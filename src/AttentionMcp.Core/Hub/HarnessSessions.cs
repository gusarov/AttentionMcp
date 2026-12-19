using System.Text.Json.Nodes;

namespace AttentionMcp.Core.Hub;

/// <summary>The agent programs whose sessions can be woken, each by its own babysitter session.</summary>
public enum Harness
{
    Claude,
    Codex,
    Copilot,
}

/// <summary>
/// One session a babysitter can wake: who to read the hub as, the word that names it in a push request, and the alias of
/// the babysitter that wakes sessions of its kind on this PC.
/// </summary>
/// <param name="PushId">E.g. <c>local_…</c>, <c>codex_…</c>, <c>copilot_…</c>: a form the hub's redactor leaves alone (it hides a bare GUID).</param>
public sealed record WakeTarget(Harness Harness, string Session, AgentIdentity Identity, string PushId, string Alias);

/// <summary>
/// Gives each Codex and Copilot CLI session its own hub key, <c>codex/&lt;thread&gt;</c> or <c>copilot-cli/&lt;session&gt;</c>,
/// instead of one key per account: mail can then name one session, and a babysitter can wake exactly that one.
/// </summary>
public static class HarnessSessions
{
    public const string CodexApp = "codex";
    public const string CopilotCliApp = "copilot-cli";

    /// <summary>Set by Copilot CLI for the MCP servers it starts.</summary>
    public const string CopilotSessionVariable = "COPILOT_AGENT_SESSION_ID";

    /// <summary>The folder the Copilot CLI session works in.</summary>
    public const string CopilotFolderVariable = "COPILOT_SESSION_CWD";

    /// <summary>
    /// The identity of the Copilot CLI session that started this bridge, or null when it is another app or the session
    /// is not known: the caller then keeps the account's identity.
    /// </summary>
    public static AgentIdentity? CopilotSession(string accountAgentId, Func<string, string?> environment)
    {
        var (app, _) = Split(accountAgentId);
        return app == CopilotCliApp && Guid.TryParse(environment(CopilotSessionVariable), out var session)
            ? Session(accountAgentId, session, environment(CopilotFolderVariable))
            : null;
    }

    /// <summary>
    /// The identity of the Codex thread that made a tool call, read from the call's <c>_meta</c> (Codex sends
    /// <c>threadId</c> there, and nothing when it starts the server); null for another app or a call without it.
    /// </summary>
    public static AgentIdentity? CodexSession(string accountAgentId, JsonObject? meta)
    {
        var (app, _) = Split(accountAgentId);
        if (app != CodexApp || meta is null || !Guid.TryParse(Text(meta["threadId"]) ?? Text(meta["sessionId"]), out var thread))
        {
            return null;
        }

        var folder = (meta["x-codex-turn-metadata"] as JsonObject)?["workspaces"] is JsonObject { Count: > 0 } workspaces ? workspaces.First().Key : null;
        return Session(accountAgentId, thread, folder);
    }

    /// <summary>The session a mail address names on this PC, when a babysitter can wake it; null for any other address.</summary>
    public static WakeTarget? TargetOf(string to, string machine)
    {
        var slash = to.IndexOf('/');
        if (slash < 0 || !string.Equals(to[..slash], machine, StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        var id = to[(slash + 1)..];
        var label = HubTokenIssuer.Label(machine);
        if (SessionLinks.ForDesktopSession(id) is { } link)
        {
            return new(Harness.Claude, id, AgentIdentity.Create(link, null), id, "babysitter-" + label);
        }

        var (app, session) = Split(id);
        if (!Guid.TryParse(session, out var guid))
        {
            return null;
        }

        return app switch
        {
            CodexApp => new(Harness.Codex, guid.ToString(), AgentIdentity.Create(null, id), "codex_" + guid, "babysitter-codex-" + label),
            CopilotCliApp => new(Harness.Copilot, guid.ToString(), AgentIdentity.Create(null, id), "copilot_" + guid, "babysitter-copilot-" + label),
            _ => null,
        };
    }

    /// <summary>The Codex or Copilot session a push request names (<c>codex_…</c>, <c>copilot_…</c>), or null for anything else.</summary>
    public static WakeTarget? FromPushId(string? pushId, string machine)
    {
        var parts = (pushId ?? "").Trim().Split('_', 2);
        var app = parts[0] switch { "codex" => CodexApp, "copilot" => CopilotCliApp, _ => null };
        return app is not null && parts.Length == 2 && Guid.TryParse(parts[1], out var session) ? TargetOf($"{machine}/{app}/{session}", machine) : null;
    }

    private static AgentIdentity Session(string accountAgentId, Guid session, string? folder)
    {
        var (app, _) = Split(accountAgentId);
        var name = CopilotSettings.Title(accountAgentId);
        var folderName = string.IsNullOrWhiteSpace(folder) ? null : SessionTitles.FolderName(folder);
        return AgentIdentity.Create(null, $"{app}/{session}", folderName is null ? name : $"{name} · {folderName}");
    }

    private static (string App, string Tail) Split(string id)
    {
        var slash = id.IndexOf('/');
        return slash < 0 ? (id, "") : (id[..slash], id[(slash + 1)..]);
    }

    private static string? Text(JsonNode? node) => node is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;
}
