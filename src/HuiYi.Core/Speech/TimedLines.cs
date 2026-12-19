using System.Text.RegularExpressions;

namespace HuiYi.Speech;

/// One line laid out from a single recognition: its text, its absolute span in the session, the
/// audio it covers (so the voiceprint is taken from just this line), what the glossary corrected in
/// it, and whether the local speaker splitter said someone else starts talking here.
public sealed record TimedLine(string Text, double Start, double End, int FromSample, int ToSample,
    IReadOnlyList<LineFix>? Fixes, bool NewSpeaker = false);

/// Lays out the timed pieces of one recognition as lines. A decoder that returns a whole clip with
/// each piece timed (SpeechCapabilities.TimedSegments) needs no second decode: the same answer is
/// cut into lines at its sentence ends, and the clip's own times become each line's times.
///
/// Order of preference: a trustworthy sentence end, then a clause end or the longest pause once a
/// line has run long. Signed numbers, decimals, version numbers and e-mail addresses are never cut.
/// Pieces whose times are unusable, out of order or outside the clip fall back to one line over
/// the whole clip, so a bad clock costs the layout of that clip only and never drops speech.
/// A piece the aligner gave no length (start == end) is a real answer, not a bad clock, and a last
/// piece ending a little past the clip is clipped to the clip's end.
public static class TimedLines
{
    /// A line this long is cut at its last clause end, or at its longest pause when it has none.
    public const double MaxLineSeconds = 12;
    /// The same limit, counted in characters, for scripts written without spaces.
    public const int MaxLineChars = 24;
    /// Neither side of a cut may be shorter than this.
    public const double MinPieceSeconds = 0.7;
    /// A speaker change this close to a timed word boundary moves onto it.
    public const double SnapSeconds = 0.8;
    /// How far past the clip's end a decoder's piece may land (rounding at the very end) before the
    /// clock is distrusted; such an end is clipped to the clip's end.
    public const double ClipEndSlackSeconds = 0.1;
    private static readonly char[] SentenceMarks = ['。', '？', '！', '?', '!', '.'];
    private static readonly char[] ClauseMarks = ['，', '、', '；', ',', ';', ':', '：'];
    private static readonly Regex ProtectedText = new(
        @"[A-Za-z0-9_+%-]+(?:\.[A-Za-z0-9_+%-]+)*@[A-Za-z0-9-]+(?:\.[A-Za-z0-9-]+)+|[-+−][0-9]+(?:\.[0-9]+)*|[0-9]+(?:\.[0-9]+)+",
        RegexOptions.CultureInvariant);
    /// Longer than any punctuation-plus-space run a decoder puts between two of its own pieces.
    private const int MaxGapChars = 32;

    /// The lines of `whole`, or null when the pieces cannot be trusted and the caller should keep
    /// the whole text as one line. `turns`: sample offsets where the local voiceprint says someone
    /// else started talking; each is moved onto a timed word boundary inside its own line.
    public static IReadOnlyList<TimedLine>? Split(Recognized whole, int sampleCount, int rate,
        SpeechVocabulary? vocabulary, IReadOnlyList<int>? turns = null)
    {
        var tokens = whole.Tokens;
        var times = whole.Times;
        var ends = whole.Ends;
        if (tokens == null || times == null || tokens.Length == 0 || tokens.Length != times.Length) return null;
        if (ends == null || ends.Length != times.Length || sampleCount <= 0) return null;
        var previousEnd = 0f;
        var limit = sampleCount + rate * ClipEndSlackSeconds;
        for (var i = 0; i < times.Length; i++)
        {
            var start = times[i];
            var end = ends[i];
            // Zero-length pieces (start == end) are the aligner's normal rounding and stay; only a
            // piece that ends before it starts, overlaps the one before, or sits past the clip's
            // end by more than the rounding slack is a clock that cannot be trusted. Compare in
            // double seconds: a huge time overflows an integer sample index into a small one.
            if (!float.IsFinite(start) || !float.IsFinite(end) || start < previousEnd || end < start
                || (double)start * rate > limit || (double)end * rate > limit) return null;
            previousEnd = end;
        }

        var text = whole.Raw ?? whole.Text;
        if (text.Length == 0) return null;
        var starts = new int[tokens.Length];
        var stops = new int[tokens.Length];
        if (!Locate(text, tokens, starts, stops)) return null;

        // An omitted sign belongs to the next number, but adds no time to that piece.
        for (var i = 1; i < starts.Length; i++)
        {
            var start = starts[i];
            if (start > stops[i - 1] && start < text.Length && char.IsAsciiDigit(text[start])
                && text[start - 1] is '-' or '+' or '−') starts[i]--;
        }
        // Inspect the original text, including marks that the aligner omitted between segments.
        var protectedSpans = ProtectedText.Matches(text);
        bool CanCut(int i)
        {
            // Matches are sorted and do not overlap. Avoid scanning every number or address again
            // at every token boundary when the input is an entire recording.
            int low = 0, high = protectedSpans.Count - 1;
            var position = starts[i];
            while (low <= high)
            {
                var mid = low + (high - low) / 2;
                var span = protectedSpans[mid];
                if (position <= span.Index) high = mid - 1;
                else if (position >= span.Index + span.Length) low = mid + 1;
                else return false;
            }
            return true;
        }

        // Where each line begins: token indices, in order, always starting at 0.
        var boundaries = new List<int> { 0 };
        for (var from = 0; from < tokens.Length - 1;)
        {
            var next = NextCut(text, times, ends, starts, stops, from, CanCut);
            if (next <= from || next >= tokens.Length) break;
            boundaries.Add(next);
            from = next;
        }
        // Speaker changes found by the local voiceprint become line starts too, and a line that
        // starts at one is someone else: the two never share a line, with voices on or off.
        var turnAt = new HashSet<int>();
        if (turns is { Count: > 0 }) (boundaries, turnAt) = AddTurns(boundaries, times, ends, sampleCount, rate, turns, CanCut);
        (boundaries, turnAt) = DropEmpty(text, starts, boundaries, turnAt);

        var lines = new List<TimedLine>(boundaries.Count);
        for (var k = 0; k < boundaries.Count; k++)
        {
            var first = boundaries[k];
            var after = k + 1 < boundaries.Count ? boundaries[k + 1] : tokens.Length;
            var raw = text[(k == 0 ? 0 : starts[first])..(after < tokens.Length ? starts[after] : text.Length)];
            var (lineText, fixes) = Clean(raw, vocabulary);
            if (!lineText.Any(char.IsLetterOrDigit)) return null;
            var from = Math.Clamp(Sample(times[first], rate), 0, sampleCount - 1);
            var to = Math.Clamp(Sample(ends[after - 1], rate), 0, sampleCount);
            if (to <= from)
            {
                // Only a line the aligner gave no length (a single zero-length piece, or one past
                // the clip's end): it runs to the next piece, or a short span when that is far away
                // or there is none, so it can still be replayed without borrowing another line's words.
                from = Math.Min(from, sampleCount - 1);
                var next = after < tokens.Length ? Sample(times[after], rate) : sampleCount;
                to = Math.Min(sampleCount, Math.Max(from + 1, Math.Min(next, from + rate / 2)));
            }
            lines.Add(new TimedLine(lineText, from / (double)rate, to / (double)rate, from, to, fixes,
                k > 0 && turnAt.Contains(first)));
        }
        return lines.Count == 0 ? null : lines;
    }

    /// Finds where each piece sits in the text, allowing the whitespace and punctuation a decoder
    /// may put between its pieces. A piece of nothing but spacing is accepted where it is (it adds
    /// no text of its own); false when a piece with words cannot be found where it should be.
    private static bool Locate(string text, string[] tokens, int[] starts, int[] stops)
    {
        var cursor = 0;
        for (var i = 0; i < tokens.Length; i++)
        {
            var token = tokens[i];
            if (token.Trim().Length == 0)
            {
                starts[i] = stops[i] = cursor;
                continue;
            }
            var at = text.IndexOf(token, cursor, StringComparison.Ordinal);
            if (at >= 0 && at - cursor <= MaxGapChars && !Readable(text, cursor, at))
            {
                starts[i] = at;
                stops[i] = at + token.Length;
                cursor = stops[i];
                continue;
            }
            // The decoder may have written a differently spaced version (" " vs "  "): find it trimmed.
            var trimmed = token.Trim();
            at = text.IndexOf(trimmed, cursor, StringComparison.Ordinal);
            if (at < 0 || at - cursor > MaxGapChars || Readable(text, cursor, at)) return false;
            starts[i] = at;
            stops[i] = at + trimmed.Length;
            cursor = stops[i];
        }
        return !Readable(text, cursor, text.Length);
    }

    /// The piece index where the line starting at `from` ends. A sentence end may sit inside a piece
    /// ("开会了。") or in the text between two pieces ("开会了" + "。" + "现在开始"): a decoder that
    /// returns unpunctuated segments still has the speaker's punctuation in `text`, and that is the
    /// true boundary.
    private static int NextCut(string text, float[] times, float[] ends, int[] starts,
        int[] stops, int from, Func<int, bool> canCut)
    {
        var clause = -1;
        var pause = -1;
        var pauseGap = 0.25f;
        for (var j = from; j + 1 < times.Length; j++)
        {
            if (!canCut(j + 1)) continue;
            var mark = starts[j + 1] - 1;
            while (mark >= starts[j] && (char.IsWhiteSpace(text[mark]) || text[mark] is '”' or '’' or '」' or '』' or ')' or '）' or '"')) mark--;
            if (mark >= starts[j])
            {
                if (SentenceMarks.Contains(text[mark])) return j + 1;
                if (ClauseMarks.Contains(text[mark])) clause = j + 1;
            }
            var gap = times[j + 1] - ends[j];
            if (gap > pauseGap)
            {
                pauseGap = gap;
                pause = j + 1;
            }
            if (ends[j] - times[from] < MaxLineSeconds && stops[j] - starts[from] < MaxLineChars) continue;
            return clause > from ? clause : pause > from ? pause : j + 1;
        }
        return times.Length;
    }

    /// Adds the speaker changes as line starts, each moved onto the nearest timed word boundary
    /// that still leaves a line on both sides of it. Returns the starts in order, and which of them
    /// are the speaker changes.
    private static (List<int> Boundaries, HashSet<int> Turns) AddTurns(List<int> boundaries, float[] times,
        float[] ends, int sampleCount, int rate, IReadOnlyList<int> turns, Func<int, bool> canCut)
    {
        var all = new SortedSet<int>(boundaries);
        var moved = new HashSet<int>();
        var margin = (int)(MinPieceSeconds * rate);
        var speechEnd = Math.Min(sampleCount, Sample(ends[^1], rate));
        foreach (var turn in turns)
        {
            var best = -1;
            var bestDistance = double.MaxValue;
            // Every piece may begin a line, so a change with no punctuation near it still cuts there.
            for (var i = 1; i < times.Length; i++)
            {
                var at = Sample(times[i], rate);
                if (!canCut(i) || at - Sample(times[0], rate) < margin || speechEnd - at < margin) continue;
                var distance = Math.Abs(at - turn);
                if (distance > SnapSeconds * rate || distance >= bestDistance) continue;
                bestDistance = distance;
                best = i;
            }
            if (best <= 0) continue;
            all.Add(best);
            moved.Add(best);
        }
        return ([.. all], moved);
    }

    /// Drops line starts that would leave nothing readable before them, so no line is only
    /// punctuation and no line is empty at the end of the clip. A dropped speaker change goes with
    /// the start it would have created.
    private static (List<int> Boundaries, HashSet<int> Turns) DropEmpty(string text, int[] starts,
        List<int> boundaries, HashSet<int> turns)
    {
        var kept = new List<int>(boundaries.Count) { boundaries[0] };
        var keptTurns = new HashSet<int>();
        for (var k = 1; k < boundaries.Count; k++)
        {
            var cut = starts[boundaries[k]];
            if (!Readable(text, starts[kept[^1]], cut)) continue;
            if (!Readable(text, cut, text.Length)) continue;
            kept.Add(boundaries[k]);
            if (turns.Contains(boundaries[k])) keptTurns.Add(boundaries[k]);
        }
        return (kept, keptTurns);
    }

    private static bool Readable(string text, int from, int to)
    {
        for (var i = Math.Max(0, from); i < Math.Min(to, text.Length); i++)
            if (char.IsLetterOrDigit(text[i])) return true;
        return false;
    }

    private static int Sample(float seconds, int rate) => (int)Math.Round((double)seconds * rate);

    internal static TimedLine WholeClip(Recognized whole, int sampleCount, int rate, SpeechVocabulary? vocabulary)
    {
        var (text, fixes) = Clean(whole.Text, whole.Raw != null ? vocabulary : null);
        return new(text, 0, sampleCount / (double)rate, 0, sampleCount, fixes ?? LineFix.Kept(whole.Fixes, text));
    }

    /// The line as shown: tidied, then corrected against the user's glossary on this line alone, so
    /// a replacement can never move the offsets of another line. Only the corrections still visible
    /// in the text are kept, as for any other line.
    private static (string Text, IReadOnlyList<LineFix>? Fixes) Clean(string raw, SpeechVocabulary? vocabulary)
    {
        var text = HeardText.Clean(raw);
        // The shared cleaner strips a leading ASCII hyphen; here it is the number's minus sign.
        if (raw.AsSpan().TrimStart() is ['-', >= '0' and <= '9', ..]) text = "-" + text;
        if (text.Length == 0 || vocabulary?.Fix is not { } fix) return (text, null);
        try
        {
            var (fixedText, fixes) = fix(text);
            return (fixedText, LineFix.Kept(fixes, fixedText));
        }
        catch (Exception e)
        {
            Log.Debug($"asr: line glossary fix failed ({e.GetType().Name})");
            return (text, null);
        }
    }
}
