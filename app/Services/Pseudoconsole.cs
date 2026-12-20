using System;
using System.Collections.Generic;
using System.IO;

namespace GTerm.Services;

/// <summary>
/// Um processo que acha que está num terminal de verdade: a gente lê e escreve o fluxo VT
/// dele. No Windows é o ConPTY (<see cref="ConPty"/>); no Linux, um PTY (<see cref="PtyPosix"/>).
/// </summary>
public interface IPseudoconsole : IDisposable
{
    /// <summary>Saída do processo, já com as sequências VT (UTF-8). Termina quando ele sai.</summary>
    Stream Saida { get; }

    /// <summary>Disparado (fora da thread de UI) quando o processo termina.</summary>
    event Action? Encerrou;

    /// <summary>O processo que roda no terminal (o Claude, nos terminais dos projetos).</summary>
    int Pid { get; }

    void Escrever(byte[] dados);

    void Redimensionar(int colunas, int linhas);

    /// <summary>
    /// Encerra o processo à força, sem fechar o terminal: o que ele escreveu continua na
    /// tela, e o <see cref="Encerrou"/> dispara como numa saída normal.
    /// </summary>
    void Encerrar();
}

public static class Pseudoconsole
{
    /// <param name="linhaDeComando">
    /// No formato do Windows: o programa e os argumentos separados por espaço, entre aspas
    /// o que tem espaço (<see cref="Cia.Aspas"/>). No Linux ela é separada do mesmo jeito,
    /// sem shell no meio (<see cref="LinhaDeComando.Separar"/>).
    /// </param>
    /// <param name="ambiente">Ajustes no ambiente herdado; null remove a variável.</param>
    public static IPseudoconsole Iniciar(string linhaDeComando, string pasta, int colunas, int linhas,
                                         IDictionary<string, string?>? ambiente = null) =>
        OperatingSystem.IsWindows()
            ? ConPty.Iniciar(linhaDeComando, pasta, colunas, linhas, ambiente)
            : PtyPosix.Iniciar(linhaDeComando, pasta, colunas, linhas, ambiente);
}
