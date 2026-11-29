using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace GTerm.Services;

/// <summary>Um shell que o terminal sabe abrir.</summary>
/// <param name="Caminho">No Linux, o executável que veio do /etc/shells.</param>
public sealed record Shell(string Id, string Nome, string? Caminho = null)
{
    public override string ToString() => Nome;
}

/// <summary>Linha de comando e ambiente de cada shell, achando o executável na máquina.</summary>
public static class Shells
{
    // antes do Todos: os campos estáticos sobem na ordem do arquivo
    /// <summary>Entradas do /etc/shells que não são shells de uso interativo.</summary>
    private static readonly HashSet<string> Escondidos = new() { "nologin", "false", "git-shell", "tmux", "screen" };

    private static readonly Dictionary<string, string> Nomes = new()
    {
        ["bash"] = "Bash", ["zsh"] = "Zsh", ["fish"] = "Fish", ["sh"] = "sh", ["dash"] = "Dash",
        ["tcsh"] = "tcsh", ["csh"] = "csh", ["ksh"] = "KornShell", ["nu"] = "Nushell", ["pwsh"] = "PowerShell",
    };

    /// <summary>O primeiro da lista: no Windows o PowerShell, no Linux o shell do usuário.</summary>
    public static string Padrao => Todos[0].Id;

    public static readonly IReadOnlyList<Shell> Todos = OperatingSystem.IsWindows()
        ? new[]
        {
            new Shell("pwsh", "PowerShell"),
            new Shell("cmd", "Prompt de Comando"),
            new Shell("gitbash", "Git Bash"),
        }
        : DoSistema(Ler("/etc/shells"), Environment.GetEnvironmentVariable("SHELL"), File.Exists);

    /// <summary>Id desconhecido (workspace editado à mão) cai no padrão.</summary>
    public static Shell Achar(string? id) =>
        Todos.FirstOrDefault(s => s.Id.Equals(id, StringComparison.OrdinalIgnoreCase)) ?? Todos[0];

    /// <summary>
    /// Linha de comando e ajustes de ambiente (null = herdar). <paramref name="existe"/> e
    /// <paramref name="path"/> só são trocados nos testes.
    /// </summary>
    public static (string Linha, Dictionary<string, string?>? Ambiente) Comando(
        string? id, Func<string, bool>? existe = null, string? path = null)
    {
        if (!OperatingSystem.IsWindows()) return DoLinux(Achar(id));

        existe ??= File.Exists;
        path ??= Environment.GetEnvironmentVariable("PATH") ?? "";

        // Todo shell sai daqui avisando quando um comando termina (OSC 133;D e, onde dá, o
        // código de saída): é disso que a Atividade tira o verde e o vermelho da sidebar.
        switch (Achar(id).Id)
        {
            case "cmd":
                // $E é o ESC; o cmd não tem como pôr o código de saída no prompt
                return ("cmd.exe", new Dictionary<string, string?> { ["PROMPT"] = @"$E]133;D$E\$P$G" });

            case "gitbash":
                var bash = Bash(existe, path) ?? throw new FileNotFoundException(
                    "Git Bash não encontrado. Instale o Git ou escolha outro shell para o projeto.");
                return ($"\"{bash}\" --login -i", new Dictionary<string, string?>
                {
                    // o /etc/profile do Git Bash vai para o HOME sem isto
                    ["CHERE_INVOKING"] = "1",
                    ["MSYSTEM"] = "MINGW64",
                    ["TERM"] = "xterm-256color",
                    // um .bashrc que defina PROMPT_COMMAND vence este, e aí o estado não muda
                    ["PROMPT_COMMAND"] = @"printf '\033]133;D;%s\007' ""$?""",
                });

            default:
                // PowerShell 7 quando instalado; o 5.1 vem com o Windows
                return (PowerShell(existe, path) + " -NoLogo -NoExit -EncodedCommand " + Codificar(MarcaDoPowerShell), null);
        }
    }

    /// <summary>
    /// Linha de comando do painel lateral: um PowerShell sem perfil (para abrir na hora)
    /// que roda o script e sai com ele.
    /// </summary>
    public static string Painel(string script, Func<string, bool>? existe = null, string? path = null) =>
        !OperatingSystem.IsWindows()
        ? Cia.Aspas(Todos[0].Caminho ?? "/bin/sh") + " -c " + Cia.Aspas(script)
        : PowerShell(existe ?? File.Exists, path ?? Environment.GetEnvironmentVariable("PATH") ?? "") +
        " -NoLogo -NoProfile -EncodedCommand " + Codificar(script);

    private static string PowerShell(Func<string, bool> existe, string path) =>
        NoPath("pwsh.exe", existe, path) is { } pwsh ? $"\"{pwsh}\"" : "powershell.exe";

    // em base64 o script chega inteiro, sem briga de aspas na linha de comando
    private static string Codificar(string script) =>
        Convert.ToBase64String(System.Text.Encoding.Unicode.GetBytes(script));

    /// <summary>
    /// Roda depois do perfil do usuário e embrulha o prompt que ele deixou (oh-my-posh,
    /// starship, o padrão). O Write-Error devolve o <c>$?</c> de falha que as linhas
    /// anteriores apagaram: o prompt original também decide o que mostrar por ele.
    /// </summary>
    private const string MarcaDoPowerShell = """
        $global:__gtermPrompt = $function:prompt
        function global:prompt {
            $ok = $?
            $codigo = $global:LASTEXITCODE
            $saida = if ($ok) { 0 } elseif ($codigo) { $codigo } else { 1 }
            $marca = "$([char]27)]133;D;$saida$([char]7)"
            $global:LASTEXITCODE = $codigo
            if (-not $ok) { Write-Error 'falha' -ErrorAction Ignore }
            $marca + ($global:__gtermPrompt.Invoke() -join '')
        }
        """;

    private static string? NoPath(string exe, Func<string, bool> existe, string path) =>
        path.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(p => Path.Combine(p, exe))
            .FirstOrDefault(existe);

    /// <summary>
    /// O bash.exe da instalação do Git. O git-bash.exe não serve: ele abre a janela do
    /// mintty em vez de conversar pelo pseudoconsole.
    /// </summary>
    private static string? Bash(Func<string, bool> existe, string path)
    {
        // no PATH costuma estar Git\cmd: a raiz da instalação é a pasta acima
        var raizes = path.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(p => existe(Path.Combine(p, "git.exe")))
            .Select(p => Path.GetDirectoryName(p.TrimEnd('\\', '/')) ?? "")
            .Concat(new[]
            {
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Git"),
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), "Git"),
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs", "Git"),
            });

        return raizes.Where(r => r.Length > 0)
            .Select(r => Path.Combine(r, "bin", "bash.exe"))
            .FirstOrDefault(existe);
    }

    // ------------------------------------------------------------------ Linux

    /// <summary>
    /// Um perfil por shell do /etc/shells, o do usuário em primeiro: a mesma regra do GTerm
    /// do Linux (<c>src/lib/shells.js</c>). O Fedora lista /bin/bash e /usr/bin/bash: fica o
    /// primeiro que existir.
    /// </summary>
    internal static IReadOnlyList<Shell> DoSistema(string texto, string? doUsuario, Func<string, bool> existe)
    {
        var lista = new List<Shell>();
        foreach (var bruta in texto.Split('\n'))
        {
            var linha = bruta.Trim();
            if (linha.Length == 0 || linha.StartsWith('#')) continue;
            var id = linha[(linha.LastIndexOf('/') + 1)..];
            if (Escondidos.Contains(id) || lista.Any(s => s.Id == id) || !existe(linha)) continue;
            lista.Add(new Shell(id, Nomes.GetValueOrDefault(id, id), linha));
        }

        if (doUsuario is { Length: > 0 })
        {
            var id = doUsuario[(doUsuario.LastIndexOf('/') + 1)..];
            var dele = lista.FirstOrDefault(s => s.Id == id) ?? new Shell(id, Nomes.GetValueOrDefault(id, id), doUsuario);
            lista.Remove(dele);
            lista.Insert(0, dele);
        }
        if (lista.Count == 0) lista.Add(new Shell("sh", "sh", "/bin/sh"));
        return lista;
    }

    private static string Ler(string arquivo)
    {
        try { return File.ReadAllText(arquivo); }
        catch (IOException) { return ""; }
        catch (UnauthorizedAccessException) { return ""; }
    }

    /// <summary>
    /// O shell interativo, sem ser de login (como o Ptyxis e o GTerm do Linux), com a marca
    /// do fim de cada comando: no bash pelo PROMPT_COMMAND, como no Git Bash; no zsh por um
    /// .zshenv do GTerm que devolve o ZDOTDIR do usuário (o jeito do kitty e do ghostty).
    /// </summary>
    private static (string Linha, Dictionary<string, string?>? Ambiente) DoLinux(Shell shell)
    {
        var linha = Cia.Aspas(shell.Caminho ?? shell.Id);
        switch (shell.Id)
        {
            // o sh do Fedora é o bash, que também roda o PROMPT_COMMAND; o dash só ignora
            case "bash" or "sh":
                return (linha, new Dictionary<string, string?>
                {
                    ["PROMPT_COMMAND"] = @"printf '\033]133;D;%s\007' ""$?""",
                });

            case "zsh":
                var pasta = Path.Combine(Temporarios.Pasta, "zsh");
                Directory.CreateDirectory(pasta);
                var zshenv = Path.Combine(pasta, ".zshenv");
                if (!File.Exists(zshenv) || File.ReadAllText(zshenv) != IntegracaoDoZsh)
                    File.WriteAllText(zshenv, IntegracaoDoZsh);
                return (linha, new Dictionary<string, string?>
                {
                    ["GTERM_ZDOTDIR"] = Environment.GetEnvironmentVariable("ZDOTDIR"),
                    ["ZDOTDIR"] = pasta,
                });

            default:
                return (linha, null);
        }
    }

    /// <summary>
    /// Roda antes de tudo do usuário: devolve o ZDOTDIR dele (o .zshrc vem de lá), carrega
    /// o .zshenv dele e põe a marca no começo do precmd, para ela ver o <c>$?</c> do comando.
    /// </summary>
    private const string IntegracaoDoZsh = """
        # GTerm: devolve o ZDOTDIR do usuário e marca o fim de cada comando (OSC 133;D)
        if [[ -n ${GTERM_ZDOTDIR-} ]]; then ZDOTDIR=$GTERM_ZDOTDIR; else unset ZDOTDIR; fi
        unset GTERM_ZDOTDIR
        [[ -f ${ZDOTDIR:-$HOME}/.zshenv ]] && builtin source ${ZDOTDIR:-$HOME}/.zshenv
        if [[ -o interactive ]]; then
          __gterm_marca() { builtin print -n "\e]133;D;$?\a" }
          typeset -ga precmd_functions
          precmd_functions=(__gterm_marca ${precmd_functions:#__gterm_marca})
        fi

        """;
}

/// <summary>
/// Onde ficam os arquivos de cada terminal (o do estado dos hooks, a integração do zsh).
/// No Linux, o $XDG_RUNTIME_DIR: só do usuário. No /tmp, outro usuário da máquina poderia
/// criar antes o .zshenv que o zsh do GTerm vai carregar.
/// </summary>
public static class Temporarios
{
    public static string Pasta =>
        OperatingSystem.IsWindows() ? Path.Combine(Path.GetTempPath(), "gterm")
        : Environment.GetEnvironmentVariable("XDG_RUNTIME_DIR") is { Length: > 0 } run ? Path.Combine(run, "gterm")
        : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".cache", "gterm");
}
