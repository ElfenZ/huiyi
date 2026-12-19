using System.Net;
using System.Net.Sockets;
using HuiYi.Audio;
using HuiYi.Speech;

namespace HuiYi.Tests;

/// The live and imported paths of a timed-segment decoder, driven through the real local VAD when
/// this machine has it: one decode per stretch, several lines from that one answer, no live draft.
/// Skipped (never failed) where the Silero model is not present, so the suite stays runnable anywhere.
public sealed class TimedSegmentConsumerTests
{
    private const int Rate = Recognizer.SampleRate;

    /// The decoder every timed-segment test uses: two sentences, one request per stretch.
    private sealed class TwoSentences(Func<float[], Recognized>? answer = null) : ISpeechRecognizer
    {
        public int Requests { get; private set; }
        public List<int> Lengths { get; } = [];
        public bool LongWindows { get; init; }
        public SpeechCapabilities Capabilities =>
            SpeechCapabilities.Metered | SpeechCapabilities.WordTimestamps | SpeechCapabilities.TimedSegments |
            (LongWindows ? SpeechCapabilities.LongWindows : SpeechCapabilities.None);

        public Recognized Recognize(float[] samples)
        {
            Requests++;
            lock (Lengths) Lengths.Add(samples.Length);
            if (answer != null) return answer(samples);
            const string text = "第一句。第二句。";
            var seconds = samples.Length / (double)Rate;
            var half = (float)(seconds / 2);
            return new(text, "zh-CN", ["第一句。", "第二句。"], [0f, half])
            {
                Ends = [half, (float)seconds],
                Raw = text,
            };
        }

        public void Dispose() { }
    }

    private sealed class PushSource : IAudioSource
    {
        public event Action<float[]>? Samples;
        public event Action<string>? Failed { add { } remove { } }
        public void Start() { }
        public void Stop() { }
        public void Dispose() { }
        public void Push(float[] chunk) => Samples?.Invoke(chunk);
    }

    /// A speech-like, continuously voiced signal the local VAD hears as speech (a pure tone does
    /// not pass Silero); never silent, so the stretch is decoded.
    private static float[] Speech(double seconds)
    {
        var samples = new float[(int)(seconds * Rate)];
        var noise = new Random(7);
        for (var i = 0; i < samples.Length; i++)
        {
            var t = i / (double)Rate;
            var envelope = 0.5 + 0.5 * Math.Sin(2 * Math.PI * 4 * t);
            samples[i] = (float)(0.3 * envelope * (Math.Sin(2 * Math.PI * 130 * t)
                + 0.5 * Math.Sin(2 * Math.PI * 260 * t) + 0.3 * Math.Sin(2 * Math.PI * 390 * t))
                + (float)(noise.NextDouble() - 0.5) * 0.02f);
        }
        return samples;
    }

    private static string? VadModelRoot => Environment.GetEnvironmentVariable("HUIYI_LOCAL_MODELS");

    public sealed class VadFactAttribute : FactAttribute
    {
        public VadFactAttribute()
        {
            if (VadModelRoot is not { Length: > 0 } root || !File.Exists(Path.Combine(root, "silero_vad.onnx")))
                Skip = "Set HUIYI_LOCAL_MODELS to a fixture directory containing the local Silero model.";
        }
    }

    private static void PushClip(PushSource source, double seconds) => PushClip(source, Speech(seconds));

    private static void PushClip(PushSource source, float[] audio)
    {
        for (var i = 0; i + 512 <= audio.Length; i += 512) source.Push(audio[i..(i + 512)]);
        for (var i = 0; i < 64; i++) source.Push(new float[512]);
    }

    [VadFact]
    public async Task ATimedDecoderTurnsOneStretchIntoTwoLinesAndNeverAsksTwice()
    {
        using var recognizer = new TwoSentences();
        using var engine = new ListenEngine(recognizer, new ModelStore(VadModelRoot));
        var finals = new List<HeardSegment>();
        engine.Final += finals.Add;
        var source = new PushSource();
        engine.Start(source);
        PushClip(source, 2);
        engine.CompleteInput();
        await engine.Completion.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(new[] { "第一句。", "第二句。" }, finals.Select(h => h.Text));
        Assert.Equal(1, recognizer.Requests);
        Assert.All(finals, h => Assert.NotNull(h.Samples));
        Assert.True(finals[0].End <= finals[1].Start);
    }

    [VadFact]
    public async Task LiveClipWithTurnAndBadTimesNeverDecodesPartsAgain()
    {
        const string text = "第一项。12345";
        using var recognizer = new TwoSentences(_ => new(text, "zh-CN", ["第一项", "12345"], [0, .5f])
            { Ends = [1.2f, 1.5f], Raw = text });
        using var engine = new ListenEngine(recognizer, new ModelStore(VadModelRoot));
        var turns = 0;
        engine.Turns = (samples, _) => { turns++; return [samples.Length / 2]; };
        var finals = new List<HeardSegment>();
        engine.Final += finals.Add;
        var source = new PushSource();
        engine.Start(source);
        PushClip(source, 2);
        engine.CompleteInput();
        await engine.Completion.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(1, turns);
        Assert.Equal(1, recognizer.Requests);
        var line = Assert.Single(finals);
        Assert.Equal(text, line.Text);
        Assert.True(line.End - line.Start > 1.5);
    }

    [VadFact]
    public async Task MeetingStoresSeparateTimedLinesAtExactlyTheJoinGap()
    {
        const string first = "这是第一条已经确认分行并且需要保留自己播放位置的长句内容，";
        using var recognizer = new TwoSentences(_ => new(first + "12345", "zh-CN", [first, "12345"], [0, 2f])
            { Ends = [.5f, 2.8f], Raw = first + "12345" });
        using var engine = new ListenEngine(recognizer, new ModelStore(VadModelRoot));
        using var root = new SessionFixture();
        var store = new SessionStore(root.Path);
        var ai = new AiClient();
        var controller = new MeetingController(new AppSettings { SpeakerVoices = false, TranslationOn = false },
            store, new TranslationService(ai), new NotesEngine(ai, store), engine, () => ["zh-CN"]);
        var source = new PushSource();
        var finals = new List<HeardSegment>();
        engine.Final += finals.Add;
        controller.Start(source);
        try
        {
            PushClip(source, 4);
            engine.CompleteInput();
            await engine.Completion.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.Equal(1, recognizer.Requests);
            Assert.Equal(2, finals.Count);
            Assert.Equal((long)(HeardText.JoinGap * Rate),
                (long)Math.Round(finals[1].Start * Rate) - (long)Math.Round(finals[0].End * Rate));
            var saved = store.Snapshot(controller.SessionId!)!.Lines;
            Assert.Equal(new[] { first, "12345" }, saved.Select(l => l.Src));
            Assert.Equal(HeardText.JoinGap, saved[1].T - saved[0].End!.Value, 2);
        }
        finally { controller.Stop(); await controller.WaitPostProcessAsync(); }
    }

    private sealed class SessionFixture : IDisposable
    {
        public string Path { get; } = Directory.CreateTempSubdirectory("huiyi-timed-session-").FullName;
        public void Dispose() => Directory.Delete(Path, recursive: true);
    }

    [Fact]
    public void ATimedDecoderNeverShowsALiveDraft()
    {
        using var engine = new ListenEngine(new TwoSentences(), new ModelStore());
        Assert.Equal(TimeSpan.Zero, engine.PartialEvery);
        Assert.True(engine.SplitsTimedLines);
    }

    [VadFact]
    public async Task AnImportedStretchOfATimedDecoderStoresOneLinePerSentence()
    {
        var recognizer = new TwoSentences();
        var session = await MediaImport.Recognize("fixture", 2, new FiniteSource(Speech(2)), recognizer,
            new ModelStore(VadModelRoot), distinguishVoices: false, progress: null, CancellationToken.None);
        Assert.Equal(new[] { "第一句。", "第二句。" }, session.Lines.Select(l => l.Src));
        Assert.Equal(1, recognizer.Requests);
        // Every line can be replayed at its own place in the imported recording.
        var seconds = session.EndedAt!.Value.Subtract(session.StartedAt).TotalSeconds;
        foreach (var line in session.Lines)
        {
            Assert.InRange(line.T, 0, seconds);
            Assert.InRange(line.End!.Value, line.T, seconds);
        }
        Assert.True(session.Lines[0].End <= session.Lines[1].T + 0.01);
    }

    [VadFact]
    public async Task QwenAlignerImportStopsOnConnectionRefusalAndReportsItsAddress()
    {
        // Keep a loopback TCP port reserved but not listening, so nobody else can answer it.
        using var reserved = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        reserved.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        var address = $"http://{reserved.LocalEndPoint}";
        var fallbackCalled = false;
        using var recognizer = new QwenAlignerRecognizer(address, "", QwenAlignerRecognizer.DefaultModel,
            fallback: new SingleLine(), failed: _ => fallbackCalled = true, allowsAnonymous: true);
        using var source = new FiniteSource(Speech(2).Concat(new float[Rate * 2]).Concat(Speech(2)).ToArray());
        var error = await Assert.ThrowsAsync<MediaImportException>(() => MediaImport.Recognize("fixture", 6, source, recognizer,
            new ModelStore(VadModelRoot), distinguishVoices: false, progress: null, CancellationToken.None)
            .WaitAsync(TimeSpan.FromSeconds(8)));

        Assert.Equal(MediaFailure.QwenAlignerUnreachable, error.Failure);
        Assert.Equal(address, error.Detail);
        Assert.Contains(address, error.Localized);
        Assert.Contains("Qwen3-ASR 0.6B", error.Localized);
        Assert.Contains("Soniox", error.Localized);
        Assert.False(fallbackCalled);
    }

    [VadFact]
    public async Task QwenAlignerImportCanFallBackAfterRequestsTimeOut()
    {
        foreach (var status in new[] { 408, 504, 0 })
        {
            using var listener = TestHttpListener.Start(out var address);
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(12));
            var expectedRequests = status == 504 ? 2 : 1;
            var server = Task.Run(async () =>
            {
                for (var i = 0; i < expectedRequests; i++)
                {
                    var request = await listener.GetContextAsync().WaitAsync(timeout.Token);
                    await request.Request.InputStream.CopyToAsync(Stream.Null, timeout.Token);
                    if (status == 0) continue; // Accepted the upload, but never sent a response.
                    request.Response.StatusCode = status;
                    request.Response.Close();
                }
            });
            bool? usedFallback = null;
            using var recognizer = new QwenAlignerRecognizer(address, "", QwenAlignerRecognizer.DefaultModel,
                fallback: new SingleLine(), failed: fallback => usedFallback = fallback,
                timeout: TimeSpan.FromSeconds(2), allowsAnonymous: true);
            using var source = new FiniteSource(Speech(2));
            var session = await MediaImport.Recognize("fixture", 2, source, recognizer,
                new ModelStore(VadModelRoot), distinguishVoices: false, progress: null, timeout.Token);
            await server;
            Assert.True(usedFallback);
            Assert.Equal("一整句。", Assert.Single(session.Lines).Src);
        }
    }

    [VadFact]
    public async Task QwenAlignerImportRetriesTruncatedResponsesAndKeepsEarlierLines()
    {
        using var listener = TestHttpListener.Start(out var address);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(12));
        var server = Task.Run(async () =>
        {
            for (var i = 0; i < 3; i++)
            {
                var request = await listener.GetContextAsync().WaitAsync(timeout.Token);
                await request.Request.InputStream.CopyToAsync(Stream.Null, timeout.Token);
                if (i == 0)
                {
                    var answer = """{"text":"第一句。","segments":[{"text":"第一句。","start_time":0,"end_time":1}]}"""u8.ToArray();
                    request.Response.ContentLength64 = answer.Length;
                    await request.Response.OutputStream.WriteAsync(answer, timeout.Token);
                    request.Response.Close();
                }
                else
                {
                    request.Response.ContentLength64 = 100;
                    await request.Response.OutputStream.WriteAsync("{"u8.ToArray(), timeout.Token);
                    request.Response.Abort();
                }
            }
        });
        bool? usedFallback = null;
        using var recognizer = new QwenAlignerRecognizer(address, "", QwenAlignerRecognizer.DefaultModel,
            fallback: new SingleLine(), failed: fallback => usedFallback = fallback, allowsAnonymous: true);
        using var source = new FiniteSource(Speech(2).Concat(new float[Rate * 3]).Concat(Speech(2)).ToArray());
        var session = await MediaImport.Recognize("fixture", 7, source, recognizer,
            new ModelStore(VadModelRoot), distinguishVoices: false, progress: null, timeout.Token);
        Assert.True(usedFallback, $"Lines: {string.Join(" / ", session.Lines.Select(line => line.Src))}");
        Assert.Equal(new[] { "第一句。", "一整句。" }, session.Lines.Select(line => line.Src));
        await server;
    }

    [VadFact]
    public async Task ALongWindowImportMergesShortPausesIntoOneRequestAndSplitsAtLongOnes()
    {
        // 2 s speech + 1 s quiet + 2 s speech: short VAD gives two clips to the aligner; a decoder
        // that takes long windows gets one clip holding the whole exchange.
        var shortAnswer = await Import(new TwoSentences(), Speech(2).Concat(new float[Rate]).Concat(Speech(2)).ToArray());
        Assert.Equal(2, shortAnswer.Requests);
        var longAnswer = await Import(new TwoSentences { LongWindows = true }, Speech(2).Concat(new float[Rate]).Concat(Speech(2)).ToArray());
        Assert.Equal(1, longAnswer.Requests);

        // A real pause (3 s of quiet) still ends the window, so talk across a gap is never guessed.
        var afterPause = await Import(new TwoSentences { LongWindows = true }, Speech(2).Concat(new float[Rate * 3]).Concat(Speech(2)).ToArray());
        Assert.Equal(2, afterPause.Requests);
    }

    [VadFact]
    public async Task ALongWindowImportNeverSendsMoreThanTheServiceAccepts()
    {
        // 15 bursts of 4 s speech with 0.25 s gaps (~63 s without a real pause): the aligner service
        // refuses anything over 60 s, so the pass must cut the stretch itself below that limit.
        var audio = new List<float>();
        var gap = new float[Rate / 4];
        for (var i = 0; i < 15; i++) { audio.AddRange(Speech(4)); audio.AddRange(gap); }
        var recognizer = new TwoSentences { LongWindows = true };
        await MediaImport.Recognize("fixture", 63, new FiniteSource(audio.ToArray()), recognizer,
            new ModelStore(VadModelRoot), distinguishVoices: false, progress: null, CancellationToken.None);
        Assert.True(recognizer.Requests >= 2, $"expected the stretch to be cut, got {recognizer.Requests} request(s)");
        Assert.All(recognizer.Lengths, length => Assert.InRange(length, 1, (int)(ListenEngine.LongWindowSeconds * Rate)));
    }

    [VadFact]
    public async Task ALiveMeetingOfALongWindowDecoderKeepsTheShortUtteranceWindow()
    {
        // The same 1 s quiet that a file pass merges still ends the live line, so subtitles keep flowing.
        using var recognizer = new TwoSentences { LongWindows = true };
        using var engine = new ListenEngine(recognizer, new ModelStore(VadModelRoot));
        var source = new PushSource();
        engine.Start(source);
        PushClip(source, Speech(2).Concat(new float[Rate]).Concat(Speech(2)).ToArray());
        engine.CompleteInput();
        await engine.Completion.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(2, recognizer.Requests);
    }

    private static async Task<TwoSentences> Import(TwoSentences recognizer, float[] audio)
    {
        using var owned = recognizer;
        await MediaImport.Recognize("fixture", audio.Length / (double)Rate, new FiniteSource(audio), recognizer,
            new ModelStore(VadModelRoot), distinguishVoices: false, progress: null, CancellationToken.None);
        return recognizer;
    }

    [Fact]
    public void AnOrdinaryDecoderKeepsItsExistingBehavior()
    {
        using var engine = new ListenEngine(new SingleLine(), new ModelStore());
        Assert.False(engine.SplitsTimedLines);
    }

    private sealed class SingleLine : ISpeechRecognizer
    {
        public SpeechCapabilities Capabilities => SpeechCapabilities.Metered;
        public Recognized Recognize(float[] samples) => new("一整句。", "zh-CN");
        public void Dispose() { }
    }

    private sealed class FiniteSource(float[] audio) : IFiniteAudioSource
    {
        public bool CanWait => true;
        public event Action<float[]>? Samples;
        public event Action<string>? Failed { add { } remove { } }
        public event Action? Finished;
        public void Start()
        {
            // 100 ms chunks, as FileSource and Pcm16WavSource feed a real import.
            for (var i = 0; i < audio.Length; i += Rate / 10) Samples?.Invoke(audio[i..Math.Min(i + Rate / 10, audio.Length)]);
            Finished?.Invoke();
        }
        public void Stop() => Finished?.Invoke();
        public void Dispose() { }
    }
}
