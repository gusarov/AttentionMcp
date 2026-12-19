using System.Text.Json.Nodes;
using AttentionMcp.Core.Hub;

namespace AttentionMcp.Tests;

public sealed class HarnessSessionsTests
{
    private const string Thread = "01a28c07-4629-7fb0-9ade-b21c8223c8a8";
    private const string CopilotSession = "0203e207-29b8-4dec-9431-2260425128e1";

    private static Func<string, string?> Env(string? session, string? folder = null) => name => name switch
    {
        HarnessSessions.CopilotSessionVariable => session,
        HarnessSessions.CopilotFolderVariable => folder,
        _ => null,
    };

    [Fact]
    public void ACopilotCliSession_IsItsOwnAgent_NamedByAccountAndFolder()
    {
        var agent = HarnessSessions.CopilotSession("copilot-cli/gusarov", Env(CopilotSession, @"C:\src\Shop"))!;

        Assert.Equal("copilot-cli/" + CopilotSession, agent.Id);
        Assert.Equal("copilot-cli", agent.Client);
        Assert.Equal("Copilot CLI (gusarov) · Shop", agent.Title);
    }

    [Theory]
    [InlineData("copilot-cli/gusarov", null)]
    [InlineData("copilot-cli/gusarov", "not a session id")]
    [InlineData("copilot-vscode/gusarov", CopilotSession)]
    [InlineData("codex/gusarov", CopilotSession)]
    public void WithoutAKnownCopilotCliSession_TheAccountStaysTheAgent(string agentId, string? session) =>
        Assert.Null(HarnessSessions.CopilotSession(agentId, Env(session)));

    [Fact]
    public void ACodexThread_IsItsOwnAgent_ReadFromTheToolCall()
    {
        var meta = new JsonObject
        {
            ["threadId"] = Thread,
            ["sessionId"] = Thread,
            ["x-codex-turn-metadata"] = new JsonObject { ["workspaces"] = new JsonObject { [@"C:\src\Shop"] = new JsonObject { ["has_changes"] = false } } },
        };

        var agent = HarnessSessions.CodexSession("codex/gusarov", meta)!;

        Assert.Equal("codex/" + Thread, agent.Id);
        Assert.Equal("codex", agent.Client);
        Assert.Equal("Codex (gusarov) · Shop", agent.Title);
    }

    [Fact]
    public void ACallThatDoesNotNameACodexThread_KeepsTheAccount()
    {
        Assert.Null(HarnessSessions.CodexSession("codex/gusarov", null));
        Assert.Null(HarnessSessions.CodexSession("codex/gusarov", new JsonObject { ["threadId"] = "nope" }));
        Assert.Null(HarnessSessions.CodexSession("codex/gusarov", new JsonObject { ["threadId"] = 5 }));
        Assert.Null(HarnessSessions.CodexSession("copilot-cli/gusarov", new JsonObject { ["threadId"] = Thread }));
    }

    [Theory]
    [InlineData("x/local_abc", Harness.Claude, "local_abc", "babysitter-x")]
    [InlineData("X/codex/" + Thread, Harness.Codex, "codex_" + Thread, "babysitter-codex-x")]
    [InlineData("x/copilot-cli/" + CopilotSession, Harness.Copilot, "copilot_" + CopilotSession, "babysitter-copilot-x")]
    public void ASessionOnThisPc_HasABabysitterOfItsOwnKind(string to, Harness harness, string pushId, string alias)
    {
        var target = HarnessSessions.TargetOf(to, "X")!;

        Assert.Equal(harness, target.Harness);
        Assert.Equal(pushId, target.PushId);
        Assert.Equal(alias, target.Alias);
        Assert.NotEmpty(target.Identity.Headers());
    }

    [Theory]
    [InlineData("cad614/codex/" + Thread)]
    [InlineData("x/codex/gusarov")]
    [InlineData("x/copilot-cli/gusarov")]
    [InlineData("x/copilot-vscode/" + CopilotSession)]
    [InlineData("x/claude-code/s1")]
    [InlineData("quotaly-devops")]
    [InlineData("x")]
    public void OtherAddresses_AreNotWoken(string to) => Assert.Null(HarnessSessions.TargetOf(to, "X"));

    [Fact]
    public void APushId_NamesTheSameSessionAsItsKey()
    {
        Assert.Equal(HarnessSessions.TargetOf("x/codex/" + Thread, "X"), HarnessSessions.FromPushId("codex_" + Thread, "X"));
        Assert.Equal(Harness.Copilot, HarnessSessions.FromPushId(" copilot_" + CopilotSession, "X")!.Harness);
        Assert.Null(HarnessSessions.FromPushId("local_abc", "X"));
        Assert.Null(HarnessSessions.FromPushId("codex_nope", "X"));
        Assert.Null(HarnessSessions.FromPushId(null, "X"));
    }
}
