using HuiYi.Speech;

namespace HuiYi.Tests;

/// A re-transcription whose decoder returns one clip with timed pieces: the clip becomes several
/// transcript lines, while requests, progress, retries and adoption stay counted per clip.
public sealed class ArchiveTimedSegmentsTests
{
    private const int Rate = Recognizer.SampleRate;

    /// A decoder answer whose pieces sit edge to edge, exactly as the service wrote them.
    private static Recognized Answer(params (string Piece, float Start, float End)[] pieces)
    {
        var text = string.Concat(pieces.Select(p => p.Piece));
        return new(text, "zh-CN", [.. pieces.Select(p => p.Piece)], [.. pieces.Select(p => p.Start)])
        {
            Ends = [.. pieces.Select(p => p.End)],
            Raw = text,
        };
    }

    /// One one-second clip, for checks that are about what a single answer becomes.
    private static ArchiveTranscription OneClip()
    {
        var archive = new ArchiveTranscription("fixture", 1);
        archive.AddSegment(0, Enumerable.Repeat(0.25f, Rate).ToArray());
        archive.FinishSegmentation(1, 1);
        return archive;
    }

    /// Three one-second clips, each marked with its own index in every sample so a decoder can tell
    /// them apart whatever order the scheduler works in.
    private static ArchiveTranscription Clips(int concurrency = 2)
    {
        var archive = new ArchiveTranscription("fixture", concurrency);
        for (var i = 0; i < 3; i++) archive.AddSegment(i * Rate, Enumerable.Repeat(0.25f + i * 0.25f, Rate).ToArray());
        archive.FinishSegmentation(3, 3);
        return archive;
    }

    [Fact]
    public async Task EachClipBecomesItsOwnLinesAndTheWholeDraftKeepsTheirOrder()
    {
        using var archive = Clips();
        var draft = await archive.RunAsync((_, _, _) =>
            Task.FromResult(Answer(("第一句。", 0f, 0.5f), ("第二句。", 0.5f, 1f))), false, null, CancellationToken.None, timedSegments: true);
        Assert.Equal(6, draft.Lines.Count);
        // Each line has a real span, and the transcript stays in time order across all the clips.
        Assert.All(draft.Lines, line => Assert.True(line.End > line.T));
        for (var i = 1; i < draft.Lines.Count; i++) Assert.True(draft.Lines[i].T >= draft.Lines[i - 1].T);
        Assert.Equal(
            new[] { "第一句。", "第二句。", "第一句。", "第二句。", "第一句。", "第二句。" },
            draft.Lines.Select(l => l.Src));
    }

    [Fact]
    public async Task RequestsAndProgressStayCountedPerClipNotPerLine()
    {
        using var archive = Clips();
        var calls = new List<int>();
        var updates = new List<ArchiveTranscriptProgress>();
        var draft = await archive.RunAsync((samples, _, _) =>
        {
            lock (calls) calls.Add(samples.Length);
            return Task.FromResult(Answer(("甲。", 0f, 0.4f), ("乙。", 0.4f, 0.8f), ("丙。", 0.8f, 1f)));
        }, false, new InlineProgress(updates.Add), CancellationToken.None, timedSegments: true);
        Assert.Equal(3, calls.Count);
        Assert.Equal(3, archive.SegmentCount);
        Assert.Equal(9, draft.Lines.Count);
        // Progress still counts the three clips, and reaches its total exactly once.
        Assert.Equal(3, updates.Where(u => u.Total == 3).Max(u => u.Completed));
        Assert.Equal(0, updates[^1].Failed);
        Assert.True(archive.CanAdopt());
    }

    [Fact]
    public async Task APreviewOfOneClipListsEveryLineItProduced()
    {
        using var archive = Clips(concurrency: 1);
        ArchiveSegmentPreview? seen = null;
        await archive.RunAsync((samples, _, _) =>
        {
            var index = (int)Math.Round((double)Interlocked.Increment(ref calls));
            return Task.FromResult(index == 1
                ? Answer(("第一句。", 0f, 0.4f), ("第二句。", 0.4f, 0.9f))
                : Answer(("另一段。", 0f, 0.9f)));
        }, false, new InlineProgress(update =>
        {
            if (update.Segment is { Index: 0 } first) seen = first;
        }), CancellationToken.None, timedSegments: true);
        Assert.NotNull(seen);
        Assert.Equal(2, seen!.Lines.Count);
        Assert.Equal("第一句。", seen.Line!.Src);
        Assert.Equal(seen.Lines[0], seen.Line);
        Assert.True(seen.Lines[1].T >= seen.Lines[0].T);
    }

    [Fact]
    public async Task RetryingOneFailedClipReplacesOnlyThatClipsLines()
    {
        using var archive = Clips(concurrency: 1);
        // Each clip's samples carry its index (0.25, 0.5, 0.75): the middle clip fails every attempt.
        Task<Recognized> First(float[] samples, Action<string> _, CancellationToken token)
        {
            if (Math.Abs(samples[0] - 0.5f) < 0.01f) throw new CloudRequestException("disconnected");
            return Task.FromResult(Answer(("好的一句。", 0f, 0.5f), ("好的另一句。", 0.5f, 1f)));
        }
        var draft = await archive.RunAsync(First, false, null, CancellationToken.None, timedSegments: true);
        Assert.Equal(1, archive.FailedCount);
        Assert.Equal(4, draft.Lines.Count);
        var before = draft.Lines.Select(l => l.Id).ToArray();
        Assert.Equal("好的一句。", draft.Lines[0].Src);
        Assert.Equal("好的一句。", draft.Lines[2].Src);

        var retryCalls = 0;
        var fixedDraft = await archive.RunAsync((_, _, _) =>
        {
            retryCalls++;
            return Task.FromResult(Answer(("补上的一句。", 0f, 1f)));
        }, true, null, CancellationToken.None, timedSegments: true);
        Assert.Equal(1, retryCalls);
        Assert.Equal(5, fixedDraft.Lines.Count);
        // The clips that already succeeded keep their lines; only the failed clip's lines are new.
        Assert.Equal(before[..2], fixedDraft.Lines[..2].Select(l => l.Id));
        Assert.Equal(before[2..], fixedDraft.Lines[3..].Select(l => l.Id));
        Assert.Equal("补上的一句。", fixedDraft.Lines[2].Src);
        Assert.True(archive.CanAdopt());
    }

    [Fact]
    public async Task AFailedClipStaysFailedAndProducesNoLines()
    {
        using var archive = Clips(concurrency: 1);
        await archive.RunAsync((_, _, _) =>
            Task.FromException<Recognized>(new CloudRequestException("rejected", retryable: false)),
            false, null, CancellationToken.None, timedSegments: true);
        Assert.Equal(3, archive.FailedCount);
        Assert.False(archive.CanAdopt());
        Assert.True(archive.CanAdopt(acceptMissing: true) == false);
        Assert.True(archive.CanRetry);
    }

    [Fact]
    public async Task EveryLineCanBeReplayedAtItsOwnPlaceInTheRecording()
    {
        using var archive = Clips(concurrency: 1);
        var draft = await archive.RunAsync((samples, _, _) =>
            Task.FromResult(Answer(("第一句。", 0f, 0.5f), ("第二句。", 0.5f, 1f))), false, null, CancellationToken.None, timedSegments: true);
        // Each line's span sits inside the recording and after the one before it, so clicking it
        // replays its own words and not another line's.
        var seconds = draft.EndedAt!.Value.Subtract(draft.StartedAt).TotalSeconds;
        Assert.Equal(3.0, seconds, 3);
        foreach (var line in draft.Lines)
        {
            Assert.InRange(line.T, 0, seconds);
            Assert.InRange(line.End!.Value, line.T, seconds);
        }
        for (var i = 1; i < draft.Lines.Count; i++) Assert.True(draft.Lines[i].T >= draft.Lines[i - 1].T);
    }

    [Fact]
    public async Task AnEmptyAnswerFromOneClipDoesNotMakeAnEmptyLine()
    {
        using var archive = Clips(concurrency: 1);
        await archive.RunAsync((_, _, _) => Task.FromResult(new Recognized("", "")), false, null, CancellationToken.None, timedSegments: true);
        Assert.Equal(0, archive.FailedCount);
        Assert.False(archive.CanAdopt(acceptMissing: true));
    }


    [Fact]
    public async Task TheGlossaryIsCorrectedInsideEachLineItAppearsIn()
    {
        using var archive = OneClip();
        var vocabulary = new SpeechVocabulary([new() { Text = "网关", Misheard = ["网管"] }],
            text => new TermFixer([new() { Text = "网关", Misheard = ["网管"] }]).Fix(text));
        const string raw = "先看网管配置。再看网管日志。";
        var answer = new Recognized(raw, "zh-CN", ["先看网管配置。", "再看网管日志。"], [0f, 0.5f])
            { Ends = [0.5f, 1f], Raw = raw };
        var draft = await archive.RunAsync((_, _, _) => Task.FromResult(answer), false, null,
            CancellationToken.None, vocabulary: vocabulary, timedSegments: true);
        Assert.Equal(new[] { "先看网关配置。", "再看网关日志。" }, draft.Lines.Select(l => l.Src));
        // Each line reports its own corrections, so the transcript underline lands on the right words.
        Assert.All(draft.Lines, line => Assert.Contains(line.Fixes!, fix => fix.To == "网关"));
    }

    [Fact]
    public async Task ADecoderWithTokenTimesButNoTimedSegmentsCapabilityStillMakesOneLine()
    {
        // Soniox reports token starts yet never promised a line layout: its clip stays one line,
        // exactly as before, or a decoder's extra detail would silently reshape the transcript.
        using var archive = OneClip();
        const string raw = "第一句。第二句。";
        var answer = new Recognized(raw, "en", ["第一句。", "第二句。"], [0f, 0.5f])
            { Ends = [0.5f, 1f], Raw = raw };
        var draft = await archive.RunAsync((_, _, _) => Task.FromResult(answer), false, null,
            CancellationToken.None, vocabulary: null, timedSegments: false);
        var line = Assert.Single(draft.Lines);
        Assert.Equal(raw, line.Src);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ArchiveFindsUnpunctuatedTurnAndFreezesVoiceIdsAcrossRetry(bool voicesOn)
    {
        using var archive = new ArchiveTranscription("fixture", 1);
        archive.AddSegment(2L * Rate, Enumerable.Repeat(0.25f, 2 * Rate).ToArray());
        archive.AddSegment(5L * Rate, [.. Enumerable.Repeat(0.75f, 2 * Rate), .. Enumerable.Repeat(0.25f, 2 * Rate)]);
        archive.FinishSegmentation(9, 9);
        var requests = new List<float>();
        var embeddings = new List<(float Marker, int Length)>();
        var secondClip = Answer(("另一位先发言", 0, 2), ("第一位接着说", 2, 4));
        var previews = new List<ArchiveSegmentPreview>();
        var progress = new InlineProgress(report => { if (report.Segment is { } item) previews.Add(item); });
        float[] Embed(float[] samples)
        {
            embeddings.Add((samples[0], samples.Length));
            return samples.Average() > .5 ? [0, 1] : [1, 0];
        }
        Task<Recognized> Decode(float[] samples, Action<string> _, CancellationToken token)
        {
            requests.Add(samples[0]);
            return samples[0] == .25f ? Task.FromResult(Answer(("第一位先说话", 0, 2)))
                : Task.FromException<Recognized>(new CloudRequestException("fixture-error", retryable: false));
        }
        var first = await archive.RunAsync(Decode, false, progress, CancellationToken.None,
            distinguishVoices: voicesOn, timedSegments: true, embed: Embed);
        var firstLine = Assert.Single(first.Lines);
        Assert.Equal(voicesOn ? 0 : (int?)null, firstLine.Voice);
        Assert.Equal(1, archive.FailedCount);
        embeddings.Clear();
        var retry = await archive.RunAsync((samples, _, _) =>
        {
            requests.Add(samples[0]);
            return Task.FromResult(secondClip);
        }, true, progress, CancellationToken.None, distinguishVoices: !voicesOn, timedSegments: true, embed: Embed);
        Assert.Equal(new[] { .25f, .75f, .75f }, requests);
        Assert.Equal((firstLine.Id, voicesOn ? 0 : (int?)null), (retry.Lines[0].Id, retry.Lines[0].Voice));
        Assert.Equal(0, archive.FailedCount);
        Assert.Equal(retry.Lines.Skip(1).Select(l => (l.Id, l.Src, l.T, l.End, l.Voice)),
            previews[^1].Lines.Select(l => (l.Id, l.Src, l.T, l.End, l.Voice)));
        if (voicesOn)
        {
            Assert.Equal(new[] { "另一位先发言", "第一位接着说" }, retry.Lines.Skip(1).Select(l => l.Src));
            Assert.Equal(new int?[] { 0, 1, 0 }, retry.Lines.Select(l => l.Voice));
            Assert.Equal(new double[] { 2, 5, 7 }, retry.Lines.Select(l => l.T));
            Assert.Contains((.75f, 2 * Rate), embeddings);
            Assert.Contains((.25f, 2 * Rate), embeddings);
        }
        else
        {
            Assert.Empty(embeddings);
            Assert.Equal("另一位先发言第一位接着说", Assert.Single(retry.Lines.Skip(1)).Src);
        }
    }

    private int calls;

    private sealed class InlineProgress(Action<ArchiveTranscriptProgress> update) : IProgress<ArchiveTranscriptProgress>
    {
        public void Report(ArchiveTranscriptProgress value) => update(value);
    }
}
