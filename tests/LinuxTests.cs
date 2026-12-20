using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using GTerm.Services;
using GTerm.Views;
using Xunit;

namespace GTerm.Tests;

/// <summary>Teste que só faz sentido no Linux: no Windows aparece como ignorado.</summary>
public sealed class SoNoLinuxAttribute : FactAttribute
{
    public SoNoLinuxAttribute()
    {
        if (OperatingSystem.IsWindows()) Skip = "só no Linux";
    }
}

/// <summary>Teste que só faz sentido no Windows: no Linux aparece como ignorado.</summary>
public sealed class SoNoWindowsAttribute : FactAttribute
{
    public SoNoWindowsAttribute()
    {
        if (!OperatingSystem.IsWindows()) Skip = "só no Windows";
    }
}

/// <summary>
/// O shell e o Claude de mentira dos testes, um por sistema. O Claude mostra os argumentos e
/// fica aberto como ele; no Linux, num sh sem perfil, para não carregar o do usuário.
/// </summary>
public static class DeTeste
{
    // no Linux o sh: no Fedora é o bash sem o .bashrc do usuário, com o prompt sempre igual
    public static string Shell => OperatingSystem.IsWindows() ? "cmd" : "sh";

    public static char Prompt => OperatingSystem.IsWindows() ? '>' : '$';

    /// <summary>O prompt de um shell aberto na pasta: o do cmd mostra o caminho, o do sh não.</summary>
    public static string PromptNaPasta(string pasta) => OperatingSystem.IsWindows() ? pasta + ">" : "$";

    /// <summary>O arquivo do aviso do hook, como o shell de teste escreve a variável.</summary>
    public static string ArquivoDeEstado => OperatingSystem.IsWindows() ? "%GTERM_ESTADO%" : "$GTERM_ESTADO";

    /// <summary>Limpa a tela do shell de teste: o cls do cmd; no sh, a sequência que o clear mandaria.</summary>
    public static string Limpar => OperatingSystem.IsWindows() ? "cls\r" : "printf '\\033[H\\033[2J'\r";

    public static string Claude => OperatingSystem.IsWindows()
        ? "cmd.exe /k echo"
        : "/bin/sh -c \"echo $*; exec /bin/sh\" claude";
}

/// <summary>O pseudoterminal do Linux, no lugar do ConPTY.</summary>
public class PtyPosixTests
{
    /// <summary>Lê a saída numa thread, como o TerminalSessao, e deixa esperar por um trecho.</summary>
    private sealed class Leitor
    {
        private readonly StringBuilder _saida = new();
        public readonly Task Fim;

        public Leitor(IPseudoconsole pty)
        {
            Fim = Task.Run(() =>
            {
                var buf = new byte[4096];
                int n;
                while ((n = pty.Saida.Read(buf, 0, buf.Length)) > 0)
                    lock (_saida) _saida.Append(Encoding.UTF8.GetString(buf, 0, n));
            });
        }

        public string Texto
        {
            get { lock (_saida) return _saida.ToString(); }
        }

        public async Task<string> Esperar(string trecho, int segundos = 10)
        {
            var relogio = Stopwatch.StartNew();
            while (!Texto.Contains(trecho) && relogio.Elapsed < TimeSpan.FromSeconds(segundos))
                await Task.Delay(50);
            return Texto;
        }
    }

    private static string Pasta() => Directory.CreateTempSubdirectory("gterm-pty-").FullName;

    /// <summary>O que se escreve chega ao shell, a saída volta, e ele abre na pasta pedida.</summary>
    [SoNoLinux]
    public async Task ShNoPseudoterminalRespondeNaPastaPedida()
    {
        var pasta = Pasta();
        try
        {
            using var pty = Pseudoconsole.Iniciar("/bin/sh", pasta, 120, 30, new Dictionary<string, string?> { ["PS1"] = "$ " });
            var leitor = new Leitor(pty);

            // a marca sai da conta: o terminal ecoa o que se digita, e o eco já teria o texto
            pty.Escrever(Encoding.UTF8.GetBytes("echo $((40+2)); pwd\r"));

            var texto = await leitor.Esperar(Path.GetFileName(pasta));
            Assert.Contains("42", texto);
            Assert.Contains(pasta, texto);
        }
        finally
        {
            Directory.Delete(pasta, true);
        }
    }

    /// <summary>
    /// O processo tem o terminal como terminal de controle, do tamanho pedido, com o TERM do
    /// GTerm; e redimensionar chega a ele.
    /// </summary>
    [SoNoLinux]
    public async Task TerminalDeControleDoTamanhoPedido()
    {
        var pasta = Pasta();
        try
        {
            using var pty = Pseudoconsole.Iniciar("/bin/sh", pasta, 120, 30, new Dictionary<string, string?> { ["PS1"] = "$ " });
            var leitor = new Leitor(pty);

            pty.Escrever(Encoding.UTF8.GetBytes("tty; stty size; echo T=$TERM; ps -o tty= -p $$ && echo fim$((1))\r"));
            var texto = await leitor.Esperar("fim1\r\n");
            Assert.Contains("/dev/pts/", texto);
            Assert.Contains("30 120", texto);
            Assert.Contains("T=xterm-256color", texto);
            Assert.Contains("pts/", texto[texto.IndexOf("T=xterm", StringComparison.Ordinal)..]);

            pty.Redimensionar(80, 20);
            pty.Escrever(Encoding.UTF8.GetBytes("stty size; echo fim$((2))\r"));
            Assert.Contains("20 80", await leitor.Esperar("fim2\r\n"));
        }
        finally
        {
            Directory.Delete(pasta, true);
        }
    }

    /// <summary>
    /// O Ctrl+C interrompe o que está rodando e o shell continua; e o filho não herda o
    /// SIGPIPE ignorado do .NET (o "yes | head" terminaria nunca).
    /// </summary>
    [SoNoLinux]
    public async Task CtrlCInterrompeEOSinalDoPipeEhOPadrao()
    {
        var pasta = Pasta();
        try
        {
            using var pty = Pseudoconsole.Iniciar("/bin/sh", pasta, 120, 30, new Dictionary<string, string?> { ["PS1"] = "$ " });
            var leitor = new Leitor(pty);

            pty.Escrever(Encoding.UTF8.GetBytes("sleep 30; echo nao-$((1))-interrompeu\r"));
            await Task.Delay(500);
            pty.Escrever(new byte[] { 3 });
            pty.Escrever(Encoding.UTF8.GetBytes("yes | head -n 1 && echo dep$((1))ois\r"));

            var texto = await leitor.Esperar("dep1ois\r\n");
            Assert.Contains("dep1ois\r\n", texto);
            Assert.DoesNotContain("nao-1-interrompeu", texto);
        }
        finally
        {
            Directory.Delete(pasta, true);
        }
    }

    /// <summary>
    /// Encerrou só vem depois de toda a saída: o TerminalSessao escoa o que ficou e só então
    /// escreve o aviso de processo encerrado.
    /// </summary>
    [SoNoLinux]
    public async Task EncerrouDepoisDeTodaASaida()
    {
        var pasta = Pasta();
        try
        {
            using var pty = Pseudoconsole.Iniciar("/bin/sh -c \"seq 1 50000; echo ultima\"", pasta, 120, 30);
            var encerrou = new TaskCompletionSource();
            pty.Encerrou += () => encerrou.TrySetResult();
            var leitor = new Leitor(pty);

            await encerrou.Task.WaitAsync(TimeSpan.FromSeconds(20));
            Assert.Contains("50000\r\nultima", leitor.Texto);
            await leitor.Fim.WaitAsync(TimeSpan.FromSeconds(5));
        }
        finally
        {
            Directory.Delete(pasta, true);
        }
    }

    /// <summary>Descartar mata o processo (o grupo dele), como o TerminateProcess do Windows.</summary>
    [SoNoLinux]
    public async Task DescartarEncerraOProcesso()
    {
        var pasta = Pasta();
        try
        {
            var pty = Pseudoconsole.Iniciar("/bin/sh -c \"sleep 60\"", pasta, 120, 30);
            var leitor = new Leitor(pty);
            var processo = Process.GetProcessById(pty.Pid);

            pty.Dispose();

            await processo.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10));
            await leitor.Fim.WaitAsync(TimeSpan.FromSeconds(5));
        }
        finally
        {
            Directory.Delete(pasta, true);
        }
    }

    /// <summary>
    /// O zsh do GTerm marca o fim de cada comando com o código (OSC 133;D), antes do precmd
    /// do usuário, e o .zshrc dele continua vindo do ZDOTDIR dele (aqui, o HOME de teste).
    /// </summary>
    [SoNoLinux]
    public async Task ZshMarcaOFimDeCadaComandoComOCodigo()
    {
        if (!Shells.Todos.Any(s => s.Id == "zsh")) return;
        var home = Pasta();
        try
        {
            File.WriteAllText(Path.Combine(home, ".zshrc"),
                "PS1='%% '\nmeu_precmd() { true }\nprecmd_functions+=(meu_precmd)\nexport DO_ZSHRC=sim\n");
            var (linha, ambiente) = Shells.Comando("zsh");
            ambiente!["HOME"] = home;
            ambiente["GTERM_ZDOTDIR"] = null;
            using var pty = Pseudoconsole.Iniciar(linha, home, 120, 30, ambiente);
            var leitor = new Leitor(pty);

            Assert.Contains("\x1b]133;D;0\a", await leitor.Esperar("\x1b]133;D;0\a"));
            pty.Escrever(Encoding.UTF8.GetBytes("false\r"));
            Assert.Contains("\x1b]133;D;1\a", await leitor.Esperar("\x1b]133;D;1\a"));
            pty.Escrever(Encoding.UTF8.GetBytes("echo Z=${ZDOTDIR-nenhum} R=$DO_ZSHRC P=${precmd_functions[1]}\r"));
            Assert.Contains("Z=nenhum R=sim P=__gterm_marca", await leitor.Esperar("P=__gterm_marca"));
        }
        finally
        {
            Directory.Delete(home, true);
        }
    }

    [SoNoLinux]
    public void ProgramaQueNaoExisteAvisa()
    {
        var erro = Assert.ThrowsAny<Exception>(() =>
            Pseudoconsole.Iniciar("/nao/existe/claude --resume x", Path.GetTempPath(), 80, 24));
        Assert.Contains("/nao/existe/claude", erro.Message);
    }
}

public class LinuxTests
{
    /// <summary>A linha de comando que o app monta (com <see cref="Cia.Aspas"/>) volta a ser os argumentos.</summary>
    [Fact]
    public void LinhaDeComandoSeparadaComoFoiMontada()
    {
        Assert.Equal(new[] { "/usr/bin/zsh" }, LinhaDeComando.Separar("/usr/bin/zsh"));
        Assert.Equal(new[] { "/home/gf/.local/bin/claude", "--resume", "abc" },
            LinhaDeComando.Separar("\"/home/gf/.local/bin/claude\" --resume abc"));
        Assert.Equal(new[] { "claude", "/pedido 12", "" }, LinhaDeComando.Separar("claude  \"/pedido 12\" \"\""));
        Assert.Equal(new[] { "sh", "-c", "echo \"$HOME\"" },
            LinhaDeComando.Separar("sh -c " + Cia.Aspas("echo \"$HOME\"")));
    }

    /// <summary>O /etc/shells do Fedora: um perfil por nome, sem o tmux, o do usuário em primeiro.</summary>
    [Fact]
    public void ShellsDoSistemaComoNoGTermDoLinux()
    {
        const string fedora = "/bin/sh\n/bin/bash\n/usr/bin/sh\n/usr/bin/bash\n/usr/bin/tmux\n/bin/tmux\n# x\n\n/usr/bin/zsh\n/bin/zsh\n/sbin/nologin\n";

        var lista = Shells.DoSistema(fedora, "/usr/bin/zsh", _ => true);

        Assert.Equal(new[] { "zsh", "sh", "bash" }, lista.Select(s => s.Id));
        Assert.Equal("/usr/bin/zsh", lista[0].Caminho);
        Assert.Equal("/bin/bash", lista[2].Caminho);
        Assert.Equal("Zsh", lista[0].Nome);

        // o que não existe nesta máquina fica de fora; sem nada, sobra o sh
        Assert.Equal(new[] { "bash" }, Shells.DoSistema(fedora, null, c => c == "/usr/bin/bash").Select(s => s.Id));
        Assert.Equal("sh", Shells.DoSistema("", null, _ => true).Single().Id);
    }

    /// <summary>As bases do cia do Linux: a variável, senão o padrão escrito no cia.zsh.</summary>
    [Fact]
    public void BasesDoCiaDoLinux()
    {
        const string ciaZsh = "# cia\nexport CIA_BASES=\"${CIA_BASES:-/mnt/x/Projetos:/home/gf/Projetos/}\"\n";

        Assert.Equal(new[] { "/mnt/x/Projetos", "/home/gf/Projetos" }, Cia.BasesDoLinux(null, ciaZsh));
        Assert.Equal(new[] { "/a", "/b" }, Cia.BasesDoLinux("/a: /b/ :/a", ciaZsh));
        Assert.Empty(Cia.BasesDoLinux("", ""));
    }

    // no Windows o Path.Combine junta com \, e o caminho do Linux sairia /usr/bin\claude
    [SoNoLinux]
    public void ClaudeDoPathOuDoInstaladorNativoNoLinux()
    {
        Assert.Equal("/usr/bin/claude",
            Cia.Executavel(c => c == "/usr/bin/claude", "/bin:/usr/bin", "/home/gf", windows: false));
        Assert.Equal("/home/gf/.local/bin/claude",
            Cia.Executavel(c => c == "/home/gf/.local/bin/claude", "/bin:/usr/bin", "/home/gf", windows: false));
    }

    /// <summary>
    /// No Linux o hook não leva o caminho do app: instalar de outra pasta não duplica nem
    /// deixa desatualizado, e remover tira só os do GTerm.
    /// </summary>
    [SoNoLinux]
    public void HooksDoLinuxInstaladosERemovidosPreservandoOResto()
    {
        var conta = Directory.CreateTempSubdirectory("gterm-conta-").FullName;
        try
        {
            var arquivo = Path.Combine(conta, "settings.json");
            File.WriteAllText(arquivo, """
                { "model": "opus", "hooks": { "Stop": [ { "hooks": [ { "type": "command", "command": "echo do-usuario" } ] } ] } }
                """);

            Assert.False(ClaudeHooks.Instalado(conta));
            ClaudeHooks.Instalar(conta, "/opt/GTerm/GTerm");
            ClaudeHooks.Instalar(conta, "/home/gf/outra/GTerm");
            Assert.True(ClaudeHooks.Instalado(conta));
            Assert.False(ClaudeHooks.Desatualizado(conta, "/mais/uma/GTerm"));

            var json = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(arquivo))!;
            Assert.Equal(2, json["hooks"]!["Stop"]!.AsArray().Count);
            Assert.Equal("[ -z \"$GTERM_ESTADO\" ] || echo \"concluido $$\" > \"$GTERM_ESTADO\" || true",
                json["hooks"]!["Stop"]![1]!["hooks"]![0]!["command"]!.GetValue<string>());

            ClaudeHooks.Remover(conta);
            Assert.False(ClaudeHooks.Instalado(conta));
            json = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(arquivo))!;
            Assert.Equal("echo do-usuario", json["hooks"]!["Stop"]![0]!["hooks"]![0]!["command"]!.GetValue<string>());
            Assert.Null(json["hooks"]!["Notification"]);
            Assert.Equal("opus", json["model"]!.GetValue<string>());
        }
        finally
        {
            Directory.Delete(conta, true);
        }
    }

    /// <summary>
    /// Os recentes do cia do Linux: um por caminho, comparado exato (no Linux FINANCEIRO e
    /// Financeiro são pastas diferentes), e o que o cia gravou a mais fica.
    /// </summary>
    [SoNoLinux]
    public void RecenteDoLinuxComparaOCaminhoExato()
    {
        var pasta = Directory.CreateTempSubdirectory("gterm-cia-").FullName;
        try
        {
            var arquivo = Path.Combine(pasta, "estado.json");
            File.WriteAllText(arquivo, """
                {
                  "favoritos": [ "/mnt/x/DBISAM/Financeiro" ],
                  "recentes": [
                    { "nome": "Financeiro", "quando": "", "modo": "abriu" },
                    { "caminho": "/mnt/x/dbisam/FINANCEIRO", "nome": "FINANCEIRO", "quando": "", "modo": "abriu" },
                    { "caminho": "/mnt/x/DBISAM/Financeiro", "nome": "Financeiro", "quando": "", "modo": "abriu" }
                  ],
                  "sessoes": { "Financeiro": "abc" }
                }
                """);

            Cia.RegistrarRecente(arquivo, "/mnt/x/DBISAM/Financeiro", "abriu", new DateTime(2026, 11, 24, 10, 0, 0));
            Assert.DoesNotContain("pedido", File.ReadAllText(arquivo)); // como o registrar do cia-dash.py

            var estado = Cia.LerEstado(arquivo)!;
            Assert.Equal(new[] { "/mnt/x/DBISAM/Financeiro", "/mnt/x/dbisam/FINANCEIRO" },
                estado.Recentes.Select(r => r.Referencia));
            Assert.Equal(new[] { "/mnt/x/DBISAM/Financeiro" }, estado.Favoritos);
            Assert.Contains("\"abc\"", File.ReadAllText(arquivo));
        }
        finally
        {
            Directory.Delete(pasta, true);
        }
    }

    /// <summary>
    /// O hook do Linux é a linha do GTerm do Linux, letra por letra (<c>hookCommand</c> em
    /// src/lib/claude.js): assim um reconhece os hooks instalados pelo outro.
    /// </summary>
    [SoNoLinux]
    public void HookIgualAoDoGTermDoLinux()
    {
        Assert.Equal("[ -z \"$GTERM_ESTADO\" ] || echo \"concluido $$\" > \"$GTERM_ESTADO\" || true",
            ClaudeHooks.Comando("/qualquer/GTerm", "concluido"));
        Assert.Equal("concluido", ClaudeHooks.Evento("concluido 4242\n"));
    }
}

public class BotoesDoGnomeTests
{
    /// <summary>
    /// O button-layout do GNOME como o gsettings devolve: antes dos dois-pontos é a esquerda; o
    /// que não é botão da janela fica de fora. Sem dois-pontos, tudo vai para a esquerda, como no GTK.
    /// </summary>
    [Fact]
    public void ButtonLayoutDoGnome()
    {
        Assert.Equal(":minimize,maximize,close", Lados("'appmenu:minimize,maximize,close'"));
        Assert.Equal(":close", Lados("'appmenu:close'"));
        Assert.Equal("close,maximize:minimize", Lados("close,maximize:icon,spacer,minimize"));
        Assert.Equal("close:", Lados("close"));
        Assert.Equal(":", Lados("''"));
        Assert.Equal(":", Lados(null));
        Assert.Equal(":minimize,maximize,close", Lados(BotoesDoGnome.LayoutPadrao));

        static string Lados(string? layout)
        {
            var (esquerda, direita) = BotoesDoGnome.Separar(layout);
            return string.Join(",", esquerda) + ":" + string.Join(",", direita);
        }
    }
}
