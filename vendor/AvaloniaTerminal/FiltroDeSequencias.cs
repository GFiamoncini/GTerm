using System.Text;

namespace AvaloniaTerminal;

/// <summary>
/// GTerm: tira da saída as sequências CSI privadas que o XTerm.NET 1.0.16 lê como se fossem as
/// comuns, porque ignora o prefixo. O Claude Code manda ESC[&gt;4;2m (modo do teclado), que
/// virava "sublinhado e esmaecido" pela conversa afora, e ESC[?u / ESC[&gt;1u (protocolo de
/// teclado do kitty), que viravam "restaurar cursor": o texto seguinte saía no alto, por cima
/// do que já estava lá. No Windows o ConPTY consome essas sequências; o PTY do Linux entrega
/// tudo. A 3.x da biblioteca trata isso, mas pede o .NET 10 (ver o csproj).
/// </summary>
internal sealed class FiltroDeSequencias
{
    private enum Estado { Texto, Esc, Csi, Privada }

    // uma sequência de verdade não chega perto disto: passou, não é uma, e vai como veio
    private const int MaiorSequencia = 64;

    // o começo de uma sequência que ainda não se sabe se sai; a leitura corta onde quiser
    private readonly StringBuilder _retido = new();
    private Estado _estado;

    public string Filtrar(string entrada)
    {
        if (_estado == Estado.Texto && entrada.IndexOf('\x1b') < 0) return entrada;

        var saida = new StringBuilder(entrada.Length + _retido.Length);
        foreach (var c in entrada)
        {
            switch (_estado)
            {
                case Estado.Esc when c == '[':
                    Reter(c, Estado.Csi);
                    continue;
                case Estado.Csi when c is '<' or '=' or '>' or '?':
                    Reter(c, Estado.Privada);
                    continue;
                case Estado.Privada when c is >= ' ' and <= '?' && _retido.Length < MaiorSequencia:
                    _retido.Append(c); // parâmetros e intermediários
                    continue;
                case Estado.Privada when c is >= '@' and <= '~':
                    if (!Sai(_retido[2], c)) saida.Append(_retido).Append(c);
                    _retido.Clear();
                    _estado = Estado.Texto;
                    continue;
            }

            // não é sequência privada: o que estava retido segue, e o caractere conta de novo
            saida.Append(_retido);
            _retido.Clear();
            _estado = Estado.Texto;

            if (c == '\x1b') Reter(c, Estado.Esc);
            else saida.Append(c);
        }

        return saida.ToString();
    }

    private void Reter(char c, Estado proximo)
    {
        _retido.Append(c);
        _estado = proximo;
    }

    // com <, = e > só há modos de teclado e consultas, nada que mude a tela. Com ? há os
    // modos do DEC (?25h, ?1049h), que ficam; saem os que se confundem com cor e atributo (m),
    // restaurar e salvar o cursor (u, s) e região de rolagem (r)
    private static bool Sai(char prefixo, char final) => prefixo != '?' || final is 'm' or 'u' or 's' or 'r';
}
