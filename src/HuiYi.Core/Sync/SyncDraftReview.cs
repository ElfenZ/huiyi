using System.Text.Json;

namespace HuiYi.Sync;

public sealed partial class SyncEngine
{
    // Pick a reviewed pair by edit ancestry rather than by the wall clock of an unrelated draft.
    // A divergence keeps the alternative pair; it cannot silently substitute one side of the edit.
    private static Session? ReviewedDraftOwner(Session local, Session remote)
    {
        var left = local.DraftReview;
        var right = remote.DraftReview;
        if (left == null) return right == null ? null : remote;
        if (right == null) return local;
        if (left.Revision == right.Revision)
        {
            var localFits = SessionStore.CleanedFitsSource(local);
            var remoteFits = SessionStore.CleanedFitsSource(remote);
            if (localFits != remoteFits) return localFits ? local : remote;
            return Nullable.Compare(local.Cleaned?.UpdatedAt, remote.Cleaned?.UpdatedAt) > 0 ? local : remote;
        }
        if (left.Ancestors.Contains(right.Revision)) return local;
        if (right.Ancestors.Contains(left.Revision)) return remote;
        return left.Revision.CompareTo(right.Revision) > 0 ? local : remote;
    }

    private static void MergeReviewedTranslations(Session target, Session other)
    {
        var edits = other.Lines.Where(line => line.TranslationEditUtcTicks != null)
            .ToLookup(line => (line.Id, line.Src, line.DstLang));
        foreach (var line in target.Lines)
        {
            var choices = edits[(line.Id, line.Src, line.DstLang)];
            if (choices.Count() != 1) continue;
            var edit = choices.First();
            var stampOrder = Nullable.Compare(edit.TranslationEditUtcTicks, line.TranslationEditUtcTicks);
            if (stampOrder < 0 || stampOrder == 0 && string.CompareOrdinal(edit.Dst, line.Dst) <= 0) continue;
            (line.Dst, line.TranslationEditUtcTicks, line.TranslationStale) =
                (edit.Dst, edit.TranslationEditUtcTicks, edit.TranslationStale);
        }
    }

    private static List<DraftConflict>? MergeDraftConflicts(Session local, Session remote, Session? owner)
    {
        var conflicts = (local.DraftConflicts ?? []).Concat(remote.DraftConflicts ?? []).ToList();
        if (owner != null)
        {
            var alternate = owner == local ? remote : local;
            var ownerRevision = owner.DraftReview!;
            var alternateRevision = alternate.DraftReview?.Revision;
            var predecessor = alternateRevision is { } revision
                ? ownerRevision.Ancestors.Contains(revision) : SessionStore.IsReviewBase(alternate, ownerRevision);
            var sameRevision = alternateRevision == ownerRevision.Revision;
            var safeRegeneration = sameRevision
                && SessionStore.CleanedFitsSource(owner) && SessionStore.CleanedFitsSource(alternate)
                && SameDraftPair(owner.Lines, null, alternate.Lines, null, mergeTranslations: true)
                && ReviewedParagraphs(owner.Cleaned) == ReviewedParagraphs(alternate.Cleaned);
            if (!predecessor && !safeRegeneration && !SameDraftPair(owner.Lines, owner.Cleaned,
                alternate.Lines, alternate.Cleaned, mergeTranslations: sameRevision))
                conflicts.Add(new(alternateRevision, alternate.Lines, alternate.Cleaned));
        }
        if (conflicts.Count == 0) return null;
        var unique = new List<DraftConflict>();
        foreach (var conflict in conflicts.OrderBy(item => item.Revision).ThenBy(item => item.Cleaned?.UpdatedAt)
            .ThenBy(item => item.Lines.FirstOrDefault()?.Src, StringComparer.Ordinal))
        {
            if (owner != null && SameDraftPair(owner.Lines, owner.Cleaned, conflict.Lines, conflict.Cleaned)) continue;
            if (!unique.Any(other => other.Revision == conflict.Revision
                && SameDraftPair(other.Lines, other.Cleaned, conflict.Lines, conflict.Cleaned))) unique.Add(conflict);
        }
        return unique.Count == 0 ? null : Deserialize<List<DraftConflict>>(JsonSerializer.SerializeToUtf8Bytes(unique, Json.Options));
    }

    private static string ReviewedParagraphs(CleanTranscript? cleaned) => JsonSerializer.Serialize(
        cleaned?.Paragraphs.Where(paragraph => paragraph.Reviewed == true), Json.Options);

    private static bool SameDraftPair(List<TranscriptLine> leftLines, CleanTranscript? left,
        List<TranscriptLine> rightLines, CleanTranscript? right, bool mergeTranslations = false)
    {
        if (leftLines.Count != rightLines.Count || !leftLines.Zip(rightLines).All(pair =>
            (pair.First.Id, pair.First.Src, pair.First.Speaker, pair.First.Voice, pair.First.T)
                == (pair.Second.Id, pair.Second.Src, pair.Second.Speaker, pair.Second.Voice, pair.Second.T)
            && (pair.First.Dst == pair.Second.Dst || mergeTranslations && pair.First.DstLang == pair.Second.DstLang
                && (pair.First.TranslationEditUtcTicks != null || pair.Second.TranslationEditUtcTicks != null)))) return false;
        if (ReferenceEquals(left, right)) return true;
        return JsonSerializer.Serialize(left?.Paragraphs, Json.Options) == JsonSerializer.Serialize(right?.Paragraphs, Json.Options);
    }
}
