using System.Globalization;
using System.IO;
using System.Net.Http;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Markup;
using System.Windows.Media;
using System.Windows.Threading;
using AttentionMcp.Core.Hub;

namespace AttentionMcp.Host;

/// <summary>
/// The hub owner's window: who talks to whom, every message, how full each limit is, and manual actions. It reads the
/// hub's admin API with this PC's admin token, and refreshes while open.
/// </summary>
public partial class HubAdminWindow : Window
{
    private static readonly TimeSpan RefreshEvery = TimeSpan.FromSeconds(15);

    private readonly HubAdminClient _client;
    private readonly Uri _hubUrl;
    private readonly DispatcherTimer _timer = new() { Interval = RefreshEvery };
    private readonly CancellationTokenSource _closing = new();
    private HubAdminOverview _overview = new();
    private IReadOnlyList<HubAdminMessage> _messages = [];
    private string? _replyTo;
    private bool _refreshing;

    public HubAdminWindow(HubAdminClient client, Uri hubUrl)
    {
        InitializeComponent();
        _client = client;
        _hubUrl = hubUrl;
        HeaderText.Text = $"Hub {hubUrl.Authority}";
        BuildLimitColumns();
        _timer.Tick += async (_, _) => await RefreshAsync();
        Loaded += async (_, _) =>
        {
            _timer.Start();
            await RefreshAsync();
            await SearchAsync(before: null);
        };
        Closed += (_, _) =>
        {
            _timer.Stop();
            _closing.Cancel();
            _closing.Dispose();
        };
    }

    /// <summary>The hub this PC is set up for, if it also holds that hub's admin token; null otherwise.</summary>
    private static HubConfig? AdminConfig()
    {
        try
        {
            return HubConfig.Load() is { } config && File.Exists(config.AdminToken.Path) ? config : null;
        }
        catch (InvalidOperationException ex)
        {
            // Tolerable: a broken hub.json already stops hub mode and is logged at startup; here it only hides this window.
            System.Diagnostics.Trace.TraceWarning($"Hub admin: {ex}");
            return null;
        }
    }

    /// <summary>Whether to offer the window: only the hub owner's PC holds an admin token.</summary>
    public static bool Available => AdminConfig() is not null;

    /// <summary>The window for this PC's hub, or null when this PC has no admin token.</summary>
    public static HubAdminWindow? Open() =>
        AdminConfig() is { } config
            ? new HubAdminWindow(
                new HubAdminClient(new HttpClient { Timeout = TimeSpan.FromSeconds(30) }, config.Url, config.AdminToken, new AttentionMcp.Core.IpcSerializer()),
                config.Url)
            : null;

    private int Hours => WindowBox.SelectedItem is ComboBoxItem { Tag: string tag } ? int.Parse(tag, CultureInfo.InvariantCulture) : 24;

    /// <summary>Runs one hub call; a failure goes to the status line instead of a dialog, so auto-refresh stays quiet.</summary>
    private async Task<bool> RunAsync(Func<CancellationToken, Task> call, string? done = null)
    {
        try
        {
            await call(_closing.Token);
            if (done is not null)
            {
                StatusText.Text = done;
            }

            return true;
        }
        catch (HubException ex)
        {
            StatusText.Text = ex.Message;
            System.Diagnostics.Trace.TraceWarning($"Hub admin: {ex}");
            return false;
        }
        catch (OperationCanceledException) when (_closing.IsCancellationRequested)
        {
            // The window is closing; nothing left to show the result in.
            return false;
        }
    }

    private async Task RefreshAsync()
    {
        if (_refreshing)
        {
            return;
        }

        _refreshing = true;
        try
        {
            if (await RunAsync(async ct => _overview = await _client.OverviewAsync(Hours, ct)))
            {
                ShowOverview();
                StatusText.Text = $"Updated {DateTime.Now:HH:mm:ss}.";
            }
        }
        finally
        {
            _refreshing = false;
        }
    }

    private static readonly string[] StateOrder = [HubAgentState.Listening, HubAgentState.Recent, HubAgentState.Wakeable, HubAgentState.Gone];

    private void OnActiveOnlyChanged(object sender, RoutedEventArgs e)
    {
        // Also raised while the window is being built, before there is anything to show.
        if (IsLoaded)
        {
            ShowOverview();
        }
    }

    private void ShowOverview()
    {
        var now = DateTimeOffset.UtcNow;
        var o = _overview;
        var since = o.Server.StartedAt is { } started ? $"running since {started.ToLocalTime():MMM d HH:mm} (counters start there)" : "start time unknown";
        HeaderText.Text = $"Hub {_hubUrl.Authority}  ·  {o.Agents.Count(a => HubAdminView.StateOf(a, o.Agents, now) != HubAgentState.Gone)} active of {o.Agents.Count} agents  ·  {o.Traffic.Sum(t => t.Count)} messages  ·  {o.Unread.Sum(u => u.Count)} unread  ·  {o.Items.Pending} open items";
        ServerText.Text =
            $"Version {o.Server.Version ?? "unknown"}, {since}. Database: {(o.Server.MongoOk switch { true => "OK", false => "DOWN", null => "unknown" })}.\n" +
            $"Notifications and questions: {o.Items.Pending} open, {o.Items.Closed} closed in this period" +
            (o.Items.ByKind.Count > 0 ? $" ({string.Join(", ", o.Items.ByKind.OrderBy(p => p.Key).Select(p => $"{p.Value} {p.Key}"))})." : ".");

        WarningPanel.Children.Clear();
        var warnings = HubAdminView.Warnings(o, now);
        foreach (var warning in warnings)
        {
            WarningPanel.Children.Add(new TextBlock { Text = "⚠ " + warning, Foreground = new SolidColorBrush(Color.FromRgb(0xE3, 0xB3, 0x41)), TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 2, 0, 0) });
        }

        if (warnings.Count == 0)
        {
            WarningPanel.Children.Add(new TextBlock { Text = "✓ Nothing needs your attention.", Foreground = new SolidColorBrush(Color.FromRgb(0x3F, 0xB9, 0x50)) });
        }

        StreamList.ItemsSource = o.Streams.Select(s => new
        {
            s.Label,
            Machine = s.Machine ?? "—",
            Version = s.Version ?? "—",
            Connected = HubAdminView.Ago(s.ConnectedAt, now),
            Presence = s.Presence?.State ?? "—",
            PresenceAt = HubAdminView.Ago(s.Presence?.At, now),
        }).ToList();
        TokenList.ItemsSource = o.Tokens.OrderByDescending(t => t.LastUsedAt).Select(t => new { Label = t.Admin ? t.Label + "  (admin)" : t.Label, LastUsed = HubAdminView.Ago(t.LastUsedAt, now) }).ToList();
        TrafficList.ItemsSource = o.Traffic.OrderByDescending(t => t.Count).ToList();

        var selected = (AgentList.SelectedItem as AgentRow)?.Key;
        // Most reachable first. "Active only" hides the gone ones, except those with unread mail: that mail needs a look.
        var states = o.Agents.ToDictionary(a => a.Key, a => HubAdminView.StateOf(a, o.Agents, now));
        var activeOnly = ActiveOnly.IsChecked == true;
        var agents = o.Agents
            .Where(a => !activeOnly || states[a.Key] != HubAgentState.Gone || HubAdminView.UnreadFor(o, a) is { Count: > 0 })
            .OrderBy(a => Array.IndexOf(StateOrder, states[a.Key]) is var rank && rank < 0 ? StateOrder.Length : rank)
            .ThenByDescending(a => a.LastSeen)
            .Select(a =>
        {
            var unread = HubAdminView.UnreadFor(o, a);
            return new AgentRow(
                a.Key,
                a.Alias ?? "",
                states[a.Key],
                a.Client ?? "",
                a.Title ?? "",
                a.Version ?? "",
                HubAdminView.Ago(a.LastSeen, now),
                a.WaitingNow switch { true => "yes", false => "no", null => "—" },
                unread?.Count ?? 0,
                unread is null ? "" : HubAdminView.Ago(unread.OldestAt, now));
        }).ToList();

        // Mail nobody is there to read goes on top: otherwise the header counts unread mail that no row shows.
        agents.InsertRange(0, HubAdminView.UnreadWithoutReceiver(o).Select(u =>
            new AgentRow(u.Key, "", "", "(no receiver)", u.Title ?? "", "", "—", "—", u.Count, HubAdminView.Ago(u.OldestAt, now), HasAgent: false)));
        AgentList.ItemsSource = agents;
        AgentList.SelectedItem = agents.FirstOrDefault(a => a.Key == selected);

        LimitsText.Text = o.Limits.Settings.Enabled
            ? "Each bar shows how much of a limit a sender has used. A full bar means the hub rejects or holds its next call. The hub counts notifications and questions per session, and mail per agent, so a sender can have two rows. Usage is counted since the hub started."
            : "The hub's loop guard is OFF: the notification and question limits are not enforced.";
        var selectedLimit = (LimitList.SelectedItem as LimitRow)?.Row;
        var limitRows = HubAdminView.LimitRows(o.Limits).Select(r => new LimitRow(r, r.HeldUntil is { } until && until > now ? $"until {until.ToLocalTime():HH:mm}" : "")).ToList();
        LimitList.ItemsSource = limitRows;
        LimitList.SelectedItem = limitRows.FirstOrDefault(r => r.Row.Key == selectedLimit?.Key && r.Row.Scope == selectedLimit.Scope);

        var current = SendTo.Text;
        SendTo.ItemsSource = o.Agents.Select(a => a.Alias).OfType<string>().Where(a => a.Length > 0).Distinct().Order()
            .Concat(o.Agents.Select(a => a.Key).Order()).ToList();
        SendTo.Text = current;
    }

    /// <summary>The limit columns share one template: a bar that turns red when full, with "used / limit" over it.</summary>
    private void BuildLimitColumns()
    {
        var view = new GridView();
        view.Columns.Add(new GridViewColumn { Header = "Sender", Width = 250, DisplayMemberBinding = new System.Windows.Data.Binding("Row.Key") });
        view.Columns.Add(new GridViewColumn { Header = "Counts", Width = 80, DisplayMemberBinding = new System.Windows.Data.Binding("Row.Scope") });
        foreach (var (header, path) in new[]
                 {
                     ("Notify / min", "Row.NotifyMinute"), ("Notify / hour", "Row.NotifyHour"), ("Open questions", "Row.PendingAsks"),
                     ("Questions / 10 min", "Row.Asks"), ("Attract / 10 min", "Row.Attract"), ("Mail / min", "Row.MailMinute"), ("Mail / hour", "Row.MailHour"),
                 })
        {
            var template = (DataTemplate)XamlReader.Parse(
                $$"""
                <DataTemplate xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation">
                  <Grid Width="80" Height="18">
                    <ProgressBar Minimum="0" Maximum="1" Value="{Binding {{path}}.Fraction, Mode=OneWay}" BorderThickness="0" Background="#FF1F2328">
                      <ProgressBar.Style>
                        <Style TargetType="ProgressBar">
                          <Setter Property="Foreground" Value="#FF2F81F7" />
                          <Style.Triggers>
                            <DataTrigger Binding="{Binding {{path}}.Full}" Value="True">
                              <Setter Property="Foreground" Value="#FFDA3633" />
                            </DataTrigger>
                          </Style.Triggers>
                        </Style>
                      </ProgressBar.Style>
                    </ProgressBar>
                    <TextBlock Text="{Binding {{path}}.Text}" HorizontalAlignment="Center" VerticalAlignment="Center" FontSize="11" Foreground="#FFE6EDF3" />
                  </Grid>
                </DataTemplate>
                """);
            view.Columns.Add(new GridViewColumn { Header = header, Width = 96, CellTemplate = template });
        }

        view.Columns.Add(new GridViewColumn { Header = "Held", Width = 90, DisplayMemberBinding = new System.Windows.Data.Binding("Held") });
        LimitList.View = view;
    }

    private async void OnRefreshClick(object sender, RoutedEventArgs e) => await RefreshAsync();

    private async void OnWindowChanged(object sender, SelectionChangedEventArgs e)
    {
        if (IsLoaded)
        {
            await RefreshAsync();
        }
    }

    // Traffic

    private async void OnTrafficOpen(object sender, System.Windows.Input.MouseButtonEventArgs e)
    {
        if (TrafficList.SelectedItem is HubTraffic traffic)
        {
            await ShowMessagesAsync(traffic.From, traffic.To);
        }
    }

    private async Task ShowMessagesAsync(string? from, string? to)
    {
        FromBox.Text = from ?? "";
        ToBox.Text = to ?? "";
        TextBox.Text = "";
        UnreadBox.IsChecked = false;
        Tabs.SelectedIndex = 4;
        await SearchAsync(before: null);
    }

    // Agents

    private void OnAgentSelected(object sender, SelectionChangedEventArgs e)
    {
        var agent = AgentList.SelectedItem as AgentRow;
        AgentMessageButton.IsEnabled = AgentMailButton.IsEnabled = agent is not null;
        AgentReleaseButton.IsEnabled = agent is { HasAgent: true };
        AgentAliasButton.IsEnabled = agent is { HasAgent: true, Alias.Length: > 0 };
    }

    private void OnAgentMessage(object sender, RoutedEventArgs e)
    {
        if (AgentList.SelectedItem is AgentRow agent)
        {
            Compose(agent.Alias.Length > 0 ? agent.Alias : agent.Key, replyTo: null);
        }
    }

    private async void OnAgentMail(object sender, RoutedEventArgs e)
    {
        if (AgentList.SelectedItem is AgentRow agent)
        {
            await ShowMessagesAsync(from: null, to: agent.Key);
        }
    }

    private async void OnAgentRelease(object sender, RoutedEventArgs e)
    {
        if (AgentList.SelectedItem is AgentRow agent && await RunAsync(ct => _client.ReleaseAsync(agent.Key, ct), $"Limits reset for {agent.Key}."))
        {
            await RefreshAsync();
        }
    }

    private async void OnAgentAlias(object sender, RoutedEventArgs e)
    {
        if (AgentList.SelectedItem is not AgentRow agent)
        {
            return;
        }

        var answer = MessageBox.Show(this, $"Remove the alias “{agent.Alias}” from {agent.Key}?\n\nMail sent to “{agent.Alias}” then has no receiver until an agent claims the name again.", "Remove alias", MessageBoxButton.OKCancel, MessageBoxImage.Warning);
        if (answer == MessageBoxResult.OK && await RunAsync(ct => _client.RemoveAliasAsync(agent.Key, ct), $"Alias “{agent.Alias}” removed."))
        {
            await RefreshAsync();
        }
    }

    // Limits

    private void OnLimitSelected(object sender, SelectionChangedEventArgs e) => LimitReleaseButton.IsEnabled = LimitList.SelectedItem is LimitRow;

    private async void OnLimitRelease(object sender, RoutedEventArgs e)
    {
        if (LimitList.SelectedItem is LimitRow limit && await RunAsync(ct => _client.ReleaseAsync(limit.Row.Key, ct), $"Limits reset for {limit.Row.Key}."))
        {
            await RefreshAsync();
        }
    }

    // Messages

    private async void OnSearchClick(object sender, RoutedEventArgs e) => await SearchAsync(before: null);

    private async void OnOlderClick(object sender, RoutedEventArgs e) => await SearchAsync(_messages.Count > 0 ? _messages[^1].Id : null);

    private async Task SearchAsync(string? before)
    {
        var query = new HubMessageQuery
        {
            From = FromBox.Text,
            To = ToBox.Text,
            Text = TextBox.Text,
            UnreadOnly = UnreadBox.IsChecked == true,
            Before = before,
        };
        IReadOnlyList<HubAdminMessage> page = [];
        if (!await RunAsync(async ct => page = await _client.MessagesAsync(query, ct)))
        {
            return;
        }

        _messages = before is null ? page : [.. _messages, .. page];
        OlderButton.IsEnabled = page.Count >= query.Limit;
        ShowMessages();
        StatusText.Text = $"{_messages.Count} message{(_messages.Count == 1 ? "" : "s")}{(OlderButton.IsEnabled ? "; “Older” loads more" : "")}.";
    }

    private void ShowMessages()
    {
        var now = DateTimeOffset.UtcNow;
        var selected = (MessageList.SelectedItem as MessageRow)?.Message.Id;
        var rows = _messages.Select(m => new MessageRow(
            m,
            m.CreatedAt.ToLocalTime().ToString("MMM d HH:mm", CultureInfo.InvariantCulture),
            (m.FromName ?? m.FromTitle) is { Length: > 0 } name ? $"{name} ({m.From})" : m.From,
            m.To,
            m.ReadAt is null ? (m.OwnerNotifiedAt is null ? "unread" : "unread, you were reminded") : $"{HubAdminView.Ago(m.ReadAt, now)} by {m.ReadBy ?? "?"}",
            m.Text.ReplaceLineEndings(" ") is var line && line.Length > 120 ? line[..120] + "…" : m.Text.ReplaceLineEndings(" "))).ToList();
        MessageList.ItemsSource = rows;
        MessageList.SelectedItem = rows.FirstOrDefault(r => r.Message.Id == selected);
    }

    private void OnMessageSelected(object sender, SelectionChangedEventArgs e)
    {
        var message = (MessageList.SelectedItem as MessageRow)?.Message;
        ReplyButton.IsEnabled = MarkButton.IsEnabled = message is not null;
        MarkButton.Content = message?.ReadAt is null ? "Mark read" : "Mark unread";
        MessageDetail.Text = message is null
            ? ""
            : $"{message.Id}  ·  {message.CreatedAt.ToLocalTime():yyyy-MM-dd HH:mm:ss}{(message.ReplyTo is { } parent ? $"  ·  reply to {parent}" : "")}\n" +
              $"{message.From} → {message.To}\n\n{message.Text}";
    }

    private async void OnMarkClick(object sender, RoutedEventArgs e)
    {
        if ((MessageList.SelectedItem as MessageRow)?.Message is not { } message)
        {
            return;
        }

        var read = message.ReadAt is null;
        if (await RunAsync(ct => _client.MarkAsync(message.Id, read, ct), read ? "Marked read." : "Marked unread."))
        {
            _messages = _messages.Select(m => m.Id == message.Id ? m with { ReadAt = read ? DateTimeOffset.UtcNow : null, ReadBy = read ? "owner" : null } : m).ToList();
            ShowMessages();
        }
    }

    private void OnReplyClick(object sender, RoutedEventArgs e)
    {
        if ((MessageList.SelectedItem as MessageRow)?.Message is { } message)
        {
            Compose(message.From, message.Id);
        }
    }

    // Send

    private void Compose(string to, string? replyTo)
    {
        _replyTo = replyTo;
        SendTo.Text = to;
        ReplyToText.Text = replyTo is null
            ? "Sent as “owner”. An agent treats it as data from you, not as an approval prompt."
            : $"Reply to message {replyTo}. Sent as “owner”.";
        Tabs.SelectedIndex = 5;
        SendText.Focus();
    }

    private void OnSendClear(object sender, RoutedEventArgs e)
    {
        SendText.Text = "";
        Compose(SendTo.Text, replyTo: null);
    }

    private async void OnSendClick(object sender, RoutedEventArgs e)
    {
        var to = SendTo.Text.Trim();
        var text = SendText.Text.Trim();
        if (to.Length == 0 || text.Length == 0)
        {
            StatusText.Text = "Fill in both “To” and the message text.";
            return;
        }

        SendButton.IsEnabled = false;
        try
        {
            if (await RunAsync(ct => _client.SendAsync(to, text, _replyTo, ct), $"Sent to {to} at {DateTime.Now:HH:mm:ss}."))
            {
                SendText.Text = "";
                _replyTo = null;
            }
        }
        finally
        {
            SendButton.IsEnabled = true;
        }
    }

    private sealed record LimitRow(HubLimitRow Row, string Held);

    private sealed record AgentRow(string Key, string Alias, string State, string Client, string Title, string Version, string LastSeen, string Waiting, int Unread, string OldestUnread, bool HasAgent = true);

    private sealed record MessageRow(HubAdminMessage Message, string Time, string From, string To, string Read, string Preview);
}
