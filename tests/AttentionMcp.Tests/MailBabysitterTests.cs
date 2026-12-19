using System.Net;
using System.Text.Json.Nodes;
using AttentionMcp.Core;
using AttentionMcp.Core.Hub;
using Microsoft.Extensions.Time.Testing;

namespace AttentionMcp.Tests;

public sealed class MailBabysitterTests : IDisposable
{
    private const string Session = "local_abc";
    private const string SessionLink = "claude://code/continue?session=local_abc";
    private readonly FakeTimeProvider _time = new(DateTimeOffset.Parse("2026-12-18T12:00:00Z"));
    private readonly string _tokenPath = Path.Combine(Path.GetTempPath(), $"hub-token-{Guid.NewGuid():N}");
    private readonly FakeHub _hub = new();
    private readonly MailBabysitter _babysitter;
    private string _unread = "m1";
    private string _agents = """[{"key":"x/local_sitter","alias":"babysitter-x","machine":"x"},{"key":"x/local_abc","alias":null,"machine":"x"}]""";

    public MailBabysitterTests()
    {
        File.WriteAllText(_tokenPath, "tok");
        var http = new HttpClient(_hub);
        HubClient Client(AgentIdentity agent) => new(http, new Uri("https://hub.test/"), new HubToken(_tokenPath), new IpcSerializer(), agent);
        _babysitter = new MailBabysitter(Client(AgentIdentity.Create(null, "attention-host")), Client, "X", _time);
        _hub.Reply = r => Json(
            r.Url.Contains("/inbox", StringComparison.Ordinal) ? (_unread.Length > 0 ? $$"""[{"id":"{{_unread}}","from":"cad614/copilot","to":"x/local_abc","text":"hi","createdAt":"2026-12-18T12:00:00Z"}]""" : "[]")
            : r.Url.EndsWith("/api/agents", StringComparison.Ordinal) ? _agents
            : """{"id":"p1","from":"x/attention-host","to":"babysitter-x","text":"","createdAt":"2026-12-18T12:03:00Z"}""");
    }

    public void Dispose() => File.Delete(_tokenPath);

    private static HttpResponseMessage Json(string json) => new(HttpStatusCode.OK) { Content = new StringContent(json, System.Text.Encoding.UTF8, "application/json") };

    private static HubMessage Mail(string id, string to = "x/local_abc") => new() { Id = id, From = "cad614/copilot", To = to, Text = "hi" };

    private async Task ObserveAndWaitAsync(HubMessage mail)
    {
        var check = _babysitter.Observe(mail, CancellationToken.None)!;
        _time.Advance(MailBabysitter.Grace);
        await check;
    }

    private List<SentRequest> Pushes() => _hub.Requests.Where(r => r.Method == "POST").ToList();

    [Theory]
    [InlineData("x/local_abc", "local_abc", true)]
    [InlineData("X/local_abc", "local_abc", true)]
    [InlineData("cad614/local_abc", null, false)]
    [InlineData("x/claude-code/s1", null, false)]
    [InlineData("x/copilot-cli/gusarov", null, false)]
    [InlineData("quotaly-devops", null, true)]
    [InlineData("x", null, false)]
    public void MailToASessionOnThisPc_OrToAnAlias_IsWatched(string to, string? session, bool watched)
    {
        Assert.Equal(session, MailBabysitter.SessionOf(to, "X"));
        Assert.Equal(watched, _babysitter.Observe(Mail("m1", to), CancellationToken.None) is not null);
    }

    [Fact]
    public async Task MailToAnAlias_IsPushedForTheSessionThatHoldsIt()
    {
        _agents = """[{"key":"x/local_sitter","alias":"babysitter-x","machine":"x"},{"key":"x/local_abc","alias":"quotaly-devops","machine":"x"}]""";

        await ObserveAndWaitAsync(Mail("m1", "quotaly-devops"));

        // Most mail is sent to an alias; the holder is looked up, then its inbox is peeked as that session.
        Assert.Contains(_hub.Requests, r => r.Url.Contains("/inbox", StringComparison.Ordinal) && r.AgentLink == SessionLink);
        Assert.StartsWith("PUSH local_abc", JsonNode.Parse(Assert.Single(Pushes()).Body!)!["text"]!.GetValue<string>());
    }

    [Theory]
    [InlineData("""[{"key":"cad614/local_abc","alias":"quotaly-devops","machine":"cad614"}]""")]
    [InlineData("""[{"key":"x/copilot-vscode/gusarov","alias":"quotaly-devops","machine":"x"}]""")]
    [InlineData("[]")]
    public async Task MailToAnAlias_HeldElsewhereOrByNobody_IsLeftAlone(string agents)
    {
        _agents = agents;

        await ObserveAndWaitAsync(Mail("m1", "quotaly-devops"));

        Assert.DoesNotContain(_hub.Requests, r => r.Url.Contains("/inbox", StringComparison.Ordinal));
        Assert.Empty(Pushes());
    }

    [Fact]
    public async Task MailStillUnreadAfterTheGrace_IsPushedThroughTheBabysitter()
    {
        var check = _babysitter.Observe(Mail("m1"), CancellationToken.None)!;
        Assert.Empty(_hub.Requests);
        _time.Advance(MailBabysitter.Grace);
        await check;

        // The inbox is peeked as the session itself, so nothing is marked read.
        var peek = _hub.Requests[0];
        Assert.Equal("https://hub.test/api/messages/inbox?waitSeconds=0&peek=true&scope=agent", peek.Url);
        Assert.Equal(SessionLink, peek.AgentLink);

        var push = Assert.Single(Pushes());
        Assert.Equal("https://hub.test/api/messages", push.Url);
        Assert.Equal("attention-host", push.AgentId);
        var body = JsonNode.Parse(push.Body!)!;
        Assert.Equal("babysitter-x", body["to"]!.GetValue<string>());
        Assert.StartsWith($"PUSH {Session}\n1 unread agent mail", body["text"]!.GetValue<string>());

        // The mail's own text never goes into the push.
        Assert.DoesNotContain("hi", body["text"]!.GetValue<string>().Split('\n')[0]);
    }

    [Theory]
    [InlineData("x/codex/01a28c07-4629-7fb0-9ade-b21c8223c8a8", "codex/01a28c07-4629-7fb0-9ade-b21c8223c8a8", "babysitter-codex-x", "PUSH codex_01a28c07-4629-7fb0-9ade-b21c8223c8a8\n")]
    [InlineData("x/copilot-cli/0203e207-29b8-4dec-9431-2260425128e1", "copilot-cli/0203e207-29b8-4dec-9431-2260425128e1", "babysitter-copilot-x", "PUSH copilot_0203e207-29b8-4dec-9431-2260425128e1\n")]
    public async Task ACodexOrCopilotSession_IsPushedThroughItsOwnBabysitter(string to, string agentId, string alias, string firstLine)
    {
        _agents = $$"""[{"key":"x/codex/sitter","alias":"{{alias}}","machine":"x"},{"key":"x/local_sitter","alias":"babysitter-x","machine":"x"}]""";

        await ObserveAndWaitAsync(Mail("m1", to));

        Assert.Equal(agentId, _hub.Requests[0].AgentId);
        var body = JsonNode.Parse(Assert.Single(Pushes()).Body!)!;
        Assert.Equal(alias, body["to"]!.GetValue<string>());
        Assert.StartsWith(firstLine, body["text"]!.GetValue<string>());
    }

    [Fact]
    public async Task WithOnlyAClaudeBabysitter_ACodexSessionIsNotPushed()
    {
        await ObserveAndWaitAsync(Mail("m1", "x/codex/01a28c07-4629-7fb0-9ade-b21c8223c8a8"));

        Assert.Empty(Pushes());
    }

    [Theory]
    [InlineData(0, 0)]
    [InlineData(1, 1)]
    public async Task ADirectWake_ComesFirst_AndTheBabysitterIsTheFallback(int exit, int pushes)
    {
        _agents = """[{"key":"x/codex/sitter","alias":"babysitter-codex-x","machine":"x"}]""";
        var ran = 0;
        var direct = new DirectWaker(() => new DirectWakeSettings { Codex = true }, (_, _) => { ran++; return Task.FromResult(exit); }, () => "codex.exe", () => null);
        var http = new HttpClient(_hub);
        HubClient Client(AgentIdentity agent) => new(http, new Uri("https://hub.test/"), new HubToken(_tokenPath), new IpcSerializer(), agent);
        var babysitter = new MailBabysitter(Client(AgentIdentity.Create(null, "attention-host")), Client, "X", _time, direct);

        var check = babysitter.Observe(Mail("m1", "x/codex/01a28c07-4629-7fb0-9ade-b21c8223c8a8"), CancellationToken.None)!;
        _time.Advance(MailBabysitter.Grace);
        await check;

        Assert.Equal(1, ran);
        Assert.Equal(pushes, Pushes().Count);
    }

    [Fact]
    public async Task MailTheSessionRead_IsNotPushed()
    {
        _unread = "";

        await ObserveAndWaitAsync(Mail("m1"));

        Assert.Empty(Pushes());
        Assert.Single(_hub.Requests);
    }

    [Fact]
    public async Task WithoutABabysitterSession_NothingIsSent()
    {
        _agents = """[{"key":"x/local_abc","alias":"something-else","machine":"x"}]""";

        await ObserveAndWaitAsync(Mail("m1"));

        Assert.Empty(Pushes());
    }

    [Fact]
    public async Task TheBabysitterIsNotAskedToWakeItself()
    {
        _agents = """[{"key":"x/local_abc","alias":"babysitter-x","machine":"x"}]""";

        await ObserveAndWaitAsync(Mail("m1"));

        Assert.Empty(Pushes());
    }

    [Fact]
    public async Task ASessionIsPushedOncePerCooldown()
    {
        await ObserveAndWaitAsync(Mail("m1"));
        _unread = "m2";
        await ObserveAndWaitAsync(Mail("m2"));
        Assert.Single(Pushes());

        _time.Advance(MailBabysitter.Cooldown);
        _unread = "m3";
        await ObserveAndWaitAsync(Mail("m3"));
        Assert.Equal(2, Pushes().Count);
    }

    [Fact]
    public async Task AFailingHub_DoesNotThrow()
    {
        _hub.Reply = _ => new HttpResponseMessage(HttpStatusCode.InternalServerError) { Content = new StringContent("boom") };

        await ObserveAndWaitAsync(Mail("m1"));

        Assert.Empty(Pushes());
    }

    [Fact]
    public void TheAliasIsPerPc() => Assert.Equal("babysitter-work-pc", MailBabysitter.Alias("WORK-PC"));
}
