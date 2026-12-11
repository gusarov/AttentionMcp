using System.IO;
using System.Media;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using AttentionMcp.Core;
using Microsoft.Win32;

namespace AttentionMcp.Host;

public sealed class AttentionSounds
{
    private static readonly string MediaFolder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "Media");

    public void Play(AttentionLevel level)
    {
        var file = level switch
        {
            AttentionLevel.Success => "Windows Notify Calendar.wav",
            AttentionLevel.Warning => "Windows Notify Messaging.wav",
            AttentionLevel.Urgent => "Alarm01.wav",
            _ => "Windows Notify System Generic.wav",
        };

        var path = Path.Combine(MediaFolder, file);
        try
        {
            if (File.Exists(path))
            {
                using var player = new SoundPlayer(path);
                player.Play();
                return;
            }
        }
        catch (Exception ex) when (ex is InvalidOperationException or IOException)
        {
        }

        (level == AttentionLevel.Urgent ? SystemSounds.Hand : SystemSounds.Asterisk).Play();
    }
}

public sealed partial class WindowFlasher
{
    private const uint FlashAll = 0x3;
    private const uint FlashUntilForeground = 0xC;

    public void Flash(Window window)
    {
        var handle = new WindowInteropHelper(window).Handle;
        if (handle == IntPtr.Zero)
        {
            return;
        }

        var info = new FlashInfo
        {
            Size = (uint)Marshal.SizeOf<FlashInfo>(),
            Hwnd = handle,
            Flags = FlashAll | FlashUntilForeground,
            Count = uint.MaxValue,
            Timeout = 0,
        };
        FlashWindowEx(ref info);
    }

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool FlashWindowEx(ref FlashInfo info);

    [StructLayout(LayoutKind.Sequential)]
    private struct FlashInfo
    {
        public uint Size;
        public IntPtr Hwnd;
        public uint Flags;
        public uint Count;
        public uint Timeout;
    }
}

public sealed class StartupRegistration
{
    private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string ValueName = "AttentionMcp";

    public bool IsEnabled
    {
        get
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunKey);
            return key?.GetValue(ValueName) is string;
        }
    }

    public void SetEnabled(bool enabled)
    {
        using var key = Registry.CurrentUser.CreateSubKey(RunKey);
        if (enabled)
        {
            key.SetValue(ValueName, $"\"{Environment.ProcessPath}\"");
        }
        else
        {
            key.DeleteValue(ValueName, throwOnMissingValue: false);
        }
    }
}

/// <summary>Brings the requesting agent's window (the nearest ancestor process that owns one) to the front.</summary>
public sealed partial class AgentWindowActivator
{
    private const int SwRestore = 9;

    public bool CanActivate(AttentionRequest request) =>
        request.Origin is { Processes.Count: > 0 } || SessionLinks.IsAllowed(request.Origin?.SessionLink) || IsWebOnly(request);

    /// <summary>The agent runs elsewhere: Open goes to its web page (claude.ai) instead of a window on this PC.</summary>
    public bool IsWebOnly(AttentionRequest request) =>
        request.Origin is { Processes.Count: 0 } origin && !SessionLinks.IsAllowed(origin.SessionLink) && SessionLinks.IsAllowedWeb(origin.WebLink);

    /// <summary>
    /// Brings the agent's window forward, then opens the session's deep link when there is one, so the app
    /// switches to that exact session. Returns false when neither worked.
    /// </summary>
    public bool TryActivate(AttentionRequest request)
    {
        var activated = false;
        foreach (var origin in request.Origin?.Processes ?? [])
        {
            var handle = MainWindowOf(origin);
            if (handle != IntPtr.Zero)
            {
                Activate(handle);
                activated = true;
                break;
            }
        }

        if (IsWebOnly(request))
        {
            return OpenLink(request.Origin!.WebLink!);
        }

        return (SessionLinks.IsAllowed(request.Origin?.SessionLink) && OpenLink(request.Origin!.SessionLink!)) || activated;
    }

    private static bool OpenLink(string link)
    {
        try
        {
            using var process = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(link) { UseShellExecute = true });
            return true;
        }
        catch (System.ComponentModel.Win32Exception ex)
        {
            // Tolerable: no handler for the link (e.g. the Claude app was uninstalled); the window switch may still have happened.
            System.Diagnostics.Trace.TraceWarning($"Could not open {link}: {ex}");
            return false;
        }
    }

    private static IntPtr MainWindowOf(OriginProcess origin)
    {
        try
        {
            using var process = System.Diagnostics.Process.GetProcessById(origin.Id);
            if (origin.StartedAt is { } expected && ProcessAncestry.StartTimeOf(origin.Id) is { } actual && actual != expected)
            {
                return IntPtr.Zero; // The id was reused by an unrelated process.
            }

            return process.MainWindowHandle;
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException)
        {
            // Tolerable: the process has exited; try the next ancestor.
            System.Diagnostics.Trace.TraceInformation($"Origin process {origin.Id} is gone: {ex.Message}");
            return IntPtr.Zero;
        }
    }

    private static void Activate(IntPtr handle)
    {
        if (IsIconic(handle))
        {
            ShowWindow(handle, SwRestore);
        }

        if (SetForegroundWindow(handle))
        {
            return;
        }

        // Windows only lets the foreground process hand over focus (e.g. after a toast click it isn't us):
        // borrow the foreground thread's input state for the switch.
        var foregroundThread = GetWindowThreadProcessId(GetForegroundWindow(), IntPtr.Zero);
        var thisThread = GetCurrentThreadId();
        var attached = foregroundThread != thisThread && AttachThreadInput(thisThread, foregroundThread, true);
        try
        {
            BringWindowToTop(handle);
            SetForegroundWindow(handle);
        }
        finally
        {
            if (attached)
            {
                AttachThreadInput(thisThread, foregroundThread, false);
            }
        }
    }

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SetForegroundWindow(IntPtr handle);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool BringWindowToTop(IntPtr handle);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool IsIconic(IntPtr handle);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool ShowWindow(IntPtr handle, int command);

    [LibraryImport("user32.dll")]
    private static partial IntPtr GetForegroundWindow();

    [LibraryImport("user32.dll")]
    private static partial uint GetWindowThreadProcessId(IntPtr handle, IntPtr processId);

    [LibraryImport("kernel32.dll")]
    private static partial uint GetCurrentThreadId();

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool AttachThreadInput(uint attach, uint attachTo, [MarshalAs(UnmanagedType.Bool)] bool doAttach);
}

/// <summary>How long since the user last pressed a key or moved the mouse on this PC (GetLastInputInfo).</summary>
public sealed partial class UserIdleTime
{
    public TimeSpan Current()
    {
        var info = new LastInputInfo { Size = (uint)System.Runtime.InteropServices.Marshal.SizeOf<LastInputInfo>() };
        if (!GetLastInputInfo(ref info))
        {
            // Unknown: report idle, so presence is never claimed on a guess.
            return TimeSpan.MaxValue;
        }

        // Both are milliseconds since boot in 32 bits; unsigned subtraction survives the 49-day wrap.
        return TimeSpan.FromMilliseconds(unchecked((uint)Environment.TickCount - info.Time));
    }

    [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
    private struct LastInputInfo
    {
        public uint Size;
        public uint Time;
    }

    [System.Runtime.InteropServices.LibraryImport("user32.dll")]
    [return: System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.Bool)]
    private static partial bool GetLastInputInfo(ref LastInputInfo info);
}
