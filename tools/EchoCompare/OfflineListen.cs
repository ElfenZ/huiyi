using System.Collections.Concurrent;
using System.Diagnostics;
using HuiYi.Audio;
using HuiYi.Speech;

namespace EchoCompare;

internal sealed record Line(string Source, double Start, double End, bool Cut, string Text);

internal sealed class OfflineListen(Recognizer recognizer, ModelStore models)
{
    private const int Rate = Recognizer.SampleRate;
    private const int Block = Rate / 10;
    private const int RenderLead = 4 * Block;

    public Line[] Read(short[] primary, string primarySource, short[]? mic = null)
    {
        // Keep the watchdog outside ListenEngine's disposal: a stuck native decode must not
        // make even the failure path wait forever inside Core's thread joins.
        using var watchdog = new ProgressDeadline();
        using var input = new BlockSource(primary);
        using var micInput = mic is null ? null : new BlockSource(mic);
        using var progress = new AutoResetEvent(false);
        using var listen = new ListenEngine(recognizer, models);
        var lines = new ConcurrentQueue<Line>();
        var started = new int[2];
        var failed = 0;
        listen.Final += line => lines.Enqueue(new(line.Channel == 0 ? primarySource : "mic",
            line.Start, line.End, line.Cut, line.Text));
        listen.Failed += _ =>
        {
            Interlocked.Exchange(ref failed, 1);
            progress.Set();
        };
        listen.Audio += (channel, block) =>
        {
            Interlocked.Add(ref started[channel], block.Length);
            progress.Set();
        };

        void WaitForBlock(int channel, int through)
        {
            while (Volatile.Read(ref started[channel]) < through && Volatile.Read(ref failed) == 0)
                progress.WaitOne();
            if (Volatile.Read(ref failed) != 0) throw new InvalidOperationException("识别工作线程失败。");
        }

        watchdog.Reset("送块");
        listen.Start(micInput is null ? input : new BothEnds(input, micInput));
        if (micInput is null)
        {
            while (input.Position < primary.Length)
            {
                watchdog.Reset("送块");
                input.SendNext();
                WaitForBlock(0, input.Position);
            }
        }
        else
        {
            // Audio fires just before the current block enters the history ring. Allow one extra
            // render block beyond the product's echo window (+250 ms), while keeping mic close
            // enough that the 40 s render ring cannot overwrite audio it still needs.
            while (micInput.Position < primary.Length)
            {
                watchdog.Reset("送块");
                var ahead = Math.Min(primary.Length, (long)micInput.Position + Block + RenderLead);
                while (input.Position < ahead) input.SendNext();
                WaitForBlock(0, input.Position);
                micInput.SendNext();
                if (input.Position < primary.Length) WaitForBlock(1, micInput.Position);
            }
        }
        watchdog.Reset("排空");
        listen.CompleteInput();
        listen.Completion.GetAwaiter().GetResult();
        if (Volatile.Read(ref failed) != 0 || started[0] != primary.Length || (mic is not null && started[1] != mic.Length))
            throw new InvalidOperationException("识别未完整消费输入。");
        return lines.OrderBy(line => line.Start).ThenBy(line => line.End).ThenBy(line => line.Source == "mic").ToArray();
    }

    private sealed class ProgressDeadline : IDisposable
    {
        private const int TimeoutSeconds = 30;
        private readonly Timer timer;
        private readonly object gate = new();
        private long deadline = long.MaxValue;
        private string phase = "初始化";

        public ProgressDeadline() => timer = new Timer(_ => Check(), null, 500, 500);

        public void Reset(string nextPhase)
        {
            lock (gate)
            {
                phase = nextPhase;
                deadline = Stopwatch.GetTimestamp() + Stopwatch.Frequency * TimeoutSeconds;
            }
        }

        private void Check()
        {
            lock (gate)
            {
                if (Stopwatch.GetTimestamp() < deadline) return;
                // Core cannot interrupt an in-flight native decode. Exit this standalone CLI;
                // no completion marker is written, and the app's process is not involved.
                try { Console.Error.WriteLine($"EchoCompare：识别{phase}超过 {TimeoutSeconds} 秒，未生成对照结果。"); }
                finally { Environment.Exit(1); }
            }
        }

        public void Dispose()
        {
            lock (gate) deadline = long.MaxValue;
            timer.Dispose();
        }
    }

    // CanWait selects ListenEngine's offline path: backpressure instead of dropping blocks,
    // and no wall-clock partial decoding. Start attaches the engine; the caller paces both tracks.
    private sealed class BlockSource(short[] samples) : IAudioSource
    {
        public event Action<float[]>? Samples;
        public event Action<string>? Failed { add { } remove { } }
        public bool CanWait => true;
        public int Position { get; private set; }
        public void Start() { }
        public void Stop() { }
        public void Dispose() { }

        public void SendNext()
        {
            var chunk = new float[Math.Min(Block, samples.Length - Position)];
            for (var i = 0; i < chunk.Length; i++) chunk[i] = samples[Position + i] / 32768f;
            Position += chunk.Length;
            Samples?.Invoke(chunk);
        }
    }
}
