using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using AttentionMcp.Core;
using AttentionMcp.Core.Hub;

namespace AttentionMcp.Tests;

public sealed class HubClientTests : IDisposable
{
    private const string Secret = "tok-SECRET-123";
    private readonly string _tokenPath = Path.Combine(Path.GetTempPath(), $"hub-token-{Guid.NewGuid():N}");
    private readonly FakeHub _hub = new();
    private readonly HubClient _client;

    public HubClientTests()
    {
        File.WriteAllText(_tokenPath, Secret + "\n");
        _client = new HubClient(new HttpClient(_hub), new Uri("https://hub.test/"), new HubToken(_tokenPath), new IpcSerializer());
    }

    public void Dispose() => File.Delete(_tokenPath);

    [Theory]
    [InlineData(HubCallRole.Agent, false, false, true)]
    [InlineData(HubCallRole.Listener, true, false, true)]
    [InlineData(HubCallRole.Observer, false, true, false)]
    public async Task TheRoleOfACall_TellsTheHubWhetherTheAgentListens_OrIsOnlyLookedAt(HubCallRole role, bool listening, bool observer, bool version)
    {
        _hub.Reply = _ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("[]", System.Text.Encoding.UTF8, "application/json") };
        var client = new HubClient(new HttpClient(_hub), new Uri("https://hub.test/"), new HubToken(_tokenPath), new IpcSerializer(), AgentIdentity.Create(null, "claude-code/s1"), role);

        await client.InboxAsync(0, peek: true, agentOnly: true, CancellationToken.None);

        var sent = Assert.Single(_hub.Requests);
        Assert.Equal(listening, sent.Listening);
        Assert.Equal(observer, sent.Observer);
        // An observer is not the agent's own program, so it must not report a version as the agent's.
        Assert.Equal(version, sent.Version is not null);
        Assert.Equal("claude-code/s1", sent.AgentId);
    }

    [Fact]
    public async Task Create_SendsTheTokenMachineAndSpecJson_AndReadsTheItem()
    {
        _hub.Reply = _ => Json(HttpStatusCode.Created, Item("a1", status: "pending"));

        var item = await _client.CreateAsync(
            new HubCreateRequest { Kind = HubItemKind.Ask, Title = "Deploy?", Options = ["Yes", "No"], Level = AttentionLevel.Warning, TimeoutSeconds = 60 },
            CancellationToken.None);

        var sent = _hub.Requests.Single();
        Assert.Equal("POST", sent.Method);
        Assert.Equal("https://hub.test/api/attention", sent.Url);
        Assert.Equal($"Bearer {Secret}", sent.Authorization);
        Assert.Equal(Environment.MachineName, sent.Machine);
        Assert.Equal(AppVersion.Current.Wire, sent.Version);
        var body = JsonNode.Parse(sent.Body!)!;
        Assert.Equal("ask", body["kind"]!.GetValue<string>());
        Assert.Equal("warning", body["level"]!.GetValue<string>());
        Assert.Equal("Deploy?", body["title"]!.GetValue<string>());
        Assert.Equal(60, body["timeoutSeconds"]!.GetValue<int>());

        Assert.Equal("a1", item.Id);
        Assert.Equal(AttentionStatus.Pending, item.Status);
        Assert.Equal("laptop", item.Client.Machine);
        Assert.Equal("claude://code/continue?session=local_x", item.Client.AgentLink);
    }

    [Fact]
    public async Task Answer_ReportsTheWinner_WhenAnotherSurfaceAnsweredFirst()
    {
        _hub.Reply = _ => Json(HttpStatusCode.Conflict, Item("a1", status: "answered", choice: "No", channel: "telegram"));

        var result = await _client.AnswerAsync("a1", new HubAnswer { ChoiceIndex = 0, Channel = "popup", RespondedOn = "pc" }, CancellationToken.None);

        Assert.False(result.Won);
        Assert.Equal("No", result.Item.Choice);
        Assert.Equal("telegram", result.Item.Channel);
        Assert.Equal("https://hub.test/api/attention/a1/answer", _hub.Requests.Single().Url);
        var body = JsonNode.Parse(_hub.Requests.Single().Body!)!;
        Assert.Equal("popup", body["channel"]!.GetValue<string>());
        Assert.Equal(0, body["choiceIndex"]!.GetValue<int>());
        Assert.Null(body["choice"]);
        Assert.Equal(1, result.Item.ChoiceIndex);
    }

    [Fact]
    public async Task Get_ReadsTimedOutStatus_AndReturnsNullForUnknownIds()
    {
        _hub.Reply = r => r.Url.EndsWith("/a1", StringComparison.Ordinal)
            ? Json(HttpStatusCode.OK, Item("a1", status: "timed_out", choice: "Yes", channel: "timeout"))
            : new HttpResponseMessage(HttpStatusCode.NotFound);

        Assert.Equal(AttentionStatus.TimedOut, (await _client.GetAsync("a1", CancellationToken.None))!.Status);
        Assert.Null(await _client.GetAsync("zz", CancellationToken.None));
    }

    [Fact]
    public async Task Unauthorized_PointsAtTheTokenFile_WithoutLeakingTheToken()
    {
        _hub.Reply = _ => new HttpResponseMessage(HttpStatusCode.Unauthorized) { Content = new StringContent("bad token") };

        var ex = await Assert.ThrowsAsync<HubException>(() => _client.ListAsync(pendingOnly: true, CancellationToken.None));

        Assert.Equal(HttpStatusCode.Unauthorized, ex.Status);
        Assert.Contains("token", ex.Message);
        Assert.DoesNotContain(Secret, ex.ToString());
        Assert.Equal("https://hub.test/api/attention?status=pending", _hub.Requests.Single().Url);
    }

    [Fact]
    public async Task MissingTokenFile_FailsWithItsPath()
    {
        File.Delete(_tokenPath);

        var ex = await Assert.ThrowsAsync<HubException>(() => _client.ListAsync(pendingOnly: false, CancellationToken.None));

        Assert.Contains(_tokenPath, ex.Message);
        Assert.IsAssignableFrom<IOException>(ex.InnerException);
        Assert.Empty(_hub.Requests);
    }

    [Fact]
    public async Task Stream_ParsesSnapshotAndItemEvents_AndSkipsKeepalivesAndUnknownEvents()
    {
        _hub.Reply = _ => Sse(
            ": connected\n\n" +
            $"id: 7\nevent: snapshot\ndata: [{Item("a1", "pending")},{Item("a2", "pending")}]\n\n" +
            ": keepalive\n\n" +
            "id: 8\nevent: future_thing\ndata: {}\n\n" +
            "event: message\ndata: {\"id\":\"m1\",\"from\":\"cad614/copilot\",\"to\":\"x/local_abc\",\"text\":\"hi\"}\n\n" +
            "event: message\ndata: not json\n\n" +
            "event: presence\ndata: {\"machine\":\"X\",\"at\":\"2026-12-11T12:00:00Z\"}\n\n" +
            $"id: 9\nevent: closed\ndata: {Item("a1", "answered", "Yes", "telegram")}\n\n");

        var events = await Collect(_client.StreamAsync(null, CancellationToken.None));

        Assert.Equal([HubEventType.Snapshot, HubEventType.Message, HubEventType.Closed], events.Select(e => e.Type));
        Assert.Equal(["a1", "a2"], events[0].Items.Select(i => i.Id));
        Assert.Null(events[1].Sequence);
        Assert.Equal(("m1", "x/local_abc"), (events[1].Message!.Id, events[1].Message!.To));
        Assert.Equal(9, events[2].Sequence);
        Assert.Equal(AttentionStatus.Answered, events[2].Items[0].Status);
        Assert.Null(_hub.Requests.Single().LastEventId);
        Assert.Equal("text/event-stream", _hub.Requests.Single().Accept);
    }

    [Fact]
    public async Task Subscription_ResumesFromTheLastSequence_AfterTheStreamDrops()
    {
        var connections = 0;
        _hub.Reply = _ => ++connections switch
        {
            1 => Sse($"id: 5\nevent: snapshot\ndata: [{Item("a1", "pending")}]\n\n"),
            2 => Sse($"id: 6\nevent: created\ndata: {Item("a2", "pending")}\n\n"),
            _ => new HttpResponseMessage(HttpStatusCode.ServiceUnavailable),
        };

        var subscription = new HubSubscription(_client, TimeProvider.System);
        var received = new List<HubEvent>();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        subscription.EventReceived += (_, e) =>
        {
            received.Add(e);
            if (received.Count == 2)
            {
                cts.Cancel();
            }
        };

        await subscription.RunAsync(cts.Token);

        Assert.Equal([5L, 6L], received.Select(e => e.Sequence));
        Assert.Null(_hub.Requests[0].LastEventId);
        Assert.Equal("5", _hub.Requests[1].LastEventId);
        Assert.Equal(6, subscription.LastSequence);
        Assert.False(subscription.IsConnected);
    }

    [Fact]
    public async Task SseReader_JoinsDataLines_AndKeepsTheLastId()
    {
        var text = "id: 1\nevent: a\ndata: x\ndata: y\n\nevent: b\ndata:z\n\nid: 2\n\n";

        var messages = await Collect(new SseReader().ReadAsync(new StringReader(text), CancellationToken.None));

        Assert.Equal([new SseMessage("1", "a", "x\ny"), new SseMessage("1", "b", "z")], messages);
    }

    [Fact]
    public void IdentityHeaders_CarryTheMachine_AndOnlyAnAllowedSessionLink()
    {
        var withLink = HubIdentity.Headers("t", "WORK-PC", AgentIdentity.Create("claude://code/continue?session=local_abc", "claude-code/s1"));
        var withoutLink = HubIdentity.Headers("t", "WORK-PC", AgentIdentity.Create("https://evil.test", null));

        Assert.Equal("Bearer t", withLink["Authorization"]!.GetValue<string>());
        Assert.Equal("WORK-PC", withLink["X-Attention-Machine"]!.GetValue<string>());
        Assert.Equal("claude://code/continue?session=local_abc", withLink["X-Attention-Agent-Link"]!.GetValue<string>());
        Assert.Null(withLink["X-Attention-Agent-Id"]);
        Assert.Null(withoutLink["X-Attention-Agent-Link"]);
        Assert.Null(withoutLink["X-Attention-Agent-Id"]);
    }

    [Fact]
    public void IdentityHeaders_WithoutADesktopSession_CarryTheClaudeCodeSessionId()
    {
        var headers = HubIdentity.Headers("t", "WORK-PC", AgentIdentity.Create(null, "claude-code/e25903c5-c24e-48ae-845a-a4779505d554"));

        Assert.Equal("claude-code/e25903c5-c24e-48ae-845a-a4779505d554", headers["X-Attention-Agent-Id"]!.GetValue<string>());
        Assert.Null(headers["X-Attention-Agent-Link"]);
    }

    [Theory]
    [InlineData("claude-code/e25903c5-c24e-48ae-845a-a4779505d554", true)]
    [InlineData("tima", true)]
    [InlineData("claude-code/a/b", false)]
    [InlineData("claude-code/", false)]
    [InlineData("claude code/x", false)]
    [InlineData("claude-code/x\nX-Evil: 1", false)]
    [InlineData("claude-code/x\n", false)]
    [InlineData("", false)]
    public void AgentId_KeepsOnlyWhatTheHubAccepts(string id, bool kept)
    {
        Assert.Equal(kept ? id : null, AgentIdentity.Create(null, id).Id);
    }

    [Fact]
    public void AgentId_Over64Characters_IsDropped()
    {
        Assert.Null(AgentIdentity.Create(null, "claude-code/" + new string('a', 65)).Id);
    }

    [Fact]
    public async Task Requests_CarryTheAgentId()
    {
        var client = new HubClient(new HttpClient(_hub), new Uri("https://hub.test/"), new HubToken(_tokenPath), new IpcSerializer(), AgentIdentity.Create(null, "claude-code/s1"));
        _hub.Reply = _ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("[]") };

        await client.InboxAsync(0, peek: true, agentOnly: true, CancellationToken.None);

        var sent = Assert.Single(_hub.Requests);
        Assert.Equal("claude-code/s1", sent.AgentId);
        Assert.Null(sent.AgentLink);
    }

    internal static string Item(string id, string status, string? choice = null, string? channel = null) =>
        new JsonObject
        {
            ["id"] = id,
            ["kind"] = "ask",
            ["title"] = "Deploy?",
            ["message"] = "",
            ["level"] = "warning",
            ["options"] = new JsonArray("Yes", "No"),
            ["source"] = "tests",
            ["client"] = new JsonObject { ["name"] = "claude-code", ["machine"] = "laptop", ["agentLink"] = "claude://code/continue?session=local_x" },
            ["createdAt"] = "2026-12-10T12:00:00Z",
            ["status"] = status,
            ["choice"] = choice,
            ["choiceIndex"] = choice is null ? null : choice == "Yes" ? 0 : 1,
            ["channel"] = channel,
        }.ToJsonString();

    internal static HttpResponseMessage Json(HttpStatusCode status, string json) =>
        new(status) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

    internal static HttpResponseMessage Sse(string text) =>
        new(HttpStatusCode.OK) { Content = new StringContent(text, Encoding.UTF8, "text/event-stream") };

    private static async Task<List<T>> Collect<T>(IAsyncEnumerable<T> source)
    {
        var list = new List<T>();
        await foreach (var item in source)
        {
            list.Add(item);
        }

        return list;
    }
}
