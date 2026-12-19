using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Text;
using System.Runtime.InteropServices;
using System.Windows.Forms;
using System.Windows.Threading;
using AttentionMcp.Core;

namespace AttentionMcp.Host;

public sealed partial class TrayIcon : IDisposable
{
    private readonly AttentionRequestStore _store;
    private readonly SettingsStore _settings;
    private readonly NotificationCoordinator _coordinator;
    private readonly StartupRegistration _startup;
    private readonly Dispatcher _dispatcher;
    private readonly NotifyIcon _icon;
    private readonly ToolStripMenuItem _header;
    private readonly ToolStripMenuItem _doNotDisturb;
    private readonly ToolStripMenuItem _sounds;
    private readonly ToolStripMenuItem _respectPresence;
    private readonly ToolStripMenuItem _toasts;
    private readonly ToolStripMenuItem _automaticNotices;
    private readonly ToolStripMenuItem _startWithWindows;
    private readonly ToolStripMenuItem _loopGuard;
    private readonly ToolStripMenuItem _releaseHeld;
    private readonly LoopGuard _guard;
    private HistoryWindow? _historyWindow;
    private HubAdminWindow? _hubAdminWindow;
    private readonly ToolStripMenuItem _hubAdmin;
    private string? _hubStatus;
    private string? _presenceStatus;
    private IntPtr _iconHandle;

    public TrayIcon(
        AttentionRequestStore store,
        SettingsStore settings,
        NotificationCoordinator coordinator,
        LoopGuard guard,
        StartupRegistration startup,
        Dispatcher dispatcher,
        Action exit)
    {
        _store = store;
        _settings = settings;
        _coordinator = coordinator;
        _startup = startup;
        _guard = guard;
        _dispatcher = dispatcher;

        _header = new ToolStripMenuItem($"Attention MCP {AppVersion.Current.Number}") { Enabled = false, ToolTipText = AppVersion.Current.Display };
        _doNotDisturb = Toggle("Do not disturb (urgent only)", () => settings.Current.DoNotDisturb, v => settings.Update(s => s.DoNotDisturb = v));
        _respectPresence = Toggle("Quiet while presenting, full screen, Focus or locked", () => settings.Current.RespectPresence, v =>
        {
            settings.Update(s => s.RespectPresence = v);
            _coordinator.ApplyPresence();
        });
        _sounds = Toggle("Sounds", () => settings.Current.SoundEnabled, v => settings.Update(s => s.SoundEnabled = v));
        _toasts = Toggle("Mirror to Action Center", () => settings.Current.ToastsEnabled, v => settings.Update(s => s.ToastsEnabled = v));
        _automaticNotices = Toggle("Claude Code hook popups (permissions, turn end, idle)", () => settings.Current.AutomaticNotices, v => settings.Update(s => s.AutomaticNotices = v));
        _startWithWindows = Toggle("Start with Windows", () => _startup.IsEnabled, _startup.SetEnabled);
        _loopGuard = Toggle("Loop guard (rate-limit agents)", () => settings.Current.LoopGuard.Enabled, v =>
        {
            settings.Update(s => s.LoopGuard.Enabled = v);
            if (!v)
            {
                _guard.ReleaseAll();
            }
        });
        _releaseHeld = new ToolStripMenuItem("Release all held sessions", null, (_, _) => _guard.ReleaseAll());

        _hubAdmin = new ToolStripMenuItem("Hub admin…", null, (_, _) => ShowHubAdmin());

        var menu = new ContextMenuStrip();
        menu.Items.AddRange(
        [
            _header,
            new ToolStripSeparator(),
            new ToolStripMenuItem("Show pending", null, (_, _) => _coordinator.ShowAllPending()),
            new ToolStripMenuItem("History…", null, (_, _) => ShowHistory()),
            _hubAdmin,
            new ToolStripMenuItem("Mark all notifications read", null, (_, _) =>
                _store.ResolveAllPending(AttentionKind.Notify, AttentionStatus.Acknowledged, null, "tray")),
            new ToolStripSeparator(),
            _doNotDisturb,
            _respectPresence,
            _sounds,
            _toasts,
            _automaticNotices,
            _startWithWindows,
            PositionMenu(),
            DirectWakeMenu(),
            new ToolStripSeparator(),
            _loopGuard,
            _releaseHeld,
            new ToolStripSeparator(),
            new ToolStripMenuItem("Send test notification", null, (_, _) => SendTest()),
            new ToolStripMenuItem("Exit", null, (_, _) => exit()),
        ]);
        menu.Opening += (_, _) => SyncToggles();

        _icon = new NotifyIcon { ContextMenuStrip = menu, Visible = true };
        _icon.MouseClick += (_, e) =>
        {
            if (e.Button == MouseButtons.Left)
            {
                OnPrimaryClick();
            }
        };

        _store.Changed += OnStoreChanged;
        _guard.Changed += OnStoreChanged;
        _coordinator.HistoryRequested += (_, _) => ShowHistory();
        Refresh();
    }

    public void Dispose()
    {
        _store.Changed -= OnStoreChanged;
        _guard.Changed -= OnStoreChanged;
        _icon.Visible = false;
        _icon.Dispose();
        if (_iconHandle != IntPtr.Zero)
        {
            DestroyIcon(_iconHandle);
        }
    }

    private void OnStoreChanged(object? sender, EventArgs e) => _dispatcher.BeginInvoke(Refresh);

    /// <summary>Shown in the tooltip and menu header, e.g. "Hub: connected" or "Hub: offline (401)"; null when not using the hub.</summary>
    public void SetHubStatus(string? status) => _dispatcher.BeginInvoke(() =>
    {
        _hubStatus = status;
        Refresh();
    });

    /// <summary>Shown in the tooltip, e.g. "You: busy, popups held"; null while active.</summary>
    public void SetPresenceStatus(string? status) => _dispatcher.BeginInvoke(() =>
    {
        _presenceStatus = status;
        Refresh();
    });

    private void OnPrimaryClick()
    {
        if (_store.List(pendingOnly: true).Any(r => r.Request.Kind == AttentionKind.Ask))
        {
            _coordinator.ShowAllPending();
        }
        else
        {
            ShowHistory();
        }
    }

    /// <summary>The hub owner's window; offered only on a PC that holds the hub's admin token.</summary>
    private void ShowHubAdmin()
    {
        if (_hubAdminWindow is null)
        {
            if (HubAdminWindow.Open() is not { } window)
            {
                return;
            }

            _hubAdminWindow = window;
            _hubAdminWindow.Closed += (_, _) => _hubAdminWindow = null;
        }

        _hubAdminWindow.Show();
        _hubAdminWindow.Activate();
    }

    private void ShowHistory()
    {
        if (_historyWindow is null)
        {
            _historyWindow = new HistoryWindow(_store, _coordinator, _dispatcher);
            _historyWindow.Closed += (_, _) => _historyWindow = null;
        }

        _historyWindow.Show();
        _historyWindow.Activate();
    }

    private void SendTest() => _store.Submit(new AttentionRequest
    {
        Kind = AttentionKind.Ask,
        Title = "Test question",
        Message = "This is a **test** from the tray menu.\n\n- Buttons answer the question\n- `Enter` sends typed text",
        Level = AttentionLevel.Warning,
        Options = ["Looks good", "Needs work"],
        AllowFreeText = true,
        TimeoutSeconds = 120,
        DefaultOption = "Looks good",
        Source = "tray",
    });

    private void Refresh()
    {
        var pending = _store.List(pendingOnly: true);
        var asks = pending.Count(r => r.Request.Kind == AttentionKind.Ask);
        var unread = pending.Count - asks;
        var urgent = pending.Any(r => r.Request.Level == AttentionLevel.Urgent);

        var summary = asks + unread == 0
            ? "Nothing pending"
            : $"{asks} awaiting decision, {unread} unread";
        var held = _guard.HeldCalls;
        if (held > 0)
        {
            summary += $", {held} call(s) held by loop guard";
        }

        _releaseHeld.Text = held > 0 ? $"Release all held sessions ({held} call(s) held)" : "Release all held sessions";
        _header.Text = $"Attention MCP {AppVersion.Current.Number} — {summary}";
        var tip = $"Attention MCP\n{summary}" + (_settings.Current.DoNotDisturb ? "\nDo not disturb" : "") + (_presenceStatus is null ? "" : $"\n{_presenceStatus}") + (_hubStatus is null ? "" : $"\n{_hubStatus}");
        _icon.Text = tip.Length > 127 ? tip[..127] : tip;

        var color = asks > 0
            ? urgent ? Color.FromArgb(0xF8, 0x51, 0x49) : Color.FromArgb(0xD2, 0x99, 0x22)
            : unread > 0 ? Color.FromArgb(0x2F, 0x81, 0xF7) : Color.FromArgb(0x6E, 0x76, 0x81);
        SetIcon(color, asks + unread, _settings.Current.DoNotDisturb);
    }

    private void SetIcon(Color color, int count, bool doNotDisturb)
    {
        using var bitmap = new Bitmap(32, 32);
        using (var g = Graphics.FromImage(bitmap))
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
            using var fill = new SolidBrush(color);
            g.FillEllipse(fill, 1, 1, 30, 30);

            var label = count == 0 ? "!" : count > 9 ? "9+" : count.ToString();
            using var font = new Font("Segoe UI", label.Length > 1 ? 13 : 17, FontStyle.Bold, GraphicsUnit.Pixel);
            using var format = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center };
            g.DrawString(label, font, Brushes.White, new RectangleF(0, 1, 32, 32), format);

            if (doNotDisturb)
            {
                using var pen = new Pen(Color.White, 3);
                g.DrawLine(pen, 6, 26, 26, 6);
            }
        }

        var handle = bitmap.GetHicon();
        _icon.Icon = Icon.FromHandle(handle);
        if (_iconHandle != IntPtr.Zero)
        {
            DestroyIcon(_iconHandle);
        }

        _iconHandle = handle;
    }

    private void SyncToggles()
    {
        _hubAdmin.Visible = HubAdminWindow.Available;
        _doNotDisturb.Checked = _settings.Current.DoNotDisturb;
        _sounds.Checked = _settings.Current.SoundEnabled;
        _respectPresence.Checked = _settings.Current.RespectPresence;
        _toasts.Checked = _settings.Current.ToastsEnabled;
        _automaticNotices.Checked = _settings.Current.AutomaticNotices;
        _startWithWindows.Checked = _startup.IsEnabled;
        _loopGuard.Checked = _settings.Current.LoopGuard.Enabled;
    }

    private ToolStripMenuItem PositionMenu()
    {
        var menu = new ToolStripMenuItem("Popup position");
        foreach (var (position, label) in new[]
        {
            (PopupPosition.BottomRight, "Bottom right"),
            (PopupPosition.RightCenter, "Right center"),
            (PopupPosition.TopRight, "Top right"),
        })
        {
            var item = new ToolStripMenuItem(label);
            item.Click += (_, _) =>
            {
                _settings.Update(s => s.PopupPosition = position);
                _dispatcher.BeginInvoke(_coordinator.Relayout);
            };
            menu.DropDownItems.Add(item);
            menu.DropDownOpening += (_, _) => item.Checked = _settings.Current.PopupPosition == position;
        }

        return menu;
    }

    /// <summary>Off by default: the usual way to wake a session is a babysitter session the user opened in that program.</summary>
    private ToolStripMenuItem DirectWakeMenu()
    {
        var menu = new ToolStripMenuItem("Wake sessions with unread mail from the command line");
        var codex = Toggle("Codex sessions", () => _settings.Current.DirectWake.Codex, v => _settings.Update(s => s.DirectWake.Codex = v));
        var copilot = Toggle("Copilot CLI sessions", () => _settings.Current.DirectWake.Copilot, v => _settings.Update(s => s.DirectWake.Copilot = v));
        menu.DropDownItems.AddRange([codex, copilot]);
        menu.DropDownOpening += (_, _) =>
        {
            codex.Checked = _settings.Current.DirectWake.Codex;
            copilot.Checked = _settings.Current.DirectWake.Copilot;
        };
        return menu;
    }

    private ToolStripMenuItem Toggle(string text, Func<bool> get, Action<bool> set)
    {
        var item = new ToolStripMenuItem(text) { Checked = get() };
        item.Click += (_, _) =>
        {
            set(!get());
            item.Checked = get();
            Refresh();
        };
        return item;
    }

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool DestroyIcon(IntPtr handle);
}
