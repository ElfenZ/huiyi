using HuiYi.Audio;
using HuiYi.Speech;

namespace HuiYi.Tests;

public sealed class LiveRecordingTests
{
    private static readonly TimeSpan Deadline = TimeSpan.FromSeconds(15);
    private const int BlockSamples = 160;

    [TimedSegmentConsumerTests.VadFact]
    public async Task RecognitionLossDoesNotCompressTheWorkerClockOrLoseRecordedSamples()
    {
        using var arrived = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        using var recognizer = new NoSpeech();
        using var engine = new ListenEngine(recognizer, LocalVad());
        var source = new PushSource();
        var sink = new MemorySink();
        var queue = new LiveRecordingQueue(sink);
        var recognized = new List<int>();
        var lastId = -1;
        engine.Audio += (_, chunk) =>
        {
            var id = DecodeId(chunk);
            recognized.Add(id);
            Volatile.Write(ref lastId, id);
            if (id == 0)
            {
                arrived.Set();
                release.Wait(Deadline);
            }
        };
        engine.Start(source, null, queue);
        try
        {
            source.Push(Tag(0));
            Assert.True(arrived.Wait(Deadline));
            // The first chunk is already dequeued; 2000 more fill the real live queue.
            for (var i = 1; i <= 2300; i++) source.Push(Tag(i));
            release.Set();
            Assert.True(SpinWait.SpinUntil(() => Volatile.Read(ref lastId) == 2000, Deadline));
            source.Push(Tag(2301));
            engine.CompleteInput();
            await engine.Completion.WaitAsync(Deadline);
            Assert.Null(await queue.Completion.WaitAsync(Deadline));
            Assert.Equal(Enumerable.Range(0, 2001).Append(2301), recognized);
            Assert.Equal(Enumerable.Range(0, 2302), sink.Blocks.Select(b => DecodeId(b.Samples)));
            Assert.Equal(23.02, engine.FedSeconds, precision: 6);
        }
        finally
        {
            release.Set();
            engine.Stop();
        }
    }

    [TimedSegmentConsumerTests.VadFact]
    public async Task PauseMuteStopAndRestartPreserveTheirRecordingBoundaries()
    {
        using var recognizer = new NoSpeech();
        using var engine = new ListenEngine(recognizer, LocalVad());
        var pc = new PushSource();
        var mic = new PushSource();
        var sink = new MemorySink();
        var first = new LiveRecordingQueue(sink);
        var muteMic = false;
        engine.Start(new BothEnds(pc, mic, muteMic: () => muteMic), null, first);
        var late = mic.CaptureCallback();
        mic.Push(Tag(0));
        engine.SetPaused(true);
        mic.Push(Tag(1));
        pc.Push(Tag(2));
        engine.SetPaused(false);
        muteMic = true;
        mic.Push(Tag(3));
        pc.Push(Tag(4));
        muteMic = false;
        var chunk = Tag(5);
        chunk[1] = float.NaN;
        mic.Push(chunk);
        engine.SetPaused(true);
        engine.Stop();
        await engine.StopCompletion.WaitAsync(Deadline);

        var restarted = new PushSource();
        var nextSink = new MemorySink();
        var next = new LiveRecordingQueue(nextSink);
        engine.Start(restarted, null, next);
        late!(Tag(6));
        restarted.Push(Tag(7));
        engine.Stop();
        Assert.False(engine.IsPaused);
        Assert.Null(await first.Completion.WaitAsync(Deadline));
        Assert.Null(await next.Completion.WaitAsync(Deadline));
        Assert.True(sink.Closed && nextSink.Closed);
        Assert.Equal(new[] { 1, 1, 0, 1 }, sink.Blocks.Select(b => b.Channel));
        Assert.Equal(Tag(0), sink.Blocks[0].Samples);
        Assert.All(sink.Blocks[1].Samples, sample => Assert.Equal(0f, sample));
        Assert.Equal(Tag(4), sink.Blocks[2].Samples);
        Assert.Equal(Tag(5), sink.Blocks[3].Samples);
        Assert.Equal(Tag(7), Assert.Single(nextSink.Blocks).Samples);
    }

    [TimedSegmentConsumerTests.VadFact]
    public async Task FileBackpressureStillDeliversEveryBlockOnTheRecognitionEvent()
    {
        using var arrived = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        using var recognizer = new NoSpeech();
        using var engine = new ListenEngine(recognizer, LocalVad());
        var source = new PushSource(canWait: true);
        var ids = new List<int>();
        var attempted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var pastCapacity = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        engine.Audio += (_, chunk) =>
        {
            ids.Add(DecodeId(chunk));
            if (ids.Count == 1) { arrived.Set(); release.Wait(Deadline); }
        };
        engine.Start(source);
        var producer = Task.Run(() =>
        {
            for (var i = 0; i < 2100; i++)
            {
                if (i == 2001) attempted.SetResult();
                source.Push(Tag(i));
                if (i == 2001) pastCapacity.SetResult();
            }
            engine.CompleteInput();
        });
        try
        {
            Assert.True(arrived.Wait(Deadline));
            await attempted.Task.WaitAsync(Deadline);
            await Assert.ThrowsAsync<TimeoutException>(() => pastCapacity.Task.WaitAsync(TimeSpan.FromMilliseconds(100)));
            release.Set();
            await producer.WaitAsync(Deadline);
            await engine.Completion.WaitAsync(Deadline);
            Assert.Equal(Enumerable.Range(0, 2100), ids);
            Assert.Equal(21, engine.FedSeconds, precision: 6);
        }
        finally { release.Set(); engine.Stop(); }
    }

    [TimedSegmentConsumerTests.VadFact]
    public async Task RecognitionFlushesSpeechBeforeLossAndRestartsAtTheOriginalSampleOffset()
    {
        using var entered = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        using var recognizer = new NoSpeech();
        var segments = new List<(long Start, int Length)>();
        using var engine = new ListenEngine(recognizer, LocalVad())
            { CollectArchiveSegment = (start, samples) => segments.Add((start, samples.Length)) };
        var source = new PushSource();
        var count = 0;
        engine.Audio += (_, _) =>
        {
            if (Interlocked.Increment(ref count) == 1) { entered.Set(); release.Wait(Deadline); }
        };
        // A continuous synthetic numeric signal on both sides of the gap; there is no silence to
        // split it unless the worker handles the missing capture offsets itself.
        var signal = Speech(7);
        const int VoicedFrom = 1801, FirstLost = 2001, ResumeAt = 2301, VoicedEnd = 2501;
        void Push(int id) => source.Push(id >= VoicedFrom && id < VoicedEnd
            ? signal.AsSpan((id - VoicedFrom) * BlockSamples, BlockSamples).ToArray()
            : new float[BlockSamples]);

        engine.Start(source);
        try
        {
            Push(0);
            Assert.True(entered.Wait(Deadline));
            for (var id = 1; id < ResumeAt; id++) Push(id);
            release.Set();
            Assert.True(SpinWait.SpinUntil(() => Volatile.Read(ref count) == FirstLost, Deadline));
            for (var id = ResumeAt; id < VoicedEnd + 100; id++) Push(id);
            engine.CompleteInput();
            await engine.Completion.WaitAsync(Deadline);
            Assert.Collection(segments,
                before =>
                {
                    Assert.InRange(before.Start, (VoicedFrom - 35) * BlockSamples, (VoicedFrom + 35) * BlockSamples);
                    Assert.InRange(before.Start + before.Length, (FirstLost - 35) * BlockSamples, FirstLost * BlockSamples);
                },
                after =>
                {
                    Assert.InRange(after.Start, ResumeAt * BlockSamples, (ResumeAt + 35) * BlockSamples);
                    Assert.InRange(after.Start + after.Length, (VoicedEnd - 35) * BlockSamples, (VoicedEnd + 50) * BlockSamples);
                });
        }
        finally { release.Set(); engine.Stop(); }
    }

    [Fact]
    public async Task QueueOverflowIsObservableWithoutWaitingForAStalledWriter()
    {
        using var entered = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        var sink = new MemorySink(() => { entered.Set(); release.Wait(Deadline); });
        var queue = new LiveRecordingQueue(sink, sampleLimit: 2 * BlockSamples);
        queue.Enqueue(0, Tag(0));
        try
        {
            Assert.True(entered.Wait(Deadline));
            await Task.Run(() =>
            {
                queue.Enqueue(0, Tag(1));
                queue.Enqueue(0, Tag(2));
                queue.Enqueue(0, Tag(3));
            }).WaitAsync(Deadline);
            Assert.IsType<IOException>(queue.Failure);
            Assert.False(queue.Completion.IsCompleted);
        }
        finally { release.Set(); queue.CompleteInput(); }
        Assert.IsType<IOException>(await queue.Completion.WaitAsync(Deadline));
        Assert.True(sink.Closed);
        Assert.Equal(new[] { 0, 1 }, sink.Blocks.Select(b => DecodeId(b.Samples)));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task WriteOrCloseErrorPreventsSuccessfulCompletion(bool write)
    {
        var failure = new IOException("test disk unavailable");
        var sink = new MemorySink(() => { if (write) throw failure; }, () => { if (!write) throw failure; });
        var queue = new LiveRecordingQueue(sink);
        queue.Enqueue(0, Tag(0));
        queue.CompleteInput();
        Assert.Same(failure, await queue.Completion.WaitAsync(Deadline));
        Assert.True(sink.Closed);
    }

    private static ModelStore LocalVad() => new(Environment.GetEnvironmentVariable("HUIYI_LOCAL_MODELS"));

    private static float[] Speech(double seconds)
    {
        var samples = new float[(int)(seconds * 16_000)];
        var noise = new Random(7);
        for (var i = 0; i < samples.Length; i++)
        {
            var t = i / 16_000.0;
            var envelope = 0.5 + 0.5 * Math.Sin(2 * Math.PI * 4 * t);
            samples[i] = (float)(0.3 * envelope * (Math.Sin(2 * Math.PI * 130 * t)
                + 0.5 * Math.Sin(2 * Math.PI * 260 * t) + 0.3 * Math.Sin(2 * Math.PI * 390 * t))
                + (noise.NextDouble() - 0.5) * 0.02);
        }
        return samples;
    }

    private static float[] Tag(int id)
    {
        var samples = new float[BlockSamples];
        samples[0] = (id + 1) / 16_777_216f;
        return samples;
    }

    private static int DecodeId(float[] samples) => (int)(samples[0] * 16_777_216f) - 1;

    private sealed class NoSpeech : ISpeechRecognizer
    {
        public SpeechCapabilities Capabilities => SpeechCapabilities.None;
        public Recognized Recognize(float[] samples) => throw new InvalidOperationException("Sequence data must not trigger ASR.");
        public void Dispose() { }
    }

    private sealed class PushSource(bool canWait = false) : IAudioSource
    {
        public bool CanWait => canWait;
        public event Action<float[]>? Samples;
        public event Action<string>? Failed { add { } remove { } }
        public void Start() { }
        public void Stop() { }
        public void Dispose() { }
        public void Push(float[] samples) => Samples?.Invoke(samples);
        public Action<float[]>? CaptureCallback() => Samples;
    }

    private sealed class MemorySink(Action? onWrite = null, Action? onClose = null) : LiveRecordingQueue.ISink
    {
        public readonly List<(int Channel, float[] Samples)> Blocks = [];
        public bool Closed { get; private set; }
        public void Write(int channel, float[] samples)
        {
            onWrite?.Invoke();
            Blocks.Add((channel, samples));
        }
        public void Dispose()
        {
            Closed = true;
            onClose?.Invoke();
        }
    }
}
