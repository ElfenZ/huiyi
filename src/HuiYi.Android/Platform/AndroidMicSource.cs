using System.Runtime.Versioning;
using Android;
using Android.Content;
using Android.Content.PM;
using Android.Media;
using Android.OS;
using AndroidX.Core.Content;
using HuiYi.Audio;
using HuiYi.Localization;
using HuiYi.Speech;

namespace HuiYi.App.Platform;

/// Captures 16 kHz mono PCM16 microphone audio on a dedicated thread and reports system silence
/// transitions (API 29+ AudioRecordingCallback.IsClientSilenced).
public sealed class AndroidMicSource : IAudioSource
{
    private const int SampleRate = Recognizer.SampleRate;
    private const int ChunkSamples = SampleRate / 10; // 1600 samples = 100 ms
    private const int BytesPerSample = sizeof(short);

    public event Action<float[]>? Samples;
    public event Action<string>? Failed;
    public event Action<bool>? SilencedChanged;

    private readonly Context appContext;
    private readonly object stateGate = new();
    private readonly object lifecycleGate = new();

    private AudioRecord? record;
    private AudioManager? audioManager;
    private AudioManager.AudioRecordingCallback? recordingCallback;
    private Thread? captureThread;
    private volatile bool running;
    private volatile bool disposed;
    private bool lastSilenced;

    public AndroidMicSource(Context? context = null)
    {
        appContext = context?.ApplicationContext
            ?? context
            ?? global::Android.App.Application.Context;
    }

    public void Start()
    {
        lock (lifecycleGate)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            if (running) return;

            if (ContextCompat.CheckSelfPermission(appContext, Manifest.Permission.RecordAudio) != Permission.Granted)
            {
                Log.Debug("mic: RECORD_AUDIO permission not granted");
                Failed?.Invoke(L.T("无法打开麦克风：") + "RECORD_AUDIO permission not granted");
                return;
            }

            var minBuf = AudioRecord.GetMinBufferSize(
                SampleRate,
                ChannelIn.Mono,
                global::Android.Media.Encoding.Pcm16bit);
            var bufferBytes = Math.Max(minBuf * 2, ChunkSamples * BytesPerSample * 4);

            var created = TryCreateAudioRecord(AudioSource.VoiceRecognition, bufferBytes)
                ?? TryCreateAudioRecord(AudioSource.Mic, bufferBytes);

            if (created == null)
            {
                Failed?.Invoke(L.T("无法打开麦克风：") + "AudioRecord initialization failed");
                return;
            }

            try
            {
                created.StartRecording();
                if (created.RecordingState != RecordState.Recording)
                {
                    throw new InvalidOperationException($"Unexpected AudioRecord state: {created.RecordingState}");
                }
            }
            catch (Exception e)
            {
                Log.Debug($"mic: StartRecording failed ({e.GetType().Name}: {e.Message})");
                ReleaseAudioRecord(created);
                Failed?.Invoke(L.T("无法打开麦克风：") + e.Message);
                return;
            }

            var sessionId = created.AudioSessionId;
            AudioManager? am = null;
            AudioManager.AudioRecordingCallback? cb = null;
            if (OperatingSystem.IsAndroidVersionAtLeast(29))
            {
                am = appContext.GetSystemService(Context.AudioService) as AudioManager;
                if (am != null)
                {
                    cb = new RecordingCallback(this, sessionId);
                    am.RegisterAudioRecordingCallback(cb, new Handler(Looper.MainLooper!));
                }
            }

            lock (stateGate)
            {
                record = created;
                audioManager = am;
                recordingCallback = cb;
                lastSilenced = false;
                running = true;
            }

            if (OperatingSystem.IsAndroidVersionAtLeast(29) && am != null)
            {
                UpdateSilencedFromConfigs(am.ActiveRecordingConfigurations, sessionId);
            }

            var thread = new Thread(() => CaptureLoop(created))
            {
                IsBackground = true,
                Name = "huiyi-mic",
                Priority = System.Threading.ThreadPriority.AboveNormal
            };
            lock (stateGate)
            {
                captureThread = thread;
            }
            thread.Start();
        }
    }

    public void Stop() => StopCore(disposing: false);

    public void Dispose()
    {
        disposed = true;
        StopCore(disposing: true);
    }

    private void StopCore(bool disposing)
    {
        AudioRecord? rec;
        AudioManager? am;
        AudioManager.AudioRecordingCallback? cb;
        Thread? thread;
        bool wasSilenced;

        lock (lifecycleGate)
        {
            lock (stateGate)
            {
                if (!running && record == null && recordingCallback == null && captureThread == null)
                {
                    return;
                }

                running = false;
                rec = record;
                record = null;
                am = audioManager;
                audioManager = null;
                cb = recordingCallback;
                recordingCallback = null;
                thread = captureThread;
                captureThread = null;
                wasSilenced = lastSilenced;
                lastSilenced = false;
            }

            if (OperatingSystem.IsAndroidVersionAtLeast(29) && am != null && cb != null)
            {
                try { am.UnregisterAudioRecordingCallback(cb); } catch { }
                var callbackToDispose = cb;
                if (Looper.MainLooper is { } mainLooper)
                {
                    new Handler(mainLooper).Post(() =>
                    {
                        try { callbackToDispose.Dispose(); } catch { }
                    });
                }
                else
                {
                    try { callbackToDispose.Dispose(); } catch { }
                }
            }

            if (rec != null)
            {
                try { rec.Stop(); } catch { }
            }

            if (thread != null && thread != Thread.CurrentThread)
            {
                try { thread.Join(2000); } catch { }
            }

            if (rec != null)
            {
                ReleaseAudioRecord(rec);
            }
        }

        if (wasSilenced && !disposing)
        {
            SilencedChanged?.Invoke(false);
        }
    }

    private static AudioRecord? TryCreateAudioRecord(AudioSource source, int bufferBytes)
    {
        AudioRecord? candidate = null;
        try
        {
            candidate = new AudioRecord(
                source,
                SampleRate,
                ChannelIn.Mono,
                global::Android.Media.Encoding.Pcm16bit,
                bufferBytes);

            if (candidate.State == global::Android.Media.State.Initialized)
            {
                Log.Debug($"mic: initialized {source} at {SampleRate} Hz (buffer {bufferBytes} B)");
                return candidate;
            }

            Log.Debug($"mic: {source} init state={candidate.State}");
        }
        catch (Exception e)
        {
            Log.Debug($"mic: {source} init failed ({e.GetType().Name}: {e.Message})");
        }

        ReleaseAudioRecord(candidate);
        return null;
    }

    private static void ReleaseAudioRecord(AudioRecord? rec)
    {
        if (rec == null) return;
        try { rec.Release(); } catch { }
        try { rec.Dispose(); } catch { }
    }

    private void CaptureLoop(AudioRecord rec)
    {
        try
        {
            global::Android.OS.Process.SetThreadPriority(global::Android.OS.ThreadPriority.Audio);
        }
        catch
        {
            // Continue with managed AboveNormal priority if OS rejects native audio priority.
        }

        var pcm = new short[ChunkSamples];
        var offset = 0;

        while (running)
        {
            int read;
            try
            {
                read = rec.Read(pcm, offset, ChunkSamples - offset);
            }
            catch (Exception e)
            {
                if (!running) break;
                Log.Debug($"mic: read exception ({e.GetType().Name}: {e.Message})");
                Failed?.Invoke(L.T("无法打开麦克风：") + e.Message);
                break;
            }

            if (!running) break;

            if (read > 0)
            {
                offset += read;
                if (offset < ChunkSamples) continue;

                var samples = new float[ChunkSamples];
                for (var i = 0; i < ChunkSamples; i++)
                {
                    samples[i] = pcm[i] / 32768f;
                }
                offset = 0;
                Samples?.Invoke(samples);
            }
            else if (read == 0)
            {
                Thread.Sleep(5);
            }
            else
            {
                if (!running) break;
                Log.Debug($"mic: read failed ({read})");
                Failed?.Invoke(L.T("无法打开麦克风：") + $"AudioRecord error {read}");
                break;
            }
        }
    }

    [SupportedOSPlatform("android29.0")]
    private void UpdateSilencedFromConfigs(IList<AudioRecordingConfiguration>? configs, int sessionId)
    {
        if (!running || disposed || configs == null) return;

        AudioRecordingConfiguration? mine = null;
        foreach (var cfg in configs)
        {
            if (cfg != null && cfg.ClientAudioSessionId == sessionId)
            {
                mine = cfg;
                break;
            }
        }

        if (mine == null) return;

        var silenced = mine.IsClientSilenced;
        lock (stateGate)
        {
            if (!running || disposed || lastSilenced == silenced) return;
            lastSilenced = silenced;
        }

        Log.Debug($"mic: silenced={silenced}");
        SilencedChanged?.Invoke(silenced);
    }

    [SupportedOSPlatform("android29.0")]
    private sealed class RecordingCallback(AndroidMicSource owner, int sessionId)
        : AudioManager.AudioRecordingCallback
    {
        public override void OnRecordingConfigChanged(IList<AudioRecordingConfiguration>? configs)
        {
            base.OnRecordingConfigChanged(configs);
            owner.UpdateSilencedFromConfigs(configs, sessionId);
        }
    }
}
