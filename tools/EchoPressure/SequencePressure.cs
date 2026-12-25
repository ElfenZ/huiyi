using System.Collections.Concurrent;
using System.Text.Json;
using HuiYi;
using HuiYi.Audio;
using HuiYi.Speech;

namespace EchoPressure;

internal static class SequencePressure
{
    private const int BlockMs = 10;
    private const int LeadIn = 32;
    private const int QueueCapacity = 2000; // ListenEngine's live recognition queue; checked by the observed first missing ID.
    private const int FirstDrop = LeadIn + QueueCapacity;
    private const int TotalBlocks = FirstDrop + 300 + 64;
    private const int TagScale = 1 << 24;
    private static readonly TimeSpan WorkerTimeout = TimeSpan.FromSeconds(20);

    public static int Run(string outputRoot)
    {
        var models = new ModelStore(Paths.Models);
        if (!File.Exists(models.Vad))
        {
            Console.Error.WriteLine($"ListenEngine 需要本机已有的 VAD 模型：{models.Vad}。本工具不下载模型。");
            return 2;
        }

        var runDir = Path.GetFullPath(Path.Combine(outputRoot, $"run-{DateTime.Now:yyyyMMdd-HHmmss}-{Guid.NewGuid():N}"));
        Directory.CreateDirectory(runDir);
        Console.WriteLine($"结果目录：{runDir}");
        var results = new List<Scenario>();
        var text = new List<string>
        {
            $"固定数字块：每路 {TotalBlocks} 块，每块 {LiveChunkSource.ChunkSamples} 样本 / {BlockMs} ms，序号 0–{TotalBlocks - 1}。",
            "位置从 0 起；识别 Audio 输出与录音写入分别拼接计数，差值 = 麦端 − PC。"
        };
        var originalLocal = Paths.Local;
        try
        {
            foreach (var target in new[] { 0, 30, 300 })
            {
                Paths.Local = Path.Combine(runDir, $"drop-{target}");
                Directory.CreateDirectory(Paths.Local);
                var result = Measure(target, models);
                results.Add(result);
                text.Add($"\n目标 {target} 块：{(result.Passed ? "通过" : "未通过")}，" +
                    $"前置标记 #{LeadIn - 1} 麦端 − PC = {result.BeforeOffsetMs} ms，" +
                    $"识别尾标记 #{TotalBlocks - 1} 麦端 − PC = {result.FinalOffsetMs} ms。");
                foreach (var c in new[] { result.Pc, result.Mic })
                {
                    var missing = c.MissingIds.Length == 0 ? "无" :
                        $"{c.MissingIds[0]}–{c.MissingIds[^1]}（{c.MissingIds.Length} 块，逐号见 stats.json）";
                    text.Add($"  {c.Name}：缺号 {missing}；Audio {c.AudioEvents} 块 / {c.ReceivedSamples} 样本 / " +
                        $"{c.AudioEvents * BlockMs} ms；尾标记位置 {c.FinalSample} 样本 / {ToMs(c.FinalSample)} ms。");
                }
                foreach (var c in new[] { result.RecordedPc, result.RecordedMic })
                    text.Add($"  录音 {c.Name}：缺号 {c.MissingIds.Length}；{c.AudioEvents} 块 / {c.ReceivedSamples} 样本；" +
                        $"前置标记 {ToMs(c.BeforeSample)} ms，尾标记 {ToMs(c.FinalSample)} ms。");
                text.Add($"  录音麦端 − PC：前置 {result.RecordedBeforeOffsetMs} ms，尾标记 {result.RecordedFinalOffsetMs} ms。");
                text.Add(result.QueueFullLines.Length == 0 ? "  产品队列丢弃日志：无。" :
                    "  产品队列最后一条丢弃日志：" + result.QueueFullLines[^1]);
            }
        }
        catch (Exception e) when (e is TimeoutException or InvalidOperationException)
        {
            text.Add("验证中断：" + e.Message + "；请查看各组目录的 debug.log。");
        }
        finally
        {
            Paths.Local = originalLocal;
        }

        var report = string.Join(Environment.NewLine, text) + Environment.NewLine;
        File.WriteAllText(Path.Combine(runDir, "result.txt"), report);
        File.WriteAllText(Path.Combine(runDir, "stats.json"), JsonSerializer.Serialize(new
        {
            blockMs = BlockMs,
            blockSamples = LiveChunkSource.ChunkSamples,
            blocksPerChannel = TotalBlocks,
            beforeId = LeadIn - 1,
            finalId = TotalBlocks - 1,
            results,
        }, Stats.Options) + "\n");
        Console.Write(report);
        return results.Count == 3 && results.All(r => r.Passed) ? 0 : 1;
    }

    private static Scenario Measure(int target, ModelStore models)
    {
        using var recognizer = new NoSpeech();
        using var engine = new ListenEngine(recognizer, models);
        using var entered = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        var sources = new[] { new LiveChunkSource(), new LiveChunkSource() };
        var output = new[] { new ObservedChannel(), new ObservedChannel() };
        var sink = new SequenceSink();
        var recording = new LiveRecordingQueue(sink);
        var failures = new ConcurrentQueue<string>();
        var dropLogs = new ConcurrentQueue<string>();
        var expectedLogs = target == 0 ? 0 : 1 + target / 50;
        engine.Failed += failures.Enqueue;
        engine.Audio += (channel, chunk) =>
        {
            var id = output[channel].Record(channel, chunk);
            if (target > 0 && channel == 1 && id == LeadIn - 1)
            {
                // Audio runs synchronously after dequeue on the real listen-1 worker. Park it here
                // so VAD classification cannot determine whether the intended stall happens.
                entered.Set();
                release.Wait();
            }
        };
        var previousEcho = Log.Echo;
        Log.Echo = line =>
        {
            if (line.Contains("queue full, dropped", StringComparison.Ordinal)) dropLogs.Enqueue(line);
        };
        var next = 0;
        void WaitFor(int channel, int id, string phase)
        {
            if (!SpinWait.SpinUntil(() => Volatile.Read(ref output[channel].LastId) >= id || !failures.IsEmpty, WorkerTimeout))
                throw new TimeoutException($"目标 {target} 块，{phase}：通道 {channel} 未收到 #{id}，最后收到 #{Volatile.Read(ref output[channel].LastId)}");
            if (failures.TryPeek(out var failure)) throw new InvalidOperationException(failure);
        }

        void PushTo(int exclusiveEnd, bool waitForMic)
        {
            // Bound the PC backlog without any change to source.CanWait or production Feed. Sender
            // checkpoints are outside the source; while mic is parked no checkpoint waits for mic.
            const int Batch = 64;
            while (next < exclusiveEnd)
            {
                var end = Math.Min(next + Batch, exclusiveEnd);
                for (; next < end; next++)
                {
                    for (var channel = 0; channel < sources.Length; channel++)
                    {
                        var block = new float[LiveChunkSource.ChunkSamples];
                        block[0] = (2 * next + channel + 1) / (float)TagScale;
                        sources[channel].Push(block);
                    }
                }
                WaitFor(0, end - 1, "推送");
                if (waitForMic) WaitFor(1, end - 1, "推送");
            }
        }

        try
        {
            engine.Start(new BothEnds(sources[0], sources[1]), null, recording);
            PushTo(LeadIn, waitForMic: true);
            if (target > 0)
            {
                if (!entered.Wait(WorkerTimeout)) throw new TimeoutException($"目标 {target} 块：麦端未到达阻塞点");
                PushTo(FirstDrop + target, waitForMic: false);
                release.Set();
                WaitFor(1, FirstDrop - 1, "排空麦端积压");
            }
            PushTo(TotalBlocks, waitForMic: true);
            engine.CompleteInput();
            if (!engine.Completion.Wait(WorkerTimeout)) throw new TimeoutException($"目标 {target} 块：两路未结束");
            if (!SpinWait.SpinUntil(() => dropLogs.Count >= expectedLogs, WorkerTimeout))
                throw new TimeoutException($"目标 {target} 块：未收到全部生产队列丢弃日志");
        }
        finally
        {
            release.Set();
            engine.Stop();
            recording.CompleteInput();
            Log.Echo = previousEcho;
        }

        var recordingFailure = recording.Completion.WaitAsync(WorkerTimeout).GetAwaiter().GetResult();
        if (recordingFailure != null) failures.Enqueue($"录音写入：{recordingFailure.Message}");
        var recordedPc = sink.Output[0].Summarize("PC", sources[0].PushedSamples);
        var recordedMic = sink.Output[1].Summarize("麦端", sources[1].PushedSamples);
        var recordedBefore = ToMs(recordedMic.BeforeSample - recordedPc.BeforeSample);
        var recordedFinal = ToMs(recordedMic.FinalSample - recordedPc.FinalSample);
        var pc = output[0].Summarize("PC", sources[0].PushedSamples);
        var mic = output[1].Summarize("麦端", sources[1].PushedSamples);
        var before = ToMs(mic.BeforeSample - pc.BeforeSample);
        var final = ToMs(mic.FinalSample - pc.FinalSample);
        var expectedPc = Enumerable.Range(0, TotalBlocks);
        var expectedMic = expectedPc.Where(id => id < FirstDrop || id >= FirstDrop + target);
        var passed = failures.IsEmpty && pc.InvalidBlocks == 0 && mic.InvalidBlocks == 0 &&
            pc.PushedSamples == TotalBlocks * LiveChunkSource.ChunkSamples && mic.PushedSamples == pc.PushedSamples &&
            output[0].Ids.SequenceEqual(expectedPc) && output[1].Ids.SequenceEqual(expectedMic) &&
            before == 0 && final == -target * BlockMs && dropLogs.Count == expectedLogs &&
            dropLogs.All(line => line.Contains("listen: [1] queue full", StringComparison.Ordinal));
        passed &= sink.Closed && recordedPc.InvalidBlocks == 0 && recordedMic.InvalidBlocks == 0 &&
            sink.Output.All(o => o.Ids.SequenceEqual(expectedPc)) && recordedBefore == 0 && recordedFinal == 0;
        return new(target, passed, pc, mic, before, final, recordedPc, recordedMic, recordedBefore, recordedFinal,
            [.. dropLogs], [.. failures]);
    }

    private static long? ToMs(long? samples) => samples * BlockMs / LiveChunkSource.ChunkSamples;

    private sealed record Scenario(int Target, bool Passed, ChannelResult Pc, ChannelResult Mic,
        long? BeforeOffsetMs, long? FinalOffsetMs, ChannelResult RecordedPc, ChannelResult RecordedMic,
        long? RecordedBeforeOffsetMs, long? RecordedFinalOffsetMs, string[] QueueFullLines, string[] Failures);

    private sealed record ChannelResult(string Name, long PushedSamples, long ReceivedSamples, int AudioEvents,
        int[] MissingIds, int InvalidBlocks, long? BeforeSample, long? FinalSample);

    private sealed class ObservedChannel
    {
        public readonly List<int> Ids = [];
        public int LastId = -1;
        private long samples;
        private long? before;
        private long? final;
        private int invalid;

        public int Record(int channel, float[] block)
        {
            var tag = block.Length == 0 ? 0 : (int)(block[0] * TagScale);
            var id = (tag - 1) / 2;
            if (block.Length != LiveChunkSource.ChunkSamples || tag < 1 || id >= TotalBlocks ||
                (tag - 1) % 2 != channel || block[0] * TagScale != tag || block.AsSpan(1).ContainsAnyExcept(0f))
            {
                invalid++;
                id = -1;
            }
            if (id == LeadIn - 1) before = samples;
            if (id == TotalBlocks - 1) final = samples;
            samples += block.Length;
            Ids.Add(id);
            Volatile.Write(ref LastId, id);
            return id;
        }

        public ChannelResult Summarize(string name, long pushed)
        {
            var missing = Enumerable.Range(0, TotalBlocks).Except(Ids).ToArray();
            return new(name, pushed, samples, Ids.Count, missing, invalid, before, final);
        }
    }

    private sealed class SequenceSink : LiveRecordingQueue.ISink
    {
        public readonly ObservedChannel[] Output = [new(), new()];
        public bool Closed { get; private set; }
        public void Write(int channel, float[] samples) => Output[channel].Record(channel, samples);
        public void Dispose() => Closed = true;
    }

    private sealed class NoSpeech : ISpeechRecognizer
    {
        public SpeechCapabilities Capabilities => SpeechCapabilities.None;
        public Recognized Recognize(float[] samples) => throw new InvalidOperationException("纯数字块触发了意外的语音识别");
        public void Dispose() { }
    }
}
