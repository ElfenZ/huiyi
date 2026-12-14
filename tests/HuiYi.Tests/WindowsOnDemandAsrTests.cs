#if WINDOWS
using HuiYi.Speech;

namespace HuiYi.Tests;

public sealed class WindowsOnDemandAsrTests
{
    private static readonly float[] Clip = Enumerable.Repeat(0.5f, 1600).ToArray();

    [Fact]
    public void LocalDecodeLoadsOnceThenReusesAndReloadsAfterIdle()
    {
        var clock = new Clock();
        var instances = new List<Decoder>();
        var meetingActive = true;
        using var local = new OnDemandLocalAsr(AsrModel.Qwen3Asr17B, null, () =>
        {
            var decoder = new Decoder();
            instances.Add(decoder);
            return decoder;
        }, clock, tryWhenIdle: release =>
        {
            if (meetingActive) return false;
            release();
            return true;
        });

        Assert.Equal(SpeechCapabilities.None, local.Capabilities);
        Assert.True(local.Matches(AsrModel.Qwen3Asr17B, "auto"));
        Assert.Empty(local.Recognize(new float[1600]).Text);
        Assert.Empty(instances);
        Assert.Equal("local", local.Recognize(Clip).Text);
        clock.Advance(TimeSpan.FromMinutes(5));
        clock.Fire();
        var first = Assert.Single(instances);
        Assert.False(first.Disposed); // A quiet meeting still retains the model.
        clock.Advance(TimeSpan.FromMinutes(4));
        Assert.Equal("local", local.Recognize(Clip).Text);
        meetingActive = false;
        clock.Advance(TimeSpan.FromMinutes(1));
        clock.Fire(); // A queued timer cannot release weights used by a more recent decode.
        Assert.False(first.Disposed);
        clock.Advance(TimeSpan.FromMinutes(4));
        clock.Fire();
        Assert.True(first.Disposed);
        Assert.Equal("local", local.Recognize(Clip).Text);
        Assert.Equal(2, instances.Count);
        local.Dispose();
        Assert.True(instances[1].Disposed);
        Assert.Empty(local.Recognize(Clip).Text);
        Assert.Equal(2, instances.Count);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void SuccessfulAndEmptyCloudResultsNeverLoadLocal(bool automaticFallback)
    {
        var loads = 0;
        var notices = new List<bool>();
        using var local = new OnDemandLocalAsr(AsrModel.Qwen3Asr17B, null, () => { loads++; return new Decoder(); });
        using var cloud = new Cloud(automaticFallback ? local : null, notices.Add);
        using var echo = new WindowsEchoAsr(cloud, local: null);

        Assert.Equal("cloud", cloud.Recognize(Clip).Text);
        cloud.Text = "";
        Assert.Empty(cloud.Recognize(Clip).Text);
        cloud.Fails = true;
        Assert.Empty(echo.Recognize(Clip).Text); // A failed paid echo check must not load the Qwen fallback.
        Assert.Equal(0, loads);
        Assert.Empty(notices);
        Assert.Equal(automaticFallback ? "local" : "", cloud.Recognize(Clip).Text);
        Assert.Equal(automaticFallback ? 1 : 0, loads);
        Assert.Equal(automaticFallback, Assert.Single(notices));
    }

    [Fact]
    public void FailedFallbackLoadIsReportedAndCanRetryLater()
    {
        var clock = new Clock();
        var attempts = 0;
        using var local = new OnDemandLocalAsr(AsrModel.Qwen3Asr17B, null,
            () => ++attempts == 1 ? throw new IOException() : new Decoder(), clock);
        var notices = new List<bool>();
        using var cloud = new Cloud(local, notices.Add) { Fails = true };
        Assert.Empty(cloud.Recognize(Clip).Text);
        Assert.Empty(cloud.Recognize(Clip).Text);
        Assert.Equal(1, attempts);
        Assert.False(Assert.Single(notices));
        clock.Advance(TimeSpan.FromSeconds(30));
        Assert.Equal("local", cloud.Recognize(Clip).Text);
        Assert.Equal(2, attempts);
        Assert.Equal(new[] { false, true }, notices);
    }

    [Fact]
    public void EchoLoadsThePreferredLocalModelAndSharesItWithFailover()
    {
        const AsrModel qwen = AsrModel.Qwen3Asr17B;
        Assert.Equal(qwen, OnDemandLocalAsr.FindAvailable(qwen, m => m is qwen or AsrModel.WhisperBase));
        var loads = 0;
        using var local = new OnDemandLocalAsr(qwen, null, () => { loads++; return new Decoder(); });
        using var cloud = new Cloud(local, _ => { });
        using var echo = new WindowsEchoAsr(cloud, local);
        Assert.Equal(0, loads);
        Assert.Equal("local", echo.Recognize(Clip).Text);
        cloud.Fails = true;
        Assert.Equal("local", cloud.Recognize(Clip).Text);
        Assert.Equal(1, loads);
    }

    [Fact]
    public async Task ConcurrentDecodesAndDisposalNeverUseFreedWeights()
    {
        using var entered = new ManualResetEventSlim();
        using var finish = new ManualResetEventSlim();
        var decoder = new Decoder(() =>
        {
            entered.Set();
            Assert.True(finish.Wait(TimeSpan.FromSeconds(5)));
        });
        var loads = 0;
        using var local = new OnDemandLocalAsr(AsrModel.SenseVoice, null, () => { loads++; return decoder; });
        var first = Task.Run(() => local.Recognize(Clip));
        try
        {
            Assert.True(entered.Wait(TimeSpan.FromSeconds(5)));
            var second = Task.Run(() => local.Recognize(Clip));
            var stop = Task.Run(local.Dispose);
            Assert.False(stop.IsCompleted);
            Assert.False(decoder.Disposed);
            finish.Set();
            Assert.Equal("local", (await first).Text);
            await Task.WhenAll(second, stop).WaitAsync(TimeSpan.FromSeconds(5));
            Assert.True(decoder.Disposed);
            Assert.Equal(1, loads);
        }
        finally { finish.Set(); }
    }

    private sealed class Decoder(Action? duringDecode = null) : ISpeechRecognizer
    {
        public bool Disposed { get; private set; }
        public SpeechCapabilities Capabilities => SpeechCapabilities.None;
        public Recognized Recognize(float[] samples)
        {
            Assert.False(Disposed);
            duringDecode?.Invoke();
            Assert.False(Disposed);
            return new("local", "en");
        }
        public void Dispose() => Disposed = true;
    }

    private sealed class Cloud(ISpeechRecognizer? local, Action<bool> failed)
        : CloudSpeechRecognizer("fixture", local, failed, null)
    {
        public string Text { get; set; } = "cloud";
        public bool Fails { get; set; }
        public override SpeechCapabilities Capabilities => SpeechCapabilities.Metered;
        protected override Task<Recognized> RequestAsync(float[] samples, CancellationToken token, SpeechVocabulary? vocabulary) =>
            Fails ? Task.FromException<Recognized>(new CloudRequestException("fixture", retryable: false))
                : Task.FromResult(new Recognized(Text, "en"));
    }

    private sealed class Clock : TimeProvider
    {
        private long now;
        private TimerCallback? advance;
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => now;
        public void Advance(TimeSpan duration) => now += duration.Ticks;
        public void Fire() => advance!(null);
        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            advance = callback;
            return new Timer();
        }

        private sealed class Timer : ITimer
        {
            public bool Change(TimeSpan dueTime, TimeSpan period) => true;
            public void Dispose() { }
            public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        }
    }
}
#endif
