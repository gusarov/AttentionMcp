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
    private readonly PopupStack _stack = new();
    private readonly ToastPresenter _toasts = new();
    private readonly AttentionSounds _sounds = new();
    private readonly WindowFlasher _flasher = new();
    private readonly MarkdownLiteRenderer _renderer = new();

    public NotificationCoordinator(AttentionRequestStore store, SettingsStore settings, Dispatcher dispatcher)
    {
        _store = store;
        _settings = settings;
        _dispatcher = dispatcher;
        _store.Submitted += OnSubmitted;
        _store.Resolved += OnResolved;
    }

    public event EventHandler? HistoryRequested;

    public void ShowPopup(string requestId, bool activate)
    {
        var record = _store.Get(requestId);
        if (record is null || record.Response.Status != AttentionStatus.Pending)
        {
            return;
        }

        if (_popups.TryGetValue(requestId, out var existing))
        {
            existing.Reveal(activate);
            return;
        }

        var popup = new PopupWindow(record.Request, _settings.Current, _renderer, _sounds, _flasher);
        popup.Responded += (_, response) =>
            _store.TryResolve(requestId, response.Status, response.Choice, response.Text, "popup");
        popup.Closed += (_, _) => _popups.Remove(requestId);
        _popups[requestId] = popup;
        _stack.Add(popup);
        popup.Show();
        _stack.Layout();
        if (activate)
        {
            popup.Activate();
        }

        popup.Attract();
    }

    public void ShowAllPending()
    {
        foreach (var record in _store.List(pendingOnly: true).Reverse())
        {
            ShowPopup(record.Request.Id, activate: false);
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
    }

    private void OnSubmitted(object? sender, AttentionRecord record) => _dispatcher.BeginInvoke(() => Present(record.Request));

    private void OnResolved(object? sender, AttentionRecord record) => _dispatcher.BeginInvoke(() =>
    {
        if (_popups.Remove(record.Request.Id, out var popup))
        {
            popup.CloseFromHost();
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
        var popupShown = request.Popup && !quiet;

        if (popupShown)
        {
            ShowPopup(request.Id, activate: urgent);
        }

        if (request.Toast && settings.ToastsEnabled)
        {
            // With a popup on screen the toast goes straight to the Action Center without a banner.
            _toasts.Show(request, suppressBanner: popupShown);
        }

        if (request.Sound && settings.SoundEnabled && !quiet)
        {
            _sounds.Play(request.Level);
        }
    }
}
