using AttentionMcp.Core;
using AttentionMcp.Core.Hub;

namespace AttentionMcp.Tests;

public sealed class SessionTitlesTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"sessions-{Guid.NewGuid():N}");

    public SessionTitlesTests() => Directory.CreateDirectory(Path.Combine(_root, "account", "org"));

    public void Dispose() => Directory.Delete(_root, recursive: true);

    private void Write(string session, string json) => File.WriteAllText(Path.Combine(_root, "account", "org", session + ".json"), json);

    [Fact]
    public void ADesktopSessionsTitle_IsReadFromTheAppsSessionFile()
    {
        Write("local_abc", """{"sessionId":"local_abc","title":"Quotaly DevOps","titleSource":"user"}""");
        Write("local_ru", """{"title":"Бот в чате  для бабушки\n"}""");

        Assert.Equal("Quotaly DevOps", SessionTitles.OfDesktopSession("local_abc", _root));
        Assert.Equal("Бот в чате для бабушки", SessionTitles.OfDesktopSession("local_ru", _root));
    }

    [Theory]
    [InlineData("local_missing")]
    [InlineData("local_broken")]
    [InlineData("local_untitled")]
    [InlineData("..\\local_abc")]
    public void WithoutAReadableTitle_ThereIsNone(string session)
    {
        Write("local_broken", "{ not json");
        Write("local_untitled", """{"title":null}""");

        Assert.Null(SessionTitles.OfDesktopSession(session, _root));
        Assert.Null(SessionTitles.OfDesktopSession("local_abc", Path.Combine(_root, "no-such-folder")));
    }

    [Theory]
    [InlineData(@"C:\Users\me\source\repos\AttentionMcp", "AttentionMcp")]
    [InlineData(@"C:\Users\me\source\repos\Quotaly\.claude\worktrees\unruffled-feynman-ba50c9", "Quotaly")]
    [InlineData("/home/me/src/ru-tunnel/", "ru-tunnel")]
    public void OtherSessions_UseTheirFoldersName_OrTheRepositorysForAWorktree(string directory, string name) =>
        Assert.Equal(name, SessionTitles.FolderName(directory));

    [Fact]
    public void ATitle_IsOneLine_AndCapped()
    {
        Assert.Null(SessionTitles.Clean(" \r\n "));
        Assert.Equal("a b", SessionTitles.Clean("a\tb"));
        Assert.Equal(SessionTitles.MaxLength, SessionTitles.Clean(new string('x', 500))!.Length);
    }

    [Fact]
    public void TheTitleHeader_IsPercentEncoded_AndNeverChangesTheKey()
    {
        var agent = AgentIdentity.Create("claude://code/continue?session=local_abc", null, "CRA: баланс");

        var headers = agent.Headers().ToDictionary(h => h.Key, h => h.Value);

        Assert.Equal("claude://code/continue?session=local_abc", headers[AgentIdentity.LinkHeader]);
        Assert.Equal("CRA%3A%20%D0%B1%D0%B0%D0%BB%D0%B0%D0%BD%D1%81", headers[AgentIdentity.TitleHeader]);
        Assert.Equal("CRA: баланс", Uri.UnescapeDataString(headers[AgentIdentity.TitleHeader]));
        Assert.Equal("x/local_abc", HostMailSignal.AgentKey("X", agent));

        // No title, no header: the hub then keeps the title it has.
        Assert.DoesNotContain(AgentIdentity.Create(null, "attention-host").Headers(), h => h.Key == AgentIdentity.TitleHeader);
        Assert.Empty(AgentIdentity.Create(null, "not valid!", "title").Headers());
    }

    [Theory]
    [InlineData("copilot-cli/gusarov", "Copilot CLI (gusarov)")]
    [InlineData("copilot-vscode/dmitry-gusarov-soti", "Copilot in VS Code (dmitry-gusarov-soti)")]
    [InlineData("copilot-vs/gusarov", "Copilot in Visual Studio (gusarov)")]
    [InlineData("my-bot", "my-bot")]
    public void ACopilotBridge_NamesItsAppAndAccount(string agentId, string title) =>
        Assert.Equal(title, CopilotSettings.Title(agentId));

    [Theory]
    [InlineData("claude://code/continue?session=local_abc", null, "claude-code")]
    [InlineData(null, "claude-code/e25903c5", "claude-code")]
    [InlineData(null, "codex/gusarov", "codex")]
    [InlineData(null, "copilot-cli/dmitry-gusarov-soti", "copilot-cli")]
    [InlineData(null, "attention-host", "attention-host")]
    public void EveryAgent_SaysWhatKindItIs(string? link, string? id, string client)
    {
        var headers = AgentIdentity.Create(link, id).Headers().ToDictionary(h => h.Key, h => h.Value);

        Assert.Equal(client, headers[AgentIdentity.ClientHeader]);
    }

    [Fact]
    public void NoIdentity_SendsNoKind()
    {
        Assert.Empty(AgentIdentity.None.Headers());
        Assert.Empty(AgentIdentity.Create("https://evil.test", "not valid!").Headers());
    }
}
