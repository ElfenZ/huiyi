using HuiYi.Speech;

namespace HuiYi.Tests;

/// The review findings that must not come back: a numeric line never dropped, an untrustworthy clock
/// giving one line instead of a pinched one, and the real service shape (punctuated text, unpunctuated
/// segments) cut at the text's own boundaries.
public sealed class TimedLinesReviewTests
{
    private const int Rate = Recognizer.SampleRate;

    private static Recognized Answer(string text, params (string Piece, float Start, float End)[] pieces) =>
        new(text, "zh-CN", [.. pieces.Select(p => p.Piece)], [.. pieces.Select(p => p.Start)])
        {
            Ends = [.. pieces.Select(p => p.End)],
            Raw = text,
        };

    private static IReadOnlyList<TimedLine>? Split(Recognized whole, double seconds) =>
        TimedLines.Split(whole, (int)(seconds * Rate), Rate, null);

    [Theory]
    [InlineData("温度是3.14度。下一项。", "温度是|3|14|度|下一项", "温度是3.14度。")]
    [InlineData("版本是v1.2.3。下一项。", "版本是|v1|2|3|下一项", "版本是v1.2.3。")]
    [InlineData("发给first.last@example.test。下一项。", "发给|first|last|example|test|下一项", "发给first.last@example.test。")]
    public void PunctuationOmittedByTheAlignerDoesNotSplitNumbersVersionsOrEmail(string text, string tokens, string first)
    {
        var parts = tokens.Split('|').Select((piece, i) => (piece, (float)i, (float)i + .5f)).ToArray();
        var whole = Answer(text, parts);
        // Even a speaker point at the period inside the protected text must not cut that value.
        var lines = TimedLines.Split(whole, 7 * Rate, Rate, null, [2 * Rate])!;
        Assert.Equal(new[] { first, "下一项。" }, lines.Select(line => line.Text));
    }

    [Theory]
    [InlineData("The current recorded temperature is", '-')]
    [InlineData("The current recorded temperature is", '+')]
    [InlineData("The current recorded temperature is", '−')]
    [InlineData("Ready.", '-')]
    public void OmittedNumericSignStaysWithItsNumberAndReplaySpan(string prefix, char sign)
    {
        var numberLine = $"{sign}3.14 degrees.";
        const string next = "Next reading follows.";
        var text = $"{prefix} {numberLine} {next}";
        var whole = Answer(text, (prefix.TrimEnd('.'), 0.5f, 2f), ("3", 3f, 3.5f), ("14", 3.5f, 4f),
            ("degrees", 4f, 5.5f), ("Next reading follows", 6.5f, 7.5f));
        var lines = Split(whole, 8)!;
        Assert.Equal(new[] { prefix, numberLine, next }, lines.Select(line => line.Text));
        Assert.Equal(text, string.Join(" ", lines.Select(line => line.Text)));
        Assert.Equal(new[] { (Rate / 2, 2 * Rate), (3 * Rate, 11 * Rate / 2), (13 * Rate / 2, 15 * Rate / 2) },
            lines.Select(line => (line.FromSample, line.ToSample)));
    }

    [Fact]
    public void ASeparatelyAlignedSignStaysWithItsIntegerAtASpeakerChange()
    {
        var whole = Answer("The minimum was -3 degrees.", ("The minimum was", 0f, 1f), ("-", 2f, 2.25f),
            ("3", 2.5f, 3f), ("degrees", 3.5f, 4.5f));
        var lines = TimedLines.Split(whole, 5 * Rate, Rate, null, [5 * Rate / 2])!;
        Assert.Equal(new[] { "The minimum was", "-3 degrees." }, lines.Select(line => line.Text));
        Assert.Equal(2 * Rate, lines[1].FromSample);
        Assert.True(lines[1].NewSpeaker);
    }

    [Fact]
    public void ANumericLineSurvivesTheLayout()
    {
        var whole = Answer("第一项。12345", ("第一项。", 0f, 1f), ("12345", 1f, 2f));
        var lines = Split(whole, 3)!;
        Assert.Equal(new[] { "第一项。", "12345" }, lines.Select(l => l.Text));
    }

    [Fact]
    public void TheRealShapeIsCutWhereTheTextPutsItsPunctuation()
    {
        // The service returns "开会了。现在开始。" with segments that carry no punctuation at all.
        var whole = Answer("开会了。现在开始。", ("开会了", 0f, 1.2f), ("现在开始", 1.2f, 2.8f));
        var lines = Split(whole, 4)!;
        Assert.Equal(new[] { "开会了。", "现在开始。" }, lines.Select(l => l.Text));
        Assert.Equal(0.0, lines[0].Start, 3);
        Assert.Equal(2.8, lines[1].End, 3);
    }

    [Fact]
    public void OnePunctuatedSentenceAtTheEndOfTheClipIsOneLine()
    {
        var whole = Answer("开会了。", ("开会了", 0f, 1.2f));
        var lines = Split(whole, 4)!;
        Assert.Equal("开会了。", Assert.Single(lines).Text);
    }

    [Theory]
    [InlineData(0f, 3f, 2f, 4f)]     // the second piece starts before the first ends
    [InlineData(0f, 1f, 5.5f, 6f)]   // starts after the 5 s clip ends
    [InlineData(2f, 1f, 3f, 4f)]     // ends before it starts
    [InlineData(0f, 1.5f, 1f, 2f)]   // the next piece overlaps the one before
    public void AnUntrustworthyClockMakesTheWholeClipOneLine(float a0, float a1, float b0, float b1)
    {
        // The caller keeps the clip whole. Nothing is pinched to the clip's end, so no time is invented.
        var whole = Answer("第一句。12345", ("第一句。", a0, a1), ("12345", b0, b1));
        Assert.Null(Split(whole, 5));
    }

    [Fact]
    public void AZeroLengthPieceIsTheAlignersRoundingNotABadClock()
    {
        // The service legitimately reports "了" as {"start_time":2.0,"end_time":2.0}; the clip must
        // still be laid out line by line instead of falling back to one whole line.
        var whole = Answer("韵达进来了吗？进来，咱们就开始了。",
            ("韵", 0f, 0f), ("达", 0f, 0.16f), ("进", 0.16f, 0.4f), ("来", 0.4f, 0.48f), ("了", 0.48f, 0.56f),
            ("吗", 0.56f, 0.72f), ("进", 0.8f, 0.96f), ("来", 0.96f, 1.04f), ("咱", 1.04f, 1.2f), ("们", 1.2f, 1.28f),
            ("就", 1.28f, 1.36f), ("开", 1.36f, 1.52f), ("始", 1.52f, 1.6f), ("了", 1.76f, 1.76f));
        var lines = Split(whole, 3.2)!;
        Assert.Equal(new[] { "韵达进来了吗？", "进来，咱们就开始了。" }, lines.Select(l => l.Text));
        Assert.Equal(0, lines[0].FromSample);
        Assert.True(lines[1].FromSample < lines[1].ToSample);
        Assert.True(lines[0].ToSample <= lines[1].FromSample);
        Assert.InRange(lines[1].ToSample, (int)(1.76f * Rate) - 1, (int)(1.76f * Rate) + 1);
    }

    [Fact]
    public void AZeroLengthPieceClosingALineUsesItsStartAsItsEnd()
    {
        // "好了。吧。" with the aligner giving "了" no length at all: the first line still ends at
        // that piece's time and the second line starts at the next piece.
        var whole = Answer("好了。吧。", ("好", 0f, 0.5f), ("了", 0.5f, 0.5f), ("吧", 1.0f, 1.5f));
        var lines = Split(whole, 1.6)!;
        Assert.Equal(new[] { "好了。", "吧。" }, lines.Select(l => l.Text));
        Assert.Equal((int)(0.5f * Rate), lines[0].FromSample is 0 ? lines[0].ToSample : -1);
        Assert.Equal((int)(1.0f * Rate), lines[1].FromSample);
        Assert.True(lines[0].ToSample <= lines[1].FromSample);
    }

    [Fact]
    public void AZeroLengthOnlyLineGetsAShortSpanOfItsOwn()
    {
        // A line whose only piece has no length runs at most half a second from its start (and to
        // the next piece if that comes sooner), so it replays without borrowing the next speaker's words.
        var whole = Answer("啊。好。", ("啊", 0.5f, 0.5f), ("好", 1.2f, 1.6f));
        var lines = Split(whole, 2.0)!;
        Assert.Equal(new[] { "啊。", "好。" }, lines.Select(l => l.Text));
        Assert.Equal((int)(0.5f * Rate), lines[0].FromSample);
        Assert.Equal((int)(1.0f * Rate), lines[0].ToSample);
        Assert.Equal((int)(1.2f * Rate), lines[1].FromSample);
    }

    [Fact]
    public void AClockInsideTheClipStillLaysOutItsLines()
    {
        var whole = Answer("第一句。12345", ("第一句。", 0f, 1f), ("12345", 2f, 4.5f));
        var lines = Split(whole, 5)!;
        Assert.Equal(new[] { "第一句。", "12345" }, lines.Select(l => l.Text));
        Assert.All(lines, line => Assert.InRange(line.End, 0, 5));
    }

    [Fact]
    public void APieceTouchingTheClipEndIsStillValid()
    {
        var whole = Answer("第一句。第二句。", ("第一句。", 0f, 1f), ("第二句。", 1f, 5f));
        Assert.NotNull(Split(whole, 5));
    }

    [Theory]
    [InlineData("温度是3.14度。下一项。", "温度是|3|14|度|下一项", "温度是3.14度。")]
    [InlineData("版本是v1.2.3。下一项。", "版本是|v1|2|3|下一项", "版本是v1.2.3。")]
    [InlineData("发给first.last@example.test。下一项。", "发给|first|last|example|test|下一项", "发给first.last@example.test。")]
    public void PunctuationDoesNotBreakADecimalVersionOrEmail(string text, string words, string first)
    {
        var lines = Layout(text, words);
        Assert.Equal(new[] { first, "下一项。" }, lines.Select(line => line.Text));
    }

    [Theory]
    [InlineData('-')]
    [InlineData('+')]
    [InlineData('−')]
    public void AnUnclockedNumericSignStaysWithTheNumber(char sign)
    {
        var lines = Layout($"Ready. {sign}3.14 degrees. Next reading follows.", "Ready|3|14|degrees|Next reading follows");
        Assert.Equal(new[] { "Ready.", $"{sign}3.14 degrees.", "Next reading follows." }, lines.Select(line => line.Text));
        Assert.Equal(Recognizer.SampleRate, lines[1].FromSample);
    }

    [Fact]
    public void NumericContentIsNotDiscarded()
    {
        var lines = Layout("第一项。12345", "第一项|12345");
        Assert.Equal(new[] { "第一项。", "12345" }, lines.Select(line => line.Text));
    }
    private static TimedLine[] Layout(string text, string words)
    {
        var stop = 0;
        var pieces = words.Split('|').Select((word, i) =>
        {
            var start = text.IndexOf(word, stop, StringComparison.Ordinal);
            stop = start + word.Length;
            var sample = i * Recognizer.SampleRate;
            return new TimedLinesTests.SamplePiece(start, stop, sample, sample + Recognizer.SampleRate / 2);
        }).ToArray();
        return TimedLinesTests.SplitAtSamples(text, pieces, null).ToArray();
    }
}
