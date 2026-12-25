using System.Security.Cryptography;
using System.Text.Json;
using NAudio.CoreAudioApi;
using NAudio.Wave;

namespace EchoProbe;

internal static class SelfTest
{
    public static int Run()
    {
        const long origin = 10_000_000_000;
        const int knownLagMs = 73;
        const double renderPpm = -18;
        const double micPpm = 53;
        const int fullDuration = 40;
        Phase[] phases = [new("far", "仅远端", "", 0, 25), new("near", "仅本人", "", 25, 30),
            new("double", "同时说话", "", 30, 35), new("quiet", "安静", "", 35, fullDuration)];
        const int rate = Timeline.Rate;
        var random = new Random(61073);
        var signal = Signal(random, fullDuration, 1);
        var nearVoice = Signal(random, fullDuration, 1.5);
        float RenderAt(double t) => t < 25 || t is >= 30 and < 35 ? At(signal, t) : 0;
        float MicAt(double t) => .48f * RenderAt(t - knownLagMs / 1000d) + (t is >= 25 and < 35 ? .55f * At(nearVoice, t) : 0);
        var render = Packets("render", 44100, renderPpm, RenderAt);
        var mic = Packets("mic", 48000, micPpm, MicAt);
        var endpoint = new Endpoint("synthetic", "Synthetic fixture, no hardware used", null, null, false);
        var recorded = new CaptureRun(render, mic, origin, origin + fullDuration * TimeSpan.TicksPerSecond,
            DateTimeOffset.UtcNow, "completed", null, endpoint, endpoint, "syntheticFixture");
        using var output = PrivateOutputDirectory.Prepare(synthetic: true);
        var result = Output.Save(output, recorded, phases, synthetic: true);
        var diagnostic = result.Diagnostic;
        Require(diagnostic.Comparable, "Known good capture rejected: " + string.Join("; ", diagnostic.Reasons));
        Require(Math.Abs((diagnostic.Delay.InitialLagMs ?? double.PositiveInfinity) - knownLagMs) <= .5, "Known delay mismatch");
        Require(Math.Abs(diagnostic.Delay.LagTrendMsPerMinute ?? double.PositiveInfinity) <= .5, "Arrival jitter leaked into delay trend");
        Require(Math.Abs((diagnostic.MicMinusRenderClockRatePpm ?? double.PositiveInfinity) - (micPpm - renderPpm)) <= .1, "Clock rate mismatch");
        using var renderFile = new WaveFileReader(Path.Combine(result.Directory, "render.wav"));
        using var micFile = new WaveFileReader(Path.Combine(result.Directory, "mic.wav"));
        var expectedFormat = new WaveFormat(rate, 16, 1);
        Require(renderFile.WaveFormat.Equals(expectedFormat) && micFile.WaveFormat.Equals(expectedFormat)
            && renderFile.Length == micFile.Length && renderFile.Length == 2 * rate * fullDuration, "WAV format or length mismatch");
        using var manifest = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(result.Directory, "diagnostic.json")));
        var json = manifest.RootElement;
        Require(json.GetProperty("synthetic").GetBoolean() && json.GetProperty("captureComplete").GetBoolean()
            && json.GetProperty("screeningPassed").GetBoolean() && json.GetProperty("comparable").GetBoolean()
            && json.GetProperty("timeline").GetProperty("samplesPerTrack").GetInt32() == rate * fullDuration,
            "Manifest compatibility or capture state is wrong");
        CheckHash("render", Path.Combine(result.Directory, "render.wav"), json);
        CheckHash("mic", Path.Combine(result.Directory, "mic.wav"), json);
        Require(!File.Exists(Path.Combine(result.Directory, "diagnostic.json.tmp")), "Manifest was not published as the final file");
        Console.WriteLine($"PASS known lag: {diagnostic.Delay.InitialLagMs:F3} ms; trend: {diagnostic.Delay.LagTrendMsPerMinute:F3} ms/min; clock difference: {diagnostic.MicMinusRenderClockRatePpm:F3} ppm; {renderFile.Length / 2} samples per track");
        using (var partial = PrivateOutputDirectory.Prepare(synthetic: true))
        {
            var stopped = Output.Save(partial, recorded with { End = origin + 2 * TimeSpan.TicksPerSecond, StopReason = "userStopped" }, phases, synthetic: true);
            using var stoppedManifest = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(stopped.Directory, "diagnostic.json")));
            var state = stoppedManifest.RootElement;
            Require(!state.GetProperty("captureComplete").GetBoolean() && !state.GetProperty("screeningPassed").GetBoolean()
                && state.GetProperty("timeline").GetProperty("samplesPerTrack").GetInt32() == 2 * rate,
                "Early stop manifest did not report an incomplete capture");
        }
        Console.WriteLine("PASS user-private output preflight, final manifest/WAV SHA-256, and incomplete manifest");

        var alignedRender = Timeline.Build(render, origin, fullDuration * rate);
        var damagedMic = Packets("mic", 48000, micPpm, MicAt, damaged: true);
        var damagedAligned = Timeline.Build(damagedMic, origin, fullDuration * rate);
        var dropout = Diagnostics.Evaluate(alignedRender, damagedAligned, phases, "completed", null);
        Require(!dropout.Comparable, "Interrupted stage was marked comparable");
        Require(damagedAligned.Events.Any(e => e.Kind == "deviceFrameJump")
            && damagedAligned.Events.Any(e => e.Kind == "unreliableTimestamp")
            && damagedAligned.Events.Any(e => e.Kind == "deviceDiscontinuity"), "Interruption events are missing");
        Require(damagedAligned.Gaps.Any(g => g.StartSample < 7 * rate && g.EndSample - g.StartSample > rate / 4), "Dropped samples were not masked");
        Require(dropout.Delay.Windows.Any(w => w.Status != "accepted"), "Correlation accepted a mic search wholly blocked by missing samples");
        Require(Math.Abs((damagedAligned.Runs.First(r => r.Status == "qpcFit").RateErrorPpm ?? double.PositiveInfinity) - micPpm) <= .1,
            "Missing packets contaminated measured clock rate");
        Console.WriteLine("PASS frame jump, driver discontinuity and invalid timestamp: masked, non-comparable; no padding-derived drift");

        var silence = MakeTrack(new float[fullDuration * rate]);
        Require(Diagnostics.FindDelay(silence, damagedAligned, 0, 25 * rate).AcceptedWindows == 0, "Silence produced a false delay");
        var tone = MakeTrack(Enumerable.Range(0, 7 * rate).Select(i => .2f * (float)Math.Sin(i * 2 * Math.PI * 200 / rate)).ToArray());
        Require(Diagnostics.FindDelay(tone, tone, 0, tone.Samples.Length).Windows.Any(w => w.Status == "ambiguousLag"), "Periodic correlation was not rejected");
        var unrelated = MakeTrack(Signal(random, 7, 1));
        Require(Diagnostics.FindDelay(alignedRender, unrelated, 0, unrelated.Samples.Length).AcceptedWindows == 0, "Unrelated audio produced a false delay");
        Require(!Diagnostics.Evaluate(alignedRender, damagedAligned, phases, "userStopped", null).Comparable, "Early stop was marked comparable");
        var repeatedTimes = Packets("mic", 48000, micPpm, MicAt);
        for (var i = 0; i < repeatedTimes.Packets.Count; i++)
        {
            var p = repeatedTimes.Packets[i];
            repeatedTimes.Packets[i] = p with { Qpc100ns = 0 };
        }
        var noClock = Timeline.Build(repeatedTimes, origin, fullDuration * rate);
        Require(noClock.Observed.All(x => x == 0) && noClock.Runs.Count == 0, "Arrival-only data became a sampling clock");
        Console.WriteLine("PASS quiet, periodic, unrelated, early stop and missing sample clock");
        Require(!Devices.Allowed(new("x", "Renamed microphone", "{1}.ROOT\\MEDIA\\0000", 4, false), DataFlow.Capture)
            && !Devices.Allowed(new("x", "Stereo Mix", "HDAUDIO\\Example", 4, false), DataFlow.Capture)
            && Devices.Allowed(new("x", "Real microphone", "{1}.HDAUDIO\\Example", 4, false), DataFlow.Capture), "Endpoint filter regression");
        CheckSpeakerPreference();
        var previewSeconds = CheckSpeech(GuidePlayback.PreviewFile, 4, 12);
        var calibrationSeconds = CheckSpeech(GuidePlayback.CalibrationFile, 35, 60);
        Console.WriteLine($"PASS endpoint preferences and published Mandarin assets via playback loader: preview {previewSeconds:F2} s, calibration {calibrationSeconds:F2} s, 16 kHz mono PCM16");
        CheckCaptureLifecycle(endpoint);
        CheckRedirectedOutput();
        Console.WriteLine($"Synthetic pair: {result.Directory}");
        return 0;

        CaptureData Packets(string name, int nativeRate, double ppm, Func<double, float> wave, bool damaged = false)
        {
            var data = new CaptureData(name, nativeRate, new { sampleRate = nativeRate, synthetic = true });
            var physicalRate = nativeRate * (1 + ppm / 1e6);
            var chunk = nativeRate / 100;
            var first = name == "mic" ? -.043 : -.021;
            for (var frame = 0; ; frame += chunk)
            {
                var time = first + frame / physicalRate;
                if (time >= fullDuration) break;
                if (damaged && time is >= 6.85 and < 7.30) continue;
                var qpc = origin + (long)Math.Round(time * TimeSpan.TicksPerSecond);
                var arrival = qpc + 100_000 + frame / chunk % 7 * 14_000 + (name == "mic" ? 95000 : 0);
                var flags = frame == 0 || damaged && time is >= 9 and < 9.01 ? PacketFlags.Discontinuity : 0;
                if (damaged && time is >= 14 and < 14.1) flags |= PacketFlags.TimestampError;
                var silent = name == "render" && (time is >= 26 and < 29 or >= 36 and < 39);
                if (silent) flags |= PacketFlags.Silent;
                data.Packets.Add(new(arrival, frame, qpc, chunk, flags, data.Samples.Count));
                for (var i = 0; i < chunk; i++) data.Samples.Add(silent ? 0 : wave(time + i / physicalRate));
            }
            return data;
        }
    }

    private static void CheckSpeakerPreference()
    {
        var hdmi = new Endpoint("hdmi", "Monitor HDMI", "HDAUDIO\\VEN_1002", 9, true);
        var headphones = new Endpoint("phones", "Headphones (Realtek)", "HDAUDIO\\VEN_10EC", 3, false);
        var speaker = new Endpoint("speaker", "扬声器 (Realtek(R) Audio)", "HDAUDIO\\VEN_10EC", 1, false);
        var mislabeledDisplay = hdmi with { FormFactor = 1 };
        Endpoint[] render = [mislabeledDisplay, headphones, speaker];
        Require(Devices.Pick(render, DataFlow.Render, null) == 2
            && Devices.Pick(render, DataFlow.Render, "phones") == 1
            && Devices.Pick([hdmi, headphones], DataFlow.Render, null) == -1,
            "Render selection must prefer speakers over default HDMI/headphones and preserve manual selection");
        var headset = new Endpoint("headset", "USB headset", "USB\\VID_0100", 5, true);
        var mic = new Endpoint("mic", "麦克风阵列 (Realtek(R) Audio)", "HDAUDIO\\VEN_10EC", 4, false);
        Require(Devices.Pick([headset, mic], DataFlow.Capture, null) == 1, "Capture selection did not prefer Realtek microphone array");
    }

    private static double CheckSpeech(string file, int minSeconds, int maxSeconds)
    {
        var clip = GuidePlayback.ReadSpeech(Path.Combine(AppContext.BaseDirectory, file));
        var seconds = clip.Length / (double)GuidePlayback.SpeechFormat.AverageBytesPerSecond;
        double meanSquare = 0;
        for (var i = 0; i < clip.Length; i += 2)
        {
            var value = System.Buffers.Binary.BinaryPrimitives.ReadInt16LittleEndian(clip.AsSpan(i, 2)) / 32768d;
            meanSquare += value * value;
        }
        var rmsDbfs = 10 * Math.Log10(meanSquare / (clip.Length / 2d));
        Require(seconds >= minSeconds && seconds <= maxSeconds && rmsDbfs is > -35 and < -12,
            $"{file} has unexpected duration or level: {seconds:F2} s, {rmsDbfs:F2} dBFS");
        return seconds;
    }

    private static void CheckHash(string name, string file, JsonElement manifest)
    {
        using var stream = File.OpenRead(file);
        var expected = Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant();
        Require(manifest.GetProperty(name + "Sha256").GetString() == expected, $"{name}.wav manifest hash mismatch");
    }

    private static void CheckCaptureLifecycle(Endpoint endpoint)
    {
        using (var stop = new CaptureStop())
        {
            var render = new FakeCapture("render", stop.Request);
            var ran = CaptureSession.RunCore(endpoint, endpoint, stop, _ => throw new Exception("Unexpected recording"),
                () => render, () => throw new Exception("Opening mic after stop"), null);
            Require(ran.StopReason == "userStopped" && render.Disposed, "Cancel within render Start must not open or start mic");
        }
        using (var stop = new CaptureStop())
        {
            var render = new FakeCapture("render");
            var mic = new FakeCapture("mic");
            var ran = CaptureSession.RunCore(endpoint, endpoint, stop, _ => throw new Exception("Unexpected recording"),
                () => render, () => { stop.Request(); return mic; }, null);
            Require(ran.StopReason == "userStopped" && !mic.Started && render.Disposed && mic.Disposed,
                "Stop that wins before mic Start must prevent startup and release both captures");
        }
        using (var stop = new CaptureStop())
        {
            var render = new FakeCapture("render");
            var mic = new FakeCapture("mic", stop.Request);
            var ran = CaptureSession.RunCore(endpoint, endpoint, stop, _ => throw new Exception("Unexpected recording"),
                () => render, () => mic, () => throw new Exception("Starting playback after stop"));
            Require(ran.StopReason == "userStopped" && mic.Started && render.Disposed && mic.Disposed,
                "Cancel within mic Start must release both captures without playback");
        }
        using (var stop = new CaptureStop())
        {
            var render = new FakeCapture("render");
            var ran = CaptureSession.RunCore(endpoint, endpoint, stop, _ => { }, () => render,
                () => throw new InvalidOperationException("fake init failure"), null);
            Require(ran.StopReason == "error" && ran.Error?.Contains("fake init failure") == true && render.Disposed,
                "Mic initialization failure must release render capture");
        }
        using (var stop = new CaptureStop())
        {
            var render = new FakeCapture("render", onDrain: stop.Request);
            var mic = new FakeCapture("mic");
            var workerReady = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var releaseWorker = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            PlaybackWorker? worker = null;
            try
            {
                var ran = CaptureSession.RunCore(endpoint, endpoint, stop, _ => { }, () => render, () => mic, () =>
                {
                    worker = new PlaybackWorker(w =>
                    {
                        workerReady.TrySetResult();
                        releaseWorker.Task.GetAwaiter().GetResult();
                    });
                    Require(workerReady.Task.Wait(TimeSpan.FromSeconds(2)), "Blocked playback fixture did not start");
                    return worker;
                }, TimeSpan.FromMilliseconds(40));
                Require(ran.StopReason == "error" && ran.Error?.Contains("未在限时内释放") == true
                    && render.Disposed && mic.Disposed && worker is { IsFinished: false, IsStopping: true },
                    "Blocked playback must time out after both captures are released");
            }
            finally
            {
                releaseWorker.TrySetResult();
                worker?.WaitForStop(TimeSpan.FromSeconds(2));
            }
        }
        Console.WriteLine("PASS stop during render/mic startup, initialization failure, and capture release ahead of blocked playback");
    }

    private static void CheckRedirectedOutput()
    {
        var profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        try { PrivateOutputDirectory.ValidateLocalPath(profile, Path.Combine(profile, "redirected")); }
        catch (IOException) { Console.WriteLine("PASS redirected local output rejected"); return; }
        throw new InvalidOperationException("Redirected output was accepted");
    }

    private sealed class FakeCapture(string name, Action? onStart = null, Action? onDrain = null) : ICaptureDevice
    {
        public CaptureData Data { get; } = new(name, Timeline.Rate, new { synthetic = true });
        public bool Started { get; private set; }
        public bool Disposed { get; private set; }
        public void Start() { Started = true; onStart?.Invoke(); }
        public void Drain(long until, CaptureStop stop) => onDrain?.Invoke();
        public void Dispose() => Disposed = true;
    }

    private static Track MakeTrack(float[] samples) => new(samples, Enumerable.Repeat((byte)1, samples.Length).ToArray(), [], [], [], null, null, null, null);

    private static float[] Signal(Random random, int seconds, double envelope)
    {
        var samples = new float[seconds * Timeline.Rate];
        double filtered = 0;
        for (var i = 0; i < samples.Length; i++)
        {
            filtered = .82 * filtered + .18 * (random.NextDouble() * 2 - 1);
            samples[i] = (float)(filtered * (.58 + .33 * Math.Sin(i / (double)Timeline.Rate * envelope)));
        }
        return samples;
    }

    private static float At(float[] signal, double t)
    {
        var index = t * Timeline.Rate;
        if (index < 0 || index >= signal.Length - 1) return 0;
        var low = (int)index;
        return signal[low] + (signal[low + 1] - signal[low]) * (float)(index - low);
    }

    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}
