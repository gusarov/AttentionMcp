using System.Windows.Threading;
using AttentionMcp.Core;
using Microsoft.Toolkit.Uwp.Notifications;

namespace AttentionMcp.Host;

/// <summary>Routes store events to the popup, toast, sound and flash surfaces and routes answers back.</summary>
public sealed class NotificationCoordinator : IDisposable
{
    private readonly AttentionRequestStore _store;
    private readonly SettingsStore _settings;
    private readonly Dispatcher _dispatcher;
    private readonly Dictionary<string, PopupWindow> _popups = new(StringComparer.Ordinal);

    // Auto-hiding popups in the order they appeared; only the first one counts down.
    private readonly List<PopupWindow> _autoHideQueue = [];
    private readonly List<string> _deferred = [];
    private readonly HashSet<string> _held = new(StringComparer.Ordinal);
    private readonly PresenceMonitor _presence;
    private readonly PopupStack _stack;
    private readonly ToastPresenter _toasts = new();
    private readonly AttentionSounds _sounds = new();
    private readonly WindowFlasher _flasher = new();
    private readonly AgentWindowActivator _activator = new();
    private readonly MarkdownLiteRenderer _renderer = new();
    private OverflowCard? _overflowCard;
    private bool _holding;

    public NotificationCoordinator(AttentionRequestStore store, SettingsStore settings, PresenceMonitor presence, Dispatcher dispatcher)
    {
        _presence = presence;
        _stack = new PopupStack(() => settings.Current.PopupPosition);
        _store = store;
        _settings = settings;
        _dispatcher = dispatcher;
        _store.Submitted += OnSubmitted;
        _store.Resolved += OnResolved;
        _presence.Changed += OnPresenceChanged;
        _holding = Holding;
    }

    public event EventHandler? HistoryRequested;

    private int MaxVisible => Math.Max(1, _settings.Current.MaxVisiblePopups);

    /// <summary>Presenting, full screen, Focus or a locked screen: popups wait, unless the user turned this off.</summary>
    private bool Holding => _settings.Current.RespectPresence && _presence.Current.HoldsPopups();

    /// <summary>
    /// Hides visible popups when the user becomes busy or locked, and brings them back with the held ones once they're available.
    /// Called on presence changes and when the setting changes.
    /// </summary>
    public void ApplyPresence()
    {
        var holding = Holding;
        if (holding == _holding)
        {
            return;
        }

        _holding = holding;
        if (holding)
        {
            foreach (var popup in _popups.Values)
            {
                popup.Conceal();
            }

            _overflowCard?.Hide();
            return;
        }

        foreach (var popup in _popups.Values)
        {
            popup.Unconceal();
        }

        _overflowCard?.Show();
        var held = _held
            .Select(id => _store.Get(id))
            .Where(r => r?.Response.Status == AttentionStatus.Pending)
            .Select(r => r!.Request)
            .OrderBy(r => r.CreatedAt)
            .ToList();
        _held.Clear();
        foreach (var request in held)
        {
            ShowOrDefer(request, activate: false);
        }

        PromoteDeferred();
        _stack.Layout();
    }

    /// <summary>Shows the popup regardless of the visible cap (explicit user action).</summary>
    public void ShowPopup(string requestId, bool activate)
    {
        var record = _store.Get(requestId);
        if (record is null || record.Response.Status != AttentionStatus.Pending)
        {
            return;
        }

        _held.Remove(requestId);
        if (_deferred.Remove(requestId))
        {
            UpdateOverflowCard();
        }

        if (_popups.TryGetValue(requestId, out var existing))
        {
            existing.Reveal(activate);
            return;
        }

        var popup = new PopupWindow(record.Request, _settings.Current, _renderer, _sounds, _flasher, _activator);
        popup.Responded += (_, response) =>
            _store.TryResolve(requestId, response.Status, response.Choice, response.Text, "popup");
        popup.Closed += (_, _) =>
        {
            _popups.Remove(requestId);
            _dispatcher.BeginInvoke(PromoteDeferred);
        };
        _popups[requestId] = popup;
        if (popup.AutoHides)
        {
            _autoHideQueue.Add(popup);
            popup.AutoHideEnded += (_, _) =>
            {
                _autoHideQueue.Remove(popup);
                StartNextAutoHide();
            };
        }

        _stack.Add(popup);
        popup.Show();
        _stack.Layout();
        StartNextAutoHide();
        if (activate)
        {
            popup.Activate();
        }

        popup.Attract();
    }

    /// <summary>The oldest auto-hiding popup gets the turn; the next one starts its full period only after it is gone.</summary>
    private void StartNextAutoHide()
    {
        if (_autoHideQueue.Count > 0)
        {
            _autoHideQueue[0].StartAutoHideTurn();
        }
    }

    /// <summary>Re-stacks the visible popups, e.g. after the position setting changed.</summary>
    public void Relayout() => _stack.Layout();

    public void ShowAllPending()
    {
        foreach (var record in _store.List(pendingOnly: true).Reverse())
        {
            ShowOrDefer(record.Request, activate: false);
        }
    }

    public void OnToastActivated(ToastNotificationActivatedEventArgsCompat e)
    {
        var args = ToastArguments.Parse(e.Argument);
        if (!args.TryGetValue("rid", out string requestId))
        {
            return;
        }

        args.TryGetValue("action", out string action);
        var reply = e.UserInput.TryGetValue(ToastPresenter.ReplyInputId, out var value) && value is string s && !string.IsNullOrWhiteSpace(s)
            ? s.Trim()
            : null;

        if (action == "open")
        {
            _dispatcher.BeginInvoke(() =>
            {
                if (_store.Get(requestId) is { } record && _activator.TryActivate(record.Request) && record.Request.Kind == AttentionKind.Notify)
                {
                    _store.TryResolve(requestId, AttentionStatus.Acknowledged, null, null, "toast");
                }
            });
            return;
        }

        var resolved = action switch
        {
            "choice" when args.TryGetValue("choice", out string choice) =>
                _store.TryResolve(requestId, AttentionStatus.Answered, choice, reply, "toast"),
            "send" when reply is not null =>
                _store.TryResolve(requestId, AttentionStatus.Answered, null, reply, "toast"),
            _ => false,
        };

        if (!resolved)
        {
            _dispatcher.BeginInvoke(() =>
            {
                if (_store.Get(requestId)?.Response.Status == AttentionStatus.Pending)
                {
                    ShowPopup(requestId, activate: true);
                }
                else
                {
                    HistoryRequested?.Invoke(this, EventArgs.Empty);
                }
            });
        }
    }

    public void Dispose()
    {
        _store.Submitted -= OnSubmitted;
        _store.Resolved -= OnResolved;
        _presence.Changed -= OnPresenceChanged;
    }

    private bool ShowOrDefer(AttentionRequest request, bool activate)
    {
        if (!_popups.ContainsKey(request.Id) && !request.IsSystem && _popups.Count >= MaxVisible)
        {
            if (!_deferred.Contains(request.Id))
            {
                _deferred.Add(request.Id);
            }

            UpdateOverflowCard();
            return false;
        }

        ShowPopup(request.Id, activate);
        return true;
    }

    private void PromoteDeferred()
    {
        _deferred.RemoveAll(id => _store.Get(id)?.Response.Status != AttentionStatus.Pending);
        if (_holding)
        {
            UpdateOverflowCard();
            return;
        }

        while (_deferred.Count > 0 && _popups.Count < MaxVisible)
        {
            var id = _deferred[0];
            _deferred.RemoveAt(0);
            ShowPopup(id, activate: false);
        }

        UpdateOverflowCard();
    }

    private void UpdateOverflowCard()
    {
        if (_deferred.Count == 0)
        {
            _overflowCard?.Close();
            _overflowCard = null;
            return;
        }

        if (_overflowCard is null)
        {
            var card = new OverflowCard(() => HistoryRequested?.Invoke(this, EventArgs.Empty));
            card.Closed += (_, _) =>
            {
                if (_overflowCard == card)
                {
                    _overflowCard = null;
                }
            };
            _overflowCard = card;
            _stack.Add(card);
            card.Show();
        }

        _overflowCard.SetCount(_deferred.Count);
        _stack.Layout();
    }

    private void OnSubmitted(object? sender, AttentionRecord record) => _dispatcher.BeginInvoke(() => Present(record.Request));

    private void OnPresenceChanged(object? sender, UserPresence presence) => _dispatcher.BeginInvoke(ApplyPresence);

    private void OnResolved(object? sender, AttentionRecord record) => _dispatcher.BeginInvoke(() =>
    {
        if (_popups.Remove(record.Request.Id, out var popup))
        {
            popup.CloseFromHost();
        }

        _held.Remove(record.Request.Id);
        if (_deferred.Remove(record.Request.Id))
        {
            UpdateOverflowCard();
        }

        _toasts.Remove(record.Request.Id);
    });

    private void Present(AttentionRequest request)
    {
        if (_store.Get(request.Id)?.Response.Status != AttentionStatus.Pending)
        {
            return;
        }

        var settings = _settings.Current;
        var urgent = request.Level == AttentionLevel.Urgent;
        var quiet = settings.DoNotDisturb && !urgent;
        var popupWanted = request.Popup && !quiet;
        if (popupWanted && _holding)
        {
            // Nothing over a presentation or a locked screen: no window, sound or focus. The popup shows once the user is back;
            // meanwhile the toast waits in the Action Center, with a banner only for urgent items (Windows may still hold it).
            _held.Add(request.Id);
            if (request.Toast && settings.ToastsEnabled)
            {
                _toasts.Show(request, suppressBanner: !urgent, canOpen: _activator.CanActivate(request));
            }

            return;
        }

        var popupShown = popupWanted && ShowOrDefer(request, activate: urgent);

        if (request.Toast && settings.ToastsEnabled)
        {
            // With a popup on screen (or queued behind the overflow card) the toast goes straight to the Action Center.
            _toasts.Show(request, suppressBanner: popupWanted, canOpen: _activator.CanActivate(request));
        }

        if (request.Sound && settings.SoundEnabled && !quiet && (popupShown || !popupWanted))
        {
            _sounds.Play(request.Level);
        }
    }
}
