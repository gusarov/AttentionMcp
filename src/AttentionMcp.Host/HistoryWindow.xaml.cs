using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using AttentionMcp.Core;

namespace AttentionMcp.Host;

public sealed record HistoryRow(AttentionRecord Record)
{
    public string Id => Record.Request.Id;

    public string Time => Record.Request.CreatedAt.ToLocalTime().ToString("MMM dd HH:mm:ss");

    public string Kind => Record.Request.Kind.ToString();

    public string Level => Record.Request.Level.ToString();

    public string Source => Record.Request.Source;

    public string Title => Record.Request.Title;

    public string Status => Record.Response.Status == AttentionStatus.Pending && Record.Request.Kind == AttentionKind.Notify
        ? "Unread"
        : Record.Response.Status.ToString();

    public string Answer => string.Join(" — ", new[] { Record.Response.Choice, Record.Response.Text }.Where(s => !string.IsNullOrEmpty(s)));

    public bool IsPending => Record.Response.Status == AttentionStatus.Pending;
}

public partial class HistoryWindow : Window
{
    private readonly AttentionRequestStore _store;
    private readonly NotificationCoordinator _coordinator;
    private readonly Dispatcher _dispatcher;
    private readonly MarkdownLiteRenderer _renderer = new();

    public HistoryWindow(AttentionRequestStore store, NotificationCoordinator coordinator, Dispatcher dispatcher)
    {
        InitializeComponent();
        _store = store;
        _coordinator = coordinator;
        _dispatcher = dispatcher;
        _store.Changed += OnStoreChanged;
        Closed += (_, _) => _store.Changed -= OnStoreChanged;
        Reload();
    }

    private HistoryRow? Selected => Items.SelectedItem as HistoryRow;

    private void OnStoreChanged(object? sender, EventArgs e) => _dispatcher.BeginInvoke(Reload);

    private void Reload()
    {
        var selectedId = Selected?.Id;
        var rows = _store.List().Select(r => new HistoryRow(r)).ToList();
        Items.ItemsSource = rows;
        Items.SelectedItem = rows.FirstOrDefault(r => r.Id == selectedId);
        UpdateDetail();
    }

    private void OnSelectionChanged(object sender, SelectionChangedEventArgs e) => UpdateDetail();

    private void UpdateDetail()
    {
        var row = Selected;
        OpenButton.IsEnabled = row?.IsPending == true;
        ReadButton.IsEnabled = row is { IsPending: true, Record.Request.Kind: AttentionKind.Notify };
        DetailPanel.Children.Clear();
        if (row is null)
        {
            return;
        }

        var foreground = (Brush)FindResource("ForegroundBrush");
        var muted = (Brush)FindResource("MutedBrush");
        DetailPanel.Children.Add(new TextBlock { Text = row.Title, FontWeight = FontWeights.SemiBold, FontSize = 14, Foreground = foreground });
        DetailPanel.Children.Add(new TextBlock
        {
            Text = $"{row.Source} · {row.Time} · id {row.Id}",
            Foreground = muted,
            FontSize = 11,
            Margin = new Thickness(0, 0, 0, 6),
        });
        foreach (var element in _renderer.Render(row.Record.Request.Message, foreground))
        {
            DetailPanel.Children.Add(element);
        }

        if (!row.IsPending)
        {
            var response = row.Record.Response;
            DetailPanel.Children.Add(new TextBlock
            {
                Text = $"{response.Status} via {response.Channel} at {response.RespondedAt?.ToLocalTime():HH:mm:ss}"
                    + (string.IsNullOrEmpty(row.Answer) ? "" : $": {row.Answer}"),
                Foreground = muted,
                TextWrapping = TextWrapping.Wrap,
            });
        }
    }

    private void OnOpenClick(object sender, RoutedEventArgs e)
    {
        if (Selected is { IsPending: true } row)
        {
            _coordinator.ShowPopup(row.Id, activate: true);
        }
    }

    private void OnMarkReadClick(object sender, RoutedEventArgs e)
    {
        if (Selected is { } row)
        {
            _store.TryResolve(row.Id, AttentionStatus.Acknowledged, null, null, "history");
        }
    }

    private void OnClearClick(object sender, RoutedEventArgs e) => _store.ClearResolved();
}
