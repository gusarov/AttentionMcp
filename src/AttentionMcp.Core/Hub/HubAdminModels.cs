namespace AttentionMcp.Core.Hub;

/// <summary>GET api/attention/admin/overview: what the hub's owner sees at a glance. Lists are empty when the hub sends none.</summary>
public sealed record HubAdminOverview
{
    public IReadOnlyList<HubTraffic> Traffic { get; init; } = [];

    public IReadOnlyList<HubUnread> Unread { get; init; } = [];

    public IReadOnlyList<HubAdminAgent> Agents { get; init; } = [];

    public IReadOnlyList<HubStream> Streams { get; init; } = [];

    public IReadOnlyList<HubTokenUse> Tokens { get; init; } = [];

    public HubLimits Limits { get; init; } = new();

    public HubItemCounts Items { get; init; } = new();

    public HubServerInfo Server { get; init; } = new();

    /// <summary>Pairs of agents that message each other fast enough to look like a loop.</summary>
    public IReadOnlyList<HubLoop> Loops { get; init; } = [];
}

/// <summary>Messages from one agent to one address within the overview's window.</summary>
public sealed record HubTraffic(string From, string To, int Count, int Unread);

public sealed record HubUnread(string Key, string? Alias, int Count, DateTimeOffset? OldestAt, string? Title = null);

public sealed record HubAdminAgent
{
    public string Key { get; init; } = "";

    public string? Alias { get; init; }

    /// <summary>The readable name the agent sent (a session's title, a folder name, "Copilot CLI (account)"); not unique.</summary>
    public string? Title { get; init; }

    /// <summary>The AttentionMcp build the agent last called with ("1.0.46+93f2490"); null for an older build or another client.</summary>
    public string? Version { get; init; }

    public string? Machine { get; init; }

    public string? Client { get; init; }

    public DateTimeOffset? LastSeen { get; init; }

    /// <summary>Whether the agent is waiting for mail right now; null when the hub doesn't know.</summary>
    public bool? WaitingNow { get; init; }

    /// <summary>The hub's own word for how reachable the agent is (see <see cref="HubAgentState"/>); null from an older hub.</summary>
    public string? State { get; init; }
}

/// <summary>How reachable an agent is, most reachable first.</summary>
public static class HubAgentState
{
    /// <summary>Waiting for mail now: mail reaches it in seconds.</summary>
    public const string Listening = "listening";

    /// <summary>Not waiting, but it called the hub in the last <see cref="RecentFor"/>.</summary>
    public const string Recent = "recent";

    /// <summary>Silent, but a babysitter session of its kind on its PC can wake it.</summary>
    public const string Wakeable = "wakeable";

    /// <summary>Silent, and nothing can wake it.</summary>
    public const string Gone = "gone";

    public static readonly TimeSpan RecentFor = TimeSpan.FromMinutes(30);
}

/// <summary>One live stream subscriber: a desktop notifier or a bot.</summary>
public sealed record HubStream
{
    public string Label { get; init; } = "";

    public string? Machine { get; init; }

    /// <summary>The AttentionMcp build the subscriber connected with; null when it sent none.</summary>
    public string? Version { get; init; }

    public DateTimeOffset? ConnectedAt { get; init; }

    public HubStreamPresence? Presence { get; init; }
}

public sealed record HubStreamPresence(string? State, DateTimeOffset? At);

/// <summary>A token by its label only; the hub never sends hashes.</summary>
public sealed record HubTokenUse(string Label, DateTimeOffset? LastUsedAt, bool Admin = false);

public sealed record HubLimits
{
    public HubLimitSettings Settings { get; init; } = new();

    public IReadOnlyList<HubLimitUsage> Usage { get; init; } = [];
}

/// <summary>The hub's limits; 0 means the hub didn't report that limit. Notifications and questions are limited per session, mail per agent.</summary>
public sealed record HubLimitSettings
{
    /// <summary>Whether the loop guard enforces the notification and question limits.</summary>
    public bool Enabled { get; init; } = true;

    public int NotifyPerMinute { get; init; }

    public int NotifyPerHour { get; init; }

    public int MaxPendingAsks { get; init; }

    public int AsksPerTenMinutes { get; init; }

    public int AttractPerTenMinutes { get; init; }

    public int MailPerMinute { get; init; }

    public int MailPerHour { get; init; }
}

/// <summary>
/// How much of its limits one sender has used. The hub counts two things apart: scope "guard" rows are notifications
/// and questions, keyed by the loop guard's own key (token label and session link); scope "mail" rows are agent mail,
/// keyed by the agent key.
/// </summary>
public sealed record HubLimitUsage
{
    public const string GuardScope = "guard";
    public const string MailScope = "mail";

    public string Key { get; init; } = "";

    public string Scope { get; init; } = GuardScope;

    public int NotifyLastMinute { get; init; }

    public int NotifyLastHour { get; init; }

    public int PendingAsks { get; init; }

    public int AsksLast10Min { get; init; }

    public int AttractLast10Min { get; init; }

    public int MailLastMinute { get; init; }

    public int MailLastHour { get; init; }

    /// <summary>Set while the loop guard holds this sender's calls.</summary>
    public DateTimeOffset? HeldUntil { get; init; }
}

public sealed record HubItemCounts
{
    public int Pending { get; init; }

    public int Closed { get; init; }

    public IReadOnlyDictionary<string, int> ByKind { get; init; } = new Dictionary<string, int>();
}

public sealed record HubServerInfo
{
    public string? Version { get; init; }

    /// <summary>Traffic, token use and limit usage are counted in memory since this moment.</summary>
    public DateTimeOffset? StartedAt { get; init; }

    public bool? MongoOk { get; init; }
}

public sealed record HubLoop(string A, string B, int MessagesLast10Min);

/// <summary>A message as the admin sees it: with who read it and whether the owner was reminded.</summary>
public sealed record HubAdminMessage
{
    public string Id { get; init; } = "";

    public string From { get; init; } = "";

    public string? FromName { get; init; }

    /// <summary>The sender's readable name, when it sent one.</summary>
    public string? FromTitle { get; init; }

    public string To { get; init; } = "";

    public string Text { get; init; } = "";

    public string? ReplyTo { get; init; }

    public DateTimeOffset CreatedAt { get; init; }

    public DateTimeOffset? ReadAt { get; init; }

    public string? ReadBy { get; init; }

    public DateTimeOffset? OwnerNotifiedAt { get; init; }
}

/// <summary>Filters for the message list; null means any.</summary>
public sealed record HubMessageQuery
{
    public string? From { get; init; }

    public string? To { get; init; }

    public DateTimeOffset? Since { get; init; }

    public bool UnreadOnly { get; init; }

    /// <summary>Case-insensitive text search.</summary>
    public string? Text { get; init; }

    public int Limit { get; init; } = 200;

    /// <summary>Page back: only messages older than this id.</summary>
    public string? Before { get; init; }
}
