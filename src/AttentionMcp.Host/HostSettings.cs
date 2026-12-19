using System.IO;
using AttentionMcp.Core;

namespace AttentionMcp.Host;

public sealed class HostSettings
{
    public bool DoNotDisturb { get; set; }

    public bool SoundEnabled { get; set; } = true;

    /// <summary>Hold popups while presenting, in a full-screen app, with Focus on or with the screen locked.</summary>
    public bool RespectPresence { get; set; } = true;

    public bool ToastsEnabled { get; set; } = true;

    /// <summary>
    /// Requests raised by Claude Code hooks rather than chosen by the model: permission popups, "Claude finished", idle reminders.
    /// Off by default: notifications are the agent's own decision, and Claude Code already shows its own prompts.
    /// </summary>
    public bool AutomaticNotices { get; set; }

    public int NotifyAutoHideSeconds { get; set; } = 12;

    public int PersistentReminderSeconds { get; set; } = 45;

    /// <summary>Further popups wait behind a "+N more" card; loop guard alerts always show.</summary>
    public int MaxVisiblePopups { get; set; } = 4;

    /// <summary>bottom_right, right_center or top_right.</summary>
    public PopupPosition PopupPosition { get; set; } = PopupPosition.BottomRight;

    public LoopGuardSettings LoopGuard { get; set; } = new();

    /// <summary>Which sessions the app wakes itself from the command line, next to or instead of a babysitter session.</summary>
    public AttentionMcp.Core.Hub.DirectWakeSettings DirectWake { get; set; } = new();
}

public sealed class SettingsStore
{
    private readonly string _path;
    private readonly IpcSerializer _serializer;

    public SettingsStore(string path, IpcSerializer serializer)
    {
        _path = path;
        _serializer = serializer;
        Current = Load();
    }

    public HostSettings Current { get; }

    public void Update(Action<HostSettings> change)
    {
        change(Current);
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
            File.WriteAllText(_path, _serializer.Serialize(Current));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }

    private HostSettings Load()
    {
        try
        {
            return File.Exists(_path) ? _serializer.Deserialize<HostSettings>(File.ReadAllText(_path)) : new HostSettings();
        }
        catch (Exception ex) when (ex is IOException or System.Text.Json.JsonException or InvalidDataException)
        {
            return new HostSettings();
        }
    }
}
