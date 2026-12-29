using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Threading;
using AvaloniaTerminal;
using CommunityToolkit.Mvvm.ComponentModel;
using GTerm.Models;
using GTerm.Services;

namespace GTerm.ViewModels;

/// <summary>O que é preciso para subir um shell (ou o Claude direto).</summary>
/// <param name="Comando">Digitado assim que o shell mostra o primeiro prompt; vazio, nada.</param>
/// <param name="AoSair">O aviso quando o processo termina; null é o de shell.</param>
/// <param name="Claude">O processo é o próprio Claude, sem shell: o fim da sessão dele é o fim do processo.</param>
public sealed record Arranque(string Linha, string Pasta, Dictionary<string, string?>? Ambiente, string? Comando,
    string? AoSair = null, bool Claude = false)
{
    /// <summary>
    /// O terminal do projeto: o Claude Code direto no pseudoconsole, sem shell no meio, na
    /// pasta e na conta do projeto. Os argumentos vêm de <see cref="Cia.Decidir"/>.
    /// </summary>
    /// <param name="claude">O executável, já entre aspas, ou o que os testes põem no lugar.</param>
    public static Arranque DoClaude(Projeto projeto, string claude, string argumentos)
    {
        // por padrão o Claude esconde o cursor do terminal e desenha o dele, um bloco em
        // vídeo invertido; com esta variável ele usa o do terminal, a barra do GTerm
        var ambiente = ComConta(null, projeto) ?? new Dictionary<string, string?>();
        ambiente["CLAUDE_CODE_NATIVE_CURSOR"] = "1";
        return new((claude + " " + argumentos).Trim(), projeto.Pasta, ambiente, null,
            "Claude encerrado — Enter retoma a sessão", Claude: true);
    }

    /// <summary>O terminal do projeto: o shell dele, na pasta e na conta do Claude dele.</summary>
    /// <param name="comando">No lugar do comando de abertura do projeto, só desta vez.</param>
    public static Arranque DoProjeto(Projeto projeto, string? comando = null)
    {
        var (linha, ambiente) = Shells.Comando(projeto.Shell);
        return new Arranque(linha, projeto.Pasta, ComConta(ambiente, projeto), comando ?? projeto.Comando);
    }

    /// <summary>
    /// O segundo terminal do projeto: o mesmo shell, pasta e conta, sem o comando de
    /// abertura. É onde se roda um build ou um git sem interromper o Claude.
    /// </summary>
    public static Arranque DoAuxiliar(Projeto projeto) => DoProjeto(projeto, "");

    /// <summary>O painel lateral: o script das preferências, na mesma pasta e conta.</summary>
    public static Arranque DoPainel(Projeto projeto, string script) =>
        new(Shells.Painel(script), projeto.Pasta, ComConta(null, projeto), null);

    private static Dictionary<string, string?>? ComConta(Dictionary<string, string?>? ambiente, Projeto projeto)
    {
        var conta = ClaudeHooks.ContaDoProjeto(projeto.Conta, projeto.Comando);
        if (!ClaudeHooks.ContaPropria(conta)) return ambiente;
        ambiente ??= new Dictionary<string, string?>();
        ambiente["CLAUDE_CONFIG_DIR"] = conta.Trim();
        return ambiente;
    }
}

/// <summary>
/// Um shell dentro de um terminal. Continua vivo ao trocar de projeto: voltar a ele devolve
/// o mesmo shell, com o histórico e o que estiver rodando.
/// </summary>
public sealed partial class TerminalSessao : ObservableObject, IDisposable
{
    private readonly Func<Arranque> _arranque;
    private IPseudoconsole? _pty;
    private int _colunas = 100;
    private int _linhas = 24;
    private bool _tamanhoConhecido;
    private Arranque? _esperandoTela;
    private string? _comando;
    private readonly Atividade _atividade = new();

    // guardado na criação: as threads de leitura e de espera do processo só publicam aqui.
    // Pedindo Dispatcher.UIThread de lá, uma thread de fundo que chegasse primeiro (nos
    // testes, entre um teste e outro) criaria o dispatcher do processo no lugar errado
    private readonly Dispatcher _ui = Dispatcher.UIThread;
    private readonly DispatcherTimer _relogio = new() { Interval = TimeSpan.FromMilliseconds(500) };

    // por onde os hooks do Claude Code avisam o estado, um arquivo por terminal
    private readonly string _arquivoDeEstado =
        Path.Combine(Temporarios.Pasta, Guid.NewGuid().ToString("n") + ".estado");
    private string _ultimoAviso = "";

    // quem digita no terminal, um de cada vez: o comando do botão e a pausa do limite não se misturam
    private readonly SemaphoreSlim _teclado = new(1, 1);

    // o /model do Code review está sendo trocado: o Claude segue parado, e outro comando não cabe
    private bool _trocandoModelo;

    // o processo é o Claude (Arranque.Claude), e quando chegou o aviso de que ele está saindo
    private bool _processoEhOClaude;
    private DateTime? _fimDaSessao;

    /// <summary>
    /// Quanto o Claude tem para sair depois do hook SessionEnd (o aviso "fim"). Há sessões em que
    /// ele imprime o "Resume this session with" e o processo não termina: o terminal ficava parado
    /// nisso, sem o aviso de encerrado e sem o Enter para retomar. Passado o prazo, é encerrado à
    /// força, como o /exit do Encerrar no fim do dele; a conversa já foi gravada.
    /// </summary>
    internal TimeSpan PrazoDepoisDoFim { get; set; } = TimeSpan.FromSeconds(5);

    public TerminalControlModel Modelo { get; }

    /// <summary>A sessão do projeto selecionado — a única visível.</summary>
    [ObservableProperty] private bool _ativa;

    /// <summary>O shell saiu (exit, Ctrl+D): Enter abre outro na mesma pasta.</summary>
    [ObservableProperty] private bool _encerrada;

    /// <summary>Rodando, aguardando, concluído ou erro: a cor do ponto na sidebar.</summary>
    [ObservableProperty] private EstadoDoTerminal _estado;

    /// <summary>O Claude está parado esperando um pedido: <see cref="ComandoAsync"/> não interrompe nada.</summary>
    [ObservableProperty] private bool _esperaComando;

    /// <summary>O estado atual é dos que pedem aviso: terminou ou está perguntando algo.</summary>
    public bool ChamaAtencao => !Encerrada && _atividade.ChamaAtencao;

    /// <summary>O processo vivo no terminal; é por ele que se sabe qual conversa do Claude a aba tem.</summary>
    public int? Pid => _pty is { } pty && !Encerrada ? pty.Pid : null;

    /// <summary>A pasta em que o processo subiu: o Ctrl+clique num caminho relativo parte dela.</summary>
    public string? Pasta { get; private set; }


    /// <summary>O terminal foi medido na tela, com estas colunas e linhas.</summary>
    public event Action<int, int>? Mediu;

    /// <summary>
    /// Empresta a medida de outro terminal a um que espera a tela para subir o shell. Os
    /// terminais dos projetos ocupam todos o mesmo espaço, e um que nunca foi mostrado não
    /// tem como se medir: sem isto, o shell dele só subiria ao ser selecionado.
    /// </summary>
    public void Medir(int colunas, int linhas)
    {
        if (_tamanhoConhecido || _esperandoTela is null) return;
        Modelo.Resize(colunas, linhas, 1, 1); // célula de 1x1: vira colunas x linhas, e avisa
    }

    public TerminalSessao(Projeto projeto) : this(() => Arranque.DoProjeto(projeto))
    {
    }

    /// <param name="arranque">
    /// Chamado a cada vez que o shell sobe: é assim que uma edição do projeto passa a valer.
    /// </param>
    public TerminalSessao(Func<Arranque> arranque)
    {
        _arranque = arranque;

        // sem reflow: TUIs de tela cheia (vim, less, git log) se desmancham ao redimensionar
        Modelo = new TerminalControlModel(new TerminalOptions
        {
            Cols = _colunas,
            Rows = _linhas,
            Scrollback = 5000,
            ReflowOnResize = false,
        });

        Modelo.UserInput += bytes =>
        {
            if (!Encerrada)
            {
                _atividade.Entrada(bytes, DateTime.UtcNow);
                Estado = _atividade.Estado;
                _pty?.Escrever(bytes);
            }
            else if (Array.IndexOf(bytes, (byte)'\r') >= 0)
                Reabrir(_arranque);
        };
        Modelo.SizeChanged += (colunas, linhas, _, _) =>
        {
            _colunas = colunas;
            _linhas = linhas;
            _tamanhoConhecido = true;

            if (_esperandoTela is { } pendente)
            {
                _esperandoTela = null;
                Reabrir(() => pendente);
            }
            else
            {
                _pty?.Redimensionar(colunas, linhas);
            }

            Mediu?.Invoke(colunas, linhas);
        };

        _relogio.Tick += (_, _) =>
        {
            LerAvisoDoClaude();
            EncerrarQuemNaoSaiu();
            _atividade.Tique(DateTime.UtcNow);
            Estado = _atividade.Estado;
            EsperaComando = _atividade.EsperaComando && !_trocandoModelo;
        };
    }

    /// <param name="esperarTela">
    /// Só sobe o shell quando o terminal souber quantas colunas e linhas tem na tela. Sem
    /// isso ele nasce em 100x24 e é redimensionado no meio do que o perfil desenha ao
    /// abrir (o pokémon, o prompt), que sai quebrado. Pasta e shell são conferidos já.
    /// </param>
    public void Iniciar(bool esperarTela = false)
    {
        var arranque = _arranque();
        if (!Directory.Exists(arranque.Pasta))
            throw new DirectoryNotFoundException("Pasta não encontrada: " + arranque.Pasta);

        if (esperarTela && !_tamanhoConhecido)
        {
            _esperandoTela = arranque;
            Encerrada = false;
            return;
        }

        Subir(arranque);
    }

    private void Subir(Arranque arranque)
    {
        var ambiente = arranque.Ambiente is null
            ? new Dictionary<string, string?>()
            : new Dictionary<string, string?>(arranque.Ambiente);
        Directory.CreateDirectory(Path.GetDirectoryName(_arquivoDeEstado)!);
        ambiente[ClaudeHooks.VarDoArquivo] = _arquivoDeEstado;

        _pty?.Dispose();
        var pty = Pseudoconsole.Iniciar(arranque.Linha, arranque.Pasta, _colunas, _linhas, ambiente);

        // o ConPTY abre limpando a tela, e o resto do app conta com isso (o que está nela é do
        // processo novo); o PTY do Linux não limpa nada. O histórico acima dela fica
        if (!OperatingSystem.IsWindows()) Modelo.Feed("\x1b[H\x1b[2J");
        _pty = pty;
        Pasta = arranque.Pasta;
        _comando = string.IsNullOrWhiteSpace(arranque.Comando) ? null : arranque.Comando.Trim();
        _processoEhOClaude = arranque.Claude;
        _fimDaSessao = null;
        Encerrada = false;
        _atividade.Reiniciar();
        Estado = _atividade.Estado;
        EsperaComando = false;
        _relogio.Start();
        var aoSair = arranque.AoSair ?? "processo encerrado — Enter abre outro";
        var fila = new FilaDeSaida();

        pty.Encerrou += () => _ui.Post(() =>
        {
            if (_pty != pty) return; // já foi trocado por um novo
            Escoar(pty, fila, int.MaxValue); // o que ele escreveu antes de sair vem antes do aviso
            Encerrada = true;
            _relogio.Stop();
            _atividade.Reiniciar();
            Estado = _atividade.Estado;
            EsperaComando = false;
            Modelo.Feed("\r\n\x1b[2m[" + aoSair + "]\x1b[0m\r\n");
        });

        Task.Run(() => LerSaida(pty, fila));
    }

    private void Reabrir(Func<Arranque> arranque)
    {
        try
        {
            var a = arranque();
            if (!Directory.Exists(a.Pasta))
                throw new DirectoryNotFoundException("Pasta não encontrada: " + a.Pasta);
            Subir(a);
        }
        catch (Exception ex) when (ex is IOException or System.ComponentModel.Win32Exception)
        {
            // pasta removida ou shell desinstalado com o app aberto
            Modelo.Feed("\r\n\x1b[31m" + ex.Message + "\x1b[0m\r\n");
        }
    }

    // o que a tela interpreta de uma vez: uns 30 ms. Entre uma vez e outra a janela desenha
    // e atende o teclado
    internal const int SaidaPorVez = 64 * 1024;

    /// <summary>
    /// Junta o que o processo escreve, e a tela escoa na prioridade de fundo. Antes ia um
    /// pedaço por vez para a fila na prioridade normal, acima do desenho e do teclado: ao
    /// retomar uma conversa longa, o Claude despeja a conversa inteira, e a janela parava
    /// até o fim, com o foco (também de fundo) esperando atrás de tudo.
    /// </summary>
    private void LerSaida(IPseudoconsole pty, FilaDeSaida fila)
    {
        var buffer = new byte[16 * 1024];
        try
        {
            while (true)
            {
                var lidos = pty.Saida.Read(buffer, 0, buffer.Length);
                if (lidos <= 0) break;

                if (fila.Juntar(buffer, lidos))
                    _ui.Post(() => Escoar(pty, fila, SaidaPorVez), DispatcherPriority.Background);
            }
        }
        catch (IOException)
        {
            // pipe fechado: o processo saiu ou a sessão foi descartada
        }
        catch (ObjectDisposedException)
        {
        }
    }

    private void Escoar(IPseudoconsole pty, FilaDeSaida fila, int maximo)
    {
        if (_pty != pty) return; // resto de um shell já trocado

        var (dados, falta) = fila.Tirar(maximo);
        if (falta) _ui.Post(() => Escoar(pty, fila, SaidaPorVez), DispatcherPriority.Background);
        if (dados.Length == 0) return;

        _atividade.Saida(dados, DateTime.UtcNow);
        Estado = _atividade.Estado;
        Modelo.Feed(dados, dados.Length);
        EnviarComandoDeAbertura();
    }

    // atalho: espera a marca do primeiro prompt; num shell que não a emite (bash com
    // PROMPT_COMMAND próprio) o comando de abertura não é enviado. Evoluir quando isso
    // aparecer, mandando depois de um prazo
    private void EnviarComandoDeAbertura()
    {
        if (_comando is not { } comando || !_atividade.ViuPrompt) return;
        _comando = null;
        Modelo.Send(comando + "\r"); // passa pela entrada: o estado já vira "rodando"
    }

    private Task<bool>? _saida;

    /// <summary>
    /// Pede ao programa que saia sozinho, digitando como o usuário faria: Ctrl+C larga o que
    /// estiver escrito na entrada (ou interrompe o que estiver rodando) e o comando de saída
    /// vai em seguida. Devolve se ele saiu no prazo; se não, quem chamou encerra à força.
    /// </summary>
    public Task<bool> SairAsync(string comando, TimeSpan prazo)
    {
        if (_saida is not { IsCompleted: false }) _saida = Sair(comando, prazo);
        return _saida;
    }

    private async Task<bool> Sair(string comando, TimeSpan prazo)
    {
        if (Encerrada) return true;
        if (_pty is null) return false; // ainda esperando a tela: não há o que pedir

        var saiu = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        void Mudou(object? _, System.ComponentModel.PropertyChangedEventArgs e)
        {
            if (e.PropertyName == nameof(Encerrada) && Encerrada) saiu.TrySetResult();
        }

        PropertyChanged += Mudou;
        try
        {
            if (await InterromperAsync(comando)) await Task.WhenAny(saiu.Task, Task.Delay(prazo));
            return Encerrada;
        }
        finally
        {
            PropertyChanged -= Mudou;
        }
    }

    /// <summary>
    /// Quando o GTerm interrompeu este Claude no limite da sessão do plano
    /// (<see cref="MainViewModel.PausarNoLimiteAsync"/>): uma vez por aba em cada janela de 5 horas.
    /// </summary>
    internal DateTime? PausadaNoLimite { get; set; }

    /// <summary>
    /// Digita no programa como o usuário faria, mesmo com ele trabalhando: o Ctrl+C interrompe o
    /// que estiver rodando, e o segundo larga o que estiver escrito na entrada. Devolve se o Enter
    /// chegou a ir.
    /// </summary>
    public async Task<bool> InterromperAsync(string texto)
    {
        if (_pty is not { } pty) return false;

        // interrompido logo depois do envio, o Claude pode devolver a mensagem à entrada,
        // e o segundo Ctrl+C a limpa. A pausa entre os dois passa da janela do "Ctrl+C de
        // novo para sair". O Enter vai depois de outra: junto com o texto, chegaria como
        // parte dele
        var ocupado = Estado is EstadoDoTerminal.Rodando or EstadoDoTerminal.Aguardando;
        return ocupado
            ? await Digitar(pty, ("\x03", 1500), ("\x03", 300), (texto, 200), ("\r", 0))
            : await Digitar(pty, ("\x03", 300), (texto, 200), ("\r", 0));
    }

    /// <summary>Uma sequência de teclas sem outra no meio: quem mais digita aqui espera a vez.</summary>
    private async Task<bool> Digitar(IPseudoconsole pty, params (string Texto, int Pausa)[] teclas)
    {
        await _teclado.WaitAsync();
        try
        {
            foreach (var (texto, pausa) in teclas)
                if (!await Teclar(pty, texto, pausa)) return false;
            return true;
        }
        finally
        {
            _teclado.Release();
        }
    }

    // entre um passo e outro o processo pode ter saído, ou a sessão ter sido descartada
    private async Task<bool> Teclar(IPseudoconsole pty, string texto, int pausa)
    {
        if (Encerrada || _pty != pty) return false;
        pty.Escrever(Encoding.UTF8.GetBytes(texto));
        await Task.Delay(pausa);
        return true;
    }

    /// <summary>
    /// Digita um comando no Claude parado, como o usuário faria: o Ctrl+C antes larga o que
    /// estiver escrito na entrada, que senão iria junto. Conta como rodando até o próximo
    /// aviso dele; o SessionStart do fim do /compact é um deles.
    /// </summary>
    public async Task ComandoAsync(string comando)
    {
        if (!EsperaComando || _pty is not { } pty) return;

        _atividade.Claude("rodando");
        Estado = _atividade.Estado;
        EsperaComando = false;
        await Digitar(pty, ("\x03", 300), (comando, 200), ("\r", 0));
    }

    /// <summary>Quanto o /model tem para responder, e quanto o comando tem para começar.</summary>
    internal TimeSpan PrazoDoModelo { get; set; } = TimeSpan.FromSeconds(15);
    internal TimeSpan PrazoDoInicio { get; set; } = TimeSpan.FromMinutes(1);

    /// <summary>Quanto a volta do modelo espera a entrada do Claude ficar vazia.</summary>
    internal TimeSpan PrazoDaEntrada { get; set; } = TimeSpan.FromSeconds(30);

    /// <summary>O que o Claude põe na frente da entrada.</summary>
    internal string Prompt { get; set; } = "❯";

    /// <summary>
    /// Digita um comando em outro modelo e volta: o /code-review não aceita escolher o modelo, usa o
    /// da conversa na hora em que começa. Sem a troca confirmada na tela o comando não vai, e a volta
    /// é pedida de qualquer jeito: o /model grava também o padrão das sessões novas. Ela só não é
    /// digitada com algo escrito na entrada, que iria junto: aí quem chama é que conserta o padrão.
    /// </summary>
    /// <param name="comecou">O comando já começou, e o modelo dele não muda mais.</param>
    public async Task<(bool Trocou, bool Voltou)> ComandoNoModeloAsync(string comando, string modelo, string volta, Func<bool> comecou)
    {
        if (!EsperaComando || _pty is not { } pty) return (true, true);

        // trocar de modelo não é trabalho do Claude: a aba só conta como rodando com o comando
        // enviado. Rodando desde o clique, a pausa do limite interrompia a troca no meio; e sem
        // comando nenhum o estado fica como os avisos dele deixaram
        _trocandoModelo = true;
        EsperaComando = false;
        bool trocou;
        try
        {
            trocou = await Digitar(pty, ("\x03", 300)) && await TrocarModeloAsync(pty, modelo);
            if (trocou && await Digitar(pty, (comando, 200), ("\r", 0)))
            {
                _atividade.Claude("rodando");
                Estado = _atividade.Estado;
            }
            else trocou = false;
        }
        finally
        {
            _trocandoModelo = false;
        }

        if (trocou)
            for (var r = Stopwatch.StartNew(); !comecou() && !Encerrada && r.Elapsed < PrazoDoInicio;)
                await Task.Delay(200);

        var voltou = await EntradaVaziaAsync(pty) && await TrocarModeloAsync(pty, volta);
        return (trocou, voltou);
    }

    private async Task<bool> EntradaVaziaAsync(IPseudoconsole pty)
    {
        for (var r = Stopwatch.StartNew(); ; await Task.Delay(200))
        {
            if (Encerrada || _pty != pty) return false;
            if (EntradaVazia(Modelo, Prompt)) return true;
            if (r.Elapsed >= PrazoDaEntrada) return false;
        }
    }

    /// <summary>
    /// Nada escrito na entrada: o cursor está logo depois do prompt (o Claude sobe com o cursor
    /// do terminal, CLAUDE_CODE_NATIVE_CURSOR). A sugestão apagada que ele mostra ali não conta.
    /// </summary>
    // atalho: com o cursor levado ao começo de um rascunho (Home) parece vazia; evoluir se acontecer,
    // olhando também o que vem depois do cursor, fora o texto apagado
    internal static bool EntradaVazia(TerminalControlModel modelo, string prompt)
    {
        var t = modelo.Terminal;
        var linha = t.Engine.GetLine(t.Buffer.YBase + t.Buffer.Y) ?? "";
        return linha[..Math.Min(t.Buffer.X, linha.Length)].TrimEnd().EndsWith(prompt, StringComparison.Ordinal);
    }

    private async Task<bool> TrocarModeloAsync(IPseudoconsole pty, string modelo)
    {
        if (!await Digitar(pty, ("/model " + modelo, 200), ("\r", 0))) return false;

        var confirmou = false;
        for (var r = Stopwatch.StartNew(); r.Elapsed < PrazoDoModelo;)
        {
            await Task.Delay(200);
            if (Encerrada || _pty != pty) return false;
            var tela = Tela();
            if (tela.Contains("Switch model?"))
            {
                // com a conversa em cache ele pergunta antes: o Enter só vai com o Yes marcado
                if (confirmou || !Regex.IsMatch(tela, @"❯\s*(\d+\.\s*)?Yes")) continue;
                confirmou = true;
                if (!await Digitar(pty, ("\r", 0))) return false;
            }
            else if (ModeloTrocado(tela, modelo)) return true;
        }
        if (Tela().Contains("Switch model?")) await Digitar(pty, ("\x1b", 300));
        return false;
    }

    /// <summary>A resposta do último /model da tela diz que ele é o <paramref name="modelo"/>.</summary>
    internal static bool ModeloTrocado(string tela, string modelo)
    {
        // só o último: a resposta de uma troca anterior pode continuar à vista
        var ultimo = tela.LastIndexOf("/model ", StringComparison.Ordinal);
        // a resposta traz o nome de vitrine ("Opus 5.6"), não o digitado ("opus[1m]", "claude-opus-5-6")
        var nome = Regex.Match(modelo, "fable|opus|sonnet|haiku", RegexOptions.IgnoreCase).Value;
        return ultimo >= 0 && Regex.IsMatch(tela[ultimo..],
            $@"^/model {Regex.Escape(modelo)}(?!\S)[\s\S]*(Set model to|Kept model as)\W*(Claude )?{nome}", RegexOptions.IgnoreCase);
    }

    private string Tela() => Tela(Modelo);

    /// <summary>O que está na tela agora. A linha 0 do buffer é a mais antiga do histórico, não a do alto da tela.</summary>
    internal static string Tela(TerminalControlModel modelo)
    {
        var t = modelo.Terminal;
        return string.Join("\n", Enumerable.Range(0, t.Rows).Select(i => t.Engine.GetLine(t.Buffer.YBase + i)));
    }

    private void LerAvisoDoClaude()
    {
        try
        {
            if (!File.Exists(_arquivoDeEstado)) return;
            // sem travar o hook: lido com o File.ReadAllText, um aviso gravado neste instante
            // era recusado, e o hook engole o erro
            var aviso = Compartilhado.Texto(_arquivoDeEstado);
            if (aviso.Length == 0) return; // pego entre o hook esvaziar o arquivo e gravar
            if (aviso == _ultimoAviso) return;
            _ultimoAviso = aviso;
            var evento = ClaudeHooks.Evento(aviso);
            _fimDaSessao = evento == "fim" ? DateTime.UtcNow : null;
            _atividade.Claude(evento);
        }
        catch (IOException)
        {
            // o hook está gravando neste instante: o próximo tique lê
        }
    }

    // atalho: um claude rodado de dentro deste (um claude -p pelo Bash) herda o arquivo de estado,
    // e o fim dele, sem outro aviso no prazo, encerra este; evoluir quando isso acontecer, gravando
    // no aviso o pid do Claude que saiu
    private void EncerrarQuemNaoSaiu()
    {
        if (!_processoEhOClaude || _fimDaSessao is not { } fim || DateTime.UtcNow - fim < PrazoDepoisDoFim) return;
        _fimDaSessao = null;
        _pty?.Encerrar(); // o Encerrou põe o aviso, como numa saída normal
    }

    public void Dispose()
    {
        _relogio.Stop();
        _esperandoTela = null;
        var pty = _pty;
        _pty = null;
        pty?.Dispose();
        try { File.Delete(_arquivoDeEstado); } catch (IOException) { }
    }
}

/// <summary>
/// A saída lida do processo, à espera da tela. A leitura junta e a tela tira, as duas por
/// aqui, de threads diferentes. Só uma tirada fica agendada por vez, e ela tira sempre em
/// caractere inteiro: o terminal decodifica cada vez por conta própria, e um UTF-8 cortado
/// na divisa (a leitura para onde o pipe quiser) virava dois "�".
/// </summary>
internal sealed class FilaDeSaida
{
    private readonly object _trava = new();
    private byte[] _dados = new byte[16 * 1024];
    private int _tamanho;
    private bool _agendada;

    /// <returns>Se quem chamou deve agendar a tirada: não havia uma agendada.</returns>
    public bool Juntar(byte[] origem, int quantos)
    {
        lock (_trava)
        {
            if (_tamanho + quantos > _dados.Length)
                Array.Resize(ref _dados, Math.Max(_dados.Length * 2, _tamanho + quantos));
            Buffer.BlockCopy(origem, 0, _dados, _tamanho, quantos);
            _tamanho += quantos;
            if (_agendada) return false;
            _agendada = true;
            return true;
        }
    }

    /// <summary>
    /// Até <paramref name="maximo"/> bytes do começo. <c>Falta</c> diz que sobrou o que
    /// tirar, e quem tirou agenda a próxima; um caractere pela metade no fim espera a
    /// leitura seguinte, que agenda.
    /// </summary>
    public (byte[] Dados, bool Falta) Tirar(int maximo)
    {
        lock (_trava)
        {
            var n = Inteiros(_dados, Math.Min(_tamanho, maximo));
            // no máximo não cabe nem um caractere: vai o primeiro, inteiro
            if (n == 0 && _tamanho > 0 && Tamanho(_dados[0]) <= _tamanho) n = Tamanho(_dados[0]);
            var dados = _dados.AsSpan(0, n).ToArray();
            Buffer.BlockCopy(_dados, n, _dados, 0, _tamanho - n);
            _tamanho -= n;
            _agendada = Inteiros(_dados, _tamanho) > 0;
            return (dados, _agendada);
        }
    }

    /// <summary>
    /// Quantos dos primeiros <paramref name="n"/> bytes dá para mandar sem cortar um
    /// caractere: o último que começa nos três bytes finais, se não estiver completo, fica.
    /// Byte inválido passa como está, e o decodificador mostra "�" como antes.
    /// </summary>
    internal static int Inteiros(byte[] dados, int n)
    {
        for (var i = n - 1; i >= Math.Max(n - 3, 0); i--)
        {
            var b = dados[i];
            if ((b & 0xC0) == 0x80) continue; // continuação: o começo está antes
            return i + Tamanho(b) > n ? i : n;
        }
        return n;
    }

    // quantos bytes tem o caractere que começa com este; continuação ou inválido, um
    private static int Tamanho(byte b) =>
        b < 0x80 ? 1 : (b & 0xE0) == 0xC0 ? 2 : (b & 0xF0) == 0xE0 ? 3 : (b & 0xF8) == 0xF0 ? 4 : 1;
}
