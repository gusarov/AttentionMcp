namespace AttentionMcp.Core;

/// <summary>
/// Keeps the Attention MCP guidance as a marked block in a Claude Code memory file (CLAUDE.md),
/// so it is always in context. Text outside the markers is never touched.
/// </summary>
public sealed class ClaudeCodeInstructions
{
    public const string BeginMarker = "<!-- attention-mcp:begin (managed by AttentionMcp.Server install-claude-code) -->";
    public const string EndMarker = "<!-- attention-mcp:end -->";

    /// <summary>A skill file without its YAML front matter: the part that goes into always-on instructions.</summary>
    public string BodyOf(string skill)
    {
        var text = skill.Replace("\r\n", "\n");
        if (!text.StartsWith("---\n", StringComparison.Ordinal))
        {
            return text.Trim();
        }

        var end = text.IndexOf("\n---\n", 4, StringComparison.Ordinal);
        return end < 0 ? text.Trim() : text[(end + 5)..].Trim();
    }

    public const string HubOnlyBegin = "<!-- hub-only -->";
    public const string HubOnlyEnd = "<!-- /hub-only -->";

    public const string WakeOnlyBegin = "<!-- wake-only -->";
    public const string WakeOnlyEnd = "<!-- /wake-only -->";
    public const string NoWakeBegin = "<!-- no-wake -->";
    public const string NoWakeEnd = "<!-- /no-wake -->";

    /// <summary>
    /// The guidance for one mode: hub-only sections (between <see cref="HubOnlyBegin"/> and <see cref="HubOnlyEnd"/>)
    /// are kept without their markers in hub mode and dropped in local mode; wake-only and no-wake sections likewise
    /// follow whether the mail wake hook is installed.
    /// </summary>
    public string ForMode(string body, bool hub, bool wake = false)
    {
        var text = body.Replace("\r\n", "\n");
        var result = new System.Text.StringBuilder();
        var inHubOnly = false;
        var inWakeOnly = false;
        var inNoWake = false;
        foreach (var line in text.Split('\n'))
        {
            switch (line.Trim())
            {
                case HubOnlyBegin:
                    inHubOnly = true;
                    continue;
                case HubOnlyEnd:
                    inHubOnly = false;
                    continue;
                case WakeOnlyBegin:
                    inWakeOnly = true;
                    continue;
                case WakeOnlyEnd:
                    inWakeOnly = false;
                    continue;
                case NoWakeBegin:
                    inNoWake = true;
                    continue;
                case NoWakeEnd:
                    inNoWake = false;
                    continue;
            }

            if ((!inHubOnly || hub) && (!inWakeOnly || wake) && (!inNoWake || !wake))
            {
                result.Append(line).Append('\n');
            }
        }

        return result.ToString().Trim();
    }

    /// <summary>The command the guidance names as <c>AttentionMcp.Server wait-mail</c>, made runnable from any directory.</summary>
    public const string WaitMailCommand = "AttentionMcp.Server wait-mail";

    /// <summary>
    /// Points the guidance's <see cref="WaitMailCommand"/> at this executable, so an agent can run it without searching for it.
    /// Forward slashes work in both Bash and PowerShell; a path with spaces is quoted for Bash, where background tasks run.
    /// </summary>
    public string WithExecutable(string body, string exe)
    {
        var path = exe.Replace('\\', '/');
        var command = path.Contains(' ', StringComparison.Ordinal) ? $"\"{path}\" wait-mail" : $"{path} wait-mail";
        return body.Replace(WaitMailCommand, command, StringComparison.Ordinal);
    }

    /// <summary>Returns the file text with the block added, or replaced if it is already there.</summary>
    public string Upsert(string existing, string instructions)
    {
        var block = $"{BeginMarker}\n{instructions.Trim()}\n{EndMarker}";
        if (Find(existing) is var (start, end))
        {
            return existing[..start] + block + existing[end..];
        }

        var text = existing.TrimEnd();
        return (text.Length == 0 ? "" : text + "\n\n") + block + "\n";
    }

    /// <summary>Returns the file text without the block, or null when there is no block.</summary>
    public string? Remove(string existing)
    {
        if (Find(existing) is not var (start, end))
        {
            return null;
        }

        var before = existing[..start].TrimEnd();
        var after = existing[end..].TrimStart('\r', '\n');
        var text = before.Length == 0 ? after : after.Length == 0 ? before + "\n" : before + "\n\n" + after;
        return text;
    }

    private static (int Start, int End)? Find(string text)
    {
        var start = text.IndexOf(BeginMarker, StringComparison.Ordinal);
        if (start < 0)
        {
            return null;
        }

        var end = text.IndexOf(EndMarker, start, StringComparison.Ordinal);
        return end < 0 ? null : (start, end + EndMarker.Length);
    }
}
