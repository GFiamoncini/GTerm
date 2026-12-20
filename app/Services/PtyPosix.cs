using System;
using System.Collections;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace GTerm.Services;

/// <summary>
/// Processo num pseudoterminal do Linux: o mestre fica com a gente, e o escravo vira a
/// entrada, a saída e o terminal de controle do processo, numa sessão própria (o Ctrl+C
/// chega ao grupo dele, e fechar o terminal manda o SIGHUP). É o que o VTE faz.
/// </summary>
/// <remarks>
/// O processo sobe pelo <c>posix_spawn</c>: nada de código gerenciado entre o fork e o exec.
/// O pai segura uma ponta do escravo até o processo sair. Sem isso o mestre acusa
/// desligamento antes de o filho abrir o escravo, e a leitura acabaria antes de começar; com
/// isso, o fim da leitura vem quando o processo e quem herdou o terminal dele saem.
/// </remarks>
public sealed class PtyPosix : IPseudoconsole
{
    private readonly int _mestre;
    private int _escravo;
    private int _emUso; // leituras e escritas em andamento: o fd só fecha sem nenhuma
    private bool _fechar;
    private readonly object _trava = new();
    private volatile bool _encerrado;
    private volatile bool _descartado;
    private readonly TaskCompletionSource _fimDaLeitura = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public Stream Saida { get; }

    public event Action? Encerrou;

    public int Pid { get; }

    private PtyPosix(int mestre, int escravo, int pid)
    {
        _mestre = mestre;
        _escravo = escravo;
        Pid = pid;
        Saida = new FluxoDoMestre(this);

        var espera = new Thread(Esperar) { IsBackground = true, Name = "pty " + pid };
        espera.Start();
    }

    public static PtyPosix Iniciar(string linhaDeComando, string pasta, int colunas, int linhas,
                                   IDictionary<string, string?>? ambiente = null)
    {
        var argv = LinhaDeComando.Separar(linhaDeComando);
        if (argv.Count == 0) throw new ArgumentException("Linha de comando vazia", nameof(linhaDeComando));

        var mestre = posix_openpt(O_RDWR | O_NOCTTY | O_CLOEXEC);
        if (mestre < 0) throw Erro("Não foi possível criar o pseudoterminal");

        var escravo = -1;
        try
        {
            if (grantpt(mestre) != 0 || unlockpt(mestre) != 0) throw Erro("Não foi possível liberar o pseudoterminal");
            var caminho = NomeDoEscravo(mestre);

            // UTF-8 no modo de linha: o Backspace apaga o caractere inteiro, não um byte dele
            var termios = new byte[256];
            if (tcgetattr(mestre, termios) == 0)
            {
                BitConverter.TryWriteBytes(termios.AsSpan(0, 4), BitConverter.ToUInt32(termios, 0) | IUTF8);
                tcsetattr(mestre, 0, termios);
            }
            Tamanho(mestre, colunas, linhas);

            escravo = open(caminho, O_RDWR | O_NOCTTY | O_CLOEXEC);
            if (escravo < 0) throw Erro("Não foi possível abrir " + caminho);

            var pid = Subir(argv, caminho, pasta, MontarAmbiente(ambiente), linhaDeComando);
            return new PtyPosix(mestre, escravo, pid);
        }
        catch
        {
            if (escravo >= 0) close(escravo);
            close(mestre);
            throw;
        }
    }

    public void Escrever(byte[] dados)
    {
        if (_encerrado || !Entrar()) return;
        try
        {
            var feito = 0;
            while (feito < dados.Length)
            {
                var n = write(_mestre, dados.AsSpan(feito), (nint)(dados.Length - feito));
                if (n > 0) { feito += (int)n; continue; }
                var errno = Marshal.GetLastPInvokeError();
                if (errno == EINTR) continue;
                if (errno == EAGAIN) { Thread.Sleep(1); continue; }
                return; // o processo saiu entre a tecla e a escrita: nada a fazer
            }
        }
        finally
        {
            Sair();
        }
    }

    public void Redimensionar(int colunas, int linhas)
    {
        if (colunas <= 0 || linhas <= 0 || !Entrar()) return;
        try { Tamanho(_mestre, colunas, linhas); }
        finally { Sair(); }
    }

    /// <summary>
    /// O SIGKILL só no processo, como o <c>TerminateProcess</c> do <see cref="ConPty"/>: o
    /// resto do grupo recebe do sistema o SIGHUP de quando o líder da sessão sai, como numa
    /// saída normal, e o <see cref="Esperar"/> avisa o fim.
    /// </summary>
    public void Encerrar()
    {
        if (!_encerrado && !_descartado) kill(Pid, SIGKILL);
    }

    public void Dispose()
    {
        if (_descartado) return;
        _descartado = true;

        if (!_encerrado)
        {
            // o grupo inteiro: o shell e o que estiver rodando nele. Quem segurar o SIGHUP
            // morre à força logo depois, como no TerminateProcess do Windows
            kill(-Pid, SIGHUP);
            kill(Pid, SIGHUP);
            var pid = Pid;
            Task.Delay(2000).ContinueWith(_ =>
            {
                if (_encerrado) return;
                kill(-pid, SIGKILL);
                kill(pid, SIGKILL);
            });
        }

        lock (_trava)
        {
            _fechar = true;
            if (_emUso == 0) Fechar();
        }
    }

    private void Esperar()
    {
        while (waitpid(Pid, out _, 0) < 0 && Marshal.GetLastPInvokeError() == EINTR) { }
        _encerrado = true;

        // solta a ponta do escravo: sem outro dono, a leitura chega ao fim depois de
        // entregar o que ficou no terminal
        lock (_trava)
        {
            if (_escravo >= 0) close(_escravo);
            _escravo = -1;
        }

        // o que ele escreveu antes de sair vem antes do aviso; um neto que herdou o
        // terminal (um "comando &") seguraria a leitura, e aí o aviso vai sem esperar
        _fimDaLeitura.Task.Wait(1000);
        Encerrou?.Invoke();
    }

    private bool Entrar()
    {
        lock (_trava)
        {
            if (_fechar) return false;
            _emUso++;
            return true;
        }
    }

    private void Sair()
    {
        lock (_trava)
        {
            _emUso--;
            if (_fechar && _emUso == 0) Fechar();
        }
    }

    private void Fechar()
    {
        close(_mestre);
        if (_escravo >= 0) close(_escravo);
        _escravo = -1;
        _fimDaLeitura.TrySetResult();
    }

    /// <summary>
    /// A leitura do mestre. Espera em pedaços de 200 ms para notar o descarte: um read
    /// parado não acorda com o close de outra thread, e o número do fd poderia ser
    /// reaproveitado por outro arquivo.
    /// </summary>
    private int Ler(Span<byte> destino)
    {
        while (true)
        {
            if (_descartado || !Entrar()) return Fim();
            try
            {
                var p = new PollFd { Fd = _mestre, Events = POLLIN };
                var r = poll(ref p, 1, 200);
                if (r == 0) continue;
                if (r < 0)
                {
                    if (Marshal.GetLastPInvokeError() == EINTR) continue;
                    return Fim();
                }

                var n = read(_mestre, destino, (nint)destino.Length);
                if (n > 0) return (int)n;
                if (n == 0) return Fim();
                var errno = Marshal.GetLastPInvokeError();
                if (errno is EINTR or EAGAIN) continue;
                return Fim(); // EIO: ninguém mais com o escravo aberto
            }
            finally
            {
                Sair();
            }
        }
    }

    private int Fim()
    {
        _fimDaLeitura.TrySetResult();
        return 0;
    }

    private sealed class FluxoDoMestre(PtyPosix pty) : Stream
    {
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

        public override int Read(byte[] buffer, int offset, int count) => pty.Ler(buffer.AsSpan(offset, count));
        public override int Read(Span<byte> buffer) => pty.Ler(buffer);
        public override void Write(byte[] buffer, int offset, int count) => pty.Escrever(buffer[offset..(offset + count)]);
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
    }

    private static int Subir(List<string> argv, string escravo, string pasta, List<string> ambiente, string linha)
    {
        var acoes = Marshal.AllocHGlobal(256);
        var atributos = Marshal.AllocHGlobal(1024);
        var todos = Marshal.AllocHGlobal(256);
        var nenhum = Marshal.AllocHGlobal(256);
        var args = Vetor(argv);
        var amb = Vetor(ambiente);
        try
        {
            posix_spawn_file_actions_init(acoes);
            posix_spawnattr_init(atributos);
            try
            {
                // o escravo, aberto depois do setsid e sem O_NOCTTY, vira o terminal de
                // controle da sessão nova; as outras duas saídas são cópias dele
                posix_spawn_file_actions_addopen(acoes, 0, escravo, O_RDWR, 0);
                posix_spawn_file_actions_adddup2(acoes, 0, 1);
                posix_spawn_file_actions_adddup2(acoes, 0, 2);
                posix_spawn_file_actions_addchdir_np(acoes, pasta);

                // o .NET ignora o SIGPIPE e bloqueia sinais nas threads dele, e o filho
                // herdaria os dois: o "yes | head" nunca terminaria
                sigfillset(todos);
                sigemptyset(nenhum);
                posix_spawnattr_setsigdefault(atributos, todos);
                posix_spawnattr_setsigmask(atributos, nenhum);
                posix_spawnattr_setflags(atributos, (short)(POSIX_SPAWN_SETSID | POSIX_SPAWN_SETSIGDEF | POSIX_SPAWN_SETSIGMASK));

                var erro = posix_spawnp(out var pid, argv[0], acoes, atributos, args, amb);
                if (erro != 0)
                    throw new Win32Exception(erro, "Não foi possível iniciar " + linha);
                return pid;
            }
            finally
            {
                posix_spawn_file_actions_destroy(acoes);
                posix_spawnattr_destroy(atributos);
            }
        }
        finally
        {
            Liberar(args, argv.Count);
            Liberar(amb, ambiente.Count);
            Marshal.FreeHGlobal(acoes);
            Marshal.FreeHGlobal(atributos);
            Marshal.FreeHGlobal(todos);
            Marshal.FreeHGlobal(nenhum);
        }
    }

    /// <summary>
    /// O ambiente herdado com os ajustes pedidos (null remove a variável). O TERM é o do
    /// GTerm, não o de onde o app foi aberto: o XTerm.NET fala xterm-256color.
    /// </summary>
    private static List<string> MontarAmbiente(IDictionary<string, string?>? ajustes)
    {
        var vars = new SortedDictionary<string, string>(StringComparer.Ordinal);
        foreach (DictionaryEntry e in Environment.GetEnvironmentVariables())
            vars[(string)e.Key] = (string?)e.Value ?? "";
        vars["TERM"] = "xterm-256color";
        vars["COLORTERM"] = "truecolor";
        vars["TERM_PROGRAM"] = "GTerm";
        foreach (var nome in new[] { "VTE_VERSION", "TERM_PROGRAM_VERSION", "KITTY_WINDOW_ID", "GHOSTTY_RESOURCES_DIR" })
            vars.Remove(nome);
        if (ajustes is not null)
            foreach (var (nome, valor) in ajustes)
                if (valor is null) vars.Remove(nome);
                else vars[nome] = valor;
        return vars.Select(v => v.Key + "=" + v.Value).ToList();
    }

    private static string NomeDoEscravo(int mestre)
    {
        var buffer = new byte[256];
        if (ptsname_r(mestre, buffer, (nuint)buffer.Length) != 0) throw Erro("Pseudoterminal sem nome");
        return Encoding.UTF8.GetString(buffer, 0, Array.IndexOf(buffer, (byte)0));
    }

    private static void Tamanho(int fd, int colunas, int linhas)
    {
        var ws = new WinSize
        {
            Linhas = (ushort)Math.Clamp(linhas, 1, ushort.MaxValue),
            Colunas = (ushort)Math.Clamp(colunas, 1, ushort.MaxValue),
        };
        ioctl(fd, TIOCSWINSZ, ref ws);
    }

    // vetor de strings C terminado em NULL, como o argv e o envp
    private static IntPtr Vetor(List<string> itens)
    {
        var vetor = Marshal.AllocHGlobal(IntPtr.Size * (itens.Count + 1));
        for (var i = 0; i < itens.Count; i++)
            Marshal.WriteIntPtr(vetor, i * IntPtr.Size, Marshal.StringToCoTaskMemUTF8(itens[i]));
        Marshal.WriteIntPtr(vetor, itens.Count * IntPtr.Size, IntPtr.Zero);
        return vetor;
    }

    private static void Liberar(IntPtr vetor, int quantos)
    {
        for (var i = 0; i < quantos; i++) Marshal.FreeCoTaskMem(Marshal.ReadIntPtr(vetor, i * IntPtr.Size));
        Marshal.FreeHGlobal(vetor);
    }

    private static Win32Exception Erro(string mensagem) => new(Marshal.GetLastPInvokeError(), mensagem);

    // ------------------------------------------------------------------ libc (glibc, Linux)

    private const string Libc = "libc.so.6";

    private const int O_RDWR = 0x2;
    private const int O_NOCTTY = 0x100;
    private const int O_CLOEXEC = 0x80000;
    private const uint IUTF8 = 0x4000;
    private const nuint TIOCSWINSZ = 0x5414;
    private const short POLLIN = 0x1;
    private const short POSIX_SPAWN_SETSIGDEF = 0x04;
    private const short POSIX_SPAWN_SETSIGMASK = 0x08;
    private const short POSIX_SPAWN_SETSID = 0x80;
    private const int SIGHUP = 1;
    private const int SIGKILL = 9;
    private const int EINTR = 4;
    private const int EAGAIN = 11;

    [StructLayout(LayoutKind.Sequential)]
    private struct WinSize
    {
        public ushort Linhas, Colunas, LarguraPx, AlturaPx;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PollFd
    {
        public int Fd;
        public short Events, REvents;
    }

    [DllImport(Libc, SetLastError = true)] private static extern int posix_openpt(int flags);
    [DllImport(Libc, SetLastError = true)] private static extern int grantpt(int fd);
    [DllImport(Libc, SetLastError = true)] private static extern int unlockpt(int fd);
    [DllImport(Libc, SetLastError = true)] private static extern int ptsname_r(int fd, byte[] buffer, nuint tamanho);
    [DllImport(Libc, SetLastError = true)] private static extern int tcgetattr(int fd, byte[] termios);
    [DllImport(Libc, SetLastError = true)] private static extern int tcsetattr(int fd, int quando, byte[] termios);
    [DllImport(Libc, SetLastError = true)] private static extern int ioctl(int fd, nuint pedido, ref WinSize ws);
    [DllImport(Libc, SetLastError = true)] private static extern int open([MarshalAs(UnmanagedType.LPUTF8Str)] string caminho, int flags);
    [DllImport(Libc, SetLastError = true)] private static extern int close(int fd);
    [DllImport(Libc, SetLastError = true)] private static extern nint read(int fd, ref byte buffer, nint tamanho);
    [DllImport(Libc, SetLastError = true)] private static extern nint write(int fd, ref byte buffer, nint tamanho);
    [DllImport(Libc, SetLastError = true)] private static extern int poll(ref PollFd fds, nuint quantos, int prazo);
    [DllImport(Libc, SetLastError = true)] private static extern int waitpid(int pid, out int status, int opcoes);
    [DllImport(Libc, SetLastError = true)] private static extern int kill(int pid, int sinal);
    [DllImport(Libc)] private static extern int sigfillset(IntPtr conjunto);
    [DllImport(Libc)] private static extern int sigemptyset(IntPtr conjunto);
    [DllImport(Libc)] private static extern int posix_spawn_file_actions_init(IntPtr acoes);
    [DllImport(Libc)] private static extern int posix_spawn_file_actions_destroy(IntPtr acoes);
    [DllImport(Libc)] private static extern int posix_spawn_file_actions_addopen(IntPtr acoes, int fd,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string caminho, int flags, uint modo);
    [DllImport(Libc)] private static extern int posix_spawn_file_actions_adddup2(IntPtr acoes, int fd, int novo);
    [DllImport(Libc)] private static extern int posix_spawn_file_actions_addchdir_np(IntPtr acoes,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string pasta);
    [DllImport(Libc)] private static extern int posix_spawnattr_init(IntPtr atributos);
    [DllImport(Libc)] private static extern int posix_spawnattr_destroy(IntPtr atributos);
    [DllImport(Libc)] private static extern int posix_spawnattr_setflags(IntPtr atributos, short flags);
    [DllImport(Libc)] private static extern int posix_spawnattr_setsigdefault(IntPtr atributos, IntPtr conjunto);
    [DllImport(Libc)] private static extern int posix_spawnattr_setsigmask(IntPtr atributos, IntPtr conjunto);
    [DllImport(Libc)] private static extern int posix_spawnp(out int pid,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string arquivo, IntPtr acoes, IntPtr atributos, IntPtr argv, IntPtr envp);

    private static nint read(int fd, Span<byte> buffer, nint tamanho) =>
        read(fd, ref MemoryMarshal.GetReference(buffer), tamanho);

    private static nint write(int fd, ReadOnlySpan<byte> buffer, nint tamanho) =>
        write(fd, ref MemoryMarshal.GetReference(buffer), tamanho);
}

/// <summary>
/// Separa a linha de comando no formato do Windows (a que o resto do app monta) nos
/// argumentos do programa: espaço separa, aspas juntam, <c>\"</c> é uma aspa. Sem shell no
/// meio, nada é expandido: um <c>$</c> no pedido continua sendo um <c>$</c>.
/// </summary>
public static class LinhaDeComando
{
    public static List<string> Separar(string linha)
    {
        var args = new List<string>();
        var atual = new StringBuilder();
        var temArgumento = false;
        var entreAspas = false;
        for (var i = 0; i < linha.Length; i++)
        {
            var c = linha[i];
            if (c == '\\' && i + 1 < linha.Length && linha[i + 1] == '"')
            {
                atual.Append('"');
                temArgumento = true;
                i++;
            }
            else if (c == '"')
            {
                entreAspas = !entreAspas;
                temArgumento = true;
            }
            else if (!entreAspas && (c == ' ' || c == '\t'))
            {
                if (temArgumento) args.Add(atual.ToString());
                atual.Clear();
                temArgumento = false;
            }
            else
            {
                atual.Append(c);
                temArgumento = true;
            }
        }
        if (temArgumento) args.Add(atual.ToString());
        return args;
    }
}
