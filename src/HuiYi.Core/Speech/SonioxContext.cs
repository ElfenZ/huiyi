using System.Text;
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

    /// Selects glossary terms within the provider context budget.
    public static SonioxContext? Build(Glossary glossary, string? template, string? target) =>
        Build(glossary.ActiveTerms(template), target, MaxBudget);

    /// Selects glossary terms within the provider context budget.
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
