using System.Reflection;

namespace AttentionMcp.Core;

/// <summary>
/// The version of this build: 1.0.N, where N is the number of commits it was built from, plus the commit itself.
/// Both come from the build (Directory.Build.targets), so two PCs can be compared by one number.
/// </summary>
public sealed record AppVersion(string Number, string? Commit)
{
    /// <summary>Tells the hub which build is calling.</summary>
    public const string Header = "X-Attention-Client-Version";

    public static AppVersion Current { get; } = Parse(
        typeof(AppVersion).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion);

    /// <summary>For a person: "1.0.46 (5c62472)".</summary>
    public string Display => Commit is null ? Number : $"{Number} ({Commit})";

    /// <summary>For a header or a log: "1.0.46+5c62472".</summary>
    public string Wire => Commit is null ? Number : $"{Number}+{Commit}";

    /// <summary>Reads "1.0.46+&lt;commit&gt;", the form the build writes; the commit is cut to 7 characters.</summary>
    public static AppVersion Parse(string? informational)
    {
        if (string.IsNullOrWhiteSpace(informational))
        {
            return new("0.0.0", null);
        }

        var plus = informational.IndexOf('+', StringComparison.Ordinal);
        if (plus < 0)
        {
            return new(informational.Trim(), null);
        }

        var commit = informational[(plus + 1)..].Trim();
        return new(informational[..plus].Trim(), commit.Length == 0 ? null : commit.Length > 7 ? commit[..7] : commit);
    }
}
