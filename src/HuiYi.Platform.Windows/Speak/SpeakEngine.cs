using HuiYi.Localization;
using HuiYi.Audio;
using HuiYi.Speech;
using NAudio.CoreAudioApi;
using NAudio.Wave;
using Windows.Media.SpeechSynthesis;

namespace HuiYi.Speak;

/// Windows' own voices (Settings › Time & language › Speech). Picks one for a language code.
public static class Voices
{
    public static IReadOnlyList<VoiceInformation> All => SpeechSynthesizer.AllVoices;

    public static bool Fits(VoiceInformation v, string code)
    {
        var lang = v.Language; // "zh-CN", "en-US"…
        return code switch
        {
            "zh-CN" => lang.Equals("zh-CN", StringComparison.OrdinalIgnoreCase),
            "zh-TW" => lang is "zh-TW" or "zh-HK",
            "yue" => lang is "zh-HK",
            _ => lang.StartsWith(code + "-", StringComparison.OrdinalIgnoreCase) || lang.Equals(code, StringComparison.OrdinalIgnoreCase),
        };
    }

    public static VoiceInformation? For(string code, string? preferredId)
    {
        var all = All;
        return all.FirstOrDefault(v => v.Id == preferredId && Fits(v, code)) ?? all.FirstOrDefault(v => Fits(v, code));
    }

    /// The Windows locale whose voice pack speaks a target language.
    public static string Locale(string code) => code switch
    {
        "en" => "en-US", "ja" => "ja-JP", "ko" => "ko-KR", "de" => "de-DE", "fr" => "fr-FR", "es" => "es-ES",
        "pt" => "pt-BR", "ru" => "ru-RU", "it" => "it-IT", "vi" => "vi-VN", "th" => "th-TH", "id" => "id-ID",
        "ar" => "ar-SA", "tr" => "tr-TR", "nl" => "nl-NL", "pl" => "pl-PL", "yue" => "zh-HK",
        _ => code,
    };

    public enum InstallResult { Installed, NeedsRestart, Cancelled, Failed }

    /// Adds Windows' own voice pack for a language: the "Text-to-speech" Feature on Demand, the same
    /// thing Settings › Time & language › Speech › Add voices installs. Needs administrator (UAC).
    public static async Task<InstallResult> Install(string code)
    {
        var capability = $"Language.TextToSpeech~~~{Locale(code)}~0.0.1.0";
        var script = $"try {{ Add-WindowsCapability -Online -Name '{capability}' -ErrorAction Stop | Out-Null; exit 0 }} catch {{ exit 1 }}";
        try
        {
            using var p = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("powershell.exe",
                $"-NoProfile -ExecutionPolicy Bypass -WindowStyle Hidden -Command \"{script}\"")
            {
                UseShellExecute = true, Verb = "runas", WindowStyle = System.Diagnostics.ProcessWindowStyle.Hidden,
            });
            if (p == null) return InstallResult.Failed;
            await p.WaitForExitAsync();
            Log.Debug($"voices: {capability} exit {p.ExitCode}");
            if (p.ExitCode != 0) return InstallResult.Failed;
        }
        catch (System.ComponentModel.Win32Exception e) when (e.NativeErrorCode == 1223)
        {
            return InstallResult.Cancelled;
        }
        catch (Exception e)
        {
            Log.Debug($"voices: install failed {e.Message}");
            return InstallResult.Failed;
        }
        return All.Any(v => Fits(v, code)) ? InstallResult.Installed : InstallResult.NeedsRestart;
    }
}

/// 同声传译: hold the key and speak: my real mic → SenseVoice → translation → Ming or a Windows voice → the virtual mic.
/// Never speaks untranslated text into the room.
public sealed class SpeakEngine
{
    public enum State { Idle, Recording, Working, Speaking }

    public State Status { get; private set; }
    public event Action? StateChanged;
    /// A user-facing problem ("没装虚拟麦克风"…).
    public event Action<string>? Problem;
    /// What was said and what was spoken into the room.
    public event Action<string, string, string, string>? Spoke; // src, srcLang, dst, dstLang

    private readonly AppSettings settings;
    private readonly ISpeechRecognizer recognizer;
    private readonly TranslationService translator;
    private readonly Func<string?> theirLanguage;
    private readonly Func<IReadOnlyList<string>> systemLanguages;
    private MicSource? mic;
    private readonly List<float> recorded = [];
    private readonly object gate = new();
    private DateTime pressedAt;

    private readonly AiClient? ai;
    private volatile bool monitorPlaying;
    private long monitorTailUntilTick;
    /// True while translated speak-back or voice preview is playing to the local speakers/headphones
    /// (plus a short drain tail so WASAPI loopback does not re-capture our own voice as a new speaker).
    public bool IsMonitoringPlayback =>
        monitorPlaying || Environment.TickCount64 < Interlocked.Read(ref monitorTailUntilTick);
    /// The microphone I speak into (never the cable, which may be the system default while interpreting).
    public Func<string?> MyMic { get; set; } = () => null;

    public SpeakEngine(AppSettings settings, ISpeechRecognizer recognizer, TranslationService translator,
        Func<string?> theirLanguage, Func<IReadOnlyList<string>> systemLanguages, AiClient? ai = null)
    {
        this.ai = ai;
        this.settings = settings;
        this.recognizer = recognizer;
        this.translator = translator;
        this.theirLanguage = theirLanguage;
        this.systemLanguages = systemLanguages;
    }

    private void Set(State s)
    {
        Status = s;
        StateChanged?.Invoke();
    }

    /// The language spoken into the room. Never returns "auto" or empty: multilingual Whisper lines
    /// with unknown Latin language ("auto") fall back to the default opposite language (e.g. "en").
    public string Target() => ResolveTarget(settings.SpeakTarget, theirLanguage(), systemLanguages());

    public static string ResolveTarget(string? speakTarget, string? theirLanguage, IReadOnlyList<string> systemLanguages)
    {
        if (!string.IsNullOrWhiteSpace(speakTarget) && !speakTarget.Equals("auto", StringComparison.OrdinalIgnoreCase))
            return speakTarget;
        var mine = Languages.MyLanguage(systemLanguages);
        if (!string.IsNullOrWhiteSpace(theirLanguage)
            && !theirLanguage.Equals("auto", StringComparison.OrdinalIgnoreCase)
            && !Languages.SameLanguage(theirLanguage, mine))
            return theirLanguage == "yue" ? "zh-TW" : theirLanguage;
        return mine.StartsWith("zh") ? "en" : "zh-CN";
    }

    public Func<GlossaryContext>? GlossaryContextFor { get; set; }
    public Func<GlossaryContext, SpeechVocabulary>? SpeechVocabularyFor { get; set; }
    private GlossaryContext? pressedContext;

    public void Press()
    {
        if (Status != State.Idle) return;
        if (!VirtualCable.Installed)
        {
            Problem?.Invoke(L.T("还没装虚拟麦克风（VB-CABLE），先在设置里安装"));
            return;
        }
        lock (gate) recorded.Clear();
        pressedContext = GlossaryContextFor?.Invoke();
        pressedAt = DateTime.Now;
        mic = new MicSource(MyMic());
        mic.Samples += s => { lock (gate) recorded.AddRange(s); };
        mic.Failed += m => Problem?.Invoke(m);
        mic.Start();
        Log.Debug("speak: press");
        Set(State.Recording);
    }

    public void CancelRecording()
    {
        if (Status != State.Recording) return;
        mic?.Dispose();
        mic = null;
        lock (gate) recorded.Clear();
        pressedContext = null;
        Set(State.Idle);
    }

    public void Release()
    {
        if (Status != State.Recording) return;
        mic?.Dispose();
        mic = null;
        float[] audio;
        lock (gate) audio = recorded.ToArray();
        var held = DateTime.Now - pressedAt;
        Log.Debug($"speak: release {held.TotalMilliseconds:0} ms, {audio.Length} samples");
        if (held < TimeSpan.FromMilliseconds(400) || audio.Length < Recognizer.SampleRate / 3)
        {
            Set(State.Idle);
            return;
        }
        Set(State.Working);
        var context = pressedContext;
        _ = Task.Run(() => Process(audio, context));
    }

    /// Translates typed text and speaks it into the virtual microphone using the exact same
    /// translation safety check and TTS pipeline as voice speak-back.
    public bool SpeakText(string rawText)
    {
        if (Status != State.Idle) return false;
        var text = rawText?.Trim() ?? "";
        if (!text.Any(char.IsLetterOrDigit))
        {
            Problem?.Invoke(L.T("输入要转译播报的内容"));
            return false;
        }
        if (!VirtualCable.Installed)
        {
            Problem?.Invoke(L.T("还没装虚拟麦克风（VB-CABLE），先在设置里安装"));
            return false;
        }
        var srcLang = Languages.FromRecognizer(null, text);
        Set(State.Working);
        var context = GlossaryContextFor?.Invoke();
        _ = Task.Run(() => TranslateAndSpeak(text, srcLang, context));
        return true;
    }

    private async Task Process(float[] audio, GlossaryContext? context)
    {
        try
        {
            var r = recognizer.Recognize(audio, CancellationToken.None, context is { } c ? SpeechVocabularyFor?.Invoke(c) : null);
            var text = HeardText.Clean(r.Text);
            if (!text.Any(char.IsLetter))
            {
                Problem?.Invoke(L.T("没听清，再说一次"));
                Set(State.Idle);
                return;
            }
            await TranslateAndSpeak(text, r.Lang, context);
        }
        catch (Exception e)
        {
            Log.Debug($"speak: failed {e.Message}");
            Problem?.Invoke(L.T("说话功能出错：") + e.Message);
            Set(State.Idle);
        }
    }

    private async Task TranslateAndSpeak(string text, string srcLang, GlossaryContext? context)
    {
        try
        {
            var target = Target();
            string spoken;
            if (Languages.SameLanguage(srcLang, target))
            {
                // Already in their language: say it as it was said.
                spoken = text;
            }
            else
            {
                var t = await translator.Translate(text, srcLang, target, TranslationService.Kind.Speak, context: context, names: context != null ? [] : null);
                if (t == null || !TranslationService.LooksTranslated(text, t, target))
                {
                    Problem?.Invoke(L.T("翻译没成功，这句没有说出去"));
                    Log.Debug("speak: no usable translation, nothing spoken");
                    return;
                }
                spoken = t;
            }
            Spoke?.Invoke(text, srcLang, spoken, target);
            Set(State.Speaking);
            await SayIntoRoom(spoken, target);
        }
        catch (Exception e)
        {
            Log.Debug($"speak: failed {e.Message}");
            Problem?.Invoke(L.T("说话功能出错：") + e.Message);
        }
        finally
        {
            Set(State.Idle);
        }
    }

    /// Ming's built-in voice for a language (nil: Ming has none for it), and its `language_id`.
    public static (string Voice, string? Language)? MingVoice(string code)
    {
        var k = code.Split('-')[0];
        return k switch
        {
            "en" => ("US_Emma", null),
            "zh" or "yue" => ("灵小雅", null),
            "ja" or "ko" or "de" or "fr" or "es" => ("US_Emma", k),
            _ => null,
        };
    }

    /// Where the voice goes: the virtual mic, plus my speakers when monitoring (or only them for a try).
    private List<MMDevice> Outputs(bool intoRoom)
    {
        var devices = new List<MMDevice>();
        if (intoRoom && VirtualCable.Input() is { } cable) devices.Add(cable);
        if (!intoRoom || settings.SpeakMonitor)
            devices.Add(new MMDeviceEnumerator().GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia));
        return devices;
    }

    /// Optional test hook replacing WASAPI playback in unit tests without touching real audio hardware.
    internal Func<IAsyncEnumerable<byte[]>, bool, CancellationToken, Task>? PlayStreamOverride { get; set; }

    private async Task RunWithMonitorGuard(bool intoRoom, Func<Task> play)
    {
        var monitoring = !intoRoom || settings.SpeakMonitor;
        if (!monitoring)
        {
            await play();
            return;
        }
        monitorPlaying = true;
        try
        {
            await play();
        }
        finally
        {
            // Keep loopback/mic muted briefly after WASAPI returns so hardware render buffers drain cleanly.
            Interlocked.Exchange(ref monitorTailUntilTick, Environment.TickCount64 + 450);
            monitorPlaying = false;
        }
    }

    private Task PlayChunks(IAsyncEnumerable<byte[]> chunks, bool intoRoom, CancellationToken ct = default) =>
        RunWithMonitorGuard(intoRoom, () => PlayStreamOverride != null
            ? PlayStreamOverride(chunks, intoRoom, ct)
            : PlayStream(chunks, Outputs(intoRoom), ct));

    /// Speaks `text` into the virtual mic: cloud cloned voice ("我的声音") when enabled, else Ming
    /// with an Ant Ling service (natural voices, every language it has), else a Windows voice.
    public async Task SayIntoRoom(string text, string language, bool intoRoom = true)
    {
        if (settings.VoiceClone.Enabled && ai?.CanUseVoiceClone == true)
        {
            try
            {
                await PlayChunks(ai.CloneSpeech(text, language), intoRoom);
                Log.Debug("speak: voiced by voice-clone");
                return;
            }
            catch (Exception e)
            {
                Log.Debug($"speak: voice-clone failed {e.GetType().Name}, falling back");
            }
        }
        var useWindowsVoice = settings.Voices.ContainsKey(language) && Voices.For(language, settings.Voices[language]) != null;
        if (!useWindowsVoice && ai?.HasMingVoices == true && MingVoice(language) is { } ming)
        {
            try
            {
                await PlayChunks(ai.Speech(text, ming.Voice, ming.Language), intoRoom);
                Log.Debug("speak: voiced by ming");
                return;
            }
            catch (Exception e)
            {
                Log.Debug($"speak: ming failed {e.Message}, using a Windows voice");
            }
        }
        var voice = Voices.For(language, settings.Voices.GetValueOrDefault(language));
        if (voice == null)
        {
            Problem?.Invoke(L.F("系统里没有{0}语音，这句没有播报：在「设置 › 同声传译 › 播报声音」里一键安装", Languages.ChineseName(language)));
            return;
        }
        using var synth = new SpeechSynthesizer { Voice = voice };
        using var stream = await synth.SynthesizeTextToStreamAsync(text);
        var bytes = new byte[stream.Size];
        using (var reader = new Windows.Storage.Streams.DataReader(stream.GetInputStreamAt(0)))
        {
            await reader.LoadAsync((uint)stream.Size);
            reader.ReadBytes(bytes);
        }
        await RunWithMonitorGuard(intoRoom, () => Task.WhenAll(Outputs(intoRoom).Select(d => Play(bytes, d))));
    }

    /// Streams the enrolled cloned voice directly to local speakers for Settings preview without silent fallback.
    public async Task PreviewClonedVoiceAsync(string text, string language, CancellationToken ct = default)
    {
        if (ai == null) throw new InvalidOperationException("AI client is not configured.");
        await PlayChunks(ai.CloneSpeech(text, language, requireEnabled: false, ct), intoRoom: false, ct);
    }

    /// Plays streamed 24 kHz mono PCM as it arrives (the first words start before the rest exist).
    private static async Task PlayStream(IAsyncEnumerable<byte[]> chunks, List<MMDevice> devices, CancellationToken ct = default)
    {
        var format = new WaveFormat(24000, 16, 1);
        var outs = devices.Select(d =>
        {
            var buffer = new BufferedWaveProvider(format) { BufferDuration = TimeSpan.FromSeconds(120), DiscardOnBufferOverflow = true };
            var player = new WasapiOut(d, AudioClientShareMode.Shared, true, 100);
            player.Init(buffer);
            return (buffer, player);
        }).ToList();
        var started = false;
        var any = false;
        try
        {
            await foreach (var chunk in chunks.WithCancellation(ct))
            {
                if (chunk.Length == 0) continue;
                any = true;
                foreach (var (buffer, _) in outs) buffer.AddSamples(chunk, 0, chunk.Length);
                if (!started)
                {
                    started = true;
                    foreach (var (_, player) in outs) player.Play();
                }
            }
            if (!any) throw new InvalidDataException("speech: no audio");
            // Let what is buffered play out.
            while (outs.Any(o => o.buffer.BufferedDuration > TimeSpan.Zero)) await Task.Delay(50, ct);
            await Task.Delay(150, ct);
        }
        finally
        {
            foreach (var (_, player) in outs) player.Dispose();
        }
    }

    private static Task Play(byte[] wav, MMDevice device)
    {
        var done = new TaskCompletionSource();
        var reader = new WaveFileReader(new MemoryStream(wav));
        var output = new WasapiOut(device, AudioClientShareMode.Shared, true, 100);
        output.Init(reader);
        output.PlaybackStopped += (_, _) =>
        {
            output.Dispose();
            reader.Dispose();
            done.TrySetResult();
        };
        output.Play();
        return done.Task;
    }
}
