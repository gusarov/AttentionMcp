using AttentionMcp.Core;
using Microsoft.Extensions.Time.Testing;

namespace AttentionMcp.Tests;

public sealed class LoopGuardTests : IDisposable
{
    private static readonly TimeSpan TestTimeout = TimeSpan.FromSeconds(5);

    private readonly FakeTimeProvider _time = new(DateTimeOffset.Parse("2026-12-08T12:00:00Z"));
    private readonly LoopGuardSettings _settings = new();
    private readonly AttentionRequestStore _store;
    private readonly LoopGuard _guard;

    public LoopGuardTests()
    {
        _store = new AttentionRequestStore(_time);
        _guard = new LoopGuard(_store, _time, () => _settings);
    }

    public void Dispose()
    {
        _guard.Dispose();
        _store.Dispose();
    }

    [Fact]
    public async Task NotifyFlood_RaisesOneAlert_AndHoldsCallsUntilHoldExpires()
    {
        await AllowNotifies("s1", 5);

        var tripping = _guard.CheckAsync(Notify("s1"), CancellationToken.None);
        var next = _guard.CheckAsync(Notify("s1"), CancellationToken.None);

        Assert.False(tripping.IsCompleted);
        Assert.Equal(2, _guard.HeldCalls);
        Assert.Single(Alerts());
        Assert.True((await _guard.CheckAsync(Notify("s2"), CancellationToken.None)).Allowed);

        _time.Advance(TimeSpan.FromSeconds(_settings.HoldSeconds + 1));

        var verdict = await tripping.WaitAsync(TestTimeout);
        Assert.False(verdict.Allowed);
        Assert.StartsWith(LoopGuard.ErrorPrefix, verdict.Error);
        Assert.False((await next.WaitAsync(TestTimeout)).Allowed);
        Assert.Single(Alerts());
    }

    [Fact]
    public async Task Release_LetsHeldCallThrough_AndLiftsLimits()
    {
        await AllowNotifies("s1", 5);
        var held = _guard.CheckAsync(Notify("s1"), CancellationToken.None);

        _store.TryResolve(Alerts().Single().Request.Id, AttentionStatus.Answered, LoopGuard.ReleaseChoice, null, "popup");

        Assert.True((await held.WaitAsync(TestTimeout)).Allowed);
        await AllowNotifies("s1", 20);
    }

    [Fact]
    public async Task RepeatedTrips_EscalateFromMuteToBlock()
    {
        await TripAndExpireHold("s1");
        _time.Advance(TimeSpan.FromMinutes(_settings.FirstMuteMinutes));
        await TripAndExpireHold("s1");
        _time.Advance(TimeSpan.FromMinutes(_settings.RepeatMuteMinutes));
        var verdict = await TripAndExpireHold("s1");

        Assert.Contains("blocked", verdict.Error);
        Assert.Equal("Loop guard: session blocked", Alerts().Single().Request.Title);
    }

    [Fact]
    public async Task AbandonedHeldCall_IsNotAdmittedOnRelease()
    {
        await AllowNotifies("s1", 5);
        using var abandon = new CancellationTokenSource();
        var held = _guard.CheckAsync(Notify("s1"), abandon.Token);

        await abandon.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => held.WaitAsync(TestTimeout));
        Assert.Equal(0, _guard.HeldCalls);
    }

    [Fact]
    public async Task Dispose_RejectsHeldCalls()
    {
        await AllowNotifies("s1", 5);
        var held = _guard.CheckAsync(Notify("s1"), CancellationToken.None);

        _guard.Dispose();

        Assert.False((await held.WaitAsync(TestTimeout)).Allowed);
    }

    [Fact]
    public async Task TooManyPendingAsks_IsRejectedImmediately_WithoutTripping()
    {
        _store.Submit(Ask("s1"));
        _store.Submit(Ask("s1"));

        var verdict = await _guard.CheckAsync(Ask("s1"), CancellationToken.None);

        Assert.False(verdict.Allowed);
        Assert.Contains("unanswered", verdict.Error);
        Assert.Empty(Alerts());
    }

    [Fact]
    public void DismissStreak_Trips_AndBlockChoiceCancelsPendingAsks()
    {
        for (var i = 0; i < _settings.DismissStreak; i++)
        {
            _store.TryResolve(_store.Submit(Ask("s1")).Request.Id, AttentionStatus.Dismissed, null, null, "popup");
        }

        var pending = _store.Submit(Ask("s1")).Request.Id;
        _store.TryResolve(Alerts().Single().Request.Id, AttentionStatus.Answered, LoopGuard.BlockChoice, null, "popup");

        Assert.Equal(AttentionStatus.Cancelled, _store.Get(pending)!.Response.Status);
    }

    [Fact]
    public async Task HarnessRequests_AreNeitherCountedNorHeld()
    {
        for (var i = 0; i < 20; i++)
        {
            Assert.True((await _guard.CheckAsync(Ask("hooks") with { FromHarness = true }, CancellationToken.None)).Allowed);
            Assert.True((await _guard.CheckAsync(Notify("hooks") with { FromHarness = true }, CancellationToken.None)).Allowed);
        }

        Assert.Empty(Alerts());
        await AllowNotifies("hooks", _settings.NotifyPerMinute);
    }

    private async Task AllowNotifies(string session, int count)
    {
        for (var i = 0; i < count; i++)
        {
            Assert.True((await _guard.CheckAsync(Notify(session), CancellationToken.None)).Allowed);
        }
    }

    private async Task<GuardVerdict> TripAndExpireHold(string session)
    {
        await AllowNotifies(session, _settings.NotifyPerMinute);
        var held = _guard.CheckAsync(Notify(session), CancellationToken.None);
        _time.Advance(TimeSpan.FromSeconds(_settings.HoldSeconds + 1));
        var verdict = await held.WaitAsync(TestTimeout);
        Assert.False(verdict.Allowed);
        return verdict;
    }

    private List<AttentionRecord> Alerts() =>
        _store.List(pendingOnly: true).Where(r => r.Request.IsSystem).ToList();

    private static AttentionRequest Notify(string session) =>
        new() { Kind = AttentionKind.Notify, Title = "done", Session = session };

    private static AttentionRequest Ask(string session) =>
        new() { Kind = AttentionKind.Ask, Title = "ok?", Options = ["Yes"], Session = session };
}
