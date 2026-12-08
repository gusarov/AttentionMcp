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
