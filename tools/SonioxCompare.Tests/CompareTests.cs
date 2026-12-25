using System.Text.Json;

public sealed class CompareTests
{
    [Fact]
    public void PreviewIsDefaultAndConfirmationIsExplicit()
    {
        string[] args = ["audio.m4a", "--from", "0", "--to", "600", "--ref", "ref.md", "--out", "results"];
        var preview = Assert.IsType<CompareOptions>(CompareOptions.Parse(args));
        Assert.False(preview.Confirm);
        Assert.Equal(600, preview.To);
        Assert.True(CompareOptions.Parse([.. args, "--confirm-upload"])!.Confirm);
        Assert.Null(CompareOptions.Parse([.. args, "--confirm-upload", "--confirm-upload"]));
    }

    [Theory]
    [InlineData("NaN", "600")]
    [InlineData("0", "Infinity")]
    [InlineData("10", "10")]
    [InlineData("10", "9")]
    [InlineData("-1", "2")]
    public void InvalidRangeCannotStartAComparison(string from, string to) =>
        Assert.Null(CompareOptions.Parse(["audio.m4a", "--from", from, "--to", to, "--ref", "ref.md", "--out", "results"]));

    [Fact]
    public void TheTwoArmRunDoesNotRequireAnUnrelatedReference()
    {
        string[] args = ["audio.m4a", "--from", "0", "--to", "737.8", "--out", "results"];
        Assert.Null(CompareOptions.Parse(args));
        Assert.True(CompareOptions.Parse([.. args, "--baseline-only"])!.BaselineOnly);
    }

    [Fact]
    public void CerCountsUnicodeCharactersAndIgnoresPunctuationCaseAndWhitespace()
    {
        var score = SonioxCompareMetrics.Cer("Felix， 𠀀韵达!", "felix 𠀀云达");
        Assert.Equal(8, score.ReferenceChars);
        Assert.Equal(1, score.Edits);
        Assert.Equal(0.125, score.Rate);
        Assert.Equal(3, SonioxCompareMetrics.Cer("kitten", "sitting").Edits);
        Assert.Null(SonioxCompareMetrics.Cer("!", "a").Rate);
    }

    [Theory]
    [InlineData(99d, -1)]
    [InlineData(100d, 0)]
    [InlineData(400d, 0)]
    [InlineData(700d, 0)]
    [InlineData(701d, -1)]
    [InlineData(800d, 1)]
    [InlineData(1300d, 2)]
    [InlineData(1751d, -1)]
    [InlineData(null, -1)]
    public void TokenOwnershipPrefersContainingSegmentAndOnlyExtendsPreviousBy300Ms(double? start, int expected)
    {
        CompareSpan[] segments = [new(100, 400), new(800, 1100), new(1300, 1450)];
        Assert.Equal(expected, SonioxCompareMetrics.Owner(segments, start));
    }

    [Fact]
    public void ReferenceUsesStartTimestampAndReadsTheTextBlock()
    {
        string[] source = ["# Header", "### S1 · 1 · 0:59", "a", "", "### S2 · 2 · 1:00", "b", "c", "### S2 · 2 · 2:00", "d"];
        Assert.Equal(new CompareLine(0, "b c"), Assert.Single(SonioxCompareMetrics.ReadReference(source, 60000, 120000)));
    }

    [Fact]
    public void KeepAliveAndFinalizeAreDocumentedApplicationMessages()
    {
        using var ping = JsonDocument.Parse(SonioxCompareWire.Ping(7));
        Assert.Equal("ping", ping.RootElement.GetProperty("type").GetString());
        Assert.Equal(7, ping.RootElement.GetProperty("id").GetInt32());
        Assert.Equal(2, ping.RootElement.EnumerateObject().Count());
        using var finalize = JsonDocument.Parse(SonioxCompareWire.Finalize);
        Assert.Equal("finalize", finalize.RootElement.GetProperty("type").GetString());
    }
}
