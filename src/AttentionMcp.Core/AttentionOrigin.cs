using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;

namespace AttentionMcp.Core;

/// <summary>A process in the requester's ancestry; the start time guards against a reused process id.</summary>
public sealed record OriginProcess(int Id, DateTimeOffset? StartedAt);

/// <summary>
/// Where a request came from: the agent's display name and the requesting process's ancestors, nearest first.
/// The host activates the first ancestor that still owns a window (e.g. the Claude desktop app, VS Code or the terminal).
/// </summary>
public sealed record AttentionOrigin
{
    public string Agent { get; init; } = "";

    public IReadOnlyList<OriginProcess> Processes { get; init; } = [];

    /// <summary>
    /// Deep link to the exact session, e.g. claude://code/continue?session=local_… for the Claude desktop app.
    /// The host only opens links that <see cref="SessionLinks.IsAllowed"/> accepts.
    /// </summary>
    public string? SessionLink { get; init; }

    /// <summary>
    /// A web page for the agent when it runs on another PC, e.g. claude.ai's session list for a Claude Code session
    /// (Remote Control). Only links that <see cref="SessionLinks.IsAllowedWeb"/> accepts are opened.
    /// </summary>
    public string? WebLink { get; init; }

    /// <summary>
    /// Whether both requests come from the same agent session: the same desktop session link when both have one,
    /// otherwise the same direct parent process (Claude Code starts its hooks and MCP servers itself).
    /// </summary>
    public bool SharesAgentWith(AttentionOrigin other)
    {
        if (SessionLink is not null && other.SessionLink is not null)
        {
            return SessionLink == other.SessionLink;
        }

        return Processes.Count > 0 && other.Processes.Count > 0 && Processes[0] == other.Processes[0];
    }
}

/// <summary>Deep links that reopen the agent session a request came from.</summary>
public static partial class SessionLinks
{
    /// <summary>Set by the Claude desktop app for the Claude Code processes it hosts, and inherited by hooks and MCP servers.</summary>
    public const string ClaudeDesktopSessionVariable = "CLAUDE_CODE_HOST_SESSION_ID";

    private const string ClaudeDesktopPrefix = "claude://code/continue?session=";

    /// <summary>claude.ai's list of Claude Code sessions, where Remote Control sessions from every PC appear.</summary>
    public const string ClaudeWeb = "https://claude.ai/code";

    /// <summary>Only claude.ai's Claude Code pages: a hub item's link is never trusted to point anywhere else.</summary>
    public static bool IsAllowedWeb(string? link) =>
        link is not null
        && Uri.TryCreate(link, UriKind.Absolute, out var uri)
        && uri.Scheme == Uri.UriSchemeHttps
        && uri.Host == "claude.ai"
        && uri.IsDefaultPort
        && (uri.AbsolutePath == "/code" || uri.AbsolutePath.StartsWith("/code/", StringComparison.Ordinal))
        && string.IsNullOrEmpty(uri.UserInfo);

    /// <summary>The link for the desktop session in this process's environment, if any.</summary>
    public static string? FromEnvironment() =>
        Environment.GetEnvironmentVariable(ClaudeDesktopSessionVariable) is { } id && DesktopSessionId().IsMatch(id)
            ? ClaudeDesktopPrefix + id
            : null;

    /// <summary>The link of a desktop session by its id (<c>local_…</c>); null when it isn't a valid id.</summary>
    public static string? ForDesktopSession(string id) => DesktopSessionId().IsMatch(id) ? ClaudeDesktopPrefix + id : null;

    /// <summary>Only exact desktop-session links are opened, since any local process can submit a request.</summary>
    public static bool IsAllowed(string? link) =>
        link is not null
        && link.StartsWith(ClaudeDesktopPrefix, StringComparison.Ordinal)
        && DesktopSessionId().IsMatch(link[ClaudeDesktopPrefix.Length..]);

    // Same pattern the desktop app validates.
    [GeneratedRegex("^local_[A-Za-z0-9-]{1,64}$")]
    private static partial Regex DesktopSessionId();
}

/// <summary>Builds the origin of requests sent from this process; the ancestry is read once.</summary>
public sealed class OriginProvider
{
    private readonly Lazy<IReadOnlyList<OriginProcess>> _ancestors =
        new(() => new ProcessAncestry().AncestorsOf(Environment.ProcessId));

    public AttentionOrigin For(string agent) =>
        new() { Agent = Friendly(agent), Processes = _ancestors.Value, SessionLink = SessionLinks.FromEnvironment() };

    /// <summary>Maps MCP client names to the names people know, e.g. claude-code to Claude Code.</summary>
    public static string Friendly(string agent) => agent.ToLowerInvariant() switch
    {
        var a when a.Contains("claude-code") || a.Contains("claude code") => "Claude Code",
        var a when a.Contains("claude") => "Claude",
        var a when a.Contains("copilot") => "GitHub Copilot",
        var a when a.Contains("visual studio code") || a == "vscode" => "VS Code",
        _ => agent,
    };
}

/// <summary>Reads the parent chain of a process from a Toolhelp snapshot (Windows only).</summary>
public sealed class ProcessAncestry
{
    private const int MaxDepth = 16;

    /// <summary>The ancestors of <paramref name="processId"/>, nearest first, excluding the process itself.</summary>
    public IReadOnlyList<OriginProcess> AncestorsOf(int processId)
    {
        if (!OperatingSystem.IsWindows())
        {
            return [];
        }

        var parents = ParentMap();
        var result = new List<OriginProcess>();
        var seen = new HashSet<int> { processId };
        var current = processId;
        while (result.Count < MaxDepth && parents.TryGetValue(current, out var parent) && parent != 0 && seen.Add(parent))
        {
            var startedAt = StartTimeOf(parent);

            // A parent that started after its child is an unrelated process that reused the id of an exited parent.
            if (result.Count > 0 && startedAt is { } s && result[^1].StartedAt is { } childStart && s > childStart)
            {
                break;
            }

            result.Add(new OriginProcess(parent, startedAt));
            current = parent;
        }

        return result;
    }

    public static DateTimeOffset? StartTimeOf(int processId)
    {
        try
        {
            using var process = Process.GetProcessById(processId);
            return new DateTimeOffset(process.StartTime.ToUniversalTime(), TimeSpan.Zero);
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or Win32Exception)
        {
            // Tolerable: the process exited or is protected; the id is still useful without a start time.
            Trace.TraceInformation($"No start time for process {processId}: {ex.Message}");
            return null;
        }
    }

    private static Dictionary<int, int> ParentMap()
    {
        var map = new Dictionary<int, int>();
        var snapshot = CreateToolhelp32Snapshot(SnapProcess, 0);
        if (snapshot == InvalidHandle)
        {
            throw new Win32Exception(Marshal.GetLastWin32Error(), "CreateToolhelp32Snapshot failed.");
        }

        try
        {
            var entry = new ProcessEntry32 { Size = (uint)Marshal.SizeOf<ProcessEntry32>() };
            for (var ok = Process32First(snapshot, ref entry); ok; ok = Process32Next(snapshot, ref entry))
            {
                map[(int)entry.ProcessId] = (int)entry.ParentProcessId;
            }
        }
        finally
        {
            CloseHandle(snapshot);
        }

        return map;
    }

    private const uint SnapProcess = 0x2;
    private static readonly IntPtr InvalidHandle = new(-1);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr CreateToolhelp32Snapshot(uint flags, uint processId);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, EntryPoint = "Process32FirstW", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool Process32First(IntPtr snapshot, ref ProcessEntry32 entry);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, EntryPoint = "Process32NextW", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool Process32Next(IntPtr snapshot, ref ProcessEntry32 entry);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseHandle(IntPtr handle);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct ProcessEntry32
    {
        public uint Size;
        public uint Usage;
        public uint ProcessId;
        public IntPtr DefaultHeapId;
        public uint ModuleId;
        public uint Threads;
        public uint ParentProcessId;
        public int PriorityClassBase;
        public uint Flags;

        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)]
        public string ExeFile;
    }
}
