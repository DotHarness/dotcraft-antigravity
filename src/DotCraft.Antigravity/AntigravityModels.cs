using System.Text.RegularExpressions;
using DotCraft.Agents;
using DotCraft.Configuration;

namespace DotCraft.Antigravity;

internal sealed partial class AntigravityModels
{
    public const int GeminiContextWindow = 1_048_576;
    public const int ClaudeContextWindow = 1_000_000;
    public const int GptOssContextWindow = 131_072;

    private static readonly (string Suffix, ProviderReasoningEffort Effort)[] EffortSuffixes =
    [
        ("-extra-high", ProviderReasoningEffort.ExtraHigh),
        ("-xhigh", ProviderReasoningEffort.ExtraHigh),
        ("-extra-low", ProviderReasoningEffort.Low),
        ("-max", ProviderReasoningEffort.Max),
        ("-high", ProviderReasoningEffort.High),
        ("-medium", ProviderReasoningEffort.Medium),
        ("-low", ProviderReasoningEffort.Low)
    ];

    private static readonly string[] SkipPrefixes = ["error:", "usage:", "available models:", "warning:", "--", "fetching"];
    private static readonly char[] SpinnerChars = ['⠋', '⠙', '⠹', '⠸', '⠼', '⠴', '⠦', '⠧', '⠇', '⠏'];

    private readonly object _gate = new();
    private CatalogSnapshot _snapshot = BuildFallbackSnapshot();

    public CatalogSnapshot Current
    {
        get
        {
            lock (_gate) return _snapshot;
        }
    }

    public void Reset()
    {
        lock (_gate) _snapshot = BuildFallbackSnapshot();
    }

    public bool TryUpdateFromCliOutput(string stdout, DateTimeOffset observedAt)
    {
        var parsed = Parse(stdout, observedAt);
        if (parsed.Entries.Count == 0) return false;
        lock (_gate) _snapshot = parsed;
        return true;
    }

    public ModelCatalogEntry? FindModel(string modelId)
    {
        var snapshot = Current;
        var clean = modelId.Trim();
        if (snapshot.ById.TryGetValue(clean, out var exact)) return exact;
        var (baseId, _) = SplitEffortSuffix(clean);
        if (snapshot.ById.TryGetValue(baseId, out var grouped)) return grouped;
        return BuildSyntheticEntry(baseId, null, []);
    }

    public static CatalogSnapshot Parse(string text, DateTimeOffset observedAt)
    {
        var order = new List<string>();
        var displayNames = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var effortsByModel = new Dictionary<string, HashSet<ProviderReasoningEffort>>(StringComparer.OrdinalIgnoreCase);

        foreach (var raw in text.Split('\n'))
        {
            var line = AnsiRegex().Replace(raw, string.Empty).Trim();
            if (string.IsNullOrEmpty(line)) continue;
            if (SpinnerChars.Contains(line[0])) continue;
            if (SkipPrefixes.Any(prefix => line.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))) continue;

            var match = ModelLineRegex().Match(line);
            if (!match.Success) continue;

            var slug = match.Groups[1].Value;
            var label = match.Groups[2].Value.Trim();
            var (baseId, effort) = SplitEffortSuffix(slug);

            if (!effortsByModel.TryGetValue(baseId, out var efforts))
            {
                efforts = [];
                effortsByModel[baseId] = efforts;
                order.Add(baseId);
            }

            if (effort is { } eff)
                efforts.Add(eff);

            if (!string.IsNullOrWhiteSpace(label) && !displayNames.ContainsKey(baseId))
                displayNames[baseId] = StripEffortSuffixFromDisplayName(label);
        }

        var entries = new List<ModelCatalogEntry>(order.Count);
        var byId = new Dictionary<string, ModelCatalogEntry>(StringComparer.OrdinalIgnoreCase);

        foreach (var baseId in order)
        {
            var sortedEfforts = effortsByModel[baseId].Order().ToArray();
            displayNames.TryGetValue(baseId, out var display);
            var entry = BuildSyntheticEntry(baseId, display, sortedEfforts);
            entries.Add(entry);
            byId[baseId] = entry;
        }

        return new CatalogSnapshot(entries, byId, "cli", observedAt);
    }

    public static (string BaseId, ProviderReasoningEffort? Effort) SplitEffortSuffix(string slug)
    {
        foreach (var (suffix, effort) in EffortSuffixes)
        {
            if (slug.Length > suffix.Length && slug.EndsWith(suffix, StringComparison.OrdinalIgnoreCase))
                return (slug[..^suffix.Length], effort);
        }
        return (slug, null);
    }

    private static ModelCatalogEntry BuildSyntheticEntry(string baseId, string? displayName, ProviderReasoningEffort[] efforts)
    {
        var lower = baseId.ToLowerInvariant();
        var isClaude = lower.StartsWith("claude-", StringComparison.Ordinal);
        var isGptOss = lower.StartsWith("gpt-oss", StringComparison.Ordinal);
        var contextWindow = isGptOss ? GptOssContextWindow : isClaude ? ClaudeContextWindow : GeminiContextWindow;
        var ownedBy = isClaude ? "Anthropic" : isGptOss ? "OpenAI" : "Google";
        string[] modalities = isGptOss ? new[] { "text" } : new[] { "text", "image" };

        ModelReasoningSupport? reasoning = efforts.Length > 0
            ? new(
                SupportsDisable: false,
                SupportedEfforts: efforts,
                DefaultEffort: efforts.Contains(ProviderReasoningEffort.High)
                    ? ProviderReasoningEffort.High
                    : efforts.Contains(ProviderReasoningEffort.Medium)
                        ? ProviderReasoningEffort.Medium
                        : efforts[^1],
                DefaultEnabled: true)
            : null;

        return new ModelCatalogEntry
        {
            Id = baseId,
            DisplayName = string.IsNullOrWhiteSpace(displayName) ? baseId : displayName,
            OwnedBy = ownedBy,
            ContextWindow = contextWindow,
            MaxOutputTokens = 65_536,
            InputModalities = modalities,
            Reasoning = reasoning
        };
    }

    private static string StripEffortSuffixFromDisplayName(string label) =>
        DisplayEffortSuffixRegex().Replace(label, string.Empty).Trim();

    private static CatalogSnapshot BuildFallbackSnapshot()
    {
        const string fallback = """
            gemini-4-neon-xhigh          Gemini 4 Neon (XHigh)
            gemini-4-neon-high           Gemini 4 Neon (High)
            gemini-4-neon-medium         Gemini 4 Neon (Medium)
            gemini-4-neon-low            Gemini 4 Neon (Low)
            gemini-4-carbon-high         Gemini 4 Carbon (High)
            gemini-4-carbon-medium       Gemini 4 Carbon (Medium)
            gemini-4-carbon-low          Gemini 4 Carbon (Low)
            gemini-4-argon-high          Gemini 4 Argon (High)
            gemini-4-argon-medium        Gemini 4 Argon (Medium)
            gemini-4-argon-low           Gemini 4 Argon (Low)
            gemini-4-hydrogen-xhigh      Gemini 4 Hydrogen (XHigh)
            gemini-4-hydrogen-high       Gemini 4 Hydrogen (High)
            gemini-4-hydrogen-medium     Gemini 4 Hydrogen (Medium)
            gemini-4-hydrogen-low        Gemini 4 Hydrogen (Low)
            gemini-pro-orchestrator-neon Orchestrator (Neon)
            gemini-pro-orchestrator      Orchestrator (Carbon)
            gemini-3.8-flash-high        Gemini 3.8 Flash (High)
            gemini-3.8-flash-medium      Gemini 3.8 Flash (Medium)
            gemini-3.8-flash-low         Gemini 3.8 Flash (Low)
            claude-opus-5-5-high         Claude Opus 5.5 (High)
            claude-opus-5-5-medium       Claude Opus 5.5 (Medium)
            claude-opus-5-5-low          Claude Opus 5.5 (Low)
            claude-sonnet-5-5-high       Claude Sonnet 5.5 (High)
            claude-sonnet-5-5-medium     Claude Sonnet 5.5 (Medium)
            claude-sonnet-5-5-low        Claude Sonnet 5.5 (Low)
            claude-sonnet-4-6            Claude Sonnet 4.6
            claude-opus-4-6-thinking     Claude Opus 4.6 (Thinking)
            gpt-oss-120b-medium          GPT-OSS 120B (Medium)
            """;
        var parsed = Parse(fallback, DateTimeOffset.MinValue);
        return parsed with { Source = "fallback" };
    }

    [GeneratedRegex(@"\x1B\[[0-9;?]*[A-Za-z]")]
    private static partial Regex AnsiRegex();

    [GeneratedRegex(@"^([a-zA-Z0-9][a-zA-Z0-9_\-\.]+)(?:\s+(.*))?$")]
    private static partial Regex ModelLineRegex();

    [GeneratedRegex(@"\s*\((?:Extra\s*High|XHigh|High|Medium|Low|Extra\s*Low|Max)\)\s*$", RegexOptions.IgnoreCase)]
    private static partial Regex DisplayEffortSuffixRegex();

    internal sealed record CatalogSnapshot(
        IReadOnlyList<ModelCatalogEntry> Entries,
        IReadOnlyDictionary<string, ModelCatalogEntry> ById,
        string Source,
        DateTimeOffset RefreshedAt);
}
