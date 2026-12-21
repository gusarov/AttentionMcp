namespace AttentionMcp.Core;

/// <summary>
/// A file that says the user stopped the desktop app on purpose (tray Exit, <c>stop-host</c>). While it is there, a mail
/// waiter that finds the app gone leaves it alone; without it, the app died or was killed, and the waiter starts it again.
/// The app removes the file when it starts.
/// </summary>
public sealed class HostStopMarker
{
    private readonly string _path;

    public HostStopMarker(string path)
    {
        _path = path;
    }

    public static HostStopMarker ForCurrentUser() => new(Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "AttentionMcp", "stopped-on-purpose"));

    public bool IsSet => File.Exists(_path);

    /// <param name="how">What stopped the app, for whoever reads the file.</param>
    public void Set(string how)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
        File.WriteAllText(_path, $"{DateTimeOffset.Now:O} {how}");
    }

    public void Clear() => File.Delete(_path);
}
