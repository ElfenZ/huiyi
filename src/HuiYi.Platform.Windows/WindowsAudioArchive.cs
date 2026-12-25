using System.Buffers.Binary;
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
    public static string? CompressToLocalArchive(string sessionFolder, string?[] wavPaths) =>
        CompressToLocalArchive(sessionFolder, wavPaths, reduceEcho: false, CancellationToken.None);

    internal static string? CompressToLocalArchive(string sessionFolder, string?[] wavPaths,
        bool reduceEcho, CancellationToken shutdown) =>
        CompressToLocalArchive(sessionFolder, wavPaths, reduceEcho, shutdown, ArchiveEchoCancellation.Bundled);

    /// Meeting archives read the switch and the shutdown token from the app in one place.
    internal static string? CompressMeetingArchive(string sessionFolder, string?[] wavPaths, AppSettings settings,
        CancellationToken shutdown, ArchiveEchoCancellation? echo = null) =>
        CompressToLocalArchive(sessionFolder, wavPaths, settings.ReduceArchiveEcho, shutdown,
            echo ?? ArchiveEchoCancellation.Bundled);

    internal static bool MixMeetingTracks(string outputWav, string?[] wavPaths, AppSettings settings,
        CancellationToken shutdown, ArchiveEchoCancellation? echo = null) =>
        MixTracks(outputWav, wavPaths, settings.ReduceArchiveEcho, shutdown, echo);

    private static string? CompressToLocalArchive(string sessionFolder, string?[] wavPaths,
        bool reduceEcho, CancellationToken shutdown, ArchiveEchoCancellation echo)
    {
        Directory.CreateDirectory(sessionFolder);
        var tempWav = Path.Combine(sessionFolder, "audio.tmp.wav");
        try
        {
            if (!MixTracks(tempWav, wavPaths, reduceEcho, shutdown, echo)) return null;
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

    /// Mixes the tracks for the archive: echo reduction only when requested, and it never outlives cancellation.
    internal static bool MixTracks(string outputWav, string?[] wavPaths, bool reduceEcho, CancellationToken shutdown,
        ArchiveEchoCancellation? echo = null) =>
        reduceEcho
            ? (echo ?? ArchiveEchoCancellation.Bundled).Mix(wavPaths, outputWav, shutdown)
            : AudioArchive.MixWavsToMonoPcm16(wavPaths, outputWav);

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

    /// Places local recordings on the merged wall-clock timeline and encodes the archive once.
    public sealed class MeetingMerger : IMeetingAudioMerger
    {
        private static readonly WaveFormat ArchiveFormat = new(16_000, 16, 1);
        private readonly Action<string, string> encodeAac;
        private readonly Func<WaveStream, WaveFormat, MediaFoundationResampler> resample;

        /// Uses Windows Media Foundation for encoding and for recordings that need conversion.
        public MeetingMerger() : this(EncodeAac, Resample) { }

        internal MeetingMerger(Action<string, string> encodeAac,
            Func<WaveStream, WaveFormat, MediaFoundationResampler> resample)
        {
            this.encodeAac = encodeAac;
            this.resample = resample;
        }

        /// Stages AAC when encoding succeeds; otherwise keeps the already written PCM WAV.
        public string Merge(IReadOnlyList<MeetingAudioPart> parts, double durationSeconds, string stagedBasePath)
        {
            var wav = stagedBasePath + ".wav";
            var m4a = stagedBasePath + ".m4a";
            using (var output = new WaveFileWriter(wav, ArchiveFormat))
                Stitch(parts, durationSeconds, output);

            try
            {
                encodeAac(wav, m4a);
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                Log.Debug($"merge: AAC unavailable ({ex.GetType().Name}), keeping WAV fallback");
                try { File.Delete(m4a); }
                catch (Exception delEx) when (delEx is IOException or UnauthorizedAccessException)
                { Log.Debug($"merge: m4a cleanup skipped ({delEx.GetType().Name})"); }
                return wav;
            }
            try { File.Delete(wav); }
            catch (Exception delEx) when (delEx is IOException or UnauthorizedAccessException)
            { Log.Debug($"merge: wav cleanup skipped ({delEx.GetType().Name})"); }
            return m4a;
        }

        private static void EncodeAac(string wav, string m4a)
        {
            EnsureMediaFoundation();
            using var pcm = new WaveFileReader(wav);
            MediaFoundationEncoder.EncodeToAac(pcm, m4a, desiredBitRate: 48_000);
            using var encoded = new MediaFoundationReader(m4a);
            if (encoded.TotalTime <= TimeSpan.Zero) throw new InvalidDataException("Missing merged audio");
        }

        private static MediaFoundationResampler Resample(WaveStream input, WaveFormat format)
        {
            EnsureMediaFoundation();
            return new MediaFoundationResampler(input, format);
        }

        private void Stitch(IReadOnlyList<MeetingAudioPart> parts, double seconds, WaveFileWriter output)
        {
            const int frameBytes = sizeof(short);
            var blockFrames = ArchiveFormat.SampleRate;
            var buffer = new byte[blockFrames * frameBytes];
            var silence = new byte[buffer.Length];
            var mix = new int[blockFrames];
            var offsets = parts.Select(p => ToFrames(p.WallOffsetSeconds)).ToArray();
            var finalFrame = Math.Max(ToFrames(seconds), offsets[^1]);
            // Part starts are chronological; open listeners only when their first frame is due.
            var playing = new List<Track>();
            var next = 0;
            try
            {
                // Capture can finish shortly after EndedAt. Keep those samples without moving the meeting end.
                for (long position = 0; position < finalFrame || next < parts.Count || playing.Count > 0;)
                {
                    while (next < parts.Count && offsets[next] == position)
                        playing.Add(OpenTrack(parts[next++].Path));
                    var boundary = next < parts.Count ? offsets[next] : long.MaxValue;
                    if (position < finalFrame) boundary = Math.Min(boundary, finalFrame);
                    var frames = (int)Math.Min(blockFrames, boundary - position);
                    var bytes = frames * frameBytes;
                    var framesToWrite = (int)Math.Clamp(finalFrame - position, 0, frames);
                    if (playing.Count == 0) output.Write(silence, 0, framesToWrite * frameBytes);
                    else
                    {
                        Array.Clear(mix, 0, frames);
                        for (var i = playing.Count - 1; i >= 0; i--)
                        {
                            var track = playing[i];
                            var read = track.Read(buffer, bytes);
                            framesToWrite = Math.Max(framesToWrite, read / frameBytes);
                            for (var j = 0; j < read / frameBytes; j++)
                                mix[j] += BinaryPrimitives.ReadInt16LittleEndian(buffer.AsSpan(j * frameBytes));
                            if (read == bytes) continue;
                            track.Dispose();
                            playing.RemoveAt(i);
                        }
                        for (var i = 0; i < framesToWrite; i++)
                        {
                            var sample = (short)Math.Clamp(mix[i], short.MinValue, short.MaxValue);
                            BinaryPrimitives.WriteInt16LittleEndian(buffer.AsSpan(i * frameBytes), sample);
                        }
                        output.Write(buffer, 0, framesToWrite * frameBytes);
                    }
                    position += frames;
                }
            }
            finally
            {
                foreach (var track in playing) track.Dispose();
            }
        }

        private static long ToFrames(double seconds) => (long)Math.Round(seconds * ArchiveFormat.SampleRate);

        private Track OpenTrack(string path)
        {
            var input = OpenRecording(path);
            try
            {
                var format = input.WaveFormat;
                if (format is WaveFormatExtensible extensible) format = extensible.ToStandardWaveFormat();
                // The recorder and WAV fallback already use PCM16; do not start Media Foundation for those inputs.
                return new Track(input, format.Equals(ArchiveFormat) ? null : resample(input, ArchiveFormat));
            }
            catch
            {
                input.Dispose();
                throw;
            }
        }

        private sealed class Track(WaveStream input, MediaFoundationResampler? converted) : IDisposable
        {
            private bool heard;

            public int Read(byte[] buffer, int count)
            {
                IWaveProvider source = converted is null ? input : converted;
                var total = 0;
                while (total < count)
                {
                    var read = source.Read(buffer, total, count - total);
                    if (read == 0) break;
                    if (read % ArchiveFormat.BlockAlign != 0) throw new InvalidDataException("Incomplete PCM frame");
                    total += read;
                }
                if (!heard && total == 0) throw new InvalidDataException("Missing audio track");
                heard = true;
                return total;
            }

            public void Dispose()
            {
                converted?.Dispose();
                input.Dispose();
            }
        }

        private static WaveStream OpenRecording(string path)
        {
            if (Path.GetExtension(path).Equals(".wav", StringComparison.OrdinalIgnoreCase))
                return new WaveFileReader(path);
            EnsureMediaFoundation();
            return new MediaFoundationReader(path);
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
    private FileStream? playbackLease;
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
            // Keep the name stable while the recording is loaded, regardless of decoder sharing flags.
            playbackLease = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read);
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
        if (!Load(path) || seconds >= DurationSeconds) return;
        Seek(seconds);
        StartPlayback();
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
        StartPlayback();
    }

    private void StartPlayback()
    {
        output?.Play();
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
        playbackLease?.Dispose();
        playbackLease = null;
        output = null;
        reader = null;
    }

    public void Dispose() => Unload();
}
