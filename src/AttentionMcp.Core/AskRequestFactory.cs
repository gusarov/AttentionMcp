namespace AttentionMcp.Core;

public sealed record AskSpec
{
    public string Title { get; init; } = "";

    public string Message { get; init; } = "";

    public IReadOnlyList<string>? Options { get; init; }

    public IReadOnlyList<string>? Recommended { get; init; }

    public IReadOnlyDictionary<string, string>? OptionReasons { get; init; }

    public bool AllowFreeText { get; init; }

    public string? DefaultOption { get; init; }

    public bool AutoSelectRecommended { get; init; }

    public int TimeoutSeconds { get; init; }

    public AttentionLevel Level { get; init; } = AttentionLevel.Warning;

    public string Source { get; init; } = "";

    public string Session { get; init; } = "";
}

/// <summary>Validates and normalizes ask requests coming from MCP tools and the CLI.</summary>
public sealed class AskRequestFactory
{
    public const int MaxOptions = 8;

    /// <exception cref="ArgumentException">The spec is inconsistent.</exception>
    public AttentionRequest Create(AskSpec spec)
    {
        var options = (spec.Options ?? [])
            .Where(o => !string.IsNullOrWhiteSpace(o))
            .Select(o => o.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        if (options.Count > MaxOptions)
        {
            throw new ArgumentException($"At most {MaxOptions} options are supported.");
        }

        var recommended = (spec.Recommended ?? [])
            .Where(r => !string.IsNullOrWhiteSpace(r))
            .Select(r => Match(options, r, "recommended"))
            .Distinct(StringComparer.Ordinal)
            .ToList();

        var reasons = (spec.OptionReasons ?? new Dictionary<string, string>())
            .Where(p => !string.IsNullOrWhiteSpace(p.Value))
            .ToDictionary(p => Match(options, p.Key, "optionReasons"), p => p.Value.Trim(), StringComparer.Ordinal);

        var defaultOption = spec.DefaultOption is { } explicitDefault && options.Count > 0
            ? Match(options, explicitDefault, "defaultOption")
            : spec.DefaultOption;

        if (spec.AutoSelectRecommended)
        {
            if (recommended.Count == 0)
            {
                throw new ArgumentException("autoSelectRecommended requires at least one 'recommended' option.");
            }

            if (spec.TimeoutSeconds <= 0)
            {
                throw new ArgumentException("autoSelectRecommended requires timeoutSeconds > 0.");
            }

            defaultOption ??= recommended[0];
        }

        return new AttentionRequest
        {
            Kind = AttentionKind.Ask,
            Title = spec.Title,
            Message = spec.Message,
            Level = spec.Level,
            Options = options,
            Recommended = recommended,
            OptionReasons = reasons,
            AllowFreeText = spec.AllowFreeText || options.Count == 0,
            DefaultOption = defaultOption,
            TimeoutSeconds = Math.Max(0, spec.TimeoutSeconds),
            Source = spec.Source,
            Session = spec.Session,
        };
    }

    private static string Match(List<string> options, string value, string parameter) =>
        options.FirstOrDefault(o => string.Equals(o, value.Trim(), StringComparison.OrdinalIgnoreCase))
        ?? throw new ArgumentException($"'{value}' in {parameter} is not one of the options.");
}
