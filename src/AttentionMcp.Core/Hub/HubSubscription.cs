using System.Diagnostics;

namespace AttentionMcp.Core.Hub;

/// <summary>
/// Keeps the hub's event stream open: reconnects with backoff after a drop and resumes from the last sequence seen,
/// so the hub replays what was missed (or sends a fresh snapshot when that is too old).
/// </summary>
public sealed class HubSubscription
{
    private static readonly TimeSpan[] Backoff =
        [TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(30)];

    private readonly HubClient _client;
    private readonly TimeProvider _time;

    public HubSubscription(HubClient client, TimeProvider time)
    {
        _client = client;
        _time = time;
    }

    /// <summary>Raised for every event, in order, on the subscription's thread.</summary>
    public event EventHandler<HubEvent>? EventReceived;

    /// <summary>Raised when the stream connects (null) or drops (the failure, or null when the hub closed it cleanly).</summary>
    public event EventHandler<HubConnectionState>? StateChanged;

    public long? LastSequence { get; private set; }

    public bool IsConnected { get; private set; }

    /// <summary>Runs until cancelled.</summary>
    public async Task RunAsync(CancellationToken cancellationToken)
    {
        var failures = 0;
        while (!cancellationToken.IsCancellationRequested)
        {
            HubException? failure = null;
            try
            {
                await foreach (var hubEvent in _client.StreamAsync(LastSequence, cancellationToken).ConfigureAwait(false))
                {
                    if (!IsConnected)
                    {
                        SetState(true, null);
                    }

                    failures = 0;
                    if (hubEvent.Sequence is { } sequence)
                    {
                        LastSequence = sequence;
                    }

                    EventReceived?.Invoke(this, hubEvent);
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex) when (ex is HubException or IOException)
            {
                // Tolerable: the stream is retried below; the state change carries the failure to the tray.
                Trace.TraceWarning($"Hub stream dropped: {ex}");
                failure = ex as HubException ?? new HubException("The hub stream was interrupted.", inner: ex);
            }

            SetState(false, failure);
            var delay = Backoff[Math.Min(failures++, Backoff.Length - 1)];
            try
            {
                await Task.Delay(delay, _time, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                break;
            }
        }

        if (IsConnected)
        {
            SetState(false, null);
        }
    }

    private void SetState(bool connected, HubException? failure)
    {
        IsConnected = connected;
        StateChanged?.Invoke(this, new HubConnectionState(connected, failure));
    }
}

public sealed record HubConnectionState(bool Connected, HubException? Failure);
