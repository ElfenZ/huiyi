using HuiYi.Audio;

namespace HuiYi.Speech;

public static class MediaImport
{
    internal static Session CreateSession(string title) => new()
    {
        Title = title, Renamed = false, StartedAt = DateTime.UtcNow, HasAudio = false,
    };

    /// Recognizes speech from a platform-provided finite 16 kHz mono audio source.
    /// When `saveAudioWavPath` is provided, side-taps the decoded 16 kHz mono PCM16 audio into that
    /// WAV file and keeps it only on successful recognition (incomplete files are deleted on error,
    /// cancellation, or empty recognition). The copy is optional: a fault opening, writing or
    /// closing it drops the copy and reports through `audioCopyFailed`, and never fails the
    /// transcription itself.
    public static async Task<Session> Recognize(string title, double duration, IFiniteAudioSource source,
        ISpeechRecognizer recognizer, ModelStore models, bool distinguishVoices, IProgress<double>? progress, CancellationToken token,
        string? saveAudioWavPath = null, Func<SpeechVocabulary>? vocabulary = null, Action? audioCopyFailed = null,
        bool allowUnknownDuration = false)
    {
        ArgumentNullException.ThrowIfNull(source);
        token.ThrowIfCancellationRequested();
        if (duration <= 0 && !allowUnknownDuration) throw new MediaImportException(MediaFailure.NoAudioTrack);
        using var prints = distinguishVoices ? new Voiceprints(models) : null;
        var tagger = new SpeakerTagger(() => prints);
        var result = CreateSession(title);
        // Container metadata duration (e.g., Android MediaExtractor KeyDuration on VBR MP3/AAC/AMR)
        // can severely under-report the real audio length. Treat `duration` as a progress estimate only;
        // never drop recognized speech past it, and finalize EndedAt from the actual decoded audio length.
        var estimatedDuration = Math.Max(0, duration);
        result.EndedAt = result.StartedAt.AddSeconds(estimatedDuration);
        // The offline worker finishes before we close the WAV writer, including on failure or cancellation.
        using var audioTap = AudioTap.TryCreate(saveAudioWavPath);
        using var engine = new ListenEngine(recognizer, models) { IsMediaImport = true };
        string? failure = null;
        void OnFailed(string message) { failure = message; source.Stop(); engine.CancelInput(); }
        void OnAudio(int _, float[] samples)
        {
            audioTap?.Write(samples);
            if (estimatedDuration > 0)
                progress?.Report(Math.Min(0.99, engine.FedSeconds / estimatedDuration));
        }
        engine.Failed += OnFailed;
        source.Finished += engine.CompleteInput;
        engine.Audio += OnAudio;
        tagger.Merged += (from, into) =>
        {
            foreach (var line in result.Lines.Where(l => l.Voice == from)) line.Voice = into;
        };
        if (prints != null)
            engine.Turns = (samples, heard) => new TurnFinder(prints.Embed, tagger.Nearest).Points(samples, heard.SentenceEnds());
        engine.Final += segment =>
        {
            token.ThrowIfCancellationRequested();
            result.Lines.Add(new TranscriptLine
            {
                Id = Guid.NewGuid().ToString("N"),
                T = Math.Max(0, segment.Start),
                End = Math.Max(segment.Start, segment.End),
                Src = segment.Text, SrcLang = segment.Lang, Fixes = segment.Fixes?.ToList(),
                Voice = segment.Samples != null && SpeakerLabels.Substantive(segment.Text) ? tagger.Voice(segment.Samples) : null
            });
        };
        try
        {
            // The engine reports a source that fails while starting by throwing; a file import keeps
            // reporting it as one failure message, so the partial copy is discarded the same way.
            var started = true;
            try { engine.Start(source, vocabulary); }
            catch (IOException e) { failure ??= e.Message; started = false; }
            if (started)
            {
                using var registration = token.Register(() => { source.Stop(); engine.CancelInput(); });
                await engine.Completion.ConfigureAwait(false);
            }
        }
        finally
        {
            source.Finished -= engine.CompleteInput;
            engine.Failed -= OnFailed;
            engine.Audio -= OnAudio;
            engine.Stop();
            await engine.StopCompletion.ConfigureAwait(false);
        }
        token.ThrowIfCancellationRequested();
        if (engine.ImportFailure is { } importFailure) throw importFailure;
        if (failure != null) throw new InvalidOperationException(failure);
        if (result.Lines.Count == 0) throw new MediaImportException(MediaFailure.NoSpeech);
        // File sources append ~2 s of trailing silence for VAD flush; prefer actual decoded length over header estimate.
        var lastSegmentEnd = result.Lines.Max(l => l.End ?? l.T);
        var actualDuration = ResolveImportedDuration(estimatedDuration, engine.FedSeconds, lastSegmentEnd);
        result.EndedAt = result.StartedAt.AddSeconds(actualDuration);
        // Flush and close the RIFF header before returning so callers can immediately archive or read the WAV.
        // A copy that could not be opened, written or closed is reported once and leaves no file:
        // the transcript is complete either way, so the meeting is still made without replay.
        audioTap?.Complete();
        if (token.IsCancellationRequested)
        {
            audioTap?.Discard();
            token.ThrowIfCancellationRequested();
        }
        if (audioTap?.Failed == true) audioCopyFailed?.Invoke();
        progress?.Report(1);
        return result;
    }

    public static async Task<ArchiveTranscription> PrepareArchive(string title, double duration, IFiniteAudioSource source,
        ISpeechRecognizer recognizer, ModelStore models, int maxConcurrency, IProgress<double>? progress, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (duration <= 0) throw new MediaImportException(MediaFailure.NoAudioTrack);
        var archive = new ArchiveTranscription(title, maxConcurrency);
        try
        {
            using var engine = new ListenEngine(recognizer, models) { CollectArchiveSegment = archive.AddSegment };
            string? failure = null;
            void Stop() { engine.CancelInput(); source.Stop(); }
            void OnFailed(string message) { failure = message; Stop(); }
            engine.Failed += OnFailed;
            source.Finished += engine.CompleteInput;
            engine.Audio += (_, _) => progress?.Report(Math.Min(0.99, engine.FedSeconds / duration));
            try
            {
                engine.Start(source);
                using var registration = token.Register(Stop);
                await engine.Completion.ConfigureAwait(false);
            }
            finally { source.Finished -= engine.CompleteInput; }
            token.ThrowIfCancellationRequested();
            if (failure != null) throw new InvalidOperationException(failure);
            archive.FinishSegmentation(duration, engine.FedSeconds);
            progress?.Report(1);
            return archive;
        }
        catch
        {
            archive.Dispose();
            throw;
        }
    }

    /// Computes final imported meeting duration from actual decoded audio and speech timestamps
    /// rather than trusting container header metadata (which can under-report VBR MP3/AAC/AMR files).
    internal static double ResolveImportedDuration(double estimatedDuration, double fedSeconds, double lastSegmentEnd)
    {
        var decodedSeconds = fedSeconds > 2.2 ? fedSeconds - 2.0 : fedSeconds;
        var baseDuration = decodedSeconds > 0 ? decodedSeconds : Math.Max(0, estimatedDuration);
        return Math.Max(Math.Max(0, lastSegmentEnd), baseDuration);
    }

    /// Detects partially-cached streaming videos (such as WeChat sparse MP4 caches where only the
    /// initial ~1 min was buffered and the remaining tail decodes as pure digital silence).
    public static bool LooksPartiallyCached(double totalSeconds, double activeSeconds, double lastActiveSeconds) =>
        totalSeconds >= 90.0
        && activeSeconds > 0.5
        && totalSeconds - lastActiveSeconds >= 60.0
        && activeSeconds / totalSeconds < 0.60;

    /// Side-taps 16 kHz mono samples into a PCM16 WAV file during media import.
    /// Keeps the finalized file only after `Complete()`; otherwise closes the handle and deletes it.
    /// The copy is optional, so a fault opening, writing or closing it marks `Failed` and leaves no
    /// file instead of interrupting the import; input, recognition and cancellation still throw.
    internal sealed class AudioTap : IDisposable
    {
        private readonly object gate = new();
        private readonly string path;
        private IAudioCopyWriter? writer;
        private bool completed;
        private bool disposed;
        private bool failed;

        private AudioTap(string path, int sampleRate)
        {
            this.path = path;
            try
            {
                var dir = Path.GetDirectoryName(path);
                if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
                writer = new WavSink(path, sampleRate);
            }
            catch (Exception e) when (IsCopyFault(e))
            {
                Log.Debug($"import: audio copy unavailable ({e.GetType().Name})");
                writer = null;
                failed = true;
                TryDelete(path);
            }
        }

        private AudioTap(string path, IAudioCopyWriter writer)
        {
            this.path = path;
            this.writer = writer;
        }

        /// True once the optional copy could not be opened, written, closed or validated.
        public bool Failed { get { lock (gate) return failed; } }

        public static AudioTap? TryCreate(string? saveAudioWavPath, int sampleRate = Recognizer.SampleRate) =>
            string.IsNullOrWhiteSpace(saveAudioWavPath) ? null : new AudioTap(saveAudioWavPath, sampleRate);

        /// A tap whose writer is supplied by a test, to drive a write or close fault without a real disk.
        internal static AudioTap ForTest(string path, IAudioCopyWriter writer) => new(path, writer);

        public void Write(float[] samples)
        {
            if (samples == null || samples.Length == 0) return;
            lock (gate)
            {
                if (disposed || completed || writer == null) return;
                try
                {
                    writer.Write(samples);
                }
                catch (Exception e) when (IsCopyFault(e))
                {
                    // Disk full or the handle went away: stop the copy, keep the transcript.
                    Log.Debug($"import: audio copy write failed ({e.GetType().Name})");
                    failed = true;
                    Drop();
                }
            }
        }

        public void Complete()
        {
            lock (gate)
            {
                if (disposed) return;
                disposed = true;
                if (writer == null) { TryDelete(path); return; }
                try
                {
                    writer.Dispose();
                    writer = null;
                    // A header-only file holds no audio: treat it as a failed copy.
                    if (new FileInfo(path) is { Exists: false } or { Length: <= 44 }) failed = true;
                    if (!failed) completed = true;
                }
                catch (Exception e) when (IsCopyFault(e))
                {
                    Log.Debug($"import: audio copy close failed ({e.GetType().Name})");
                    failed = true;
                    writer = null;
                }
                if (failed) TryDelete(path);
            }
        }

        /// Removes a copy when cancellation overlaps finalizing its WAV header.
        public void Discard()
        {
            lock (gate) TryDelete(path);
        }

        public void Dispose()
        {
            var shouldDelete = false;
            lock (gate)
            {
                if (disposed) return;
                disposed = true;
                shouldDelete = !completed;
                Drop();
            }
            if (shouldDelete) TryDelete(path);
        }

        // Closes the writer without letting a copy fault escape; callers only reach this for the copy.
        private void Drop()
        {
            try { writer?.Dispose(); }
            catch (Exception e) when (IsCopyFault(e)) { }
            writer = null;
        }

        /// Only the optional copy's own faults are isolated; bad arguments or cancellation are not.
        private static bool IsCopyFault(Exception e) =>
            e is IOException or UnauthorizedAccessException or NotSupportedException or System.Security.SecurityException;

        private static void TryDelete(string filePath)
        {
            try
            {
                if (File.Exists(filePath)) File.Delete(filePath);
            }
            catch { }
        }

        /// The one file on disk: a PCM16 WAV whose header `Dispose` rewrites.
        private sealed class WavSink(string path, int sampleRate) : IAudioCopyWriter
        {
            private readonly Pcm16WavWriter writer = new(path, sampleRate);
            public void Write(ReadOnlySpan<float> samples) => writer.Write(samples);
            public void Dispose() => writer.Dispose();
        }
    }

    /// What an audio copy writes into; the WAV file in the app, a failing stand-in in tests.
    internal interface IAudioCopyWriter : IDisposable
    {
        void Write(ReadOnlySpan<float> samples);
    }
}
