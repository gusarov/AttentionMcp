using AttentionMcp.Core.Hub;

namespace AttentionMcp.Tests;

public sealed class DirectWakerTests
{
    private const string Thread = "01a28c07-4629-7fb0-9ade-b21c8223c8a8";
    private const string CopilotSession = "0203e207-29b8-4dec-9431-2260425128e1";
    private readonly DirectWakeSettings _settings = new();
    private readonly List<WakeCommand> _ran = [];
    private int _exit;

    private DirectWaker Waker(string? codex = @"C:\app\codex.exe", string? copilot = @"C:\npm\copilot.cmd") =>
        new(() => _settings, (command, _) => { _ran.Add(command); return Task.FromResult(_exit); }, () => codex, () => copilot);

    private static WakeTarget Target(string to) => HarnessSessions.TargetOf(to, "X")!;

    [Fact]
    public async Task OffByDefault_NothingRuns()
    {
        Assert.False(await Waker().WakeAsync(Target("x/codex/" + Thread), CancellationToken.None));
        Assert.False(await Waker().WakeAsync(Target("x/copilot-cli/" + CopilotSession), CancellationToken.None));
        Assert.Empty(_ran);
    }

    [Fact]
    public async Task Codex_IsResumedByThreadId_WithTheAttentionToolsApproved()
    {
        _settings.Codex = true;

        Assert.True(await Waker().WakeAsync(Target("x/codex/" + Thread), CancellationToken.None));

        var command = Assert.Single(_ran);
        Assert.Equal(@"C:\app\codex.exe", command.File);
        Assert.Equal(["exec", "resume", "--skip-git-repo-check", "-c", "mcp_servers.attention.default_tools_approval_mode=\"approve\"", Thread, DirectWaker.Prompt], command.Arguments);
    }

    [Fact]
    public async Task Copilot_IsResumedBySessionId_AllowedOnlyTheAttentionTools()
    {
        _settings.Copilot = true;

        Assert.True(await Waker().WakeAsync(Target("x/copilot-cli/" + CopilotSession), CancellationToken.None));

        Assert.Equal(["--resume", CopilotSession, "-p", DirectWaker.Prompt, "--allow-tool", "attention", "-s"], Assert.Single(_ran).Arguments);
    }

    [Fact]
    public async Task AFailedRun_IsNotAWake()
    {
        _settings.Copilot = true;
        _exit = 1; // e.g. the session is open in another Copilot process

        Assert.False(await Waker().WakeAsync(Target("x/copilot-cli/" + CopilotSession), CancellationToken.None));
    }

    [Fact]
    public void AClaudeSession_OrAMissingProgram_HasNoCommand()
    {
        _settings.Codex = _settings.Copilot = true;

        Assert.Null(Waker().CommandFor(Target("x/local_abc")));
        Assert.Null(Waker(codex: null).CommandFor(Target("x/codex/" + Thread)));
    }

    [Fact]
    public void AConfiguredPath_WinsOverTheInstalledProgram()
    {
        _settings.Codex = true;
        _settings.CodexPath = @"D:\tools\codex.exe";

        Assert.Equal(@"D:\tools\codex.exe", Waker().CommandFor(Target("x/codex/" + Thread))!.File);
    }
}
