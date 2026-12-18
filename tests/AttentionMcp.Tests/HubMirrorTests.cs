using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using AttentionMcp.Core;
using AttentionMcp.Core.Hub;
using Microsoft.Extensions.Time.Testing;

namespace AttentionMcp.Tests;

public sealed class HubMirrorTests : IDisposable
{
    private const string Machine = "WORK-PC";
    private readonly FakeTimeProvider _time = new(DateTimeOffset.Parse("2026-12-10T12:00:00Z"));
    private readonly string _tokenPath = Path.Combine(Path.GetTempPath(), $"hub-token-{Guid.NewGuid():N}");
    private readonly FakeHub _hub = new();
    private readonly AttentionRequestStore _store;
    private readonly HubMirror _mirror;
    private readonly IpcSerializer _serializer = new();

    public HubMirrorTests()
    {
        File.WriteAllText(_tokenPath, "tok");
        _store = new AttentionRequestStore(_time);
        _mirror = new HubMirror(_store, new HubClient(new HttpClient(_hub), new Uri("https://hub.test/"), new HubToken(_tokenPath), _serializer), Machine);
    }

    public void Dispose()
    {
        _mirror.Dispose();
        _store.Dispose();
        File.Delete(_tokenPath);
    }

    [Fact]
    public void Snapshot_AddsPendingItems_WithTheHubsTimes_AndNoLocalTimeout()
    {
        _mirror.Apply(Snapshot(Ask("a1") with { TimeoutSeconds = 60, CreatedAt = _time.GetUtcNow().AddSeconds(-30) }));

        var record = _store.Get("a1")!;
        Assert.True(record.Request.Remote);
        Assert.Equal(_time.GetUtcNow().AddSeconds(-30), record.Request.CreatedAt);

        _time.Advance(TimeSpan.FromMinutes(5));
        Assert.Equal(AttentionStatus.Pending, _store.Get("a1")!.Response.Status);
    }

    [Fact]
    public async Task PopupAnswer_GoesToTheHubByIndex_AndClosesWithTheHubsReply()
    {
        _mirror.Apply(Snapshot(Ask("a1")));
        var replied = new TaskCompletionSource();
        _hub.Reply = r =>
        {
            replied.TrySetResult();
            return Reply(HttpStatusCode.OK, Ask("a1") with { Status = AttentionStatus.Answered, Choice = "No", ChoiceIndex = 1, Channel = "popup", RespondedOn = Machine });
        };

        Assert.True(_store.TryResolve("a1", AttentionStatus.Answered, "No", null, "popup"));
        await replied.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await WaitFor(() => _store.Get("a1")!.Response.Status != AttentionStatus.Pending);

        var body = JsonNode.Parse(_hub.Requests.Single().Body!)!;
        Assert.Equal(1, body["choiceIndex"]!.GetValue<int>());
        Assert.Equal("popup", body["channel"]!.GetValue<string>());
        Assert.Equal(Machine, body["respondedOn"]!.GetValue<string>());
        var response = _store.Get("a1")!.Response;
        Assert.Equal(AttentionStatus.Answered, response.Status);
        Assert.Equal("No", response.Choice);
        Assert.Equal($"popup on {Machine}", response.Channel);
    }

    [Fact]
    public async Task LateAnswer_TakesTheWinnersOutcome_AndSaysWhereItWasAnswered()
    {
        _mirror.Apply(Snapshot(Ask("a1")));
        _hub.Reply = _ => Reply(HttpStatusCode.Conflict, Ask("a1") with { Status = AttentionStatus.Answered, Choice = "Yes", ChoiceIndex = 0, Channel = "telegram" });
        var elsewhere = new TaskCompletionSource<HubItem>();
        _mirror.AnsweredElsewhere += (_, item) => elsewhere.TrySetResult(item);

        await _mirror.AnswerAsync(new RemoteAnswer(_store.Get("a1")!, AttentionStatus.Answered, "No", null, "popup"), CancellationToken.None);

        Assert.Equal("telegram", (await elsewhere.Task).Channel);
        Assert.Equal("Yes", _store.Get("a1")!.Response.Choice);
        Assert.Equal("telegram", _store.Get("a1")!.Response.Channel);
    }

    [Fact]
    public async Task FailedAnswer_LeavesTheRequestPending_AndReportsIt()
    {
        _mirror.Apply(Snapshot(Ask("a1")));
        _hub.Reply = _ => new HttpResponseMessage(HttpStatusCode.BadGateway);
        RemoteAnswerFailure? failure = null;
        _mirror.AnswerFailed += (_, f) => failure = f;

        await _mirror.AnswerAsync(new RemoteAnswer(_store.Get("a1")!, AttentionStatus.Answered, "Yes", null, "popup"), CancellationToken.None);

        Assert.Equal(HttpStatusCode.BadGateway, failure!.Error.Status);
        Assert.Equal(AttentionStatus.Pending, _store.Get("a1")!.Response.Status);
    }

    [Fact]
    public void DismissingAnAsk_OnlyHidesItHere_AndHostChannelsNeverReachTheHub()
    {
        _mirror.Apply(Snapshot(Ask("a1")));

        Assert.True(_store.TryResolve("a1", AttentionStatus.Dismissed, null, null, "popup"));
        _store.ResolveAllPending(AttentionKind.Ask, AttentionStatus.Cancelled, "exit", "host");

        Assert.Empty(_hub.Requests);
        Assert.Equal(AttentionStatus.Pending, _store.Get("a1")!.Response.Status);
    }

    [Fact]
    public void ClosedEvents_AndItemsMissingFromANewSnapshot_CloseTheLocalCopy()
    {
        _mirror.Apply(Snapshot(Ask("a1"), Ask("a2"), Ask("a3"), Ask("a4")));

        _mirror.Apply(new HubEvent(2, HubEventType.Closed, [Ask("a1") with { Status = AttentionStatus.TimedOut, Choice = "Yes", Channel = "timeout" }]));
        _mirror.Apply(new HubEvent(3, HubEventType.Snapshot, [Ask("a3"), Ask("a4") with { Status = AttentionStatus.Answered, Choice = "No", Channel = "telegram" }]));

        Assert.Equal(AttentionStatus.TimedOut, _store.Get("a1")!.Response.Status);
        Assert.Equal(AttentionStatus.Cancelled, _store.Get("a2")!.Response.Status);
        Assert.Equal(AttentionStatus.Pending, _store.Get("a3")!.Response.Status);
        Assert.Equal("No", _store.Get("a4")!.Response.Choice);
        Assert.Equal("telegram", _store.Get("a4")!.Response.Channel);
    }

    [Fact]
    public void Open_IsOfferedOnlyOnTheAgentsOwnMachine_WithAnAllowedLink()
    {
        var link = "claude://code/continue?session=local_abc";

        var here = _mirror.ToRequest(Ask("a1") with { Client = new HubClientInfo { Machine = "work-pc", AgentLink = link, Name = "claude-code" } });
        var elsewhere = _mirror.ToRequest(Ask("a2") with { Client = new HubClientInfo { Machine = "LAPTOP", AgentLink = link } });
        var badLink = _mirror.ToRequest(Ask("a3") with { Client = new HubClientInfo { Machine = Machine, AgentLink = "https://evil.test" } });

        Assert.Equal(link, here.Origin!.SessionLink);
        Assert.Equal("Claude Code", here.Origin.Agent);
        Assert.Equal("tests", here.Source);
        Assert.Null(elsewhere.Origin!.SessionLink);
        Assert.Equal(SessionLinks.ClaudeWeb, elsewhere.Origin.WebLink);
        Assert.Equal("tests · LAPTOP", elsewhere.Source);
        Assert.Null(badLink.Origin);
    }

    [Fact]
    public void UnreadMailReminder_OpensTheSessionTheMailIsFor()
    {
        HubItem Reminder(string to) => Ask("r") with { Kind = HubItemKind.Notify, Source = "agent mail", Title = $"Unread message for {to}" };

        var here = _mirror.ToRequest(Reminder("work-pc/local_abc"));
        var elsewhere = _mirror.ToRequest(Reminder("laptop/local_abc"));
        var alias = _mirror.ToRequest(Reminder("quotaly-devops"));
        var forged = _mirror.ToRequest(Reminder("work-pc/local_abc&x=1") with { });

        Assert.Equal("claude://code/continue?session=local_abc", here.Origin!.SessionLink);
        Assert.Equal(SessionLinks.ClaudeWeb, elsewhere.Origin!.WebLink);
        Assert.Null(elsewhere.Origin.SessionLink);
        Assert.Null(alias.Origin);
        Assert.Null(forged.Origin?.SessionLink);
    }

    [Fact]
    public void UnreadMailReminder_WithANameInItsTitle_TakesTheSessionFromItsBody()
    {
        HubItem Reminder(string title, string body) => Ask("r") with { Kind = HubItemKind.Notify, Source = "agent mail", Title = $"Unread message for {title}", Message = body };

        var named = _mirror.ToRequest(Reminder("Quotaly DevOps", "To work-pc/local_abc, from tima, unread for 30 min:\n\nhello"));
        var alias = _mirror.ToRequest(Reminder("quotaly-devops", "To quotaly-devops, from tima, unread for 30 min:\n\nhello"));
        var forged = _mirror.ToRequest(Reminder("Quotaly DevOps", "To work-pc/local_abc&x=1, from tima, unread for 30 min:"));

        Assert.Equal("claude://code/continue?session=local_abc", named.Origin!.SessionLink);
        Assert.Null(alias.Origin);
        Assert.Null(forged.Origin?.SessionLink);
    }

    [Fact]
    public void FromAnotherPc_OnlyClaudeItemsGetTheClaudeAiLink()
    {
        var claudeCli = _mirror.ToRequest(Ask("a1") with { Client = new HubClientInfo { Machine = "LAPTOP", Name = "claude-code" } });
        var copilot = _mirror.ToRequest(Ask("a2") with { Client = new HubClientInfo { Machine = "LAPTOP", Name = "github-copilot" } });

        Assert.Equal(SessionLinks.ClaudeWeb, claudeCli.Origin!.WebLink);
        Assert.Null(copilot.Origin);
    }

    [Theory]
    [InlineData("https://claude.ai/code", true)]
    [InlineData("https://claude.ai/code/session_01abc", true)]
    [InlineData("http://claude.ai/code", false)]
    [InlineData("https://claude.ai.evil.test/code", false)]
    [InlineData("https://user@claude.ai/code", false)]
    [InlineData("https://claude.ai/settings", false)]
    [InlineData("https://claude.ai:8443/code", false)]
    public void WebLinks_AreLimitedToClaudeCodePages(string link, bool allowed) =>
        Assert.Equal(allowed, SessionLinks.IsAllowedWeb(link));

    [Fact]
    public void Attract_ShowsAsAPersistentUrgentQuestion()
    {
        var request = _mirror.ToRequest(Ask("a1") with { Kind = HubItemKind.Attract, Level = AttentionLevel.Info });

        Assert.Equal(AttentionKind.Ask, request.Kind);
        Assert.Equal(AttentionLevel.Urgent, request.Level);
        Assert.True(request.Persistent);
    }

    [Fact]
    public void AfterARestart_UnreadNotificationsPopUpAgain_ExceptThoseOverADayOld_AndOpenQuestionsAlwaysDo()
    {
        var store = new AttentionRequestStore(_time);
        using var mirror = new HubMirror(store, new HubClient(new HttpClient(_hub), new Uri("https://hub.test/"), new HubToken(_tokenPath), _serializer), Machine, _time);
        HubItem Notice(string id, double hoursAgo) => Ask(id) with { Kind = HubItemKind.Notify, Options = [], CreatedAt = _time.GetUtcNow().AddHours(-hoursAgo) };
        var recent = Notice("n1", 23);
        var old = Notice("n2", 25);
        var oldAsk = Ask("a1") with { CreatedAt = _time.GetUtcNow().AddHours(-48) };
        store.Load(new[] { recent, old, oldAsk }.Select(i =>
            new AttentionRecord(mirror.ToRequest(i), new AttentionResponse { RequestId = i.Id, Status = AttentionStatus.Pending })));

        mirror.Apply(Snapshot(recent, old, oldAsk));

        Assert.True(store.Get("n1")!.Request.Popup);
        var quiet = store.Get("n2")!;
        Assert.Equal(AttentionStatus.Pending, quiet.Response.Status);
        Assert.False(quiet.Request.Popup);
        Assert.False(quiet.Request.Toast);
        Assert.False(quiet.Request.Sound);
        Assert.True(store.Get("a1")!.Request.Popup);
        store.Dispose();
    }

    private static HubItem Ask(string id) => new()
    {
        Id = id,
        Kind = HubItemKind.Ask,
        Title = "Deploy?",
        Options = ["Yes", "No"],
        Level = AttentionLevel.Warning,
        Source = "tests",
        Status = AttentionStatus.Pending,
        CreatedAt = DateTimeOffset.Parse("2026-12-10T11:59:00Z"),
    };

    private static HubEvent Snapshot(params HubItem[] items) => new(1, HubEventType.Snapshot, items);

    private HttpResponseMessage Reply(HttpStatusCode status, HubItem item) =>
        new(status) { Content = new StringContent(JsonSerializer.Serialize(item, _serializer.Options), System.Text.Encoding.UTF8, "application/json") };

    private static async Task WaitFor(Func<bool> condition)
    {
        for (var i = 0; i < 100 && !condition(); i++)
        {
            await Task.Delay(20);
        }
    }
}

public sealed class HubConfigTests : IDisposable
{
    private readonly string _path = Path.Combine(Path.GetTempPath(), $"hub-{Guid.NewGuid():N}.json");

    public void Dispose() => File.Delete(_path);

    [Fact]
    public void NoUrl_MeansLocalMode()
    {
        Assert.Null(HubConfig.Load(null, _path));
    }

    [Fact]
    public void SavedUrl_RoundTrips_AndTheVariableOverridesIt()
    {
        new HubConfig(HubConfig.Parse("https://hub.example.com")!).Save(_path);

        Assert.Equal("https://hub.example.com/", HubConfig.Load(null, _path)!.Url.ToString());
        Assert.Equal("https://staging.example.com/base/", HubConfig.Load("https://staging.example.com/base", _path)!.Url.ToString());
    }

    [Fact]
    public void Tokens_AreNamedAfterTheHubHost_InPat()
    {
        var config = new HubConfig(HubConfig.Parse("https://hub.example.com:8443/")!);

        Assert.EndsWith(Path.Combine(".pat", "hub.example.com:8443@attention"), config.AgentToken.Path);
        Assert.EndsWith(Path.Combine(".pat", "hub.example.com:8443@attention-notifier"), config.NotifierToken.Path);
    }

    [Fact]
    public void BadUrls_AreRejected()
    {
        Assert.Null(HubConfig.Parse("ftp://hub.example.com"));
        Assert.Null(HubConfig.Parse("not a url"));
        File.WriteAllText(_path, "{\"url\":\"nope\"}");
        Assert.Throws<InvalidOperationException>(() => HubConfig.Load(null, _path));
    }
}

public sealed class GuidanceModeTests
{
    private readonly ClaudeCodeInstructions _instructions = new();

    [Fact]
    public void HubGuidance_NamesTheWaitMailExecutable_ByItsFullPath()
    {
        var skill = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..", "skills", "attention", "SKILL.md"));
        var hub = _instructions.ForMode(_instructions.BodyOf(skill), hub: true);

        Assert.Contains("`C:/tools/AttentionMcp.Server.exe wait-mail`", _instructions.WithExecutable(hub, @"C:\tools\AttentionMcp.Server.exe"));
        Assert.Contains("`\"C:/Program Files/A/AttentionMcp.Server.exe\" wait-mail`", _instructions.WithExecutable(hub, @"C:\Program Files\A\AttentionMcp.Server.exe"));
        Assert.DoesNotContain("wait-mail", _instructions.ForMode(_instructions.BodyOf(skill), hub: false));
    }

    [Fact]
    public void HubOnlySections_AreDroppedInLocalMode_AndUnwrappedInHubMode()
    {
        var body = "# A\n<!-- hub-only -->\nhub line\n<!-- /hub-only -->\n- local line";

        Assert.Equal("# A\n- local line", _instructions.ForMode(body, hub: false));
        Assert.Equal("# A\nhub line\n- local line", _instructions.ForMode(body, hub: true));
    }

    [Fact]
    public void TheRepositorySkill_InLocalMode_SaysNothingAboutTheHub()
    {
        var path = Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..", "skills", "attention", "SKILL.md");
        var body = _instructions.BodyOf(File.ReadAllText(path));

        var local = _instructions.ForMode(body, hub: false);
        var hub = _instructions.ForMode(body, hub: true);

        // "GitHub Copilot" is fine; nothing about a hub is.
        Assert.DoesNotContain("Hub mode", local);
        Assert.DoesNotContain("the hub", local, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("choiceIndex", local);
        Assert.Contains("choiceIndex", hub);
        Assert.DoesNotContain("<!--", hub);
    }
}

public sealed class HubTokenIssuerTests : IDisposable
{
    private readonly string _pat = Path.Combine(Path.GetTempPath(), $"pat-{Guid.NewGuid():N}");

    public void Dispose()
    {
        if (Directory.Exists(_pat))
        {
            Directory.Delete(_pat, recursive: true);
        }
    }

    [Fact]
    public void Ensure_CreatesBothTokens_AndReportsOnlyLabelsAndHashes()
    {
        var config = new HubConfig(HubConfig.Parse("https://hub.example.com/")!, _pat);

        var issued = new HubTokenIssuer().Ensure(config, "Work-PC");

        Assert.Equal(["agent-work-pc", "notifier-work-pc"], issued.Select(t => t.Label));
        Assert.All(issued, t => Assert.True(t.Created));
        var agent = File.ReadAllText(config.AgentToken.Path);
        Assert.StartsWith(HubTokenIssuer.Prefix, agent);
        Assert.Equal(HubTokenIssuer.Prefix.Length + 43, agent.Length);
        Assert.DoesNotContain('=', agent);
        Assert.Equal(HubTokenIssuer.Sha256Hex(agent), issued[0].Sha256);
        Assert.Matches("^[0-9a-f]{64}$", issued[0].Sha256);
        Assert.NotEqual(agent, File.ReadAllText(config.NotifierToken.Path));
    }

    [Fact]
    public void Ensure_NeverOverwritesAnExistingToken()
    {
        var config = new HubConfig(HubConfig.Parse("https://hub.example.com/")!, _pat);
        Directory.CreateDirectory(_pat);
        File.WriteAllText(config.AgentToken.Path, "existing");

        var issued = new HubTokenIssuer().Ensure(config, "x");

        Assert.Equal("existing", File.ReadAllText(config.AgentToken.Path));
        Assert.False(issued[0].Created);
        Assert.Equal(HubTokenIssuer.Sha256Hex("existing"), issued[0].Sha256);
        Assert.True(issued[1].Created);
    }

    [Fact]
    public void Labels_AreLowercase_WithoutSeparators()
    {
        Assert.Equal("my-pc", HubTokenIssuer.Label("My:PC"));
        Assert.Throws<ArgumentException>(() => HubTokenIssuer.Label("::"));
    }
}

public sealed class HubPresenceTests : IDisposable
{
    private readonly FakeTimeProvider _time = new(DateTimeOffset.Parse("2026-12-11T12:00:00Z"));
    private readonly string _tokenPath = Path.Combine(Path.GetTempPath(), $"hub-token-{Guid.NewGuid():N}");
    private readonly FakeHub _hub = new() { Reply = _ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{}") } };
    private readonly HubClient _client;
    private UserPresence _presence = UserPresence.Active;

    public HubPresenceTests()
    {
        File.WriteAllText(_tokenPath, "tok");
        _client = new HubClient(new HttpClient(_hub), new Uri("https://hub.test/"), new HubToken(_tokenPath), new IpcSerializer());
    }

    public void Dispose() => File.Delete(_tokenPath);

    private HubPresence Presence() => new(_client, () => _presence, _time);

    [Fact]
    public async Task PostsWhileActive_AtMostOncePerMinute()
    {
        var presence = Presence();

        Assert.True(await presence.CheckAsync(CancellationToken.None));
        _time.Advance(TimeSpan.FromSeconds(30));
        Assert.False(await presence.CheckAsync(CancellationToken.None));
        _time.Advance(TimeSpan.FromSeconds(30));
        Assert.True(await presence.CheckAsync(CancellationToken.None));

        var sent = _hub.Requests[0];
        Assert.Equal("POST", sent.Method);
        Assert.Equal("https://hub.test/api/attention/presence", sent.Url);
        Assert.Equal("""{"state":"active"}""", sent.Body);
        Assert.Equal(Environment.MachineName, sent.Machine);
        Assert.Equal(2, _hub.Requests.Count);
    }

    [Fact]
    public async Task StaysQuiet_WhenAwayAtStartup()
    {
        _presence = UserPresence.Idle;
        var presence = Presence();

        Assert.False(await presence.CheckAsync(CancellationToken.None));
        _time.Advance(TimeSpan.FromMinutes(2));
        Assert.False(await presence.CheckAsync(CancellationToken.None));
        Assert.Empty(_hub.Requests);
    }

    [Fact]
    public async Task PostsEachChangeAtOnce_AndAwayOnlyOnce()
    {
        var presence = Presence();
        Assert.True(await presence.CheckAsync(CancellationToken.None));

        _time.Advance(TimeSpan.FromSeconds(5));
        _presence = UserPresence.Busy;
        Assert.True(await presence.CheckAsync(CancellationToken.None));

        _time.Advance(TimeSpan.FromSeconds(5));
        _presence = UserPresence.Locked;
        Assert.True(await presence.CheckAsync(CancellationToken.None));

        _time.Advance(TimeSpan.FromMinutes(5));
        _presence = UserPresence.Idle;
        Assert.False(await presence.CheckAsync(CancellationToken.None));

        _time.Advance(TimeSpan.FromSeconds(5));
        _presence = UserPresence.Active;
        Assert.True(await presence.CheckAsync(CancellationToken.None));

        Assert.Equal(
            ["""{"state":"active"}""", """{"state":"busy"}""", """{"state":"away"}""", """{"state":"active"}"""],
            _hub.Requests.Select(r => r.Body));
    }

    [Fact]
    public async Task RepeatsBusy_OncePerMinute()
    {
        _presence = UserPresence.Busy;
        var presence = Presence();

        Assert.True(await presence.CheckAsync(CancellationToken.None));
        _time.Advance(TimeSpan.FromSeconds(55));
        Assert.False(await presence.CheckAsync(CancellationToken.None));
        _time.Advance(TimeSpan.FromSeconds(5));
        Assert.True(await presence.CheckAsync(CancellationToken.None));
    }

    [Fact]
    public async Task AFailedPost_IsNotRetriedOnEveryCheck()
    {
        _hub.Reply = _ => new HttpResponseMessage(HttpStatusCode.BadGateway);
        var presence = Presence();

        Assert.False(await presence.CheckAsync(CancellationToken.None));
        _time.Advance(TimeSpan.FromSeconds(30));
        Assert.False(await presence.CheckAsync(CancellationToken.None));

        Assert.Single(_hub.Requests);
    }
}

public sealed class PresenceMonitorTests
{
    private readonly FakeTimeProvider _time = new();
    private TimeSpan _idle = TimeSpan.FromSeconds(1);
    private bool _busy;
    private bool _locked;

    private PresenceMonitor Monitor() => new(() => _idle, () => _busy, () => _locked, _time);

    [Fact]
    public void LockedWinsOverBusy_AndBusyOverIdle()
    {
        var monitor = Monitor();
        Assert.Equal(UserPresence.Active, monitor.Current);

        _idle = PresenceMonitor.IdleAfter;
        Assert.Equal(UserPresence.Idle, monitor.Check());

        _busy = true;
        Assert.Equal(UserPresence.Busy, monitor.Check());

        _locked = true;
        Assert.Equal(UserPresence.Locked, monitor.Check());
    }

    [Fact]
    public void RaisesChanged_OnlyOnTransitions()
    {
        var monitor = Monitor();
        var seen = new List<UserPresence>();
        monitor.Changed += (_, p) => seen.Add(p);

        monitor.Check();
        _busy = true;
        monitor.Check();
        monitor.Check();
        _busy = false;
        monitor.Check();

        Assert.Equal([UserPresence.Busy, UserPresence.Active], seen);
    }

    [Theory]
    [InlineData(UserPresence.Active, false, "active")]
    [InlineData(UserPresence.Idle, false, "away")]
    [InlineData(UserPresence.Busy, true, "busy")]
    [InlineData(UserPresence.Locked, true, "away")]
    public void MapsToPopupHoldAndHubState(UserPresence presence, bool holds, string hubState)
    {
        Assert.Equal(holds, presence.HoldsPopups());
        Assert.Equal(hubState, presence.HubState());
    }
}
