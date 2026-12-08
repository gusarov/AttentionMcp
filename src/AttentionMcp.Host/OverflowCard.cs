using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace AttentionMcp.Host;

/// <summary>Compact card shown above the popup stack when more requests are waiting than may be shown.</summary>
public sealed class OverflowCard : Window
{
    private readonly TextBlock _text;

    public OverflowCard(Action showAll)
    {
        WindowStyle = WindowStyle.None;
        AllowsTransparency = true;
        Background = Brushes.Transparent;
        Topmost = true;
        ShowActivated = false;
        ShowInTaskbar = false;
        ResizeMode = ResizeMode.NoResize;
        SizeToContent = SizeToContent.Height;
        Width = 420;
        FontFamily = new FontFamily("Segoe UI");

        _text = new TextBlock
        {
            Foreground = (Brush)FindResource("ForegroundBrush"),
            FontSize = 13,
            VerticalAlignment = VerticalAlignment.Center,
            TextWrapping = TextWrapping.Wrap,
        };
        var button = new Button { Content = "Show all", Style = (Style)FindResource("SecondaryButton"), Margin = new Thickness(8, 0, 0, 0) };
        button.Click += (_, _) => showAll();
        DockPanel.SetDock(button, Dock.Right);

        var panel = new DockPanel { Margin = new Thickness(14, 8, 10, 8) };
        panel.Children.Add(button);
        panel.Children.Add(_text);

        Content = new Border
        {
            Margin = new Thickness(12),
            CornerRadius = new CornerRadius(10),
            Background = (Brush)FindResource("SurfaceRaisedBrush"),
            BorderBrush = (Brush)FindResource("BorderBrush"),
            BorderThickness = new Thickness(1),
            Child = panel,
        };
    }

    public void SetCount(int count) =>
        _text.Text = $"+{count} more waiting (they will appear as you clear the ones below)";
}
