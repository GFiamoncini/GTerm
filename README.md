# GTerm

Terminal com os projetos do `cia` à esquerda e o Claude Code numa aba por projeto.
C# / .NET 10 + Avalonia, para Windows e Linux.

- **Os projetos numa árvore**: Favoritos, Recentes e uma pasta por base, as mesmas do `cia`
  (os dois dividem o `estado.json`). Cada projeto mostra o estado do Claude, e a aba fica
  amarela quando um deles espera por você.
- **O Claude direto no terminal do projeto**: retoma a sessão de hoje, abre sessão nova,
  compacta, roda o code review e mostra o consumo (o contexto da conversa e os limites do
  plano).
- **As abas ficam na barra de título**, como no Windows Terminal, e não têm botão de fechar:
  encerrar o Claude ou fechar a janela com terminal vivo sempre confirma antes.

## Download (Windows)

Em [Releases](https://github.com/GFiamoncini/GTerm/releases/latest):

- `GTerm-<versão>-standalone.exe`: não precisa de nada instalado.
- `GTerm-<versão>.exe`: menor, precisa do
  [.NET 10 Desktop Runtime](https://dotnet.microsoft.com/download/dotnet/10.0).

O GTerm procura a versão nova uma vez por dia; também dá para procurar em
Configurações → Sobre.

## Linux

Baixe o `GTerm-<versão>-linux-x64` da [última versão](https://github.com/GFiamoncini/GTerm/releases/latest)
numa pasta sua (`~/.local/opt/GTerm/GTerm`, por exemplo), dê `chmod +x` e execute: não precisa do
.NET instalado, e as versões seguintes ele mesmo instala. Para compilar, com o SDK do .NET 10:

```bash
git clone https://github.com/GFiamoncini/GTerm.git
cd GTerm
dotnet publish app -c Release -o dist/linux
./dist/linux/GTerm
```

Os projetos vêm do `cia` do Linux (`~/.config/zsh/cia.zsh` e `~/.local/share/cia`).

## Desenvolvimento

```bash
dotnet run --project app   # abre o aplicativo
dotnet build               # compila
dotnet test                # testes (xunit)
```

As orientações para trabalhar no código estão no [CLAUDE.md](CLAUDE.md).

## Repositório

Até 29/11/2026 o GTerm ficava em github.com/GFBmsoft/GTerm, e as versões até a 1.0.0.36
continuam lá. Quem tem uma delas instalada precisa baixar a 1.0.0.37 daqui uma vez; daí em
diante as atualizações chegam sozinhas.

## Licença

[GPL-3.0](LICENSE). O `vendor/AvaloniaTerminal` tem a licença dele na pasta, e os ícones
da fonte `GTerm Glifos` são da Fluent UI System Icons (MIT).
