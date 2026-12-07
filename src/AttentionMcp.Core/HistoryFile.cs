namespace AttentionMcp.Core;

/// <summary>Persists request history as JSON so the tray history survives host restarts.</summary>
public sealed class HistoryFile
{
    private readonly string _path;
    private readonly IpcSerializer _serializer;
    private readonly Lock _gate = new();

    public HistoryFile(string path, IpcSerializer serializer)
    {
        _path = path;
        _serializer = serializer;
    }

    public IReadOnlyList<AttentionRecord> Load()
    {
        try
        {
            return File.Exists(_path)
                ? _serializer.Deserialize<List<AttentionRecord>>(File.ReadAllText(_path))
                : [];
        }
        catch (Exception ex) when (ex is IOException or System.Text.Json.JsonException or InvalidDataException)
        {
            return [];
        }
    }

    public void Save(IReadOnlyList<AttentionRecord> records)
    {
        lock (_gate)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
            var temp = _path + ".tmp";
            File.WriteAllText(temp, _serializer.Serialize(records));
            File.Move(temp, _path, overwrite: true);
        }
    }
}
