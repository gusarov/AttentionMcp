using System.IO;
using System.Windows;
using System.Windows.Threading;
using AttentionMcp.Core;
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
    private TrayIcon? _tray;
    private DispatcherTimer? _saveTimer;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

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
        var serializer = new IpcSerializer();
        var settings = new SettingsStore(Path.Combine(dataDirectory, "settings.json"), serializer);

        _store = new AttentionRequestStore(TimeProvider.System);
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

        _coordinator = new NotificationCoordinator(_store, settings, Dispatcher);
        ToastNotificationManagerCompat.OnActivated += _coordinator.OnToastActivated;

        _guard = new LoopGuard(_store, TimeProvider.System, () => settings.Current.LoopGuard);
        _tray = new TrayIcon(_store, settings, _coordinator, _guard, new StartupRegistration(), Dispatcher, Shutdown);

        _pipeServer = new AttentionPipeServer(AttentionEndpoint.ForCurrentUser(), _store, serializer, _guard);
        _pipeServer.ShutdownRequested += (_, _) => Dispatcher.BeginInvoke(Shutdown);
        _pipeServer.Start();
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
        catch (IOException)
        {
        }
    }
}
