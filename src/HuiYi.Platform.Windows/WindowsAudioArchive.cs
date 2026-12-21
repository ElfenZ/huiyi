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
        CompressToLocalArchive(sessionFolder, wavPaths, reduceEcho: false, CancellationToken.None, null);

    internal static string? CompressMeetingArchive(string sessionFolder, string?[] wavPaths, AppSettings settings,
        CancellationToken shutdown, ArchiveEchoCancellation? echo = null)
    {
        var reduceEcho = settings.ReduceArchiveEcho;
        var archive = CompressToLocalArchive(sessionFolder, wavPaths, reduceEcho, shutdown, echo);
        if (archive != null && reduceEcho) ArchiveEchoCancellation.MarkArchiveSaved(wavPaths);
        return archive;
    }

    private static string? CompressToLocalArchive(string sessionFolder, string?[] wavPaths, bool reduceEcho,
        CancellationToken shutdown, ArchiveEchoCancellation? echo)
    {
        Directory.CreateDirectory(sessionFolder);
        var tempWav = Path.Combine(sessionFolder, "audio.tmp.wav");
        try
        {
            if (!MixTracks(tempWav, wavPaths, reduceEcho, shutdown, echo)) return null;
            var m4aPath = Path.Combine(sessionFolder, "audio.m4a");
            try
            {
                EnsureMediaFoundation();
                using var reader = new WaveFileReader(tempWav);
                // 48 kbps mono AAC gives crystal-clear voice quality at ~21 MB/hour.
                MediaFoundationEncoder.EncodeToAac(reader, m4aPath, desiredBitRate: 48_000);
                if (File.Exists(m4aPath) && new FileInfo(m4aPath).Length > 128)
                    return m4aPath;
            }
            catch (Exception ex)
            {
                Log.Debug($"audio: AAC encode unavailable ({ex.GetType().Name}), keeping WAV fallback");
                try { if (File.Exists(m4aPath)) File.Delete(m4aPath); } catch { }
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

    private static bool MixTracks(string outputWav, string?[] wavPaths, bool reduceEcho, CancellationToken shutdown,
        ArchiveEchoCancellation? echo) =>
        reduceEcho
            ? (echo ?? ArchiveEchoCancellation.Bundled).Mix(wavPaths, outputWav, shutdown)
            : AudioArchive.MixWavsToMonoPcm16(wavPaths, outputWav);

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
