using System.Security.Cryptography;
using System.Text;

namespace AttentionMcp.Core.Hub;

/// <summary>One token this machine holds for a hub: its label and SHA-256, which is all the hub's admin needs.</summary>
public sealed record IssuedToken(string Label, string Sha256, string Path, bool Created);

/// <summary>
/// Creates this machine's hub tokens locally, so the secret never leaves it: the hub's admin registers only the label
/// and the SHA-256. Existing token files are kept as they are.
/// </summary>
public sealed class HubTokenIssuer
{
    public const string Prefix = "qatt_";

    /// <summary>The agent and notifier tokens for <paramref name="config"/>, created where missing.</summary>
    public IReadOnlyList<IssuedToken> Ensure(HubConfig config, string machine)
    {
        var host = Label(machine);
        return
        [
            Ensure(config.AgentToken, $"agent-{host}"),
            Ensure(config.NotifierToken, $"notifier-{host}"),
        ];
    }

    /// <summary>The hub owner's admin token, created if missing. Only the owner's PC should have one.</summary>
    public IssuedToken EnsureAdmin(HubConfig config, string machine) => Ensure(config.AdminToken, $"admin-{Label(machine)}");

    /// <summary>Lowercase, and only letters, digits, '-' and '.': ':' separates fields in the hub's token config.</summary>
    public static string Label(string machine)
    {
        var label = new string(machine.ToLowerInvariant().Select(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '.' ? c : '-').ToArray()).Trim('-');
        return label.Length > 0 ? label : throw new ArgumentException($"'{machine}' doesn't make a usable token label.", nameof(machine));
    }

    public static string Sha256Hex(string token) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(token)));

    private static IssuedToken Ensure(HubToken file, string label)
    {
        var created = false;
        if (!File.Exists(file.Path))
        {
            Directory.CreateDirectory(Path.GetDirectoryName(file.Path)!);
            var token = Prefix + Base64UrlEncode(RandomNumberGenerator.GetBytes(32));
            try
            {
                // CreateNew: never replace a token that appeared in the meantime.
                using var stream = new FileStream(file.Path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
                stream.Write(Encoding.UTF8.GetBytes(token));
                created = true;
            }
            catch (IOException ex) when (File.Exists(file.Path))
            {
                // Tolerable: another run created it first; that file is kept and reported below.
                System.Diagnostics.Trace.TraceInformation($"Token file {file.Path} appeared while creating it: {ex.Message}");
            }
        }

        return new IssuedToken(label, Sha256Hex(file.Read()), file.Path, created);
    }

    private static string Base64UrlEncode(byte[] bytes) =>
        Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');
}
