using System.Diagnostics;
using AttentionMcp.Core;

namespace AttentionMcp.Server;

/// <summary>Starts AttentionMcp.Host.exe without inheriting this process's stdio handles.</summary>
public sealed class HostProcessLauncher : IHostLauncher
{
    public const string HostPathVariable = "ATTENTION_MCP_HOST_PATH";

    public void Launch()
    {
        var path = Environment.GetEnvironmentVariable(HostPathVariable);
        if (string.IsNullOrWhiteSpace(path))
        {
            path = Path.Combine(AppContext.BaseDirectory, "AttentionMcp.Host.exe");
        }

        if (!File.Exists(path))
        {
            throw new FileNotFoundException($"Attention host not found at '{path}'. Set {HostPathVariable}.", path);
        }

        // ShellExecute does not inherit handles; inheriting the MCP stdio pipes would keep the client waiting.
        Process.Start(new ProcessStartInfo(path) { UseShellExecute = true, WorkingDirectory = Path.GetDirectoryName(path)! });
    }
}
