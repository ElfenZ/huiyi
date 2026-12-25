using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using HuiYi.Speech;

namespace HuiYi.Tests;

public sealed class ArchiveTranscriptionTests
{
    [Fact]
    public async Task PublishesAvailableSegmentsWithoutWaitingAndMergesInTimeOrder()
    {
        using var archive = Clips(2);
        var gates = Enumerable.Range(0, 3).Select(_ => NewSignal()).ToArray();
        var started = new ConcurrentQueue<int>();
        var published = NewSignal();
        var third = NewSignal();
        var updates = new InlineProgress(update =>
        {
            if (update.Segment?.Index == 1) published.TrySetResult();
        });
        var task = archive.RunAsync(async (samples, _, token) =>
        {
            var index = (int)samples[0];
            started.Enqueue(index);
            if (index == 2) third.TrySetResult();
            await gates[index].Task.WaitAsync(token);
            return new($"word {index}", "en");
        }, false, updates, CancellationToken.None);
        try
        {
            Assert.Equal(new[] { 0, 1 }, started.ToArray());
            Assert.False(archive.CanAdopt());
            gates[1].SetResult();
            await published.Task.WaitAsync(TimeSpan.FromSeconds(3));
            await third.Task.WaitAsync(TimeSpan.FromSeconds(3));
            Assert.False(task.IsCompleted);
            gates[0].SetResult();
            gates[2].SetResult();
            var result = await task.WaitAsync(TimeSpan.FromSeconds(3));
            Assert.Equal(new[] { "word 0", "word 1", "word 2" }, result.Lines.Select(l => l.Src));
            Assert.True(archive.CanAdopt());
        }
        finally { foreach (var gate in gates) gate.TrySetResult(); }
    }

    [Fact]
    public async Task RetriesOnlyFailedSegmentsAndRequiresApprovalForGaps()
    {
        using var archive = Clips(2);
        var counts = new int[3];
        var reports = new List<ArchiveTranscriptProgress>();
        Task<Recognized> Decode(float[] samples, Action<string> _, CancellationToken token)
        {
            var index = (int)samples[0];
            if (Interlocked.Increment(ref counts[index]) <= 3 && index == 1)
                throw new CloudRequestException("disconnected");
            return Task.FromResult(new Recognized($"word {index}", "en"));
        }
        var draft = await archive.RunAsync(Decode, false, new InlineProgress(reports.Add), CancellationToken.None);
        Assert.Equal(new[] { 1, 3, 1 }, counts);
        var missing = Assert.Single(reports.Where(r => r.Segment is { Failed: true })).Segment!;
        Assert.Equal(1, missing.Start);
        Assert.True(missing.End > missing.Start);
        Assert.False(archive.CanAdopt());
        Assert.True(archive.CanAdopt(acceptMissing: true));
        Assert.True(archive.CanRetry);
        var fixedDraft = await archive.RunAsync(Decode, true, null, CancellationToken.None);
        Assert.Equal(new[] { 1, 4, 1 }, counts);
        Assert.Equal(new[] { "word 0", "word 1", "word 2" }, fixedDraft.Lines.Select(l => l.Src));
        Assert.Equal(draft.Lines[0].Id, fixedDraft.Lines[0].Id);
        Assert.False(archive.CanRetry);
        Assert.True(archive.CanAdopt());
    }

    [Fact]
    public async Task CanceledRetryKeepsNewSuccessAndResubmitsOnlyTheRemainingGap()
    {
        using var archive = Clips(2);
        await archive.RunAsync((samples, _, _) => samples[0] == 0
            ? Task.FromResult(new Recognized("first word", "en"))
            : Task.FromException<Recognized>(new CloudRequestException("rejected", retryable: false)),
            false, null, CancellationToken.None);

        using var cancel = new CancellationTokenSource();
        var published = NewSignal();
        var lastStarted = NewSignal();
        var requestEnding = NewSignal();
        var releaseRequest = NewSignal();
        var retry = archive.RunAsync(async (samples, _, token) =>
        {
            if (samples[0] == 1) return new("second word", "en");
            Assert.Equal(2, samples[0]);
            // The production provider runs outside the UI context. Simulate that worker so its
            // cancellation acknowledgement does not depend on a free xUnit scheduler slot.
            return await Task.Run<Recognized>(async () =>
            {
                lastStarted.SetResult();
                try { await Task.Delay(Timeout.InfiniteTimeSpan, token); }
                finally
                {
                    requestEnding.SetResult();
                    await releaseRequest.Task;
                }
                throw new InvalidOperationException("Cancellation should end the request");
            });
        }, true, new InlineProgress(update =>
        {
            if (update.Segment is { Index: 1, Failed: false }) published.SetResult();
        }), cancel.Token);
        try
        {
            await published.Task.WaitAsync(TimeSpan.FromSeconds(3));
            await lastStarted.Task.WaitAsync(TimeSpan.FromSeconds(3));
            cancel.Cancel();
            await requestEnding.Task.WaitAsync(TimeSpan.FromSeconds(3));
            Assert.False(retry.IsCompleted); // The operation still owns the spool while requests are winding down.
            Assert.False(archive.CanRetry);
        }
        finally { releaseRequest.TrySetResult(); }
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => retry.WaitAsync(TimeSpan.FromSeconds(3)));
        Assert.False(archive.CanAdopt(acceptMissing: true));
        Assert.True(archive.CanRetry);
        var calls = new List<int>();
        var draft = await archive.RunAsync((samples, _, _) =>
        {
            calls.Add((int)samples[0]);
            return Task.FromResult(new Recognized("third word", "en"));
        }, true, null, CancellationToken.None);
        Assert.Equal(new[] { 2 }, calls);
        Assert.Equal(new[] { "first word", "second word", "third word" }, draft.Lines.Select(l => l.Src));
        Assert.True(archive.CanAdopt());
    }

    [Theory]
    [InlineData("connect_failed")]
    [InlineData("connect_timeout")]
    public async Task QwenAlignerStopsAfterThreeUnreachableClipsAndLeavesAllRemainingForRetry(string kind)
    {
        using var archive = Clips(4, count: 12);
        var calls = 0;
        var draft = await archive.RunAsync((_, _, _) =>
        {
            Interlocked.Increment(ref calls);
            return Task.FromException<Recognized>(new CloudRequestException(kind));
        }, false, null, CancellationToken.None, probeAddress: "http://127.0.0.1:1");

        Assert.Equal(3, calls);
        Assert.Equal("http://127.0.0.1:1", archive.UnreachableService);
        Assert.Equal(3, archive.FailedCount);
        Assert.True(archive.CanRetry);
        Assert.Empty(draft.Lines);
    }

    [Fact]
    public async Task QwenAlignerRetriesFailedAndUnsubmittedClipsAfterConnectionRefusal()
    {
        using var reserved = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        reserved.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        var address = $"http://{reserved.LocalEndPoint}";
        using var archive = Clips(4, count: 8);
        using var offline = new QwenAlignerRecognizer(address, "", QwenAlignerRecognizer.DefaultModel, allowsAnonymous: true);
        var models = new ModelStore();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var interrupted = await archive.RunAsync(offline, null, models, false, false, null, timeout.Token);
        Assert.Empty(interrupted.Lines);
        Assert.Equal(3, archive.FailedCount);
        Assert.Equal(address, archive.UnreachableService);
        Assert.True(archive.CanRetry);
        Assert.False(archive.CanAdopt(acceptMissing: true));

        using var listener = TestHttpListener.Start(out var prefix);
        var server = Task.Run(async () =>
        {
            for (var i = 0; i < archive.SegmentCount; i++)
            {
                var context = await listener.GetContextAsync().WaitAsync(timeout.Token);
                await context.Request.InputStream.CopyToAsync(Stream.Null, timeout.Token);
                await context.Response.OutputStream.WriteAsync("""{"text":"恢复。"}"""u8.ToArray(), timeout.Token);
                context.Response.Close();
            }
        });
        using var online = new QwenAlignerRecognizer(prefix, "", QwenAlignerRecognizer.DefaultModel, allowsAnonymous: true);
        var retry = await archive.RunAsync(online, null, models, false, true, null, timeout.Token);
        await server;
        Assert.Equal(8, retry.Lines.Count);
        Assert.Null(archive.UnreachableService);
        Assert.Equal(0, archive.FailedCount);
        Assert.False(archive.CanRetry);
        Assert.True(archive.CanAdopt());
    }

    [Fact]
    public async Task QwenAlignerReleasesProbeFailuresWhenAClipAnswers()
    {
        using var archive = Clips(2, count: 3);
        var calls = new int[3];
        var draft = await archive.RunAsync((samples, _, _) =>
        {
            var index = (int)samples[0];
            calls[index]++;
            return index == 1
                ? Task.FromResult(new Recognized("online", "en"))
                : Task.FromException<Recognized>(new CloudRequestException("connect_failed"));
        }, false, null, CancellationToken.None, probeAddress: "http://127.0.0.1:1");

        Assert.Null(archive.UnreachableService);
        Assert.Equal("online", Assert.Single(draft.Lines).Src);
        Assert.Equal(7, calls.Sum());
    }

    [Theory]
    [InlineData("timeout", null)]
    [InlineData("http_error", 408)]
    [InlineData("http_error", 504)]
    [InlineData("disconnected", null)]
    public async Task QwenAlignerRequestFailuresUseRetriesWithoutMarkingTheServiceUnreachable(string kind, int? status)
    {
        using var archive = Clips(4);
        var calls = 0;
        var draft = await archive.RunAsync((_, _, _) =>
        {
            calls++;
            return Task.FromException<Recognized>(new CloudRequestException(kind, status));
        }, false, null, CancellationToken.None, probeAddress: "http://127.0.0.1:1");

        Assert.Empty(draft.Lines);
        Assert.Null(archive.UnreachableService);
        Assert.Equal(3, archive.FailedCount);
        Assert.Equal(9, calls);
    }

    [Theory]
    [InlineData("timeout")]
    [InlineData("connect_failed")]
    public async Task QwenAlignerRetryKeepsTheDraftAdoptableWhenOnlyTheGapFailsAgain(string kind)
    {
        const string address = "http://127.0.0.1:1";
        using var archive = Clips(4);
        var original = await archive.RunAsync((samples, _, _) => samples[0] == 0
            ? Task.FromResult(new Recognized("kept", "en"))
            : Task.FromException<Recognized>(new CloudRequestException("http_error", 400, retryable: false)),
            false, null, CancellationToken.None, probeAddress: address);
        var calls = new List<int>();
        var retry = await archive.RunAsync((samples, _, _) =>
        {
            calls.Add((int)samples[0]);
            return Task.FromException<Recognized>(new CloudRequestException(kind));
        }, true, null, CancellationToken.None, probeAddress: address);

        Assert.Equal(Assert.Single(original.Lines).Id, Assert.Single(retry.Lines).Id);
        Assert.Null(archive.UnreachableService);
        Assert.Equal(3, calls.Count(i => i == 1));
        Assert.Equal(3, calls.Count(i => i == 2));
        Assert.DoesNotContain(0, calls);
        Assert.True(archive.CanRetry);
        Assert.True(archive.CanAdopt(acceptMissing: true));
    }

    [Fact]
    public async Task CancelingWhileReleasingProbeFailuresRetainsTheSuccessfulProbe()
    {
        const string address = "http://127.0.0.1:1";
        using var archive = Clips(1);
        using var cancel = new CancellationTokenSource();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => archive.RunAsync((samples, _, _) => (int)samples[0] switch
        {
            0 => Task.FromException<Recognized>(new CloudRequestException("connect_failed", retryable: false)),
            1 => Task.FromException<Recognized>(new CloudRequestException("connect_failed")),
            _ => Task.FromResult(new Recognized("kept", "en")),
        }, false, new InlineProgress(p =>
        {
            if (p.Segment is { Index: 0, Failed: true }) cancel.Cancel();
        }), cancel.Token, probeAddress: address));

        var requests = new List<int>();
        var recovered = await archive.RunAsync((samples, _, _) =>
        {
            var index = (int)samples[0];
            requests.Add(index);
            return Task.FromResult(new Recognized($"word {index}", "en"));
        }, true, null, CancellationToken.None, probeAddress: address);
        Assert.Equal(new[] { 0, 1 }, requests);
        Assert.Equal(new[] { "word 0", "word 1", "kept" }, recovered.Lines.Select(line => line.Src));
    }

    [Fact]
    public async Task CanceledRetryRetainsSuccessThatReturnedBeforeSchedulerCouldRecordIt()
    {
        using var archive = Clips(2, count: 4);
        await archive.RunAsync((samples, _, _) => samples[0] == 0
            ? Task.FromResult(new Recognized("first word", "en"))
            : Task.FromException<Recognized>(new CloudRequestException("rejected", retryable: false)),
            false, null, CancellationToken.None);

        using var cancel = new CancellationTokenSource();
        var second = new TaskCompletionSource<Recognized>(TaskCreationOptions.RunContinuationsAsynchronously);
        var third = new TaskCompletionSource<Recognized>(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = new List<int>();
        var published = new List<int>();
        var retry = archive.RunAsync((samples, _, _) =>
        {
            var index = (int)samples[0];
            calls.Add(index);
            return index == 1 ? second.Task : third.Task;
        }, true, new InlineProgress(update =>
        {
            if (update.Segment is not { Failed: false } segment) return;
            published.Add(segment.Index);
            if (segment.Index != 1) return;
            // Deliver C while the scheduler is publishing B, then cancel before it can read C.
            third.SetResult(new("third word", "en"));
            cancel.Cancel();
        }), cancel.Token);
        second.SetResult(new("second word", "en"));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => retry.WaitAsync(TimeSpan.FromSeconds(3)));
        Assert.Equal(new[] { 1, 2 }, published);
        Assert.Equal(new[] { 1, 2 }, calls);
        Assert.False(archive.CanAdopt(acceptMissing: true));

        calls.Clear();
        var draft = await archive.RunAsync((samples, _, _) =>
        {
            calls.Add((int)samples[0]);
            return Task.FromResult(new Recognized("fourth word", "en"));
        }, true, null, CancellationToken.None);
        Assert.Equal(new[] { 3 }, calls);
        Assert.Equal(new[] { "first word", "second word", "third word", "fourth word" }, draft.Lines.Select(l => l.Src));
        Assert.True(archive.CanAdopt());
    }

    [Fact]
    public async Task CancellationStopsInflightRequestsAndLeavesDraftIneligible()
    {
        using var archive = Clips(2);
        using var cancel = new CancellationTokenSource();
        var requests = 0;
        var stopped = 0;
        var task = archive.RunAsync(async (_, _, token) =>
        {
            Interlocked.Increment(ref requests);
            try { await Task.Delay(Timeout.InfiniteTimeSpan, token); }
            finally { Interlocked.Increment(ref stopped); }
            return new("unexpected", "en");
        }, false, null, cancel.Token);
        cancel.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => task.WaitAsync(TimeSpan.FromSeconds(3)));
        Assert.Equal(2, requests);
        Assert.Equal(2, stopped);
        Assert.False(archive.CanAdopt(acceptMissing: true));
    }

    [Fact]
    public async Task QwenAlignerServiceNeverGetsMoreThanOneRequestAtATime()
    {
        // The self-hosted service answers 429 while another clip is being aligned. A pass asked
        // for four at once must still keep only one request in flight for a decoder with that ceiling.
        using var archive = Clips(4, count: 6);
        using var recognizer = new CappedAligner();
        var draft = await archive.RunAsync(recognizer, null, new ModelStore(), false, false, null, CancellationToken.None);
        Assert.Equal(6, draft.Lines.Count);
        Assert.Equal(1, recognizer.MaxInFlight);
        Assert.Equal(6, recognizer.Requests);
    }

    private sealed class CappedAligner() : CloudSpeechRecognizer("fixture", null, null, null)
    {
        private int inFlight;
        private int maxInFlight;
        public int MaxInFlight => Volatile.Read(ref maxInFlight);
        public int Requests;
        public override SpeechCapabilities Capabilities =>
            SpeechCapabilities.Metered | SpeechCapabilities.WordTimestamps | SpeechCapabilities.TimedSegments |
            SpeechCapabilities.LongWindows;
        internal override int MaxConcurrentRequests => 1;

        protected override async Task<Recognized> RequestAsync(float[] samples, CancellationToken token,
            SpeechVocabulary? vocabulary)
        {
            Interlocked.Increment(ref Requests);
            var now = Interlocked.Increment(ref inFlight);
            lock (this) if (now > maxInFlight) maxInFlight = now;
            try
            {
                await Task.Delay(40, token);
                return new("word", "en");
            }
            finally { Interlocked.Decrement(ref inFlight); }
        }
    }

    [Fact]
    public async Task AFailedClipIsRetriedBeforeUnattemptedClips()
    {
        using var archive = Clips(1, count: 4);
        var order = new List<int>();
        var failures = 0;
        var draft = await archive.RunAsync((samples, _, _) =>
        {
            var index = (int)samples[0];
            order.Add(index);
            if (index == 0 && Interlocked.Increment(ref failures) == 1)
                return Task.FromException<Recognized>(new CloudRequestException("http_error", 503));
            return Task.FromResult(new Recognized($"word {index}", "en"));
        }, false, null, CancellationToken.None);
        Assert.Equal(new[] { 0, 0, 1, 2, 3 }, order);
        Assert.Equal(new[] { "word 0", "word 1", "word 2", "word 3" }, draft.Lines.Select(l => l.Src));
        Assert.Equal(0, archive.FailedCount);
    }

    [Fact]
    public async Task AClipWaitingForItsAutomaticRetryIsShownAsRetryingNotFailedOrMissing()
    {
        using var archive = Clips(1, count: 3);
        var reports = new List<ArchiveTranscriptProgress>();
        var failures = 0;
        var draft = await archive.RunAsync((samples, _, _) =>
        {
            var index = (int)samples[0];
            if (index == 1 && Interlocked.Increment(ref failures) == 1)
                return Task.FromException<Recognized>(new CloudRequestException("http_error", 503));
            return Task.FromResult(new Recognized($"word {index}", "en"));
        }, false, new InlineProgress(reports.Add), CancellationToken.None);
        Assert.Equal(3, draft.Lines.Count);
        // While clip 1 waits for its retry: reported as retrying, not counted as completed or failed.
        var waiting = Assert.Single(reports, r => r.Segment is { Retrying: true });
        Assert.Equal(1, waiting.Segment!.Index);
        Assert.False(waiting.Segment.Failed);
        Assert.Equal(1, waiting.Retrying);
        Assert.Equal(0, waiting.Failed);
        Assert.Equal(1, waiting.Completed);
        Assert.Equal("word 1", draft.Lines[1].Src);
        // Once everything finished nothing is left waiting.
        Assert.Equal(0, reports[^1].Retrying);
        Assert.Equal(3, reports[^1].Completed);
        Assert.Equal(0, reports[^1].Failed);
        Assert.Equal(0, archive.FailedCount);
    }

    private static ArchiveTranscription Clips(int concurrency, int count = 3)
    {
        var archive = new ArchiveTranscription("fixture", concurrency);
        for (var i = 0; i < count; i++) archive.AddSegment(i * Recognizer.SampleRate, [i]);
        archive.FinishSegmentation(count, count + 2);
        return archive;
    }

    private static TaskCompletionSource NewSignal() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    private sealed class InlineProgress(Action<ArchiveTranscriptProgress> update) : IProgress<ArchiveTranscriptProgress>
    {
        public void Report(ArchiveTranscriptProgress value) => update(value);
    }
}
