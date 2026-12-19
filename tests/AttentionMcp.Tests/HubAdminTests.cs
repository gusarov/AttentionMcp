using System.Net;
using AttentionMcp.Core;
using AttentionMcp.Core.Hub;

namespace AttentionMcp.Tests;

public sealed class HubAdminTests : IDisposable
{
    private static readonly DateTimeOffset Now = DateTimeOffset.Parse("2026-12-18T12:00:00Z");
    private readonly string _tokenPath = Path.Combine(Path.GetTempPath(), $"hub-admin-token-{Guid.NewGuid():N}");
    private readonly FakeHub _hub = new();
    private readonly HubAdminClient _client;

    public HubAdminTests()
    {
        File.WriteAllText(_tokenPath, "admin-tok");
        _client = new HubAdminClient(new HttpClient(_hub), new Uri("https://hub.test/"), new HubToken(_tokenPath), new IpcSerializer());
    }

    public void Dispose() => File.Delete(_tokenPath);

    private static HttpResponseMessage Json(string json) => new(HttpStatusCode.OK) { Content = new StringContent(json, System.Text.Encoding.UTF8, "application/json") };

    [Fact]
    public void StateOf_UsesTheHubsState_AndWorksItOutForAnOlderHub()
    {
        HubAdminAgent Agent(string key, int minutesAgo, bool? waiting = false, string? alias = null, string? state = null) =>
            new() { Key = key, Alias = alias, LastSeen = Now.AddMinutes(-minutesAgo), WaitingNow = waiting, State = state };
        var waiting = Agent("x/local_a", 500, waiting: true);
        var recent = Agent("x/local_b", 29);
        var silent = Agent("x/local_c", 31);
        var codex = Agent("x/codex/01a2873d-e3b9-7222-b925-c98dbe2728a6", 300);
        var elsewhere = Agent("cad614/local_d", 300);
        var sitter = Agent("x/local_s", 5, alias: "babysitter-x");
        var deadSitter = Agent("x/codex/01a28bd8-33b8-7a01-9a3d-720dfe717205", 90, alias: "babysitter-codex-x");
        HubAdminAgent[] all = [waiting, recent, silent, codex, elsewhere, sitter, deadSitter];

        Assert.Equal(HubAgentState.Listening, HubAdminView.StateOf(waiting, all, Now));
        Assert.Equal(HubAgentState.Recent, HubAdminView.StateOf(recent, all, Now));
        // Silent, but this PC's Claude babysitter is awake.
        Assert.Equal(HubAgentState.Wakeable, HubAdminView.StateOf(silent, all, Now));
        // The Codex babysitter is itself silent, and another PC has none.
        Assert.Equal(HubAgentState.Gone, HubAdminView.StateOf(codex, all, Now));
        Assert.Equal(HubAgentState.Gone, HubAdminView.StateOf(elsewhere, all, Now));
        Assert.Equal(HubAgentState.Gone, HubAdminView.StateOf(silent, [silent], Now));
        // The hub's own word wins.
        Assert.Equal("listening", HubAdminView.StateOf(Agent("x/local_e", 900, state: "listening"), all, Now));
    }

    [Fact]
    public async Task Overview_IsReadWithTheAdminToken_AndMissingPartsAreEmpty()
    {
        _hub.Reply = _ => Json("""
            {
              "traffic": [{"from":"x/tima","to":"quotaly-devops","count":7,"unread":2}],
              "unread": [{"key":"x/claude-code","alias":"quotaly-devops","count":2,"oldestAt":"2026-12-18T11:00:00Z"}],
              "agents": [{"key":"x/tima","alias":"tima","machine":"x","client":"tima","version":"1.0.46+93f2490","lastSeen":"2026-12-18T11:59:00Z","waitingNow":true}],
              "streams": [{"label":"notifier-x","machine":"X","version":"1.0.46+93f2490","connectedAt":"2026-12-18T09:00:00Z","presence":null}],
              "tokens": [{"label":"admin-x","lastUsedAt":null,"admin":true}],
              "limits": {"settings":{"enabled":true,"notifyPerMinute":5,"mailPerMinute":10,"mailPerHour":100},"usage":[{"key":"agent-x · link","scope":"guard","notifyLastMinute":4},{"key":"x/tima","scope":"mail","mailLastMinute":10,"mailLastHour":12}]},
              "items": {"pending":3,"closed":40,"byKind":{"ask":5,"notify":38}},
              "server": {"version":"Release-700","startedAt":"2026-12-17T13:13:00Z","mongoOk":true}
            }
            """);

        var overview = await _client.OverviewAsync(24, CancellationToken.None);

        var sent = Assert.Single(_hub.Requests);
        Assert.Equal("GET https://hub.test/api/attention/admin/overview?hours=24", $"{sent.Method} {sent.Url}");
        Assert.Equal("Bearer admin-tok", sent.Authorization);
        Assert.Equal(new HubTraffic("x/tima", "quotaly-devops", 7, 2), Assert.Single(overview.Traffic));
        Assert.True(Assert.Single(overview.Agents).WaitingNow);
        Assert.Null(Assert.Single(overview.Streams).Presence);
        Assert.Equal("1.0.46+93f2490", overview.Agents[0].Version);
        Assert.Equal("1.0.46+93f2490", overview.Streams[0].Version);
        Assert.Equal(38, overview.Items.ByKind["notify"]);
        Assert.True(Assert.Single(overview.Tokens).Admin);
        Assert.Equal(5, overview.Limits.Settings.NotifyPerMinute);
        Assert.Equal(["guard", "mail"], overview.Limits.Usage.Select(u => u.Scope));
        Assert.Empty(overview.Loops);
    }

    [Fact]
    public async Task Messages_SendOnlyTheFiltersThatAreSet()
    {
        _hub.Reply = _ => Json("""[{"id":"m2","from":"x/a","to":"tima","text":"hi","createdAt":"2026-12-18T11:00:00Z","readAt":null,"ownerNotifiedAt":"2026-12-18T11:30:00Z"}]""");

        var messages = await _client.MessagesAsync(new HubMessageQuery { To = " tima ", Text = "a b", UnreadOnly = true, Before = "m9", From = "  " }, CancellationToken.None);

        Assert.Equal("https://hub.test/api/attention/admin/messages?limit=200&to=tima&q=a b&before=m9&unread=true", Assert.Single(_hub.Requests).Url); // Uri.ToString shows the escaped space unescaped
        Assert.NotNull(Assert.Single(messages).OwnerNotifiedAt);
    }

    [Fact]
    public async Task Actions_GoToTheirEndpoints()
    {
        _hub.Reply = r => r.Method == "POST" && r.Url.EndsWith("/messages", StringComparison.Ordinal)
            ? Json("""{"id":"m1","from":"owner","to":"tima","text":"hello","createdAt":"2026-12-18T12:00:00Z"}""")
            : r.Url.EndsWith("/unread", StringComparison.Ordinal)
                ? new HttpResponseMessage(HttpStatusCode.Conflict) { Content = new StringContent("{}") } // already unread: as good as done
                : Json("{}");

        var sent = await _client.SendAsync("tima", "hello", "m0", CancellationToken.None);
        await _client.MarkAsync("m1", read: true, CancellationToken.None);
        await _client.MarkAsync("m1", read: false, CancellationToken.None);
        await _client.ReleaseAsync("agent-x · claude://code", CancellationToken.None);
        await _client.RemoveAliasAsync("x/tima", CancellationToken.None);

        Assert.Equal("owner", sent.From);
        Assert.Equal("""{"to":"tima","text":"hello","replyTo":"m0"}""", _hub.Requests[0].Body);
        Assert.Equal(
            [
                "POST https://hub.test/api/attention/admin/messages",
                "POST https://hub.test/api/attention/admin/messages/m1/read",
                "POST https://hub.test/api/attention/admin/messages/m1/unread",
                "POST https://hub.test/api/attention/admin/agents/release",
                "DELETE https://hub.test/api/attention/admin/agents/alias?key=x%2Ftima",
            ],
            _hub.Requests.Select(q => $"{q.Method} {q.Url}"));
        Assert.Equal("agent-x · claude://code", System.Text.Json.Nodes.JsonNode.Parse(_hub.Requests[3].Body!)!["key"]!.GetValue<string>());
    }

    [Theory]
    [InlineData(HttpStatusCode.NotFound, "no admin API yet")]
    [InlineData(HttpStatusCode.Forbidden, "isn't an admin token")]
    [InlineData(HttpStatusCode.Unauthorized, "doesn't know this PC's admin token")]
    [InlineData(HttpStatusCode.InternalServerError, "boom")]
    public async Task AFailure_SaysWhatIsWrong(HttpStatusCode status, string expected)
    {
        _hub.Reply = _ => new HttpResponseMessage(status) { Content = new StringContent("boom") };

        var ex = await Assert.ThrowsAsync<HubException>(() => _client.OverviewAsync(24, CancellationToken.None));

        Assert.Equal(status, ex.Status);
        Assert.Contains(expected, ex.Message);
    }

    [Fact]
    public void LimitRows_ShowHowFullEachLimitIs_HeldAndFullestFirst()
    {
        var limits = new HubLimits
        {
            Settings = new HubLimitSettings { NotifyPerMinute = 5, NotifyPerHour = 30, MaxPendingAsks = 2, MailPerMinute = 10 },
            Usage =
            [
                new HubLimitUsage { Key = "x/quiet", NotifyLastMinute = 1 },
                new HubLimitUsage { Key = "x/busy", NotifyLastMinute = 5, PendingAsks = 1, AttractLast10Min = 3 },
                new HubLimitUsage { Key = "x/held", HeldUntil = Now.AddMinutes(5) },
                new HubLimitUsage { Key = "x/mailer", Scope = "mail", MailLastMinute = 9, MailLastHour = 40, NotifyLastMinute = 99 },
            ],
        };

        var rows = HubAdminView.LimitRows(limits);

        Assert.Equal(["x/held", "x/busy", "x/mailer", "x/quiet"], rows.Select(r => r.Key));
        var busy = rows[1];
        Assert.True(busy.NotifyMinute.Full);
        Assert.Equal("5 / 5", busy.NotifyMinute.Text);
        Assert.Equal(0.5, busy.PendingAsks.Fraction);
        Assert.Equal("", busy.MailMinute.Text);

        // The hub reported no attract limit: the count shows, but it is never "full".
        Assert.Equal("3", busy.Attract.Text);
        Assert.False(busy.Attract.Full);
        Assert.Equal(0, busy.Attract.Fraction);

        // A mail row has only mail limits; no hourly limit was reported, so that one shows the count alone.
        var mailer = rows[2];
        Assert.Equal("9 / 10", mailer.MailMinute.Text);
        Assert.Equal("40", mailer.MailHour.Text);
        Assert.Equal("", mailer.NotifyMinute.Text);
        Assert.Equal(0.9, mailer.Fullest);
    }

    [Fact]
    public void Warnings_NameWhatNeedsTheOwner_AndAreEmptyWhenAllIsWell()
    {
        var overview = new HubAdminOverview
        {
            Server = new HubServerInfo { MongoOk = false },
            Loops = [new HubLoop("x/a", "x/b", 24)],
            Limits = new HubLimits
            {
                Settings = new HubLimitSettings { NotifyPerMinute = 5 },
                Usage =
                [
                    new HubLimitUsage { Key = "x/near", NotifyLastMinute = 4 },
                    new HubLimitUsage { Key = "x/held", HeldUntil = Now.AddMinutes(5) },
                    new HubLimitUsage { Key = "x/released", HeldUntil = Now.AddMinutes(-5) },
                    new HubLimitUsage { Key = "x/fine", NotifyLastMinute = 3 },
                ],
            },
            Unread =
            [
                new HubUnread("x/claude-code", "quotaly-devops", 2, Now.AddMinutes(-45)),
                new HubUnread("x/fresh", null, 1, Now.AddMinutes(-5)),
            ],
        };

        var warnings = HubAdminView.Warnings(overview, Now);

        Assert.Equal(5, warnings.Count);
        Assert.Contains("database", warnings[0]);
        Assert.Contains("x/a and x/b exchanged 24", warnings[1]);
        Assert.Contains(warnings, w => w.StartsWith("x/held is held", StringComparison.Ordinal));
        Assert.Contains(warnings, w => w.StartsWith("x/near is at 80", StringComparison.Ordinal));
        Assert.Contains(warnings, w => w.StartsWith("quotaly-devops has 2 unread, the oldest from 45 min ago", StringComparison.Ordinal));
        Assert.DoesNotContain(warnings, w => w.Contains("x/fine") || w.Contains("x/released") || w.Contains("x/fresh"));
        Assert.Empty(HubAdminView.Warnings(new HubAdminOverview(), Now));
    }

    [Fact]
    public void UnreadMail_IsCountedForItsAgent_OrShownAsHavingNoReceiver()
    {
        var tima = new HubAdminAgent { Key = "x/tima", Alias = "tima" };
        var idle = new HubAdminAgent { Key = "x/idle" };
        var overview = new HubAdminOverview
        {
            Agents = [tima, idle],
            Unread =
            [
                new HubUnread("x/tima", null, 1, Now.AddMinutes(-5)),
                new HubUnread("Tima", null, 2, Now.AddMinutes(-50)),
                new HubUnread("x/gone-session", null, 5, Now.AddHours(-20)),
                new HubUnread("quotaly-devops", null, 2, Now.AddDays(-6)),
            ],
        };

        // Mail to the agent's key and to its alias is the same inbox.
        Assert.Equal(new HubUnread("x/tima", "tima", 3, Now.AddMinutes(-50)), HubAdminView.UnreadFor(overview, tima));
        Assert.Null(HubAdminView.UnreadFor(overview, idle));

        // A name nobody holds and an agent the hub no longer lists: oldest first.
        Assert.Equal(["quotaly-devops", "x/gone-session"], HubAdminView.UnreadWithoutReceiver(overview).Select(u => u.Key));
    }

    [Theory]
    [InlineData(-20, "just now")]
    [InlineData(-300, "5 min ago")]
    [InlineData(-3 * 3600, "3 h ago")]
    public void Ago_IsShortAndReadable(int seconds, string expected) =>
        Assert.Equal(expected, HubAdminView.Ago(Now.AddSeconds(seconds), Now));

    [Fact]
    public void TheAdminToken_IsItsOwnFile_WithAnAdminLabel()
    {
        var dir = Path.Combine(Path.GetTempPath(), $"pat-{Guid.NewGuid():N}");
        try
        {
            var config = new HubConfig(new Uri("https://hub.test/"), dir);

            var issued = new HubTokenIssuer().EnsureAdmin(config, "WORK-PC");

            Assert.Equal("admin-work-pc", issued.Label);
            Assert.True(issued.Created);
            Assert.Equal(Path.Combine(dir, "hub.test@attention-admin"), issued.Path);
            Assert.Equal(HubTokenIssuer.Sha256Hex(config.AdminToken.Read()), issued.Sha256);
            Assert.False(File.Exists(config.AgentToken.Path));
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }
}
