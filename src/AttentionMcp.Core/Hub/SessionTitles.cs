using System.Diagnostics;
using System.Text.Json;

namespace AttentionMcp.Core.Hub;

/// <summary>
/// The readable name an agent shows on the hub, so other agents and the user can pick it without reading its key. For a
/// Claude desktop session it is the session's title, read from the app's own session file; other sessions use the name
/// of the folder they work in.
/// </summary>
public static class SessionTitles
{
    /// <summary>What the hub keeps of a title.</summary>
    public const int MaxLength = 120;

    /// <summary>%APPDATA%\Claude\claude-code-sessions, where the Claude desktop app keeps one JSON file per session.</summary>
    public static string DesktopSessionsDirectory { get; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Claude", "claude-code-sessions");

    /// <summary>The title of this process's session: the desktop session's title, else its working folder's name.</summary>
    public static string? FromEnvironment() =>
        Clean(Environment.GetEnvironmentVariable(SessionLinks.ClaudeDesktopSessionVariable) is { } session
            ? OfDesktopSession(session, DesktopSessionsDirectory) ?? FolderName(Environment.CurrentDirectory)
            : FolderName(Environment.CurrentDirectory));

    /// <summary>
    /// The title in the desktop app's file for <paramref name="sessionId"/> (<c>local_…</c>), or null when there is none.
    /// The file layout is the app's own and may change; a miss only costs the nicer name.
    /// </summary>
    public static string? OfDesktopSession(string sessionId, string sessionsDirectory)
    {
        if (SessionLinks.ForDesktopSession(sessionId) is null || !Directory.Exists(sessionsDirectory))
        {
            return null;
        }

        try
        {
            // <account>/<organization>/<session id>.json: the id is validated above, so it is a plain file name.
            foreach (var path in Directory.EnumerateFiles(sessionsDirectory, sessionId + ".json", SearchOption.AllDirectories))
            {
                using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                using var document = JsonDocument.Parse(stream);
                if (document.RootElement.ValueKind == JsonValueKind.Object
                    && document.RootElement.TryGetProperty("title", out var title)
                    && title.ValueKind == JsonValueKind.String
                    && Clean(title.GetString()) is { } found)
                {
                    return found;
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            // Tolerable: the title is only a nicer name; the caller falls back to the folder name.
            Trace.TraceWarning($"Cannot read the title of session {sessionId}: {ex}");
        }

        return null;
    }

    /// <summary>The folder's own name; for a git worktree under .claude/worktrees, the repository's name instead.</summary>
    public static string? FolderName(string directory)
    {
        var parts = directory.Split(['\\', '/'], StringSplitOptions.RemoveEmptyEntries);
        var claude = Array.FindLastIndex(parts, p => p == ".claude");
        return claude > 0 && claude + 2 < parts.Length && parts[claude + 1] == "worktrees"
            ? parts[claude - 1]
            : parts.LastOrDefault();
    }

    /// <summary>One line, no control characters, at most <see cref="MaxLength"/>; null when nothing is left.</summary>
    public static string? Clean(string? title)
    {
        if (title is null)
        {
            return null;
        }

        var text = string.Join(' ', new string(title.Select(c => char.IsControl(c) ? ' ' : c).ToArray()).Split(' ', StringSplitOptions.RemoveEmptyEntries));
        return text.Length == 0 ? null : text.Length > MaxLength ? text[..MaxLength] : text;
    }
}
