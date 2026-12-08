using AttentionMcp.Core;

namespace AttentionMcp.Tests;

public sealed class AttentionOriginTests
{
    [Fact]
    public void Ancestry_StartsWithTheParent_AndHasNoDuplicates()
    {
        if (!OperatingSystem.IsWindows())
        {
            return; // Toolhelp is Windows-only.
        }

        var ancestors = new ProcessAncestry().AncestorsOf(Environment.ProcessId);

        Assert.NotEmpty(ancestors);
        Assert.DoesNotContain(ancestors, a => a.Id == Environment.ProcessId);
        Assert.Equal(ancestors.Count, ancestors.Select(a => a.Id).Distinct().Count());
    }

    [Theory]
    [InlineData("claude-code", "Claude Code")]
    [InlineData("claude-ai", "Claude")]
    [InlineData("github-copilot-developer", "GitHub Copilot")]
    [InlineData("Visual Studio Code", "VS Code")]
    [InlineData("my-agent", "my-agent")]
    public void AgentNames_AreFriendly(string client, string expected) =>
        Assert.Equal(expected, OriginProvider.Friendly(client));

    [Fact]
    public void Origin_SurvivesThePipeSerializer()
    {
        var serializer = new IpcSerializer();
        var request = new AttentionRequest
        {
            Title = "x",
            Origin = new AttentionOrigin { Agent = "Claude Code", Processes = [new OriginProcess(42, DateTimeOffset.Parse("2026-12-08T10:00:00Z"))] },
        };

        var copy = serializer.Deserialize<AttentionRequest>(serializer.Serialize(request));

        Assert.Equal("Claude Code", copy.Origin!.Agent);
        Assert.Equal(42, copy.Origin.Processes.Single().Id);
        Assert.Equal(request.Origin.Processes[0].StartedAt, copy.Origin.Processes[0].StartedAt);
    }
}

public sealed class SessionLinksTests
{
    [Theory]
    [InlineData("claude://code/continue?session=local_eb7471f3-3bdc-4c52-b013-2741686e5c60", true)]
    [InlineData("claude://code/continue?session=local_x&evil=1", false)]
    [InlineData("claude://code/continue?session=../x", false)]
    [InlineData("https://example.com/?session=local_x", false)]
    [InlineData("file:///C:/Windows/System32/calc.exe", false)]
    [InlineData(null, false)]
    public void OnlyDesktopSessionLinksAreAllowed(string? link, bool allowed) =>
        Assert.Equal(allowed, SessionLinks.IsAllowed(link));

    [Fact]
    public void FromEnvironment_BuildsTheLink_OnlyForAValidId()
    {
        var saved = Environment.GetEnvironmentVariable(SessionLinks.ClaudeDesktopSessionVariable);
        try
        {
            Environment.SetEnvironmentVariable(SessionLinks.ClaudeDesktopSessionVariable, "local_abc-123");
            Assert.Equal("claude://code/continue?session=local_abc-123", SessionLinks.FromEnvironment());

            Environment.SetEnvironmentVariable(SessionLinks.ClaudeDesktopSessionVariable, "local_abc&x=1");
            Assert.Null(SessionLinks.FromEnvironment());
        }
        finally
        {
            Environment.SetEnvironmentVariable(SessionLinks.ClaudeDesktopSessionVariable, saved);
        }
    }
}
