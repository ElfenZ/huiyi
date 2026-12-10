using NAudio.MediaFoundation;
using NAudio.Wave;

namespace HuiYi;

/// Windows compressed local audio archiver (AAC .m4a ~48 kbps, ~21 MB/hour via Windows Media Foundation)
/// and lightweight seekable playback engine for click-to-replay transcript verification.
public static class WindowsAudioArchive
{
    private static bool mfInitialized;
    private static readonly object MfGate = new();

    /// Mixes channel WAVs and compresses them into `<sessionFolder>/audio.m4a` (falls back to `audio.wav` if AAC unavailable).
    public static string? CompressToLocalArchive(string sessionFolder, string?[] wavPaths)
    {
        Directory.CreateDirectory(sessionFolder);
        var tempWav = Path.Combine(sessionFolder, "audio.tmp.wav");
        try
        {
            if (!AudioArchive.MixWavsToMonoPcm16(wavPaths, tempWav)) return null;
            var m4aPath = Path.Combine(sessionFolder, AudioArchive.DefaultM4aName);
            var stagedM4a = Path.Combine(sessionFolder, "audio.tmp.m4a");
            try
            {
                EnsureMediaFoundation();
                using var reader = new WaveFileReader(tempWav);
                // 48 kbps mono AAC gives crystal-clear voice quality at ~21 MB/hour.
                EncodeAac(reader, stagedM4a);
                if (File.Exists(stagedM4a) && new FileInfo(stagedM4a).Length > 128)
                {
                    File.Move(stagedM4a, m4aPath, overwrite: true);
                    return m4aPath;
                }
            }
            catch (Exception ex)
            {
                Log.Debug($"audio: AAC encode unavailable ({ex.GetType().Name}), keeping WAV fallback");
            }
            finally
            {
                try { File.Delete(stagedM4a); } catch (IOException) { } catch (UnauthorizedAccessException) { }
            }

            var wavOut = Path.Combine(sessionFolder, "audio.wav");
            File.Move(tempWav, wavOut, overwrite: true);
            return wavOut;
        }
        finally
        {
            try { if (File.Exists(tempWav)) File.Delete(tempWav); } catch { }
        }
    }

    /// Encodes one existing recording without copying its PCM data or retaining a WAV fallback.
    public static TimeSpan ImportToM4a(string input, string output, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        EnsureMediaFoundation();
        using var reader = OpenRecording(input);
        if (reader.TotalTime <= TimeSpan.Zero) throw new InvalidDataException("Missing audio track");
        var drive = new DriveInfo(Path.GetPathRoot(Path.GetFullPath(output))!);
        var bytesNeeded = reader.TotalTime.TotalSeconds * AacBitRate / 8 * 1.1 + 1_048_576;
        if (drive.AvailableFreeSpace < bytesNeeded) throw new InsufficientAudioSpaceException();
        // Some sample rates expose only 32 kbps for mono, even when the caller requests 48 kbps.
        int sampleRate = MediaFoundationEncoder.GetOutputMediaTypes(AudioSubtypes.MFAudioFormat_AAC)
            .Where(t => t.ChannelCount == 1 && t.AverageBytesPerSecond * 8 == AacBitRate)
            .Select(t => t.SampleRate).OrderBy(rate => Math.Abs(rate - 16_000)).FirstOrDefault();
        if (sampleRate == 0) throw new NotSupportedException("48 kbps mono AAC is unavailable");
        using var mono = new MediaFoundationResampler(reader, new WaveFormat(sampleRate, 16, 1));
        EncodeAac(new CancellableWaveProvider(mono, token), output);
        token.ThrowIfCancellationRequested();
        using var encoded = new MediaFoundationReader(output);
        return encoded.TotalTime;
    }

    private static WaveStream OpenRecording(string path) => Path.GetExtension(path).Equals(".wav", StringComparison.OrdinalIgnoreCase)
        ? new WaveFileReader(path) : new MediaFoundationReader(path);

    /// Stitch decoded PCM one source at a time; encode once with the existing AAC archive path.
    public sealed class MeetingMerger : IMeetingAudioMerger
    {
        public const int MaximumFullGapSeconds = 600, ShortGapSeconds = 2;

        public MergedAudioTimeline Merge(IReadOnlyList<MeetingAudioPart> parts, string stagedM4aPath)
        {
            EnsureMediaFoundation();
            const int rate = 16_000;
            var format = new WaveFormat(rate, 16, 1);
            var pcm = Path.ChangeExtension(stagedM4aPath, ".pcm.wav");
            var offsets = new List<double>(parts.Count);
            var samples = new byte[rate * format.BlockAlign];
            var silence = new byte[samples.Length];
            long positionFrames = 0, skippedFrames = 0;
            try
            {
                using (var writer = new WaveFileWriter(pcm, format))
                {
                    foreach (var part in parts)
                    {
                        var gap = Math.Max(0L, (long)Math.Round(part.WallOffsetSeconds * rate) - skippedFrames - positionFrames);
                        if (gap > MaximumFullGapSeconds * rate)
                        {
                            skippedFrames += gap - ShortGapSeconds * rate;
                            gap = ShortGapSeconds * rate;
                        }
                        positionFrames += gap;
                        while (gap > 0)
                        {
                            var frames = (int)Math.Min(gap, rate);
                            writer.Write(silence, 0, frames * format.BlockAlign);
                            gap -= frames;
                        }
                        offsets.Add(positionFrames / (double)rate);
                        using var input = OpenRecording(part.Path);
                        using var converted = new MediaFoundationResampler(input, format);
                        long segmentFrames = 0;
                        int read;
                        while ((read = converted.Read(samples, 0, samples.Length)) > 0)
                        {
                            if (read % format.BlockAlign != 0) throw new InvalidDataException("Incomplete PCM frame");
                            writer.Write(samples, 0, read);
                            segmentFrames += read / format.BlockAlign;
                        }
                        if (segmentFrames == 0) throw new InvalidDataException("Missing audio track");
                        positionFrames += segmentFrames;
                    }
                }
                ImportToM4a(pcm, stagedM4aPath, CancellationToken.None);
                return new(offsets, positionFrames / (double)rate);
            }
            finally
            {
                if (File.Exists(pcm)) File.Delete(pcm);
            }
        }
    }

    public sealed class VoiceClipReader : VoiceHistoryLearning.IAudio
    {
        private readonly WaveStream source;

        public VoiceClipReader(string path)
        {
            EnsureMediaFoundation();
            source = OpenRecording(path);
        }

        public float[] Read(double start, double seconds, CancellationToken token)
        {
            const int rate = 16000;
            if (start >= source.TotalTime.TotalSeconds) return [];
            var length = (int)Math.Ceiling(Math.Min(seconds, source.TotalTime.TotalSeconds - start) * rate);
            source.CurrentTime = TimeSpan.FromSeconds(start);
            using var pcm = new MediaFoundationResampler(source, new WaveFormat(rate, 16, 1));
            var samples = new float[length];
            var buffer = new byte[4096];
            var offset = 0;
            while (offset < length)
            {
                token.ThrowIfCancellationRequested();
                var count = pcm.Read(buffer, 0, Math.Min(buffer.Length, (length - offset) * 2));
                if (count < 2) break;
                for (int i = 0; i + 1 < count; i += 2) samples[offset++] = BitConverter.ToInt16(buffer, i) / 32768f;
            }
            return offset == length ? samples : samples[..offset];
        }

        public void Dispose() => source.Dispose();
    }

    private const int AacBitRate = 48_000;

    private static void EncodeAac(IWaveProvider pcm, string path) =>
        MediaFoundationEncoder.EncodeToAac(pcm, path, desiredBitRate: AacBitRate);

    private sealed class CancellableWaveProvider(IWaveProvider source, CancellationToken token) : IWaveProvider
    {
        public WaveFormat WaveFormat => source.WaveFormat;

        public int Read(byte[] buffer, int offset, int count)
        {
            token.ThrowIfCancellationRequested();
            return source.Read(buffer, offset, count);
        }
    }

    private sealed class InsufficientAudioSpaceException : IOException;

    private static void EnsureMediaFoundation()
    {
        lock (MfGate)
        {
            if (mfInitialized) return;
            MediaFoundationApi.Startup();
            mfInitialized = true;
        }
    }
}

/// Lightweight seekable local audio player backed by NAudio (supports .m4a and .wav).
public sealed class LocalAudioPlayer : IDisposable
{
    private WaveOutEvent? output;
    private AudioFileReader? reader;
    private string? loadedPath;

    public event Action? StateChanged;

    public string? LoadedPath => loadedPath;
    public bool IsLoaded => reader != null;
    public bool IsPlaying => output?.PlaybackState == PlaybackState.Playing;
    public double PositionSeconds => reader?.CurrentTime.TotalSeconds ?? 0;
    public double DurationSeconds => reader?.TotalTime.TotalSeconds ?? 0;

    public bool Load(string path)
    {
        if (string.Equals(loadedPath, path, StringComparison.OrdinalIgnoreCase) && reader != null)
            return true;
        Unload();
        if (!File.Exists(path)) return false;
        try
        {
            reader = new AudioFileReader(path);
            output = new WaveOutEvent();
            output.PlaybackStopped += (_, _) => StateChanged?.Invoke();
            output.Init(reader);
            loadedPath = path;
            StateChanged?.Invoke();
            return true;
        }
        catch (Exception ex)
        {
            Log.Debug($"audio: load failed ({ex.GetType().Name})");
            Unload();
            return false;
        }
    }

    public void PlayFrom(string path, double seconds)
    {
        if (!Load(path)) return;
        Seek(seconds);
        Play();
    }

    public void Seek(double seconds)
    {
        if (reader == null) return;
        var clamped = Math.Clamp(seconds, 0, Math.Max(0, reader.TotalTime.TotalSeconds - 0.05));
        reader.CurrentTime = TimeSpan.FromSeconds(clamped);
    }

    public void Play()
    {
        if (output == null || reader == null) return;
        if (reader.CurrentTime >= reader.TotalTime - TimeSpan.FromMilliseconds(150))
            reader.CurrentTime = TimeSpan.Zero;
        output.Play();
        StateChanged?.Invoke();
    }

    public void Pause()
    {
        output?.Pause();
        StateChanged?.Invoke();
    }

    public void Toggle()
    {
        if (IsPlaying) Pause();
        else Play();
    }

    public void Unload()
    {
        loadedPath = null;
        try { output?.Stop(); } catch { }
        try { output?.Dispose(); } catch { }
        try { reader?.Dispose(); } catch { }
        output = null;
        reader = null;
    }

    public void Dispose() => Unload();
}
