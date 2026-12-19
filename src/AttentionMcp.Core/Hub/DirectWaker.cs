using System.ComponentModel;
using System.Diagnostics;
using Microsoft.Win32;

namespace AttentionMcp.Core.Hub;

/// <summary>
/// Which sessions the desktop app may wake itself, by resuming them from the command line. Off by default: the usual way
/// is a babysitter session the user opened in that program. With both, the command line is tried first.
/// </summary>
public sealed class DirectWakeSettings
{
    public bool Codex { get; set; }

    public bool Copilot { get; set; }

    /// <summary>The Codex program to run; empty means the one inside the installed Codex desktop app.</summary>
    public string? CodexPath { get; set; }

    /// <summary>The Copilot CLI program to run; empty means <c>copilot</c> from PATH.</summary>
    public string? CopilotPath { get; set; }
}

public sealed record WakeCommand(string File, IReadOnlyList<string> Arguments);

/// <summary>
/// Wakes a Codex or Copilot CLI session by resuming it from the command line with one fixed prompt. The woken run may
/// call the attention tools and nothing else needs approving; the mail's own text is never put on the command line.
/// </summary>
public sealed class DirectWaker
{
    public const string Prompt = "You have unread agent mail on the Attention hub. Call check_inbox and handle it.";

    public static readonly TimeSpan Timeout = TimeSpan.FromMinutes(10);

    private readonly Func<DirectWakeSettings> _settings;
    private readonly Func<WakeCommand, CancellationToken, Task<int>> _run;
    private readonly Func<string?> _codex;
    private readonly Func<string?> _copilot;

    public DirectWaker(Func<DirectWakeSettings> settings, Func<WakeCommand, CancellationToken, Task<int>>? run = null, Func<string?>? codex = null, Func<string?>? copilot = null)
    {
        _settings = settings;
        _run = run ?? RunAsync;
        _codex = codex ?? InstalledCodex;
        _copilot = copilot ?? (() => OnPath("copilot"));
    }

    /// <summary>The command that wakes <paramref name="target"/>, or null when that is switched off or the program isn't found.</summary>
    public WakeCommand? CommandFor(WakeTarget target)
    {
        var settings = _settings();
        switch (target.Harness)
        {
            case Harness.Codex when settings.Codex:
                // The npm "codex" can be older than the desktop app and refuse the app's model, so the app's own program is used.
                return Use(settings.CodexPath, _codex) is { } codex
                    ? new(codex, ["exec", "resume", "--skip-git-repo-check", "-c", "mcp_servers.attention.default_tools_approval_mode=\"approve\"", target.Session, Prompt])
                    : null;
            case Harness.Copilot when settings.Copilot:
                return Use(settings.CopilotPath, _copilot) is { } copilot
                    ? new(copilot, ["--resume", target.Session, "-p", Prompt, "--allow-tool", "attention", "-s"])
                    : null;
            default:
                return null;
        }
    }

    /// <summary>True when the session was resumed and its run ended well; false when this is off, or the run failed (a session that is open elsewhere refuses).</summary>
    public async Task<bool> WakeAsync(WakeTarget target, CancellationToken cancellationToken)
    {
        if (CommandFor(target) is not { } command)
        {
            return false;
        }

        var exit = await _run(command, cancellationToken).ConfigureAwait(false);
        if (exit != 0)
        {
            Trace.TraceWarning($"Waking {target.PushId} with {Path.GetFileName(command.File)} ended with exit code {exit}.");
        }

        return exit == 0;
    }

    /// <summary>Runs the command with no window and no input; -1 when it could not start or ran past <see cref="Timeout"/>.</summary>
    public static async Task<int> RunAsync(WakeCommand command, CancellationToken cancellationToken)
    {
        var start = new ProcessStartInfo(command.File) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var argument in command.Arguments)
        {
            start.ArgumentList.Add(argument);
        }

        try
        {
            using var process = Process.Start(start);
            if (process is null)
            {
                return -1;
            }

            // Codex waits for more input while stdin is open; the output is drained so a full pipe can't block the run.
            process.StandardInput.Close();
            var output = process.StandardOutput.ReadToEndAsync(cancellationToken);
            var error = process.StandardError.ReadToEndAsync(cancellationToken);
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            limit.CancelAfter(Timeout);
            try
            {
                await process.WaitForExitAsync(limit.Token).ConfigureAwait(false);
                await Task.WhenAll(output, error).ConfigureAwait(false);
                return process.ExitCode;
            }
            catch (OperationCanceledException ex)
            {
                Trace.TraceWarning($"{Path.GetFileName(command.File)} was stopped: it ran past {Timeout.TotalMinutes:0} minutes or the app is closing. {ex.Message}");
                process.Kill(entireProcessTree: true);
                return -1;
            }
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException or IOException)
        {
            Trace.TraceWarning($"Couldn't run {command.File}: {ex}");
            return -1;
        }
    }

    /// <summary>The <c>codex.exe</c> inside the installed Codex desktop app (a Store package), or null.</summary>
    public static string? InstalledCodex()
    {
        if (!OperatingSystem.IsWindows())
        {
            return OnPath("codex");
        }

        const string packages = @"Software\Classes\Local Settings\Software\Microsoft\Windows\CurrentVersion\AppModel\Repository\Packages";
        using var key = Registry.CurrentUser.OpenSubKey(packages);
        if (key is null)
        {
            return null;
        }

        foreach (var name in key.GetSubKeyNames().Where(n => n.StartsWith("OpenAI.Codex_", StringComparison.OrdinalIgnoreCase)).OrderDescending())
        {
            using var package = key.OpenSubKey(name);
            if (package?.GetValue("PackageRootFolder") is string root && Path.Combine(root, "app", "resources", "codex.exe") is var exe && File.Exists(exe))
            {
                return exe;
            }
        }

        return null;
    }

    /// <summary>The first <paramref name="name"/> on PATH that Windows can start (.exe, then .cmd), or null.</summary>
    public static string? OnPath(string name)
    {
        string[] extensions = OperatingSystem.IsWindows() ? [".exe", ".cmd"] : [""];
        return (Environment.GetEnvironmentVariable("PATH") ?? "")
            .Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .SelectMany(folder => extensions.Select(extension => Path.Combine(folder, name + extension)))
            .FirstOrDefault(File.Exists);
    }

    private static string? Use(string? configured, Func<string?> find) => string.IsNullOrWhiteSpace(configured) ? find() : configured;
}
