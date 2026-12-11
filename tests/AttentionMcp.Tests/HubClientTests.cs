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

        var result = await _client.AnswerAsync("a1", new HubAnswer { Choice = "Yes", Channel = "popup", RespondedOn = "pc" }, CancellationToken.None);

        Assert.False(result.Won);
        Assert.Equal("No", result.Item.Choice);
        Assert.Equal("telegram", result.Item.Channel);
        Assert.Equal("https://hub.test/api/attention/a1/answer", _hub.Requests.Single().Url);
        Assert.Equal("popup", JsonNode.Parse(_hub.Requests.Single().Body!)!["channel"]!.GetValue<string>());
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
            $"id: 7\nevent: snapshot\ndata: [{Item("a1", "pending")},{Item("a2", "pending")}]\n\n" +
            ": keepalive\n\n" +
            "id: 8\nevent: future_thing\ndata: {}\n\n" +
            $"id: 9\nevent: closed\ndata: {Item("a1", "answered", "Yes", "telegram")}\n\n");

        var events = await Collect(_client.StreamAsync(null, CancellationToken.None));

        Assert.Equal([HubEventType.Snapshot, HubEventType.Closed], events.Select(e => e.Type));
        Assert.Equal(["a1", "a2"], events[0].Items.Select(i => i.Id));
        Assert.Equal(9, events[1].Sequence);
        Assert.Equal(AttentionStatus.Answered, events[1].Items[0].Status);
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

    private static string Item(string id, string status, string? choice = null, string? channel = null) =>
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
            ["channel"] = channel,
        }.ToJsonString();

    private static HttpResponseMessage Json(HttpStatusCode status, string json) =>
        new(status) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

    private static HttpResponseMessage Sse(string text) =>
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

    private sealed record SentRequest(string Method, string Url, string? Authorization, string? Machine, string? LastEventId, string? Accept, string? Body);

    /// <summary>An in-process stand-in for the hub: records each request and answers with <see cref="Reply"/>.</summary>
    private sealed class FakeHub : HttpMessageHandler
    {
        public List<SentRequest> Requests { get; } = [];

        public Func<SentRequest, HttpResponseMessage> Reply { get; set; } = _ => new HttpResponseMessage(HttpStatusCode.NotFound);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var sent = new SentRequest(
                request.Method.Method,
                request.RequestUri!.ToString(),
                request.Headers.Authorization?.ToString(),
                request.Headers.TryGetValues("X-Attention-Machine", out var m) ? m.Single() : null,
                request.Headers.TryGetValues("Last-Event-ID", out var l) ? l.Single() : null,
                request.Headers.Accept.FirstOrDefault()?.MediaType,
                request.Content is null ? null : await request.Content.ReadAsStringAsync(cancellationToken));
            lock (Requests)
            {
                Requests.Add(sent);
            }

            return Reply(sent);
        }
    }
}
