using System.Diagnostics;
using System.Windows.Documents;
using System.Windows.Media;

namespace Forwarder.App;

/// <summary>Кирпичики окон. Цвета — из темы Windows (светлая и тёмная).</summary>
public static class Ui
{
    public static TextBlock Text(string text, double size = 14, bool bold = false, string? brush = null)
    {
        var t = new TextBlock { Text = text, FontSize = size, TextWrapping = TextWrapping.Wrap, VerticalAlignment = VerticalAlignment.Center };
        if (bold) t.FontWeight = FontWeights.SemiBold;
        if (brush != null) t.SetResourceReference(TextBlock.ForegroundProperty, brush);
        return t;
    }

    public static TextBlock Small(string text) => Text(text, 12, brush: "TextFillColorSecondaryBrush");
    public static TextBlock Head(string text) => new() { Text = text, FontSize = 15, FontWeight = FontWeights.SemiBold, Margin = new(0, 14, 0, 4) };

    public static Button Button(string text, Action click, bool accent = false, string? tip = null)
    {
        var b = new Button { Content = text, Margin = new(0, 0, 8, 8), Padding = new(12, 6, 12, 6), ToolTip = tip };
        if (accent) b.SetResourceReference(FrameworkElement.StyleProperty, "AccentButtonStyle");
        b.Click += (_, _) => click();
        return b;
    }

    public static T With<T>(this T e, double top = 0, double bottom = 0, double left = 0, double right = 0) where T : FrameworkElement
    {
        e.Margin = new(left, top, right, bottom);
        return e;
    }

    public static StackPanel Column(params IEnumerable<UIElement> items) => Fill(new StackPanel(), items);
    public static WrapPanel Row(params IEnumerable<UIElement> items) => Fill(new WrapPanel(), items);

    private static T Fill<T>(T panel, IEnumerable<UIElement> items) where T : Panel
    {
        foreach (var i in items) panel.Children.Add(i);
        return panel;
    }

    /// <summary>Карточка на фоне темы.</summary>
    public static Border Card(UIElement content)
    {
        var b = new Border { Child = content, CornerRadius = new(8), Padding = new(14, 10, 14, 10), BorderThickness = new(1) };
        b.SetResourceReference(Border.BackgroundProperty, "CardBackgroundFillColorDefaultBrush");
        b.SetResourceReference(Border.BorderBrushProperty, "CardStrokeColorDefaultBrush");
        return b;
    }

    /// <summary>Подпись слева, поле справа.</summary>
    public static Grid Field(string label, FrameworkElement field, double labelWidth = 250)
    {
        var g = new Grid { Margin = new(0, 4, 0, 4) };
        g.ColumnDefinitions.Add(new() { Width = new(labelWidth) });
        g.ColumnDefinitions.Add(new());
        var t = Text(label);
        t.Margin = new(0, 0, 10, 0);
        Grid.SetColumn(field, 1);
        g.Children.Add(t);
        g.Children.Add(field);
        return g;
    }

    public static TextBlock Link(string text, string url)
    {
        var h = new Hyperlink(new Run(text)) { NavigateUri = new(url) };
        h.RequestNavigate += (_, e) => Process.Start(new ProcessStartInfo(e.Uri.AbsoluteUri) { UseShellExecute = true });
        return new TextBlock(h) { FontSize = 14 };
    }

    /// <summary>Окно-диалог: содержимое и кнопки снизу. Содержимое, которое не помещается, прокручивается само.</summary>
    public static Window Dialog(Window? owner, string title, double width, double height, UIElement content, params Button[] buttons)
    {
        var bar = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new(0, 12, 0, 0) };
        foreach (var b in buttons) { b.Margin = new(8, 0, 0, 0); b.MinWidth = 90; bar.Children.Add(b); }
        var dock = new DockPanel { Margin = new(18) };
        DockPanel.SetDock(bar, Dock.Bottom);
        dock.Children.Add(bar);
        dock.Children.Add(content);
        var w = new Window
        {
            Title = title, Width = width, ShowInTaskbar = owner == null, Content = dock,
            WindowStartupLocation = owner != null ? WindowStartupLocation.CenterOwner : WindowStartupLocation.CenterScreen,
        };
        if (owner != null) w.Owner = owner;
        if (double.IsNaN(height)) { w.SizeToContent = SizeToContent.Height; w.ResizeMode = ResizeMode.NoResize; }
        else { w.Height = height; w.MinWidth = Math.Min(width, 420); w.MinHeight = 320; w.ResizeMode = ResizeMode.CanResize; }
        w.PreviewKeyDown += (_, e) => { if (e.Key == System.Windows.Input.Key.Escape) w.Close(); };
        return w;
    }

    public static ScrollViewer Scroll(UIElement content) =>
        new() { Content = content, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Padding = new(0, 0, 14, 0) };

    public static void Warn(Window? owner, string text)
    {
        if (owner is { IsVisible: true }) MessageBox.Show(owner, text, Program.Title, MessageBoxButton.OK, MessageBoxImage.Warning);
        else MessageBox.Show(text, Program.Title, MessageBoxButton.OK, MessageBoxImage.Warning);
    }

    public static bool Ask(Window owner, string text) =>
        MessageBox.Show(owner, text, Program.Title, MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) == MessageBoxResult.Yes;
}
