using System.Text.Json.Nodes;
using AttentionMcp.Core;
using AttentionMcp.Core.Hub;
using Microsoft.Extensions.Time.Testing;

namespace AttentionMcp.Tests;

public sealed class MailWakeHookTests : IDisposable
{
    private const string Session = "e25903c5-c24e-48ae-845a-a4779505d554";
    private readonly string _dir = Path.Combine(Path.GetTempPath(), $"wake-{Guid.NewGuid():N}");
    private readonly FakeTimeProvider _time = new(DateTimeOffset.Parse("2026-12-18T12:00:00Z"));
    private readonly StringWriter _stderr = new();
    private readonly List<DateTimeOffset> _capNotices = [];

    public void Dispose()
    {
        if (Directory.Exists(_dir))
        {
            Directory.Delete(_dir, recursive: true);
        }
    }

    private MailWakeHook Hook() => new(_dir, _time);

    private Task OnCap(DateTimeOffset resumeAt, CancellationToken _)
    {
        _capNotices.Add(resumeAt);
        return Task.CompletedTask;
    }

    private static Func<TextWriter, CancellationToken, Task<int>> Delivers(int count, string text = "[agent mail from a (x/a), id m1, reply with send_message to=x/a replyTo=m1]\nhello") =>
        async (writer, _) =>
        {
            if (count > 0)
            {
                await writer.WriteLineAsync(text);
            }

            return count;
        };

    [Fact]
    public async Task Mail_GoesToStderr_AndExits2()
    {
        var exit = await Hook().RunAsync(Session, _stderr, Delivers(1), OnCap, CancellationToken.None);

        Assert.Equal(MailWakeHook.WakeExitCode, exit);
        Assert.StartsWith("Agent mail arrived", _stderr.ToString());
        Assert.Contains("hello", _stderr.ToString());
    }

    [Fact]
    public async Task NoMail_ExitsQuietly()
    {
        var exit = await Hook().RunAsync(Session, _stderr, Delivers(0), OnCap, CancellationToken.None);

        Assert.Equal(0, exit);
        Assert.Equal("", _stderr.ToString());
    }

    [Fact]
    public async Task ASecondWaiter_ForTheSameSession_ExitsAtOnce()
    {
        var release = new TaskCompletionSource();
        var first = Hook().RunAsync(Session, _stderr, async (w, ct) => { await release.Task; return 0; }, OnCap, CancellationToken.None);

        var second = await Hook().RunAsync(Session, new StringWriter(), (w, ct) => throw new InvalidOperationException("must not wait"), OnCap, CancellationToken.None);

        Assert.Equal(0, second);
        release.SetResult();
        Assert.Equal(0, await first);

        // The lock is gone with the first waiter, so the next turn end can wait again.
        Assert.Equal(MailWakeHook.WakeExitCode, await Hook().RunAsync(Session, _stderr, Delivers(1), OnCap, CancellationToken.None));
    }

    [Fact]
    public async Task AtTheCap_TellsTheUserOnce_PausesUntilTheOldestWakeIsAnHourOld_ThenWakes()
    {
        for (var i = 0; i < MailWakeHook.MaxWakesPerHour; i++)
        {
            Assert.Equal(MailWakeHook.WakeExitCode, await Hook().RunAsync(Session, new StringWriter(), Delivers(1), OnCap, CancellationToken.None));
            _time.Advance(TimeSpan.FromMinutes(1));
        }

        var paused = Hook().RunAsync(Session, _stderr, Delivers(1), OnCap, CancellationToken.None);
        var resumeAt = DateTimeOffset.Parse("2026-12-18T13:00:00Z");
        Assert.Equal([resumeAt], _capNotices);
        Assert.False(paused.IsCompleted);

        _time.Advance(resumeAt - _time.GetUtcNow() + TimeSpan.FromSeconds(1));
        Assert.Equal(MailWakeHook.WakeExitCode, await paused);
        Assert.Contains("hello", _stderr.ToString());
        Assert.Single(_capNotices);
    }

    [Fact]
    public async Task TheCapNotice_IsSentOncePerPause_EvenAcrossWaiters()
    {
        for (var i = 0; i < MailWakeHook.MaxWakesPerHour; i++)
        {
            await Hook().RunAsync(Session, new StringWriter(), Delivers(1), OnCap, CancellationToken.None);
        }

        using var cancel = new CancellationTokenSource();
        var first = Hook().RunAsync(Session, _stderr, Delivers(1), OnCap, cancel.Token);
        await cancel.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => first);

        using var cancelAgain = new CancellationTokenSource();
        var second = Hook().RunAsync(Session, _stderr, Delivers(1), OnCap, cancelAgain.Token);
        await cancelAgain.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => second);

        Assert.Single(_capNotices);
    }

    [Fact]
    public async Task AFailedCapNotice_StillPauses()
    {
        for (var i = 0; i < MailWakeHook.MaxWakesPerHour; i++)
        {
            await Hook().RunAsync(Session, new StringWriter(), Delivers(1), OnCap, CancellationToken.None);
        }

        var paused = Hook().RunAsync(Session, _stderr, Delivers(1), (_, _) => throw new HubException("The hub is unreachable."), CancellationToken.None);

        Assert.False(paused.IsCompleted);
        _time.Advance(TimeSpan.FromHours(1) + TimeSpan.FromSeconds(1));
        Assert.Equal(MailWakeHook.WakeExitCode, await paused);
    }

    [Theory]
    [InlineData("{\"session_id\":\"abc-1\",\"stop_hook_active\":false}", "env-2", "abc-1")]
    [InlineData("not json", "env-2", "env-2")]
    [InlineData("{\"session_id\":\"../evil\"}", "env-2", "env-2")]
    [InlineData("{\"session_id\":\"../evil\"}", null, null)]
    [InlineData("", "env-2", "env-2")]
    public void SessionId_ComesFromTheHookInput_ThenTheEnvironment_AndIsFileSafe(string input, string? env, string? expected) =>
        Assert.Equal(expected, MailWakeHook.SessionId(input, env));
}

public sealed class WakeHookSettingsTests
{
    private const string Exe = @"C:\Tools\Attention\AttentionMcp.Server.exe";
    private readonly ClaudeCodeSettings _settings = new();

    [Fact]
    public void InstallWake_AddsAnAsyncRewakeStopHook_BesideOtherStopHooks()
    {
        var settings = JsonNode.Parse("""{"hooks":{"Stop":[{"hooks":[{"type":"command","command":"python other.py"}]}]}}""")!.AsObject();

        Assert.True(_settings.InstallWake(settings, Exe));

        var stop = settings["hooks"]!["Stop"]!.AsArray();
        Assert.Equal(2, stop.Count);
        var wake = stop[1]!["hooks"]![0]!;
        Assert.Equal(Exe, wake["command"]!.GetValue<string>());
        Assert.Equal(["wait-mail", "--hook", "--timeout", "86340"], wake["args"]!.AsArray().Select(a => a!.GetValue<string>()));
        Assert.True(wake["asyncRewake"]!.GetValue<bool>());
        Assert.Equal(ClaudeCodeSettings.WakeHookTimeoutSeconds, wake["timeout"]!.GetValue<int>());
        Assert.True(_settings.IsWakeInstalled(settings));
        Assert.False(_settings.InstallWake(settings, Exe));
    }

    [Fact]
    public void InstallWake_AlsoStartsTheWaiterWhenASessionStartsOrResumes()
    {
        var settings = JsonNode.Parse("""{"hooks":{"SessionStart":[{"hooks":[{"type":"command","command":"python other.py"}]}]}}""")!.AsObject();

        _settings.InstallWake(settings, Exe);

        // A restarted session has no waiter until its next turn ends, unless one starts with the session.
        var start = settings["hooks"]!["SessionStart"]!.AsArray();
        Assert.Equal(2, start.Count);
        var wake = start[1]!["hooks"]![0]!;
        Assert.Equal(["wait-mail", "--hook", "--timeout", "86340"], wake["args"]!.AsArray().Select(a => a!.GetValue<string>()));
        Assert.True(wake["asyncRewake"]!.GetValue<bool>());

        Assert.True(_settings.UninstallWake(settings));
        Assert.Single(settings["hooks"]!["SessionStart"]!.AsArray());
        Assert.Null(settings["hooks"]!["Stop"]);
    }

    [Fact]
    public void TheWakeHook_AndTheNotificationHooks_AreInstalledAndRemovedApart()
    {
        var settings = new JsonObject();
        _settings.InstallWake(settings, Exe);
        _settings.Install(settings, Exe, permissionPopups: false);

        Assert.True(_settings.IsWakeInstalled(settings));
        Assert.True(_settings.Uninstall(settings));
        Assert.True(_settings.IsWakeInstalled(settings));
        Assert.False(_settings.IsInstalled(settings));

        Assert.True(_settings.UninstallWake(settings));
        Assert.Null(settings["hooks"]);
    }

    [Fact]
    public void WakeSections_FollowTheWakeHook()
    {
        var instructions = new ClaudeCodeInstructions();
        var body = "<!-- hub-only -->\n<!-- no-wake -->\nstart wait-mail\n<!-- /no-wake -->\n<!-- wake-only -->\nthe hook wakes you\n<!-- /wake-only -->\n<!-- /hub-only -->\n- always";

        Assert.Equal("start wait-mail\n- always", instructions.ForMode(body, hub: true));
        Assert.Equal("the hook wakes you\n- always", instructions.ForMode(body, hub: true, wake: true));
        Assert.Equal("- always", instructions.ForMode(body, hub: false));
    }
}
