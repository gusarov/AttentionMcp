using System.IO;
using System.Net.Http;
using System.Windows;
using System.Windows.Threading;
using AttentionMcp.Core;
using AttentionMcp.Core.Hub;
using Microsoft.Toolkit.Uwp.Notifications;

namespace AttentionMcp.Host;

public partial class App : Application
{
    private Mutex? _instanceMutex;
    private AttentionRequestStore? _store;
    private HistoryFile? _history;
    private AttentionPipeServer? _pipeServer;
    private NotificationCoordinator? _coordinator;
    private LoopGuard? _guard;
    private string? _logPath;
    private TrayIcon? _tray;
    private DispatcherTimer? _saveTimer;
    private HubMirror? _hubMirror;
    private CancellationTokenSource? _hubCts;
    private Task? _hubTask;
    private Task? _presenceTask;
    private WindowsPresence? _windowsPresence;
    private PresenceMonitor? _presence;
    private CancellationTokenSource? _presenceCts;
    private Task? _presenceMonitorTask;
    private readonly AgentMailRelay _mailRelay = new(TimeProvider.System);

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        // --hub-admin: only the hub owner's window, beside a running host (no tray icon, pipe or popups of its own).
        if (e.Args.Contains("--hub-admin", StringComparer.OrdinalIgnoreCase))
        {
            if (HubAdminWindow.Open() is not { } admin)
            {
                MessageBox.Show("This PC has no hub admin token. On the hub owner's PC, run: AttentionMcp.Server hub-token --admin", "Attention Hub — Admin", MessageBoxButton.OK, MessageBoxImage.Information);
                Shutdown();
                return;
            }

            admin.Closed += (_, _) => Shutdown();
            admin.Show();
            return;
        }

        _instanceMutex = new Mutex(true, $@"Local\AttentionMcp.Host.{Environment.UserName}", out var isFirstInstance);
        if (!isFirstInstance)
        {
            _instanceMutex.Dispose();
            _instanceMutex = null;
            Shutdown();
            return;
        }

        var dataDirectory = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "AttentionMcp");
        _logPath = Path.Combine(dataDirectory, "host.log");
        // Running again: a mail waiter may restart this app if it dies, until the user stops it on purpose.
        var stopped = HostStopMarker.ForCurrentUser();
        stopped.Clear();
        SessionEnding += (_, args) => Log($"Windows session ending: {args.ReasonSessionEnding}", null);

        // A single UI-thread exception must not take down the host and every agent waiting on it.
        DispatcherUnhandledException += (_, args) =>
        {
            Log("Unhandled UI exception", args.Exception);
            args.Handled = true;
        };
        TaskScheduler.UnobservedTaskException += (_, args) =>
        {
            Log("Unobserved task exception", args.Exception);
            args.SetObserved();
        };
        AppDomain.CurrentDomain.UnhandledException += (_, args) => Log("Fatal exception", args.ExceptionObject as Exception);

        var serializer = new IpcSerializer();
        var settings = new SettingsStore(Path.Combine(dataDirectory, "settings.json"), serializer);

        _store = new AttentionRequestStore(TimeProvider.System, automaticNotices: () => settings.Current.AutomaticNotices);
        _history = new HistoryFile(Path.Combine(dataDirectory, "history.json"), serializer);
        _store.Load(_history.Load());

        _saveTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(500) };
        _saveTimer.Tick += (_, _) =>
        {
            _saveTimer.Stop();
            SaveHistory();
        };
        _store.Changed += (_, _) => Dispatcher.BeginInvoke(() =>
        {
            _saveTimer.Stop();
            _saveTimer.Start();
        });

        _windowsPresence = new WindowsPresence();
        var idle = new UserIdleTime();
        _presence = new PresenceMonitor(idle.Current, _windowsPresence.IsBusy, _windowsPresence.IsLocked, TimeProvider.System);
        _coordinator = new NotificationCoordinator(_store, settings, _presence, Dispatcher);
        ToastNotificationManagerCompat.OnActivated += _coordinator.OnToastActivated;

        _guard = new LoopGuard(_store, TimeProvider.System, () => settings.Current.LoopGuard);
        _tray = new TrayIcon(_store, settings, _coordinator, _guard, new StartupRegistration(), Dispatcher, () => StopOnPurpose(stopped, "tray Exit"));
        _presence.Changed += (_, presence) =>
        {
            _tray.SetPresenceStatus(PresenceStatus(presence));
            Log($"Presence: {presence}", null);
        };
        _tray.SetPresenceStatus(PresenceStatus(_presence.Current));
        Log($"Presence at start: {_presence.Current}", null);
        _presenceCts = new CancellationTokenSource();
        _presenceMonitorTask = Task.Run(() => _presence.RunAsync(_presenceCts.Token));

        _pipeServer = new AttentionPipeServer(AttentionEndpoint.ForCurrentUser(), _store, serializer, _guard, _mailRelay);
        _pipeServer.ShutdownRequested += (_, _) => Dispatcher.BeginInvoke(() => StopOnPurpose(stopped, "stop-host"));
        _pipeServer.Faulted += (_, ex) => Log("Pipe listener error", ex);
        _pipeServer.Start();

        try
        {
            StartHub(serializer, settings);
        }
        catch (InvalidOperationException ex)
        {
            // Tolerable: a broken hub config only turns hub mode off; local mode keeps working.
            Log("Hub mode not started", ex);
        }
    }

    /// <summary>
    /// Mirrors the Attention Hub when this PC has a hub token: hub items show here, and answers go back to the hub.
    /// The local pipe keeps serving agents still on the stdio server until they move to the hub.
    /// </summary>
    private void StartHub(IpcSerializer serializer, SettingsStore settings)
    {
        if (HubConfig.Load() is not { } config || !File.Exists(config.NotifierToken.Path))
        {
            return;
        }

        var hubUrl = config.Url;
        var token = config.NotifierToken;

        var restHttp = new HttpClient { Timeout = TimeSpan.FromSeconds(30) };
        var rest = new HubClient(restHttp, hubUrl, token, serializer);
        var stream = new HubClient(new HttpClient { Timeout = Timeout.InfiniteTimeSpan }, hubUrl, token, serializer);
        _hubMirror = new HubMirror(_store!, rest, Environment.MachineName, TimeProvider.System);
        _hubMirror.AnsweredElsewhere += (_, item) => _store!.Submit(new AttentionRequest
        {
            Kind = AttentionKind.Notify,
            Title = "Already answered",
            Message = $"**{item.Title}** was answered on {HubMirror.Where(item)}" + (item.Choice is { } choice ? $": {choice}" : "."),
            Source = "Attention Hub",
            Sound = false,
            Toast = false,
        });
        _hubMirror.AnswerFailed += (_, failure) => Dispatcher.BeginInvoke(() =>
        {
            Log("Hub answer failed", failure.Error);
            _coordinator!.ShowPopup(failure.Answer.Record.Request.Id, activate: false);
            _store!.Submit(new AttentionRequest
            {
                Kind = AttentionKind.Notify,
                Title = "Answer not sent",
                Message = $"Couldn't reach the hub: {failure.Error.Message}\n\nThe question is open again.",
                Level = AttentionLevel.Warning,
                Source = "Attention Hub",
                Toast = false,
            });
        });

        var subscription = new HubSubscription(stream, TimeProvider.System);
        var unclaimed = new UnclaimedMailNotifier(rest, _store!, Environment.MachineName, TimeProvider.System);
        // Mail a desktop session here leaves unread is pushed through this PC's babysitter session, if one is open.
        var hostAgent = AgentIdentity.Create(null, "attention-host");
        var babysitter = new MailBabysitter(
            new HubClient(restHttp, hubUrl, token, serializer, hostAgent),
            // As an observer: the look into a session's inbox must not make the session seem alive on the hub.
            session => new HubClient(restHttp, hubUrl, token, serializer, session, HubCallRole.Observer),
            Environment.MachineName,
            TimeProvider.System,
            new DirectWaker(() => settings.Current.DirectWake),
            // In the log, so a mail that woke nobody can be explained afterwards.
            line => Log(line, null));
        subscription.EventReceived += (_, hubEvent) =>
        {
            if (hubEvent is { Type: HubEventType.Message, Message: { } mail })
            {
                // Wakes local wait-mail callers; mail for the whole PC gets a popup if no agent reads it.
                _mailRelay.Publish(mail);
                unclaimed.Observe(mail, _hubCts!.Token);
                babysitter.Observe(mail, _hubCts!.Token);
                return;
            }

            _hubMirror.Apply(hubEvent);
        };
        subscription.StateChanged += (_, state) =>
        {
            _mailRelay.SetConnected(state.Connected);
            _tray!.SetHubStatus(state.Connected ? "Hub: connected" : $"Hub: offline{(state.Failure?.Status is { } code ? $" ({(int)code})" : "")}");
            if (state.Failure is { } failure)
            {
                Log("Hub stream dropped", failure);
            }
        };

        _tray!.SetHubStatus("Hub: connecting…");
        _hubCts = new CancellationTokenSource();
        _hubTask = Task.Run(() => subscription.RunAsync(_hubCts.Token));

        // Lets the hub know whether the user is at this PC (machine name and active/busy/away only).
        var monitor = _presence!;
        var presence = new HubPresence(rest, () => monitor.Current, TimeProvider.System);
        _presenceTask = Task.Run(() => presence.RunAsync(_hubCts.Token));
    }

    protected override void OnExit(ExitEventArgs e)
    {
        if (_store is not null)
        {
            // Unblock agents waiting on an answer or held by the loop guard before the pipe goes away.
            _guard?.Dispose();
            _store.ResolveAllPending(AttentionKind.Ask, AttentionStatus.Cancelled, "The attention host exited.", "host");
            Thread.Sleep(300);
        }

        Log($"Exiting, code {e.ApplicationExitCode}", null);
        _hubCts?.Cancel();
        _presenceCts?.Cancel();
        _presenceMonitorTask?.Wait(TimeSpan.FromSeconds(2));
        _windowsPresence?.Dispose();
        _hubTask?.Wait(TimeSpan.FromSeconds(2));
        _presenceTask?.Wait(TimeSpan.FromSeconds(2));
        _hubMirror?.Dispose();
        _pipeServer?.DisposeAsync().AsTask().Wait(TimeSpan.FromSeconds(2));
        _saveTimer?.Stop();
        SaveHistory();
        _tray?.Dispose();
        _coordinator?.Dispose();
        _store?.Dispose();
        _instanceMutex?.ReleaseMutex();
        _instanceMutex?.Dispose();
        base.OnExit(e);
    }

    private void StopOnPurpose(HostStopMarker stopped, string how)
    {
        Log($"Stopping on purpose: {how}", null);
        try
        {
            stopped.Set(how);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Tolerable: without the marker a mail waiter starts the app again, which the user can stop once more.
            Log("Could not write the stop marker", ex);
        }

        Shutdown();
    }

    private static string? PresenceStatus(UserPresence presence) => presence switch
    {
        UserPresence.Busy => "You: busy (presenting, full screen or Focus), popups held",
        UserPresence.Locked => "You: locked, popups held",
        UserPresence.Idle => "You: idle",
        _ => null,
    };

    private void SaveHistory()
    {
        if (_store is null || _history is null)
        {
            return;
        }

        try
        {
            _history.Save(_store.List().Reverse().ToList());
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Log("Saving history failed", ex);
        }
    }

    private void Log(string message, Exception? exception)
    {
        if (_logPath is null)
        {
            return;
        }

        try
        {
            File.AppendAllText(_logPath, $"{DateTimeOffset.Now:O} {message}{(exception is null ? "" : $": {exception}")}{Environment.NewLine}");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }
}
