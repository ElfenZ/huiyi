using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace HuiYi.Speech;

public sealed record SonioxTranslationTerm(
    [property: JsonPropertyName("source")] string Source,
    [property: JsonPropertyName("target")] string Target);

public sealed record SonioxContext(
    [property: JsonPropertyName("terms")] IReadOnlyList<string> Terms,
    [property: JsonPropertyName("translation_terms"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        IReadOnlyList<SonioxTranslationTerm>? TranslationTerms)
{
    // Soniox caps context at 8,000 model tokens. Budget in UTF-8 bytes, not UTF-16 characters,
    // with room for structural tokens and different scripts, rather than relying on ~10,000 characters.
    internal const int MaxBudget = 6000;
    internal const int RecentLineCount = 5;
    private const int StreamTermsBudget = 5000;
    private const int StreamContextBudget = 7800;
    internal static readonly JsonSerializerOptions StreamJson = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    [JsonInclude, JsonPropertyName("text"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    internal string? Text { get; init; }

    internal static SonioxContext? ForStream(SpeechVocabulary? vocabulary, SonioxContext? defaults, IReadOnlyList<string> recent)
    {
        IReadOnlyList<string> terms = vocabulary == null ? defaults?.Terms ?? []
            : Build(vocabulary.HotwordTerms, target: null, StreamTermsBudget)?.Terms ?? [];
        var result = new SonioxContext(terms, null);
        // Count the actual UTF-8 JSON, including escaping and structure, before sending it.
        while (JsonSerializer.SerializeToUtf8Bytes(result, StreamJson).Length > StreamTermsBudget && terms.Count > 0)
        {
            terms = terms.Take(terms.Count - 1).ToArray();
            result = result with { Terms = terms };
        }
        string? text = null;
        foreach (var line in recent.TakeLast(RecentLineCount).Reverse())
        {
            if (string.IsNullOrWhiteSpace(line)) continue;
            var candidate = result with { Text = text == null ? line : line + "\n" + text };
            if (JsonSerializer.SerializeToUtf8Bytes(candidate, StreamJson).Length > StreamContextBudget) break;
            result = candidate;
            text = candidate.Text;
        }
        return result.Terms.Count == 0 && result.Text == null ? null : result;
    }

    public static SonioxContext? Build(Glossary glossary, string? template, string? target) =>
        Build(glossary.ActiveTerms(template), target, MaxBudget);

    internal static SonioxContext? Build(IEnumerable<GlossaryTerm> entries, string? target, int budget = MaxBudget)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var terms = new List<string>();
        var translations = new List<SonioxTranslationTerm>();
        foreach (var entry in entries)
        {
            var text = entry.Text.Trim();
            if (!entry.Enabled || text.Length == 0 || seen.Contains(text)) continue;
            var cost = Encoding.UTF8.GetByteCount(text) + 4;
            if (cost > budget) continue;
            budget -= cost;
            terms.Add(text);
            seen.Add(text);
            if (target != null && entry.TranslationFor(target)?.Trim() is { Length: > 0 } translation)
                translations.Add(new(text, translation));
        }
        // Prefer recognition hints. Translation pairs are optional and have their own cost.
        translations = translations.Where(t =>
        {
            var cost = Encoding.UTF8.GetByteCount(t.Source) + Encoding.UTF8.GetByteCount(t.Target) + 26;
            if (cost > budget) return false;
            budget -= cost;
            return true;
        }).ToList();
        return terms.Count == 0 ? null : new(terms, translations.Count == 0 ? null : translations);
    }
}
