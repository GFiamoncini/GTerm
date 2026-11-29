using System.Text;
using AvaloniaTerminal;
using Xunit;

namespace GTerm.Tests;

/// <summary>
/// O XTerm.NET ignora o prefixo das sequências CSI privadas: os modos de teclado que o Claude
/// Code manda deixavam o texto todo sublinhado e jogavam o cursor para o alto, com a pergunta
/// sobre confiar na pasta desenhada por cima do boneco dele. Só aparecia no Linux, porque no
/// Windows o ConPTY consome essas sequências antes.
/// </summary>
public class SequenciasPrivadasTests
{
    private static Terminal Novo() => new(new TerminalOptions { Cols = 40, Rows = 10 });

    private static (bool Sublinhado, bool Esmaecido) Atributos(Terminal terminal, int linha, int coluna)
    {
        var celula = terminal.Buffer.Lines[terminal.Buffer.YBase + linha]![coluna];
        return (celula.Attributes.IsUnderline(), celula.Attributes.IsDim());
    }

    [Theory]
    [InlineData("\x1b[>4;2m")]
    [InlineData("\x1b[>4m")]
    [InlineData("\x1b[?4m")]
    public void ModoDeTecladoNaoSublinhaNemEsmaece(string sequencia)
    {
        var terminal = Novo();

        terminal.Feed(sequencia + "X");

        Assert.Equal((false, false), Atributos(terminal, 0, 0));
    }

    [Theory]
    [InlineData("\x1b[?u")]
    [InlineData("\x1b[>1u")]
    [InlineData("\x1b[>5u")]
    [InlineData("\x1b[<u")]
    [InlineData("\x1b[?1049s")]
    [InlineData("\x1b[?1049r")]
    public void SequenciaPrivadaNaoMexeNoCursorNemNaRolagem(string sequencia)
    {
        var terminal = Novo();
        terminal.Feed("\x1b[2;2H\x1b" + "7\x1b[3;8r\x1b[5;5H"); // cursor salvo em (2,2), região 3–8

        terminal.Feed(sequencia);

        Assert.Equal((4, 4), (terminal.Buffer.Y, terminal.Buffer.X));
        Assert.Equal((2, 7), (terminal.Buffer.ScrollTop, terminal.Buffer.ScrollBottom));
        terminal.Feed("\x1b" + "8");
        Assert.Equal((1, 1), (terminal.Buffer.Y, terminal.Buffer.X));
    }

    [Fact]
    public void SequenciaCortadaEntreDuasLeiturasTambemSai()
    {
        const string saida = "a\x1b[>4;2mção\x1b[?u!";
        var bytes = Encoding.UTF8.GetBytes(saida);

        // byte a byte: o pior corte possível, menos no meio de um caractere (a FilaDeSaida cuida)
        var terminal = Novo();
        foreach (var letra in saida) terminal.Feed(letra.ToString());

        Assert.Equal("ação!", terminal.Buffer.Lines[0]!.TranslateToString(true));
        Assert.Equal((false, false), Atributos(terminal, 0, 4));

        // e em dois pedaços, cortando em cada ponto
        for (var corte = 1; corte < bytes.Length; corte++)
        {
            if ((bytes[corte] & 0xC0) == 0x80) continue;
            terminal = Novo();
            terminal.Feed(bytes[..corte]);
            terminal.Feed(bytes[corte..]);

            Assert.Equal("ação!", terminal.Buffer.Lines[0]!.TranslateToString(true));
            Assert.Equal((false, false), Atributos(terminal, 0, 4));
        }
    }

    [Fact]
    public void SequenciasComunsEModosDoDecContinuamValendo()
    {
        var terminal = Novo();

        terminal.Feed("\x1b[4;2mX\x1b[0m\x1b[?25l");
        Assert.Equal((true, true), Atributos(terminal, 0, 0));
        Assert.False(terminal.Engine.CursorVisible);

        terminal.Feed("\x1b[?25h\x1b[?1049h");
        Assert.True(terminal.Engine.CursorVisible);
        Assert.True(terminal.IsAlternateBufferActive);

        terminal.Feed("\x1b[?1049l\x1b[3;3H\x1b[s\x1b[6;6H\x1b[u");
        Assert.False(terminal.IsAlternateBufferActive);
        Assert.Equal((2, 2), (terminal.Buffer.Y, terminal.Buffer.X));
    }
}
