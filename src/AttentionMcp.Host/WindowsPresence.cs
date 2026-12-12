using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.Win32;

namespace AttentionMcp.Host;

/// <summary>
/// Windows signals for <see cref="AttentionMcp.Core.PresenceMonitor"/>: busy is presenting, a full-screen app or Windows quiet time
/// (SHQueryUserNotificationState) or Focus / Do not disturb; locked is the lock screen or another user's session.
/// </summary>
public sealed partial class WindowsPresence : IDisposable
{
    // SHQueryUserNotificationState results (QUERY_USER_NOTIFICATION_STATE).
    private const int NotPresent = 1;
    private const int Busy = 2;
    private const int RunningD3DFullScreen = 3;
    private const int PresentationMode = 4;
    private const int QuietTime = 6;
    private const int App = 7;

    // Undocumented: the Focus / Do not disturb profile the shell publishes (0 off, 1 priority only, 2 alarms only).
    private const ulong QuietHoursProfileState = 0x0D83063EA3BF1C75;

    private volatile bool _sessionLocked;
    private bool _focusUnavailable;

    public WindowsPresence() => SystemEvents.SessionSwitch += OnSessionSwitch;

    public bool IsBusy() =>
        NotificationState() is Busy or RunningD3DFullScreen or PresentationMode or QuietTime or App || IsForegroundFullScreen() || IsFocusOn();

    public bool IsLocked() => _sessionLocked || NotificationState() == NotPresent;

    public void Dispose() => SystemEvents.SessionSwitch -= OnSessionSwitch;

    private void OnSessionSwitch(object? sender, SessionSwitchEventArgs e)
    {
        switch (e.Reason)
        {
            case SessionSwitchReason.SessionLock:
            case SessionSwitchReason.ConsoleDisconnect:
            case SessionSwitchReason.RemoteDisconnect:
                _sessionLocked = true;
                break;
            case SessionSwitchReason.SessionUnlock:
            case SessionSwitchReason.ConsoleConnect:
            case SessionSwitchReason.RemoteConnect:
            case SessionSwitchReason.SessionLogon:
                _sessionLocked = false;
                break;
        }
    }

    private static int NotificationState() =>
        // Unknown on failure: treated as accepting notifications.
        SHQueryUserNotificationState(out var state) == 0 ? state : 0;

    /// <summary>
    /// The foreground window is exactly its monitor, taskbar included: a browser in F11, a video, a slideshow. Windows' own busy
    /// state misses some of these.
    /// </summary>
    private static bool IsForegroundFullScreen()
    {
        var window = GetForegroundWindow();
        if (window == IntPtr.Zero || !GetWindowRect(window, out var rect))
        {
            return false;
        }

        // The desktop, the taskbar and the shell's full-monitor overlays (Alt+Tab, Task View, Start, search) aren't the user's app.
        if (ClassName(window) is "Progman" or "WorkerW" or "Shell_TrayWnd" or "Shell_SecondaryTrayWnd"
            or "XamlExplorerHostIslandWindow" or "MultitaskingViewFrame" or "ForegroundStaging" or "Windows.UI.Core.CoreWindow")
        {
            return false;
        }

        var monitor = MonitorFromWindow(window, MonitorDefaultToNearest);
        var info = new MonitorInfo { Size = (uint)Marshal.SizeOf<MonitorInfo>() };
        if (monitor == IntPtr.Zero || !GetMonitorInfoW(monitor, ref info))
        {
            return false;
        }

        // Exactly the monitor: a maximized window overhangs it by its border, so with an auto-hiding taskbar it still doesn't match.
        var screen = info.Monitor;
        return rect.Left == screen.Left && rect.Top == screen.Top && rect.Right == screen.Right && rect.Bottom == screen.Bottom;
    }

    private static unsafe string ClassName(IntPtr window)
    {
        const int capacity = 64;
        var buffer = stackalloc char[capacity];
        var length = GetClassNameW(window, buffer, capacity);
        return length > 0 ? new string(buffer, 0, length) : "";
    }

    private bool IsFocusOn()
    {
        if (_focusUnavailable)
        {
            return false;
        }

        try
        {
            uint size = sizeof(uint);
            var status = NtQueryWnfStateData(QuietHoursProfileState, IntPtr.Zero, IntPtr.Zero, out _, out var profile, ref size);
            return status == 0 && size >= sizeof(uint) && profile != 0;
        }
        catch (Exception ex) when (ex is EntryPointNotFoundException or DllNotFoundException)
        {
            // Tolerable: an undocumented call this Windows lacks; presenting and full screen are still detected.
            _focusUnavailable = true;
            Trace.TraceWarning($"Focus state unavailable: {ex}");
            return false;
        }
    }

    private const uint MonitorDefaultToNearest = 2;

    [StructLayout(LayoutKind.Sequential)]
    private struct Rect
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MonitorInfo
    {
        public uint Size;
        public Rect Monitor;
        public Rect Work;
        public uint Flags;
    }

    [LibraryImport("user32.dll")]
    private static partial IntPtr GetForegroundWindow();

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetWindowRect(IntPtr window, out Rect rect);

    [LibraryImport("user32.dll", EntryPoint = "GetClassNameW")]
    private static unsafe partial int GetClassNameW(IntPtr window, char* className, int maxCount);

    [LibraryImport("user32.dll")]
    private static partial IntPtr MonitorFromWindow(IntPtr window, uint flags);

    [LibraryImport("user32.dll", EntryPoint = "GetMonitorInfoW")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetMonitorInfoW(IntPtr monitor, ref MonitorInfo info);

    [LibraryImport("shell32.dll")]
    private static partial int SHQueryUserNotificationState(out int state);

    [LibraryImport("ntdll.dll")]
    private static partial int NtQueryWnfStateData(
        in ulong stateName, IntPtr typeId, IntPtr explicitScope, out uint changeStamp, out uint buffer, ref uint bufferSize);
}
