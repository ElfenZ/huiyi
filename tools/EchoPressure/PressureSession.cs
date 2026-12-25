using System.Diagnostics;
using HuiYi;
using HuiYi.Audio;
using HuiYi.Speech;

namespace EchoPressure;

/// A line a channel handed on. `Text` stays in memory, only to pair duplicates; no result carries it.
internal sealed record Line(int Channel, double Start, double End, bool Cut, string Text)
{
    public int Chars => Text.Count(char.IsLetterOrDigit);
}

/// A PC line and the microphone line that says the same words. `GapSeconds` is what the two
/// timestamps claim (PC start − microphone start): negative when the microphone's copy is later, as
/// an echo of the speakers should be.
internal sealed record Pair(double PcStart, double PcEnd, double MicStart, double MicEnd, double GapSeconds,
    double Overlap, int PcChars, int MicChars);

/// A microphone line made only of near-side speech (nothing the PC played matches it), against where
/// that slice really was on the device's clock — the transcript's own view of the damaged timeline.
internal sealed record NearOnset(double ExpectedSeconds, double LineStartSeconds, double? DeviationMs, int Chars);

internal sealed record MarkerMeasure(string Name, double AtSeconds, long SourceSample, long? ReceivedSample,
    double? DeviationMs, double Peak);

internal sealed record ChannelMeasure(int Index, string Channel, long SourceSamples, long PushedSamples,
    long ReceivedSamples, int AudioEvents, int MaxChunkSamples, long FirstGapSample, long MissingSamples,
    long ResidualMismatches, MarkerMeasure[] Markers)
{
    public int MissingChunks => (int)(MissingSamples / LiveChunkSource.ChunkSamples);
    public MarkerMeasure MarkerA => Markers[0];
    public MarkerMeasure MarkerB => Markers[1];
}

internal sealed class RunResult
{
    public required string Name { get; init; }
    public required string Description { get; init; }
    public required int DropTargetChunks { get; init; }
    public required long WallMs { get; init; }
    public double? StallFromSeconds { get; init; }
    public double? StallBlockedAtSeconds { get; init; }
    public double? StallReleasedAtSeconds { get; init; }
    public double? DropFromSeconds { get; init; }
    public double? DropToSeconds { get; init; }
    public required int QueueCapacityChunks { get; init; }
    public required int CountedDrops { get; init; }
    public required string[] QueueFullLines { get; init; }
    public required int EchoChecks { get; init; }
    public required int EchoDropped { get; init; }
    public required int MicDecodes { get; init; }
    public required int PcDecodes { get; init; }
    public required long MicBusyMs { get; init; }
    public required long PcBusyMs { get; init; }
    public required int PcLines { get; init; }
    public required int MicLines { get; init; }
    public required Pair[] Pairs { get; init; }
    public required NearOnset[] NearOnsets { get; init; }
    public required ChannelMeasure[] Channels { get; init; }
    public required string[] Notes { get; init; }

    public ChannelMeasure Pc => Channels[0];
    public ChannelMeasure Mic => Channels[1];
    public long DroppedSamples => Mic.PushedSamples - Mic.ReceivedSamples;
    public int DroppedChunks => (int)(DroppedSamples / LiveChunkSource.ChunkSamples);
    public Pair[] PairsBeforeDrop => Pairs.Where(p => DropFromSeconds is null || p.PcEnd + 0.4 <= DropFromSeconds).ToArray();
    public Pair[] PairsAfterDrop => Pairs.Where(p => DropToSeconds is not null && p.PcStart >= DropToSeconds).ToArray();

    public double? MedianGapSeconds(Pair[] pairs)
    {
        if (pairs.Length == 0) return null;
        var sorted = pairs.Select(p => p.GapSeconds).Order().ToArray();
        var mid = sorted.Length / 2;
        return sorted.Length % 2 == 1 ? sorted[mid] : (sorted[mid - 1] + sorted[mid]) / 2;
    }
}

/// One run of the real `ListenEngine` over both channels, fed the way a device feeds it: 10 ms chunks
/// paced in real time, no backpressure. The only unusual thing is the hazard under test — the
/// microphone channel's recognition consumer is held, so the product's own queue overflows and drops
/// chunks, its own `Audio` event stops delivering them, and everything after the gap keeps the sample
/// positions of the pushed stream.
internal sealed class PressureSession(
    string name, string description, Tracks.Built built, ModelStore models, ISpeechRecognizer recognizer,
    Watchdog watchdog, double stallAt, int dropTarget, bool stall, string resultDir)
{
    /// `ListenEngine.QueueCapacity`, in 10 ms chunks: 2000 chunks = 20 s of audio. While a channel's
    /// worker is held, `Audio` has already counted every chunk it dequeued, so what is still queued is
    /// exactly `pushed − received`; the product drops a live chunk once that reaches the capacity.
    private const int QueueCapacity = 2000;
    private const string QueueFull = "queue full, dropped ";

    private readonly DeviceClock clock = new();
    private readonly List<float>[] received = [[], []];
    private readonly int[] audioEvents = new int[2];
    private readonly int[] maxChunk = new int[2];
    private readonly List<Line> lines = [];
    private readonly List<string> notes = [];
    private readonly List<string> queueFullLines = [];
    private long receivedMicSamples;
    private double? dropFromSeconds;
    /// Samples the device pushed that the Audio event never delivered: the loss the clock carries.
    private long DrainingDroppedSamples;
    private int countedDrops;
    private int echoChecks;
    private int echoDropped;

    public RunResult Run()
    {
        using var gate = new StallGate(stall, stallAt, () => clock.Now);
        var gated = new GatedRecognizer(recognizer, gate);
        using var engine = new ListenEngine(gated, models);
        var pc = new LiveChunkSource();
        var mic = new LiveChunkSource();
        var pcSteady = new SteadySource(pc, () => clock.Now);
        var micSteady = new SteadySource(mic, () => clock.Now);
        engine.Audio += OnAudio;
        engine.Final += OnFinal;
        engine.Failed += message =>
        {
            lock (notes) notes.Add("failed: " + message);
            watchdog.Progress();
        };
        Log.Echo += OnLog;
        var wall = Stopwatch.StartNew();
        double? dropFrom = null, dropTo = null;
        var chunks = Math.Min(built.Pc.Length, built.Mic.Length) / LiveChunkSource.ChunkSamples;
        try
        {
            // The product's own two-channel wiring: both ends on the wall clock, no mute in this run.
            engine.Start(new BothEnds(pcSteady, micSteady));
            var pace = Stopwatch.StartNew();
            var due = 0.0;
            for (var i = 0; i < chunks; i++)
            {
                due += 0.01;
                while (pace.Elapsed.TotalSeconds < due - 0.0015) Thread.Sleep(1);
                while (pace.Elapsed.TotalSeconds < due) Thread.Yield();
                clock.MovedTo((i + 1) * 0.01);
                pc.Push(Chunk(built.Pc, i));
                mic.Push(Chunk(built.Mic, i));
                if (!stall || dropTo is not null) continue;
                // The product logs its own drop count on the thread doing the push, so this reads the
                // product's number, not a guess. Stop the device the moment it says the target: with
                // the device silent while the backlog drains, nothing more can be dropped.
                if (dropFrom is null && Volatile.Read(ref countedDrops) > 0)
                {
                    dropFrom = mic.PushedSamples / (double)Tracks.Rate;
                    dropFromSeconds = dropFrom;
                }
                if (Volatile.Read(ref countedDrops) < dropTarget) continue;
                dropTo = mic.PushedSamples / (double)Tracks.Rate;
                gate.Release();
                var drain = Stopwatch.StartNew();
                while (Interlocked.Read(ref receivedMicSamples) < mic.PushedSamples && drain.Elapsed.TotalSeconds < 120)
                    Thread.Sleep(2);
                // The device clock did not move while it was silent, so the stream stays contiguous.
                due = pace.Elapsed.TotalSeconds;
            }
            gate.Release();
            Console.Error.Write($"\r  已推送 {mic.PushedSamples / 16000.0:F1} s，等待识别排空…                                   ");
            engine.CompleteInput();
            if (!engine.Completion.Wait(TimeSpan.FromSeconds(180)))
                throw new TimeoutException("识别未在 180 秒内消费完排队音频。");
        }
        finally
        {
            Log.Echo -= OnLog;
            engine.Stop();
            gate.Dispose();
            Console.Error.WriteLine();
        }

        var channels = new[]
        {
            Measure(0, "pc", pc.PushedSamples, built.Pc),
            Measure(1, "mic", mic.PushedSamples, built.Mic),
        };
        if (resultDir.Length > 0)
        {
            lock (received[0]) Tracks.WriteWav(Path.Combine(resultDir, $"pc-consumed-{name}.wav"), [.. received[0]]);
            lock (received[1]) Tracks.WriteWav(Path.Combine(resultDir, $"mic-consumed-{name}.wav"), [.. received[1]]);
        }
        DrainingDroppedSamples = mic.PushedSamples - Interlocked.Read(ref receivedMicSamples);
        Line[] all;
        lock (lines) all = [.. lines.OrderBy(l => l.Start)];
        if (Environment.GetEnvironmentVariable("ECHOPRESSURE_DUMP_LINES") == "1")
            File.WriteAllLines(Path.Combine(resultDir, $"lines-{name}.txt"),
                all.Select(l => $"{l.Channel} {l.Start:F2}-{l.End:F2} {l.Chars} {l.Text}"));
        return new RunResult
        {
            Name = name,
            Description = description,
            DropTargetChunks = dropTarget,
            WallMs = wall.ElapsedMilliseconds,
            StallFromSeconds = stall ? stallAt : null,
            StallBlockedAtSeconds = gate.BlockedAt > 0 ? gate.BlockedAt : null,
            StallReleasedAtSeconds = gate.ReleasedAt > 0 ? gate.ReleasedAt : null,
            DropFromSeconds = dropFrom,
            DropToSeconds = dropTo,
            QueueCapacityChunks = QueueCapacity,
            CountedDrops = countedDrops,
            QueueFullLines = [.. queueFullLines],
            EchoChecks = echoChecks,
            EchoDropped = echoDropped,
            MicDecodes = gated.MicDecodes,
            PcDecodes = gated.PcDecodes,
            MicBusyMs = gated.MicBusyMs,
            PcBusyMs = gated.PcBusyMs,
            PcLines = all.Count(l => l.Channel == 0),
            MicLines = all.Count(l => l.Channel == 1),
            Pairs = Pairs_(all),
            NearOnsets = NearOnsets_(all),
            Channels = channels,
            Notes = [.. notes],
        };
    }

    private ChannelMeasure Measure(int index, string channel, long pushed, float[] source)
    {
        float[] stream;
        int events, largest;
        lock (received[index])
        {
            stream = [.. received[index]];
            events = audioEvents[index];
            largest = maxChunk[index];
        }
        var (at, missing, mismatches) = Tracks.Diff(stream, source);
        var markers = new List<MarkerMeasure>();
        foreach (var marker in Tracks.Markers)
        {
            var sourceSample = (long)Math.Round((marker.At + Tracks.MarkerSeconds / 2) * Tracks.Rate);
            var found = Tracks.FindMarker(stream, marker, searchSeconds: 6, out var peak);
            markers.Add(new MarkerMeasure(marker.Name, marker.At + Tracks.MarkerSeconds / 2, sourceSample,
                found, found is { } sample ? (sample - sourceSample) * 1000.0 / Tracks.Rate : null, peak));
        }
        return new ChannelMeasure(index, channel, source.LongLength, pushed, stream.LongLength, events, largest,
            at, missing, mismatches, [.. markers]);
    }

    private void OnAudio(int channel, float[] chunk)
    {
        lock (received[channel]) received[channel].AddRange(chunk);
        if (channel == 1) Interlocked.Add(ref receivedMicSamples, chunk.Length);
        audioEvents[channel]++;
        if (chunk.Length > maxChunk[channel]) maxChunk[channel] = chunk.Length;
        watchdog.Progress();
    }

    private void OnFinal(HeardSegment segment)
    {
        lock (lines) lines.Add(new Line(segment.Channel, segment.Start, segment.End, segment.Cut, segment.Text));
        watchdog.Progress();
    }

    private void OnLog(string line)
    {
        var at = line.IndexOf(QueueFull, StringComparison.Ordinal);
        if (at >= 0)
        {
            lock (queueFullLines) queueFullLines.Add(line[at..]);
            // "listen: [1] queue full, dropped 300 chunk(s)" — the product's own running count.
            if (line.Contains("listen: [1]", StringComparison.Ordinal)
                && int.TryParse(line[(at + QueueFull.Length)..].Split(' ')[0], out var dropped))
                Volatile.Write(ref countedDrops, dropped);
            return;
        }
        if (line.Contains("of its words also played on the PC", StringComparison.Ordinal))
        {
            Interlocked.Increment(ref echoChecks);
            return;
        }
        if (line.Contains("is the speakers' echo, left out", StringComparison.Ordinal))
        {
            Interlocked.Increment(ref echoDropped);
            return;
        }
        if (line.Contains("VAD failed", StringComparison.Ordinal) || line.Contains("listen: worker", StringComparison.Ordinal))
        {
            lock (notes) notes.Add(line);
        }
    }

    /// Pairs what the PC said with the microphone line that says the same words — the duplicate a
    /// listener sees, with the distance its two timestamps claim.
    private static Pair[] Pairs_(Line[] all)
    {
        var pc = all.Where(l => l.Channel == 0).ToArray();
        var mic = all.Where(l => l.Channel == 1).ToArray();
        var used = new bool[mic.Length];
        var pairs = new List<Pair>();
        foreach (var line in pc)
        {
            var best = -1;
            var bestScore = 0.0;
            for (var j = 0; j < mic.Length; j++)
            {
                if (used[j] || mic[j].Chars < 4) continue;
                var score = EchoCheck.Overlap(mic[j].Text, line.Text);
                if (score > bestScore) { bestScore = score; best = j; }
            }
            if (best < 0 || bestScore < 0.65) continue;
            used[best] = true;
            pairs.Add(new Pair(line.Start, line.End, mic[best].Start, mic[best].End,
                line.Start - mic[best].Start, bestScore, line.Chars, mic[best].Chars));
        }
        return [.. pairs];
    }

    /// Near-side slices are laid down at known times; a kept line that matches no PC words should
    /// start there, on that same device clock. The loss moved no sample position, so the missing
    /// audio sits inside the kept stream and a line after it reads `loss` seconds early.
    private NearOnset[] NearOnsets_(Line[] all)
    {
        var loss = DrainingDroppedSamples;
        var drop = dropFromSeconds;
        var mic = all.Where(l => l.Channel == 1).ToArray();
        var pc = all.Where(l => l.Channel == 0).ToArray();
        var used = new HashSet<int>();
        var result = new List<NearOnset>();
        foreach (var (at, _, _) in Tracks.Near)
        {
            // A slice wholly before the loss keeps its place; one after it sits `loss` earlier,
            // because nothing re-numbers the samples behind a dropped chunk.
            var expected = drop is { } d && at >= d ? at - loss : at;
            var best = -1;
            var bestDistance = double.MaxValue;
            for (var i = 0; i < mic.Length; i++)
            {
                if (used.Contains(i) || mic[i].Chars < 2) continue;
                // Only a line of its own: one that repeats the PC's words is an echo, not near-side speech.
                if (pc.Any(line => EchoCheck.Overlap(mic[i].Text, line.Text) >= 0.65)) continue;
                var distance = Math.Abs(mic[i].Start - expected);
                if (distance < bestDistance) { bestDistance = distance; best = i; }
            }
            if (best < 0 || bestDistance > 1.5)
            {
                result.Add(new NearOnset(at, double.NaN, null, 0));
                continue;
            }
            used.Add(best);
            result.Add(new NearOnset(expected, mic[best].Start, (mic[best].Start - expected) * 1000.0, mic[best].Chars));
        }
        return [.. result];
    }

    private static float[] Chunk(float[] track, int index)
    {
        var chunk = new float[LiveChunkSource.ChunkSamples];
        Array.Copy(track, (long)index * LiveChunkSource.ChunkSamples, chunk, 0, chunk.Length);
        return chunk;
    }
}

/// Fails the run rather than hang on a native decode that never returns.
internal sealed class Watchdog(int idleSeconds)
{
    private long last = Environment.TickCount64;

    public void Start()
    {
        new Thread(() =>
        {
            while (true)
            {
                Thread.Sleep(500);
                if (Environment.TickCount64 - Interlocked.Read(ref last) < idleSeconds * 1000L) continue;
                Console.Error.WriteLine($"\nEchoPressure：{idleSeconds} 秒没有进展，判定卡住，未生成结论。");
                Environment.Exit(1);
            }
        }) { IsBackground = true, Name = "watchdog" }.Start();
    }

    public void Progress() => Interlocked.Exchange(ref last, Environment.TickCount64);
}
