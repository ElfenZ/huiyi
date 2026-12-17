using System.Collections.Concurrent;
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
