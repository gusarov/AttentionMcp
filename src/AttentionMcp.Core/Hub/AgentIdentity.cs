using System.Text.RegularExpressions;

namespace AttentionMcp.Core.Hub;

/// <summary>
/// Who this process is to the hub, which keys agent mail and aliases by it. A desktop session link wins; without one, a
/// Claude Code session id (background and terminal sessions), so no two sessions share the hub's machine/client key.
/// </summary>
/// <param name="Title">A readable name for lists (<see cref="SessionTitles"/>); never part of the key.</param>
public sealed partial record AgentIdentity(string? Link, string? Id, string? Title = null)
{
    public const string LinkHeader = "X-Attention-Agent-Link";
    public const string IdHeader = "X-Attention-Agent-Id";

    /// <summary>The title as UTF-8, percent-encoded: a header can't carry non-ASCII text as it is.</summary>
    public const string TitleHeader = "X-Attention-Agent-Title";

    /// <summary>The kind of agent, e.g. claude-code, codex, copilot-cli: the hub lists it, so nobody has to read it out of a key.</summary>
    public const string ClientHeader = "X-Attention-Agent-Client";

    /// <summary>What a desktop session link stands for: only Claude Code has them.</summary>
    public const string ClaudeCodeClient = "claude-code";

    /// <summary>Set by Claude Code for every session, including <c>claude --bg</c> and terminal ones.</summary>
    public const string ClaudeCodeSessionVariable = "CLAUDE_CODE_SESSION_ID";

    public static AgentIdentity None { get; } = new(null, null);

    /// <summary>The identity of the Claude Code session in this process's environment.</summary>
    public static AgentIdentity FromEnvironment() =>
        Create(SessionLinks.FromEnvironment(), Environment.GetEnvironmentVariable(ClaudeCodeSessionVariable) is { } session ? "claude-code/" + session : null, SessionTitles.FromEnvironment());

    /// <summary>Keeps only values the hub accepts: an allowed session link, else an id it would key as machine/id.</summary>
    public static AgentIdentity Create(string? link, string? id, string? title = null) =>
        SessionLinks.IsAllowed(link) ? new(link, null, SessionTitles.Clean(title))
        : id is not null && AgentId().IsMatch(id) ? new(null, id, SessionTitles.Clean(title))
        : None;

    /// <summary>The kind of agent: Claude Code for a session link, else the first part of the id (codex/gusarov is codex).</summary>
    public string? Client => Link is not null ? ClaudeCodeClient : Id?.Split('/')[0];

    /// <summary>The headers to send; the hub answers 400 to an invalid id, so only validated values get here.</summary>
    public IEnumerable<KeyValuePair<string, string>> Headers()
    {
        if (Link is not null)
        {
            yield return new(LinkHeader, Link);
        }
        else if (Id is not null)
        {
            yield return new(IdHeader, Id);
        }

        if (Client is not null)
        {
            yield return new(ClientHeader, Client);
        }

        if (Title is not null)
        {
            yield return new(TitleHeader, Uri.EscapeDataString(Title));
        }
    }

    // The hub's pattern, ending in \z: a .NET $ would also match before a trailing newline.
    [GeneratedRegex(@"^[A-Za-z0-9-]{1,64}(/[A-Za-z0-9-]{1,64})?\z")]
    private static partial Regex AgentId();
}
