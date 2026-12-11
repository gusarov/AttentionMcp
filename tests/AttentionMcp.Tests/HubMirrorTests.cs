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
        Assert.Null(elsewhere.Origin);
        Assert.Equal("tests · LAPTOP", elsewhere.Source);
        Assert.Null(badLink.Origin);
    }

    [Fact]
    public void Attract_ShowsAsAPersistentUrgentQuestion()
    {
        var request = _mirror.ToRequest(Ask("a1") with { Kind = HubItemKind.Attract, Level = AttentionLevel.Info });

        Assert.Equal(AttentionKind.Ask, request.Kind);
        Assert.Equal(AttentionLevel.Urgent, request.Level);
        Assert.True(request.Persistent);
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
