using AttentionMcp.Core;
using Microsoft.Extensions.Time.Testing;

namespace AttentionMcp.Tests;

public sealed class AttentionRequestStoreTests
{
    private readonly FakeTimeProvider _time = new(DateTimeOffset.Parse("2026-12-07T12:00:00Z"));

    [Fact]
    public async Task WaitAsync_ReturnsAnswer_WhenResolvedWhileWaiting()
    {
        using var store = new AttentionRequestStore(_time);
        var id = store.Submit(Ask()).Request.Id;

        var wait = store.WaitAsync(id, TimeSpan.FromMinutes(5), CancellationToken.None);
        Assert.True(store.TryResolve(id, AttentionStatus.Answered, "Approve", "ship it", "popup"));

        var response = await wait;
        Assert.Equal(AttentionStatus.Answered, response!.Status);
        Assert.Equal("Approve", response.Choice);
        Assert.Equal("ship it", response.Text);
    }

    [Fact]
    public async Task Timeout_ResolvesWithDefaultOption()
    {
        using var store = new AttentionRequestStore(_time);
        var id = store.Submit(Ask() with { TimeoutSeconds = 30, DefaultOption = "Reject" }).Request.Id;

        _time.Advance(TimeSpan.FromSeconds(31));

        var response = await store.WaitAsync(id, TimeSpan.Zero, CancellationToken.None);
        Assert.Equal(AttentionStatus.TimedOut, response!.Status);
        Assert.Equal("Reject", response.Choice);
    }

    [Fact]
    public void Submit_WithSameReplaceKey_KeepsOnlyTheNewest_AndRestartsTheTimeout()
    {
        using var store = new AttentionRequestStore(_time);
        var resolved = new List<AttentionRecord>();
        store.Resolved += (_, r) => resolved.Add(r);
        var notice = new AttentionRequest { Kind = AttentionKind.Notify, Title = "Claude finished", ReplaceKey = "stop:s1", TimeoutSeconds = 60 };

        var first = store.Submit(notice).Request.Id;
        var read = store.Submit(notice).Request.Id;
        store.TryResolve(read, AttentionStatus.Acknowledged, null, null, "popup");
        _time.Advance(TimeSpan.FromSeconds(50));
        var latest = store.Submit(notice).Request.Id;
        var unrelated = store.Submit(notice with { ReplaceKey = "stop:s2" }).Request.Id;

        Assert.Equal([unrelated, latest], store.List().Select(r => r.Request.Id));
        Assert.Null(store.Get(first));
        Assert.Contains(resolved, r => r.Request.Id == first && r.Response is { Status: AttentionStatus.Cancelled, Channel: "replaced" });

        _time.Advance(TimeSpan.FromSeconds(20));
        Assert.Equal(AttentionStatus.Pending, store.Get(latest)!.Response.Status);
        _time.Advance(TimeSpan.FromSeconds(41));
        Assert.Equal(AttentionStatus.TimedOut, store.Get(latest)!.Response.Status);
    }

    [Fact]
    public void TryResolve_OnlyFirstResolutionWins()
    {
        using var store = new AttentionRequestStore(_time);
        var id = store.Submit(Ask()).Request.Id;

        Assert.True(store.TryResolve(id, AttentionStatus.Answered, "Approve", null, "toast"));
        Assert.False(store.TryResolve(id, AttentionStatus.Cancelled, null, null, "agent"));
        Assert.Equal("toast", store.Get(id)!.Response.Channel);
    }

    [Fact]
    public void Load_CancelsAsksLeftPending_ButKeepsUnreadNotifications()
    {
        using var store = new AttentionRequestStore(_time);
        var ask = new AttentionRecord(Ask() with { Id = "a1" }, new AttentionResponse { RequestId = "a1" });
        var note = new AttentionRecord(
            new AttentionRequest { Id = "n1", Kind = AttentionKind.Notify, Title = "done" },
            new AttentionResponse { RequestId = "n1" });

        store.Load([ask, note]);

        Assert.Equal(AttentionStatus.Cancelled, store.Get("a1")!.Response.Status);
        Assert.Equal(AttentionStatus.Pending, store.Get("n1")!.Response.Status);
    }

    [Fact]
    public void History_TrimsOldestResolved_NeverPending()
    {
        using var store = new AttentionRequestStore(_time, historyLimit: 2);
        var pending = store.Submit(Ask()).Request.Id;
        var resolved = store.Submit(Ask()).Request.Id;
        store.TryResolve(resolved, AttentionStatus.Dismissed, null, null, "popup");

        store.Submit(Ask());

        Assert.NotNull(store.Get(pending));
        Assert.Null(store.Get(resolved));
    }

    [Fact]
    public void Submit_ClampsHugeTimeout_SoTheTimerCanBeCreated()
    {
        using var store = new AttentionRequestStore(_time);

        var record = store.Submit(Ask() with { TimeoutSeconds = int.MaxValue });

        Assert.Equal(AttentionRequestStore.MaxTimeoutSeconds, record.Request.TimeoutSeconds);
    }

    private static AttentionRequest Ask() => new()
    {
        Kind = AttentionKind.Ask,
        Title = "Deploy?",
        Options = ["Approve", "Reject"],
    };
}
