using AttentionMcp.Core;

namespace AttentionMcp.Tests;

public sealed class PipeRoundTripTests
{
    [Fact]
    public async Task Client_SubmitsAndReceivesAnswer_AcrossThePipe()
    {
        var endpoint = new AttentionEndpoint($"AttentionMcp-test-{Guid.NewGuid():N}");
        var serializer = new IpcSerializer();
        using var store = new AttentionRequestStore(TimeProvider.System);
        await using var server = new AttentionPipeServer(endpoint, store, serializer);
        server.Start();
        var client = new AttentionClient(endpoint, serializer, launcher: null);

        var submitted = await client.SubmitAsync(
            new AttentionRequest { Kind = AttentionKind.Ask, Title = "Merge?", Options = ["Yes", "No"] },
            CancellationToken.None);
        Assert.True(submitted.Ok);
        var id = submitted.Response!.RequestId;

        var wait = client.WaitAsync(id, 10, CancellationToken.None);
        await Task.Delay(200);
        store.TryResolve(id, AttentionStatus.Answered, "Yes", null, "popup");

        var reply = await wait;
        Assert.Equal(AttentionStatus.Answered, reply.Response!.Status);
        Assert.Equal("Yes", reply.Response.Choice);

        var cancelUnknown = await client.CancelAsync("missing", null, CancellationToken.None);
        Assert.False(cancelUnknown.Ok);
    }

    [Fact]
    public async Task OwnedWait_CancelsTheRequest_WhenTheClientGoesAway()
    {
        var endpoint = new AttentionEndpoint($"AttentionMcp-test-{Guid.NewGuid():N}");
        var serializer = new IpcSerializer();
        using var store = new AttentionRequestStore(TimeProvider.System);
        await using var server = new AttentionPipeServer(endpoint, store, serializer);
        server.Start();
        var client = new AttentionClient(endpoint, serializer, launcher: null);
        var id = (await client.SubmitAsync(new AttentionRequest { Kind = AttentionKind.Ask, Title = "Allow?" }, CancellationToken.None)).Response!.RequestId;

        using var gone = new CancellationTokenSource(TimeSpan.FromMilliseconds(300));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => client.WaitOwnedAsync(id, 30, gone.Token));

        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (store.Get(id)!.Response.Status == AttentionStatus.Pending && DateTime.UtcNow < deadline)
        {
            await Task.Delay(50);
        }

        Assert.Equal(AttentionStatus.Cancelled, store.Get(id)!.Response.Status);
    }

    [Fact]
    public async Task PlainWait_KeepsTheRequest_WhenTheClientGoesAway()
    {
        var endpoint = new AttentionEndpoint($"AttentionMcp-test-{Guid.NewGuid():N}");
        var serializer = new IpcSerializer();
        using var store = new AttentionRequestStore(TimeProvider.System);
        await using var server = new AttentionPipeServer(endpoint, store, serializer);
        server.Start();
        var client = new AttentionClient(endpoint, serializer, launcher: null);
        var id = (await client.SubmitAsync(new AttentionRequest { Kind = AttentionKind.Ask, Title = "Merge?" }, CancellationToken.None)).Response!.RequestId;

        using var gone = new CancellationTokenSource(TimeSpan.FromMilliseconds(300));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => client.WaitAsync(id, 30, gone.Token));
        await Task.Delay(500);

        Assert.Equal(AttentionStatus.Pending, store.Get(id)!.Response.Status);
    }

    [Fact]
    public async Task Client_Throws_WhenHostIsNotRunningAndNoLauncher()
    {
        var client = new AttentionClient(new AttentionEndpoint($"AttentionMcp-none-{Guid.NewGuid():N}"), new IpcSerializer(), null);

        await Assert.ThrowsAsync<AttentionHostUnavailableException>(() => client.PingAsync(true, CancellationToken.None));
    }
}
