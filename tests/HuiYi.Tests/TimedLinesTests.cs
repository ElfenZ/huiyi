using HuiYi.Speech;

namespace HuiYi.Tests;

/// Laying one timed answer out as several lines: where it cuts, what it never cuts through, and
/// what it does with a clock it cannot trust.
public sealed class TimedLinesTests
{
    private const int Rate = Recognizer.SampleRate;

    /// Builds a timed answer whose pieces sit edge to edge, exactly as the decoder wrote them.
    private static Recognized Timed(params (string Piece, float Start, float End)[] pieces)
    {
        var text = string.Concat(pieces.Select(p => p.Piece));
        return new(text, "zh-CN", [.. pieces.Select(p => p.Piece)], [.. pieces.Select(p => p.Start)])
        {
            Ends = [.. pieces.Select(p => p.End)],
            Raw = text,
        };
    }

    private static IReadOnlyList<TimedLine> Split(Recognized whole, double seconds, SpeechVocabulary? vocabulary = null,
        IReadOnlyList<int>? turns = null) =>
        TimedLines.Split(whole, (int)(seconds * Rate), Rate, vocabulary, turns)!;

    [Fact]
    public void TwoSentencesBecomeTwoLinesWithTheirOwnAbsoluteTimes()
    {
        var whole = Timed(("今天先确认网关配置。", 0.5f, 2.5f), ("再跑一轮压测。", 2.7f, 4.6f));
        var lines = Split(whole, 5);
        Assert.Equal(new[] { "今天先确认网关配置。", "再跑一轮压测。" }, lines.Select(l => l.Text));
        Assert.Equal(0.5, lines[0].Start, 3);
        Assert.Equal(2.5, lines[0].End, 3);
        Assert.Equal(2.7, lines[1].Start, 3);
        Assert.Equal(4.6, lines[1].End, 3);
        // No word is lost or repeated across the boundary.
        Assert.Equal("今天先确认网关配置。再跑一轮压测。", string.Concat(lines.Select(l => l.Text)));
    }

    [Fact]
    public void DecimalsVersionsAndEmailAddressesAreNeverCut()
    {
        // One sentence holding a number, a version and an address: nothing inside them may end a line.
        var whole = Timed(("The rate is 3.14 and the build is v1.2.3 for first.last@example.test today.", 0f, 3f),
            (" So measure the edge now.", 3f, 6f));
        var lines = Split(whole, 6.5);
        Assert.Equal("The rate is 3.14 and the build is v1.2.3 for first.last@example.test today.", lines[0].Text);
        Assert.Single(lines, line => line.Text.Contains("3.14"));
        Assert.Single(lines, line => line.Text.Contains("v1.2.3"));
        Assert.Single(lines, line => line.Text.Contains("first.last@example.test"));
    }

    [Fact]
    public void ALatinFullStopGluedToAWordIsNotASentenceEnd()
    {
        // "e.g." inside a sentence must not end the line.
        var whole = Timed(("Use a gateway, e.g. nginx, for the edge.", 0f, 4f), (" Then measure.", 4f, 6f));
        var lines = Split(whole, 6.5);
        Assert.Equal("Use a gateway, e.g. nginx, for the edge.", lines[0].Text);
    }

    [Fact]
    public void ALineThatRunsLongIsCutAtItsLastClauseEnd()
    {
        var pieces = Enumerable.Range(0, 20).Select(i => ($"第{i}句话，", i * 1.0f, i * 1.0f + 1.0f)).ToArray();
        var text = string.Concat(pieces.Select(p => p.Item1));
        var lines = Split(Timed(pieces), 21);
        Assert.True(lines.Count > 1, "a long unbroken stretch must still be cut");
        Assert.All(lines, line => Assert.EndsWith("，", line.Text));
        Assert.Equal(text, string.Concat(lines.Select(l => l.Text)));
    }

    [Fact]
    public void AClockSlightlyPastTheClipEndIsClippedButAFarOneIsRejected()
    {
        var whole = Timed(("sentence", 0f, 1f));
        // Rounding at the very end may land a few milliseconds (here 6 ms) past the clip: clipped, kept.
        var clipped = Assert.Single(TimedLines.Split(whole, Rate - 96, Rate, null)!);
        Assert.Equal(Rate - 96, clipped.ToSample);
        Assert.Equal(clipped.ToSample / (double)Rate, clipped.End, 6);
        // Beyond the rounding slack the clock still cannot be trusted.
        Assert.Null(TimedLines.Split(whole, Rate - (int)(TimedLines.ClipEndSlackSeconds * Rate) - 2, Rate, null));
    }

    [Fact]
    public void AnUnusableClockKeepsTheWholeClipAsOneLine()
    {
        var backwards = new Recognized("前一句。后一句。", "zh-CN", ["前一句。", "后一句。"], [2f, 1f]) { Raw = "前一句。后一句。" };
        Assert.Null(TimedLines.Split(backwards, Rate * 6, Rate, null));
        var nan = new Recognized("前一句。后一句。", "zh-CN", ["前一句。", "后一句。"], [float.NaN, 1f]) { Raw = "前一句。后一句。" };
        Assert.Null(TimedLines.Split(nan, Rate * 6, Rate, null));
        var beyondClip = new Recognized("前一句。后一句。", "zh-CN", ["前一句。", "后一句。"], [0f, 60f]) { Raw = "前一句。后一句。" };
        Assert.Null(TimedLines.Split(beyondClip, Rate * 3, Rate, null));
        // The ends must describe the same clock as the starts.
        var brokenEnds = new Recognized("前一句。后一句。", "zh-CN", ["前一句。", "后一句。"], [0f, 1f])
            { Raw = "前一句。后一句。", Ends = [1f] };
        Assert.Null(TimedLines.Split(brokenEnds, Rate * 6, Rate, null));
    }

    [Fact]
    public void PiecesThatNoLongerSitInTheTextKeepTheClipAsOneLine()
    {
        // The text lost the pieces the decoder wrote: laying it out would cut in the wrong place.
        var mismatched = new Recognized("完全不同的文字在这里。", "zh-CN", ["前一句。", "后一句。"], [0f, 1f]) { Raw = "完全不同的文字在这里。" };
        Assert.Null(TimedLines.Split(mismatched, Rate * 6, Rate, null));
    }

    [Fact]
    public void AGlossaryTermIsCorrectedInsideItsOwnLineOnly()
    {
        var vocabulary = new SpeechVocabulary([new() { Text = "网关", Misheard = ["网管"] }],
            text => new TermFixer([new() { Text = "网关", Misheard = ["网管"] }]).Fix(text));
        var whole = Timed(("先看网管配置。", 0f, 1.5f), ("再看网管日志。", 1.5f, 3f));
        var lines = Split(whole, 3.5, vocabulary);
        Assert.Equal(new[] { "先看网关配置。", "再看网关日志。" }, lines.Select(l => l.Text));
        // The corrections are reported per line, so the transcript can underline them where they are.
        Assert.All(lines, line => Assert.NotNull(line.Fixes));
        Assert.All(lines, line => Assert.Contains(line.Fixes!, fix => fix.To == "网关"));
    }

    [Fact]
    public void ASpeakerChangeInsideTheClipStartsANewLineEvenWhenTheTextHasNoPunctuation()
    {
        // One stretch, two people, neither a pause nor a punctuation mark between them.
        var whole = Timed(("我先说一句", 0f, 1.6f), ("然后换你说", 1.6f, 3.2f));
        var without = Split(whole, 3.5);
        Assert.Single(without);
        var with = Split(whole, 3.5, turns: [(int)(1.6 * Rate)]);
        Assert.Equal(new[] { "我先说一句", "然后换你说" }, with.Select(l => l.Text));
        Assert.False(with[0].NewSpeaker);
        Assert.True(with[1].NewSpeaker);
    }

    [Fact]
    public void ASpeakerChangeSnapsOntoTheNearestWordBoundary()
    {
        var whole = Timed(("第一句。", 0f, 1.0f), ("第二句。", 1.0f, 2.0f));
        // The voiceprint put the change 0.4 s late, inside the second sentence's first word.
        var lines = Split(whole, 2.5, turns: [(int)(1.4 * Rate)]);
        Assert.Equal(new[] { "第一句。", "第二句。" }, lines.Select(l => l.Text));
        Assert.True(lines[1].NewSpeaker);
    }

    [Fact]
    public void TwoPeopleInsideOneClipEachKeepTheirOwnAudio()
    {
        var whole = Timed(("我说完了。", 0f, 1.5f), ("你接着说。", 1.5f, 3f));
        var lines = Split(whole, 3.5);
        Assert.Equal(2, lines.Count);
        // The first line's audio ends before the second's starts: one voiceprint never blends two people.
        Assert.True(lines[0].ToSample <= lines[1].FromSample);
        Assert.InRange(lines[1].FromSample, (int)(1.5 * Rate) - 16, (int)(1.5 * Rate) + 16);
    }

    [Fact]
    public void EveryLineStaysInsideTheClipAndInOrder()
    {
        var whole = Timed(("第一句。", 0f, 1f), ("第二句。", 1f, 2f), ("第三句。", 2f, 3f));
        var lines = Split(whole, 3);
        for (var i = 0; i < lines.Count; i++)
        {
            Assert.True(lines[i].FromSample >= 0);
            Assert.True(lines[i].ToSample <= 3 * Rate);
            Assert.True(lines[i].ToSample > lines[i].FromSample);
            if (i > 0) Assert.True(lines[i].FromSample >= lines[i - 1].FromSample);
        }
    }

    [Fact]
    public void AnEmptyPieceNeverMakesAnEmptyLine()
    {
        var whole = Timed(("先看配置。", 0f, 1f), ("  ", 1f, 1.05f), ("然后压测。", 1.05f, 2f));
        var lines = Split(whole, 2.5);
        Assert.DoesNotContain(lines, line => line.Text.Length == 0);
        Assert.Equal(new[] { "先看配置。", "然后压测。" }, lines.Select(l => l.Text));
    }

    [Fact]
    public void SentencesKeepExactSampleOffsetsEvenLateInTheRecording()
    {
        var thirdHour = 3 * 3600 * Rate;
        var lines = SplitAtSamples("开会了。现在开始。", [
            new(0, 3, thirdHour + 48, thirdHour + 19_200),
            new(4, 8, thirdHour + 20_801, thirdHour + 44_801),
        ], null).ToArray();
        Assert.Equal(new[] { "开会了。", "现在开始。" }, lines.Select(line => line.Text));
        Assert.Equal((thirdHour + 48, thirdHour + 19_200), (lines[0].FromSample, lines[0].ToSample));
        Assert.Equal((thirdHour + 20_801, thirdHour + 44_801), (lines[1].FromSample, lines[1].ToSample));
    }

    [Fact]
    public void LongTurnSplitsAtAClauseBeforeItsLongestPause()
    {
        const string text = "半年前发来的内容，都是我们要核对的信息但没有标点直至整句说完。";
        var clause = text.IndexOf('，') + 1;
        var pieces = text.Select((_, i) => new SamplePiece(i, i + 1, i * Rate + (i >= 13 ? Rate : 0),
            i * Rate + Rate / 2 + (i >= 13 ? Rate : 0))).ToArray();
        var lines = SplitAtSamples(text, pieces, null).ToArray();
        Assert.Equal(text[..clause], lines[0].Text);
        Assert.Equal(text, string.Concat(lines.Select(line => line.Text)));
    }

    [Fact]
    public void GlossaryCorrectionsAreKeptOnTheirOwnLines()
    {
        GlossaryTerm term = new() { Text = "网关", Misheard = ["网管"] };
        var vocabulary = new SpeechVocabulary([term], new TermFixer([term]).Fix);
        var lines = SplitAtSamples("先看网管配置。再看网管日志。", [new(0, 7, 0, Rate), new(7, 14, Rate, 2 * Rate)], vocabulary).ToArray();
        Assert.Equal(new[] { "先看网关配置。", "再看网关日志。" }, lines.Select(line => line.Text));
        Assert.All(lines, line => Assert.Equal("网关", Assert.Single(line.Fixes!).To));
    }
    internal readonly record struct SamplePiece(int TextFrom, int TextTo, int FromSample, int ToSample);

    internal static IEnumerable<TimedLine> SplitAtSamples(string text, SamplePiece[] pieces, SpeechVocabulary? vocabulary)
    {
        // Decoder clocks are relative to a finite clip even if the recording clock is hours in.
        var origin = pieces[0].FromSample;
        var heard = new Recognized(text, "auto",
            pieces.Select(piece => text[piece.TextFrom..piece.TextTo]).ToArray(),
            pieces.Select(piece => (piece.FromSample - origin) / (float)Rate).ToArray())
        {
            Raw = text,
            Ends = pieces.Select(piece => (piece.ToSample - origin) / (float)Rate).ToArray(),
        };
        var duration = pieces[^1].ToSample - origin;
        return TimedLines.Split(heard, duration, Rate, vocabulary)!
            .Select(line => line with { FromSample = line.FromSample + origin, ToSample = line.ToSample + origin });
    }
}
