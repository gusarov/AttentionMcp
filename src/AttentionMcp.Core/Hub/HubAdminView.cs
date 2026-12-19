using System.Globalization;

namespace AttentionMcp.Core.Hub;

/// <summary>One limit for one sender: how much is used, and how full that is.</summary>
/// <param name="Applies">False for a limit that doesn't apply to this row (mail limits on a notification row, say).</param>
public sealed record HubLimitCell(int Used, int Limit, bool Applies = true)
{
    public static HubLimitCell None { get; } = new(0, 0, Applies: false);

    /// <summary>0 to 1; 0 when the hub reported no limit.</summary>
    public double Fraction => Limit <= 0 ? 0 : Math.Min(1, (double)Used / Limit);

    public bool Full => Limit > 0 && Used >= Limit;

    public string Text => !Applies ? "" : Limit <= 0 ? Used.ToString(CultureInfo.InvariantCulture) : $"{Used} / {Limit}";
}

public sealed record HubLimitRow(
    string Key,
    string Scope,
    HubLimitCell NotifyMinute,
    HubLimitCell NotifyHour,
    HubLimitCell PendingAsks,
    HubLimitCell Asks,
    HubLimitCell Attract,
    HubLimitCell MailMinute,
    HubLimitCell MailHour,
    DateTimeOffset? HeldUntil)
{
    /// <summary>The fullest of this row's limits, for sorting.</summary>
    public double Fullest => new[] { NotifyMinute, NotifyHour, PendingAsks, Asks, Attract, MailMinute, MailHour }.Max(c => c.Fraction);
}

/// <summary>What the admin window derives from an overview: limit fill, warnings and readable times.</summary>
public static class HubAdminView
{
    /// <summary>From this share of a limit up, an agent is called out as close to it.</summary>
    public const double NearLimit = 0.8;

    /// <summary>Unread mail older than this is called out.</summary>
    public static readonly TimeSpan StaleUnread = TimeSpan.FromMinutes(30);

    /// <summary>One row per sender and scope; held first, then fullest first.</summary>
    public static IReadOnlyList<HubLimitRow> LimitRows(HubLimits limits)
    {
        var s = limits.Settings;
        var none = HubLimitCell.None;
        return limits.Usage
            .Select(u => string.Equals(u.Scope, HubLimitUsage.MailScope, StringComparison.OrdinalIgnoreCase)
                ? new HubLimitRow(u.Key, "mail", none, none, none, none, none, new(u.MailLastMinute, s.MailPerMinute), new(u.MailLastHour, s.MailPerHour), u.HeldUntil)
                : new HubLimitRow(
                    u.Key,
                    "notify / ask",
                    new(u.NotifyLastMinute, s.NotifyPerMinute),
                    new(u.NotifyLastHour, s.NotifyPerHour),
                    new(u.PendingAsks, s.MaxPendingAsks),
                    new(u.AsksLast10Min, s.AsksPerTenMinutes),
                    new(u.AttractLast10Min, s.AttractPerTenMinutes),
                    none,
                    none,
                    u.HeldUntil))
            .OrderByDescending(r => r.HeldUntil is not null)
            .ThenByDescending(r => r.Fullest)
            .ThenBy(r => r.Key, StringComparer.Ordinal)
            .ToList();
    }

    /// <summary>The agent's unread mail: sent to its key or to its alias. Null when it has none.</summary>
    public static HubUnread? UnreadFor(HubAdminOverview overview, HubAdminAgent agent)
    {
        var mine = overview.Unread.Where(u => Same(u.Key, agent.Key) || (agent.Alias is { Length: > 0 } alias && Same(u.Key, alias))).ToList();
        return mine.Count == 0 ? null : new HubUnread(agent.Key, agent.Alias, mine.Sum(u => u.Count), mine.Min(u => u.OldestAt), agent.Title);
    }

    /// <summary>
    /// Unread mail nobody is there to read: its address is no listed agent's key or alias (a name nobody holds now, or
    /// an agent the hub no longer lists). Oldest first.
    /// </summary>
    public static IReadOnlyList<HubUnread> UnreadWithoutReceiver(HubAdminOverview overview) =>
        overview.Unread
            .Where(u => !overview.Agents.Any(a => Same(u.Key, a.Key) || (a.Alias is { Length: > 0 } alias && Same(u.Key, alias))))
            .OrderBy(u => u.OldestAt)
            .ToList();

    private static bool Same(string a, string b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

    /// <summary>What needs the owner's eye, most serious first; empty when all is well.</summary>
    public static IReadOnlyList<string> Warnings(HubAdminOverview overview, DateTimeOffset now)
    {
        var warnings = new List<string>();
        if (overview.Server.MongoOk == false)
        {
            warnings.Add("The hub can't reach its database.");
        }

        foreach (var loop in overview.Loops.OrderByDescending(l => l.MessagesLast10Min))
        {
            warnings.Add($"Possible loop: {loop.A} and {loop.B} exchanged {loop.MessagesLast10Min} messages in 10 minutes.");
        }

        foreach (var row in LimitRows(overview.Limits))
        {
            if (row.HeldUntil is { } until && until > now)
            {
                warnings.Add($"{row.Key} is held by the loop guard until {until.ToLocalTime():HH:mm}.");
            }
            else if (row.Fullest >= NearLimit)
            {
                warnings.Add($"{row.Key} is at {row.Fullest:P0} of a limit.");
            }
        }

        foreach (var unread in overview.Unread.Where(u => u.OldestAt is { } at && now - at >= StaleUnread).OrderBy(u => u.OldestAt))
        {
            warnings.Add($"{unread.Alias ?? unread.Title ?? unread.Key} has {unread.Count} unread, the oldest from {Ago(unread.OldestAt, now)}.");
        }

        return warnings;
    }

    /// <summary>The agent's state: the hub's when it sends one, else worked out here from what an older hub does send.</summary>
    public static string StateOf(HubAdminAgent agent, IReadOnlyList<HubAdminAgent> all, DateTimeOffset now)
    {
        if (!string.IsNullOrWhiteSpace(agent.State))
        {
            return agent.State;
        }

        if (Awake(agent, now) is { } awake)
        {
            return awake;
        }

        var slash = agent.Key.IndexOf('/');
        var sitter = slash > 0 ? HarnessSessions.TargetOf(agent.Key, agent.Key[..slash])?.Alias : null;
        return sitter is not null && all.Any(a => string.Equals(a.Alias, sitter, StringComparison.OrdinalIgnoreCase) && a.Key != agent.Key && Awake(a, now) is not null)
            ? HubAgentState.Wakeable
            : HubAgentState.Gone;
    }

    private static string? Awake(HubAdminAgent agent, DateTimeOffset now) =>
        agent.WaitingNow == true ? HubAgentState.Listening
        : agent.LastSeen is { } seen && now - seen < HubAgentState.RecentFor ? HubAgentState.Recent
        : null;

    /// <summary>"just now", "5 min ago", "3 h ago", then the local date and time; "—" for no time.</summary>
    public static string Ago(DateTimeOffset? at, DateTimeOffset now)
    {
        if (at is not { } time)
        {
            return "—";
        }

        var age = now - time;
        return age switch
        {
            _ when age < TimeSpan.FromMinutes(1) => "just now",
            _ when age < TimeSpan.FromHours(1) => $"{(int)age.TotalMinutes} min ago",
            _ when age < TimeSpan.FromHours(24) => $"{(int)age.TotalHours} h ago",
            _ => time.ToLocalTime().ToString("MMM d HH:mm", CultureInfo.InvariantCulture),
        };
    }
}
