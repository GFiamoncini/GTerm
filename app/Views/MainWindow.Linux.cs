using System;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;

namespace GTerm.Views;

/// <summary>
/// A faixa das abas como barra de título no Linux. Lá o Avalonia não estende a área do app até
/// a barra (o ExtendClientAreaToDecorationsHint só vale no Windows e no macOS) e o GNOME
/// desenharia a barra dele por cima da faixa. Então a janela fica sem moldura do sistema, e o
/// app faz o que o Windows fazia: os botões da janela, aqui com o desenho dos do GNOME
/// (BotoesDoGnome), o fundo da faixa arrastando a janela (o Mutter cuida do encaixe nas bordas
/// da tela) e as beiradas redimensionando.
/// </summary>
public partial class MainWindow
{
    // a beirada que redimensiona: fina, por cima do conteúdo
    private const double Beirada = 5;

    // do botão da ponta até a beirada da janela, como no GNOME: 9 até o círculo, 4 deles dentro do botão
    private const double MargemDosBotoes = 5;

    private void PrepararBarraDoLinux()
    {
        if (OperatingSystem.IsWindows() || Content is not Grid raiz) return;

        SystemDecorations = SystemDecorations.None;

        // os botões da janela como os do GNOME, no lado que o button-layout diz; as abas e os
        // modos abrem o lugar deles, como o naBarra do Windows
        var (esquerda, direita) = BotoesDoGnome.Separar(BotoesDoGnome.LerLayout());
        if (direita.Count > 0)
        {
            var botoes = new BotoesDoGnome(this, direita)
            {
                HorizontalAlignment = HorizontalAlignment.Right,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(0, 0, MargemDosBotoes, 0),
            };
            Grid.SetRow(botoes, 0);
            Grid.SetColumn(botoes, 1);
            raiz.Children.Add(botoes);
            var faixa = this.FindControl<Grid>("FaixaDasAbas")!;
            // os 10,8,10,8 do faixaDasAbas, com o lugar dos botões à direita
            faixa.Margin = new Thickness(10, 8, MargemDosBotoes + BotoesDoGnome.Largura(direita.Count) + 10, 8);
        }
        if (esquerda.Count > 0)
        {
            var botoes = new BotoesDoGnome(this, esquerda)
            {
                HorizontalAlignment = HorizontalAlignment.Left,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(MargemDosBotoes, 0, 0, 0),
            };
            Grid.SetRow(botoes, 0);
            Grid.SetColumn(botoes, 0);
            raiz.Children.Add(botoes);
            var modos = this.FindControl<Grid>("Modos")!;
            // os 10,8,9,8 do XAML, com o lugar dos botões à esquerda
            modos.Margin = new Thickness(MargemDosBotoes + BotoesDoGnome.Largura(esquerda.Count) + 10, 8, 9, 8);
        }

        var fundo = this.FindControl<Border>("FundoDaBarra")!;
        fundo.PointerPressed += (_, e) =>
        {
            if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) return;
            if (e.ClickCount == 2)
                WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;
            else
                BeginMoveDrag(e);
            e.Handled = true;
        };

        // as beiradas, por cima de tudo; maximizada, não há o que redimensionar
        var beiradas = new Panel { IsHitTestVisible = true, Background = null };
        Grid.SetRowSpan(beiradas, 2);
        Grid.SetColumnSpan(beiradas, 2);
        foreach (var (borda, h, v, largura, altura, cursor) in new (WindowEdge, HorizontalAlignment, VerticalAlignment, double, double, StandardCursorType)[]
                 {
                     (WindowEdge.West, HorizontalAlignment.Left, VerticalAlignment.Stretch, Beirada, double.NaN, StandardCursorType.LeftSide),
                     (WindowEdge.East, HorizontalAlignment.Right, VerticalAlignment.Stretch, Beirada, double.NaN, StandardCursorType.RightSide),
                     (WindowEdge.North, HorizontalAlignment.Stretch, VerticalAlignment.Top, double.NaN, Beirada, StandardCursorType.TopSide),
                     (WindowEdge.South, HorizontalAlignment.Stretch, VerticalAlignment.Bottom, double.NaN, Beirada, StandardCursorType.BottomSide),
                     (WindowEdge.NorthWest, HorizontalAlignment.Left, VerticalAlignment.Top, Beirada * 2, Beirada * 2, StandardCursorType.TopLeftCorner),
                     (WindowEdge.NorthEast, HorizontalAlignment.Right, VerticalAlignment.Top, Beirada * 2, Beirada * 2, StandardCursorType.TopRightCorner),
                     (WindowEdge.SouthWest, HorizontalAlignment.Left, VerticalAlignment.Bottom, Beirada * 2, Beirada * 2, StandardCursorType.BottomLeftCorner),
                     (WindowEdge.SouthEast, HorizontalAlignment.Right, VerticalAlignment.Bottom, Beirada * 2, Beirada * 2, StandardCursorType.BottomRightCorner),
                 })
        {
            var area = new Border
            {
                Background = Brushes.Transparent,
                HorizontalAlignment = h,
                VerticalAlignment = v,
                Width = largura,
                Height = altura,
                Cursor = new Cursor(cursor),
            };
            area.PointerPressed += (_, e) =>
            {
                if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) return;
                BeginResizeDrag(borda, e);
                e.Handled = true;
            };
            beiradas.Children.Add(area);
        }
        raiz.Children.Add(beiradas);

        // sem a sombra do sistema, um fio em volta separa a janela das outras. Na própria Window
        // não serve: o template dela não desenha o BorderBrush
        var contorno = new Border { BorderThickness = new Thickness(1), IsHitTestVisible = false };
        contorno.Bind(Border.BorderBrushProperty, this.GetResourceObservable("Border"));
        Grid.SetRowSpan(contorno, 2);
        Grid.SetColumnSpan(contorno, 2);
        raiz.Children.Add(contorno);

        // os cantos arredondados das janelas do GNOME: a janela transparente e o conteúdo numa
        // moldura de cantos redondos que corta o que passa deles. O fundo sai da janela e vai
        // para a moldura
        Content = null;
        var moldura = new Border { ClipToBounds = true, Child = raiz };
        moldura.Bind(Border.BackgroundProperty, this.GetResourceObservable("BgPanel"));
        Content = moldura;
        Background = Brushes.Transparent;
        TransparencyLevelHint = [WindowTransparencyLevel.Transparent];

        void Ajustar()
        {
            beiradas.IsVisible = WindowState == WindowState.Normal;
            contorno.IsVisible = WindowState == WindowState.Normal;
            var raio = RaioDosCantos(WindowState, ActualTransparencyLevel == WindowTransparencyLevel.Transparent);
            moldura.CornerRadius = contorno.CornerRadius = new CornerRadius(raio);
        }
        PropertyChanged += (_, e) =>
        {
            if (e.Property == WindowStateProperty || e.Property == ActualTransparencyLevelProperty) Ajustar();
        };
        Ajustar();
    }

    /// <summary>
    /// O raio dos cantos da janela no Linux: os 15 dos apps libadwaita (medidos no GTerm do GJS e
    /// anotados nas notas técnicas do GnomeCustom), e canto reto maximizada ou em tela cheia, como
    /// eles. Sem transparência (X11 sem compositor) também reto: o canto cortado sairia preto.
    /// </summary>
    internal static double RaioDosCantos(WindowState estado, bool transparente) =>
        transparente && estado is not (WindowState.Maximized or WindowState.FullScreen) ? 15 : 0;
}
