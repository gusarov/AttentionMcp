using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace AttentionMcp.Core.Hub;

/// <summary>
/// <c>wait-mail --hook</c>, run by an <c>asyncRewake</c> Stop hook: Claude Code starts it at every turn end and wakes the
/// idle session when it exits with code 2, showing it what was written to stderr. One waiter per session (a lock file),
/// and at most <see cref="MaxWakesPerHour"/> wakes an hour, so two agents answering each other can't keep a session busy:
/// at the cap the waiter tells the user once (<c>onCap</c>) and pauses until the oldest wake is an hour old.
/// Claude Code kills the hook when the session ends, so a dead session never marks mail read.
/// </summary>
public sealed partial class MailWakeHook
{
    public const int WakeExitCode = 2;
    public const int MaxWakesPerHour = 20;

    private readonly string _stateDirectory;
    private readonly TimeProvider _time;

    public MailWakeHook(string stateDirectory, TimeProvider time)
    {
        _stateDirectory = stateDirectory;
        _time = time;
    }

    public static string DefaultStateDirectory => Path.Combine(Path.GetTempPath(), "AttentionMcp", "wait-mail");

    /// <summary>The session id from the hook's stdin JSON, else from the environment; null when neither is usable.</summary>
    public static string? SessionId(string? hookInput, string? environmentSessionId)
    {
        string? fromInput = null;
        if (!string.IsNullOrWhiteSpace(hookInput))
        {
            try
            {
                using var document = JsonDocument.Parse(hookInput);
                if (document.RootElement.ValueKind == JsonValueKind.Object
                    && document.RootElement.TryGetProperty("session_id", out var id)
                    && id.ValueKind == JsonValueKind.String)
                {
                    fromInput = id.GetString();
                }
            }
            catch (JsonException ex)
            {
                // Tolerable: the environment still names the session.
                Trace.TraceWarning($"wait-mail --hook: the hook input isn't JSON: {ex}");
            }
        }

        return new[] { fromInput, environmentSessionId }.FirstOrDefault(s => s is not null && SafeId().IsMatch(s));
    }

    /// <param name="wait">Waits for mail, writes it to the writer and returns how many messages it delivered.</param>
    /// <param name="onCap">Tells the user the session hit the cap and until when it pauses; called once per pause.</param>
    /// <returns>The hook's exit code: <see cref="WakeExitCode"/> when mail was written to <paramref name="stderr"/>, else 0.</returns>
    public async Task<int> RunAsync(
        string sessionId,
        TextWriter stderr,
        Func<TextWriter, CancellationToken, Task<int>> wait,
        Func<DateTimeOffset, CancellationToken, Task> onCap,
        CancellationToken cancellationToken)
    {
        Directory.CreateDirectory(_stateDirectory);
        var lockPath = Path.Combine(_stateDirectory, sessionId + ".lock");
        FileStream held;
        try
        {
            held = new FileStream(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None, 1, FileOptions.DeleteOnClose);
        }
        catch (IOException ex)
        {
            // Expected at most turn ends: this session's waiter from an earlier turn is still waiting.
            Trace.TraceInformation($"wait-mail --hook: a waiter for {sessionId} is already running: {ex.Message}");
            return 0;
        }

        await using (held.ConfigureAwait(false))
        {
            var wakesPath = Path.Combine(_stateDirectory, sessionId + ".wakes");
            var recent = RecentWakes(wakesPath);
            if (recent.Count >= MaxWakesPerHour)
            {
                // Mail stays unread on the hub meanwhile, and check_inbox still reads it.
                var resumeAt = recent.Min().AddHours(1);
                Trace.TraceWarning($"wait-mail --hook: {sessionId} was woken {recent.Count} times in the last hour; pausing until {resumeAt:O}.");
                await NotifyCapOnceAsync(sessionId, resumeAt, onCap, cancellationToken).ConfigureAwait(false);
                var pause = resumeAt - _time.GetUtcNow();
                if (pause > TimeSpan.Zero)
                {
                    await Task.Delay(pause, _time, cancellationToken).ConfigureAwait(false);
                }

                recent = RecentWakes(wakesPath);
            }

            var buffer = new StringWriter();
            await buffer.WriteLineAsync("Agent mail arrived; the attention Stop hook woke this session. Handle each message:").ConfigureAwait(false);
            if (await wait(buffer, cancellationToken).ConfigureAwait(false) == 0)
            {
                return 0;
            }

            recent.Add(_time.GetUtcNow());
            await File.WriteAllLinesAsync(wakesPath, recent.Select(t => t.ToString("O", CultureInfo.InvariantCulture)), cancellationToken).ConfigureAwait(false);
            await stderr.WriteAsync(buffer.ToString()).ConfigureAwait(false);
            await stderr.FlushAsync(cancellationToken).ConfigureAwait(false);
            return WakeExitCode;
        }
    }

    /// <summary>One notice per pause: a later waiter of the same pause (after a restart, say) stays quiet.</summary>
    private async Task NotifyCapOnceAsync(string sessionId, DateTimeOffset resumeAt, Func<DateTimeOffset, CancellationToken, Task> onCap, CancellationToken cancellationToken)
    {
        var cappedPath = Path.Combine(_stateDirectory, sessionId + ".capped");
        var stamp = resumeAt.ToString("O", CultureInfo.InvariantCulture);
        if (File.Exists(cappedPath) && File.ReadAllText(cappedPath).Trim() == stamp)
        {
            return;
        }

        File.WriteAllText(cappedPath, stamp);
        try
        {
            await onCap(resumeAt, cancellationToken).ConfigureAwait(false);
        }
        catch (HubException ex)
        {
            // Tolerable: the notice is a courtesy; the pause and the unread mail are unaffected.
            Trace.TraceWarning($"wait-mail --hook: could not send the wake cap notice: {ex}");
        }
    }

    private List<DateTimeOffset> RecentWakes(string path)
    {
        if (!File.Exists(path))
        {
            return [];
        }

        var hourAgo = _time.GetUtcNow().AddHours(-1);
        return File.ReadAllLines(path)
            .Select(line => DateTimeOffset.TryParse(line, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var at) ? at : (DateTimeOffset?)null)
            .OfType<DateTimeOffset>()
            .Where(at => at > hourAgo)
            .ToList();
    }

    // A session id becomes a file name.
    [GeneratedRegex(@"^[A-Za-z0-9-]{1,64}\z")]
    private static partial Regex SafeId();
}
