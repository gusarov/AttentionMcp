using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using AttentionMcp.Core;

namespace AttentionMcp.Host;

public sealed record PopupResponse(AttentionStatus Status, string? Choice, string? Text);

public partial class PopupWindow : Window
{
    private readonly AttentionRequest _request;
    private readonly HostSettings _settings;
    private readonly AttentionSounds _sounds;
    private readonly WindowFlasher _flasher;
    private readonly AgentWindowActivator _activator;
    private readonly DispatcherTimer _ticker = new() { Interval = TimeSpan.FromSeconds(1) };
    private DateTimeOffset _lastReminder = DateTimeOffset.UtcNow;
    private TimeSpan? _autoHide;

    // Auto-hiding popups take turns (the coordinator starts one at a time), so several don't vanish together while one is read.
    private bool _autoHideTurn;
    private int _progressGeneration;
    private bool _responded;
    private bool _concealed;

    public PopupWindow(
        AttentionRequest request,
        HostSettings settings,
        MarkdownLiteRenderer renderer,
        AttentionSounds sounds,
        WindowFlasher flasher,
        AgentWindowActivator activator)
    {
        InitializeComponent();
        _request = request;
        _settings = settings;
        _sounds = sounds;
        _flasher = flasher;
        _activator = activator;

        var accent = new SolidColorBrush(AccentColor(request.Level));
        Title = request.Title;
        ShowInTaskbar = request.Kind == AttentionKind.Ask;
        AccentStrip.Background = accent;
        LevelGlyph.Text = Glyph(request.Level);
        LevelGlyph.Foreground = accent;
        TitleText.Text = request.Title;
        MetaText.Text = $"{request.Source}  ·  {request.CreatedAt.ToLocalTime():HH:mm}";
        MetaText.ToolTip = request.Source;

        var foreground = (Brush)FindResource("ForegroundBrush");
        foreach (var element in renderer.Render(request.Message, foreground))
        {
            BodyPanel.Children.Add(element);
        }

        BuildActions(accent);

        if (request.Kind == AttentionKind.Notify && request.Level != AttentionLevel.Urgent && settings.NotifyAutoHideSeconds > 0)
        {
            _autoHide = TimeSpan.FromSeconds(settings.NotifyAutoHideSeconds);
            MouseEnter += (_, _) => PauseAutoHide();
            MouseLeave += (_, _) => StartProgress();
        }

        ProgressBar.Fill = accent;
        StartProgress();

        _ticker.Tick += (_, _) => OnTick();
        _ticker.Start();
        UpdateCountdown();

        MouseLeftButtonDown += (_, e) =>
        {
            if (e.OriginalSource is not TextBox)
            {
                DragMove();
            }
        };
        KeyDown += (_, e) =>
        {
            if (e.Key == Key.Escape)
            {
                Respond(DismissStatus, null, null);
            }
        };
        Closed += (_, _) =>
        {
            _ticker.Stop();
            EndAutoHide();
        };
    }

    private void EndAutoHide()
    {
        if (_autoHide is null && !_autoHideTurn && AutoHideEnded is null)
        {
            return;
        }

        var ended = AutoHideEnded;
        AutoHideEnded = null;
        ended?.Invoke(this, EventArgs.Empty);
    }

    public event EventHandler<PopupResponse>? Responded;

    /// <summary>Raised once when this popup stops auto-hiding: shown from the tray, or closed. The next one's turn starts.</summary>
    public event EventHandler? AutoHideEnded;

    /// <summary>A notification that hides by itself, once it gets its turn.</summary>
    public bool AutoHides => _autoHide is not null;

    /// <summary>Starts this popup's auto-hide countdown, a full period from now.</summary>
    public void StartAutoHideTurn()
    {
        if (_autoHide is null || _autoHideTurn)
        {
            return;
        }

        _autoHideTurn = true;
        if (!_concealed && !IsMouseOver)
        {
            StartProgress();
        }
    }

    public string RequestId => _request.Id;

    /// <summary>Set when the user moved the popup; the stack then leaves it alone.</summary>
    public bool IsPinned { get; private set; }

    private AttentionStatus DismissStatus =>
        _request.Kind == AttentionKind.Notify ? AttentionStatus.Acknowledged : AttentionStatus.Dismissed;

    public void Reveal(bool activate)
    {
        _concealed = false;
        if (WindowState == WindowState.Minimized)
        {
            WindowState = WindowState.Normal;
        }

        Show();
        if (_autoHide is not null)
        {
            _autoHide = null;
            _autoHideTurn = false;
            PauseAutoHide();
            ProgressBar.Visibility = Visibility.Collapsed;
            EndAutoHide();
        }

        if (activate)
        {
            Activate();
        }

        Attract();
    }

    /// <summary>Hidden while the user is presenting or locked: no reminders, flashing or auto-hide until <see cref="Unconceal"/>.</summary>
    public void Conceal()
    {
        _concealed = true;
        PauseAutoHide();
        Hide();
    }

    public void Unconceal()
    {
        if (!_concealed)
        {
            return;
        }

        _concealed = false;
        Show();
        if (_autoHide is not null)
        {
            StartProgress();
        }
    }

    public void Attract()
    {
        if (ShowInTaskbar)
        {
            _flasher.Flash(this);
        }
    }

    /// <summary>Called when the request was resolved elsewhere (toast, timeout, agent).</summary>
    public void CloseFromHost()
    {
        _responded = true;
        Close();
    }

    protected override void OnLocationChanged(EventArgs e)
    {
        base.OnLocationChanged(e);
        if (Mouse.LeftButton == MouseButtonState.Pressed && IsMouseOver)
        {
            IsPinned = true;
        }
    }

    private void BuildActions(Brush accent)
    {
        AddOpenButton(accent);
        if (_request.Kind == AttentionKind.Notify)
        {
            CloseButton.ToolTip = "Mark as read";
            AddButton("OK", primary: true, () => Respond(AttentionStatus.Acknowledged, null, null), accent);
            return;
        }

        if (_request.AllowFreeText)
        {
            ReplyPanel.Visibility = Visibility.Visible;
            ReplyPlaceholder.Text = _request.FreeTextPlaceholder ?? "Type a reply and press Enter…";
        }

        AddOptionReasons(accent);

        var hasRecommended = _request.Recommended.Count > 0;
        for (var i = 0; i < _request.Options.Count; i++)
        {
            var option = _request.Options[i];
            var isRecommended = _request.Recommended.Contains(option);
            var button = AddButton(
                isRecommended ? $"★ {option}" : option,
                primary: hasRecommended ? isRecommended : i == 0,
                () => Respond(AttentionStatus.Answered, option, ReplyText()),
                accent);
            if (isRecommended)
            {
                button.ToolTip = "Recommended";
            }

            if (_request.OptionReasons.TryGetValue(option, out var reason))
            {
                button.ToolTip = isRecommended ? $"Recommended: {reason}" : reason;
            }
        }

        if (_request.AllowFreeText)
        {
            var send = AddButton("Send", primary: _request.Options.Count == 0, SendReply, accent);
            send.IsEnabled = false;
            ReplyBox.TextChanged += (_, _) => send.IsEnabled = ReplyText() is not null;
        }
    }

    /// <summary>
    /// "Open" switches to the agent's window. A notification counts as read; a question stays open so it can still be answered here.
    /// </summary>
    private void AddOpenButton(Brush accent)
    {
        if (!_activator.CanActivate(_request))
        {
            return;
        }

        Button? open = null;
        var web = _activator.IsWebOnly(_request);
        open = AddButton(web ? "claude.ai" : "Open", primary: false, () =>
        {
            if (!_activator.TryActivate(_request))
            {
                open!.Content = "Window closed";
                open.IsEnabled = false;
            }
            else if (_request.Kind == AttentionKind.Notify)
            {
                Respond(AttentionStatus.Acknowledged, null, null);
            }
        }, accent);
        open.ToolTip = web
            ? "The agent runs on another PC: open claude.ai and pick its session (Remote Control must be on there)"
            : $"Switch to {(_request.Origin!.Agent is { Length: > 0 } agent ? agent : "the agent")}";
    }

    /// <summary>Lists options that have a reason (recommended ones starred) beneath the message body.</summary>
    private void AddOptionReasons(Brush accent)
    {
        var withReasons = _request.Options.Where(_request.OptionReasons.ContainsKey).ToList();
        if (withReasons.Count == 0)
        {
            return;
        }

        var foreground = (Brush)FindResource("ForegroundBrush");
        var muted = (Brush)FindResource("MutedBrush");
        var list = new StackPanel { Margin = new Thickness(0, 2, 0, 4) };
        foreach (var option in withReasons)
        {
            var isRecommended = _request.Recommended.Contains(option);
            var line = new TextBlock { TextWrapping = TextWrapping.Wrap, FontSize = 12.5, Margin = new Thickness(0, 0, 0, 4) };
            line.Inlines.Add(new System.Windows.Documents.Run(isRecommended ? "★ " : "• ") { Foreground = isRecommended ? accent : muted });
            line.Inlines.Add(new System.Windows.Documents.Bold(new System.Windows.Documents.Run(option)) { Foreground = foreground });
            line.Inlines.Add(new System.Windows.Documents.Run($" — {_request.OptionReasons[option]}") { Foreground = muted });
            list.Children.Add(line);
        }

        BodyPanel.Children.Add(list);
    }

    private Button AddButton(string label, bool primary, Action onClick, Brush accent)
    {
        var button = new Button
        {
            Content = label,
            Style = (Style)FindResource(primary ? "PrimaryButton" : "SecondaryButton"),
        };
        if (primary)
        {
            button.Background = accent;
            button.BorderBrush = accent;
        }

        button.Click += (_, _) => onClick();
        ButtonsPanel.Children.Add(button);
        return button;
    }

    private string? ReplyText() =>
        ReplyPanel.Visibility == Visibility.Visible && !string.IsNullOrWhiteSpace(ReplyBox.Text) ? ReplyBox.Text.Trim() : null;

    private void SendReply()
    {
        if (ReplyText() is { } text)
        {
            Respond(AttentionStatus.Answered, null, text);
        }
    }

    private void Respond(AttentionStatus status, string? choice, string? text)
    {
        if (_responded)
        {
            return;
        }

        _responded = true;
        Responded?.Invoke(this, new PopupResponse(status, choice, text));
        Close();
    }

    private void OnCloseClick(object sender, RoutedEventArgs e) => Respond(DismissStatus, null, ReplyText());

    private void OnReplyChanged(object sender, TextChangedEventArgs e) =>
        ReplyPlaceholder.Visibility = ReplyBox.Text.Length == 0 ? Visibility.Visible : Visibility.Collapsed;

    private void OnReplyKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter)
        {
            return;
        }

        if (Keyboard.Modifiers.HasFlag(ModifierKeys.Shift))
        {
            var caret = ReplyBox.CaretIndex;
            ReplyBox.Text = ReplyBox.Text.Insert(caret, "\n");
            ReplyBox.CaretIndex = caret + 1;
        }
        else
        {
            SendReply();
        }

        e.Handled = true;
    }

    private void OnTick()
    {
        var now = DateTimeOffset.UtcNow;
        if (!_concealed && _request.Persistent && (now - _lastReminder).TotalSeconds >= _settings.PersistentReminderSeconds)
        {
            _lastReminder = now;
            if (_settings.SoundEnabled)
            {
                _sounds.Play(_request.Level);
            }

            Attract();
        }

        UpdateCountdown();
    }

    /// <summary>
    /// Shrinks the bottom bar over the auto-hide period (restarted after hover) or over the remaining timeout.
    /// </summary>
    private void StartProgress()
    {
        double from;
        TimeSpan duration;
        if (_autoHide is { } autoHide)
        {
            // Waiting for its turn: a full bar that doesn't move yet.
            ProgressBar.Visibility = Visibility.Visible;
            if (!_autoHideTurn)
            {
                ProgressScale.BeginAnimation(ScaleTransform.ScaleXProperty, null);
                ProgressScale.ScaleX = 1;
                return;
            }

            from = 1;
            duration = autoHide;
        }
        else if (_request.TimeoutSeconds > 0)
        {
            var total = TimeSpan.FromSeconds(_request.TimeoutSeconds);
            duration = _request.CreatedAt + total - DateTimeOffset.UtcNow;
            if (duration <= TimeSpan.Zero)
            {
                return;
            }

            from = duration / total;
        }
        else
        {
            return;
        }

        var generation = ++_progressGeneration;
        var animation = new DoubleAnimation(from, 0, new Duration(duration));
        if (_autoHide is not null)
        {
            animation.Completed += (_, _) =>
            {
                if (generation == _progressGeneration && !_responded && !IsMouseOver)
                {
                    // Auto-hidden notifications stay unread in the tray.
                    _responded = true;
                    Close();
                }
            };
        }

        ProgressBar.Visibility = Visibility.Visible;
        ProgressScale.BeginAnimation(ScaleTransform.ScaleXProperty, animation);
    }

    private void PauseAutoHide()
    {
        _progressGeneration++;
        ProgressScale.BeginAnimation(ScaleTransform.ScaleXProperty, null);
        ProgressScale.ScaleX = 1;
    }

    private void UpdateCountdown()
    {
        if (_request.TimeoutSeconds <= 0)
        {
            CountdownText.Visibility = Visibility.Collapsed;
            return;
        }

        var remaining = _request.CreatedAt.AddSeconds(_request.TimeoutSeconds) - DateTimeOffset.UtcNow;
        if (remaining < TimeSpan.Zero)
        {
            remaining = TimeSpan.Zero;
        }

        var format = remaining.TotalHours >= 1 ? @"h\:mm\:ss" : @"m\:ss";
        CountdownText.Text = _request.DefaultOption is { } fallback
            ? $"Auto-selects {(_request.Recommended.Contains(fallback) ? "★ " : "")}“{fallback}” in {remaining.ToString(format)}"
            : $"Expires in {remaining.ToString(format)}";
    }

    private static Color AccentColor(AttentionLevel level) => level switch
    {
        AttentionLevel.Success => Color.FromRgb(0x3F, 0xB9, 0x50),
        AttentionLevel.Warning => Color.FromRgb(0xD2, 0x99, 0x22),
        AttentionLevel.Urgent => Color.FromRgb(0xF8, 0x51, 0x49),
        _ => Color.FromRgb(0x2F, 0x81, 0xF7),
    };

    private static string Glyph(AttentionLevel level) => level switch
    {
        AttentionLevel.Success => "✔",
        AttentionLevel.Warning => "⚠",
        AttentionLevel.Urgent => "❗",
        _ => "ℹ",
    };
}
