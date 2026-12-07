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
