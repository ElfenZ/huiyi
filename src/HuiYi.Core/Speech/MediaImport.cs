using HuiYi.Audio;
using HuiYi.Localization;

namespace HuiYi.Speech;

public static class MediaImport
{
    /// Recognizes speech from a platform-provided finite 16 kHz mono audio source.
    /// When `saveAudioWavPath` is provided, side-taps the decoded 16 kHz mono PCM16 audio into that
    /// WAV file and keeps it only on successful recognition (incomplete files are deleted on error,
    /// cancellation, or empty recognition).
    public static async Task<Session> Recognize(string title, double duration, IFiniteAudioSource source,
        ISpeechRecognizer recognizer, ModelStore models, bool distinguishVoices, IProgress<double>? progress, CancellationToken token,
        string? saveAudioWavPath = null)
    {
        ArgumentNullException.ThrowIfNull(source);
        token.ThrowIfCancellationRequested();
        if (duration <= 0) throw new InvalidOperationException(L.T("文件没有可识别的音轨"));
        using var prints = distinguishVoices ? new Voiceprints(models) : null;
        var tagger = new SpeakerTagger(() => prints);
        var result = new Session
        {
            Title = title, Renamed = true,
            StartedAt = DateTime.UtcNow, HasAudio = false
        };
        result.EndedAt = result.StartedAt.AddSeconds(duration);
        // Declare audioTap before engine so LIFO disposal stops the engine worker thread before
        // closing/deleting the WAV writer on failure or cancellation.
        using var audioTap = AudioTap.TryCreate(saveAudioWavPath);
        using var engine = new ListenEngine(recognizer, models);
        string? failure = null;
        void OnFailed(string message) { failure = message; source.Stop(); engine.CancelInput(); }
        void OnAudio(int _, float[] samples)
        {
            audioTap?.Write(samples);
            progress?.Report(Math.Min(0.99, engine.FedSeconds / duration));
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
            if (segment.Start >= duration) return;
            result.Lines.Add(new TranscriptLine
            {
                Id = Guid.NewGuid().ToString("N"), T = Math.Min(duration, segment.Start),
                End = Math.Min(duration, segment.End), Src = segment.Text, SrcLang = segment.Lang, Fixes = segment.Fixes?.ToList(),
                Voice = segment.Samples != null && SpeakerLabels.Substantive(segment.Text) ? tagger.Voice(segment.Samples) : null
            });
        };
        try
        {
            engine.Start(source);
            using var registration = token.Register(() => { source.Stop(); engine.CancelInput(); });
            await engine.Completion.ConfigureAwait(false);
        }
        finally
        {
            source.Finished -= engine.CompleteInput;
            engine.Failed -= OnFailed;
            engine.Audio -= OnAudio;
        }
        token.ThrowIfCancellationRequested();
        if (failure != null) throw new InvalidOperationException(failure);
        if (result.Lines.Count == 0) throw new InvalidOperationException(L.T("文件中未识别到语音"));
        // Flush and close the RIFF header before returning so callers can immediately archive or read the WAV.
        audioTap?.Complete();
        progress?.Report(1);
        return result;
    }

    /// Side-taps 16 kHz mono samples into a PCM16 WAV file during media import.
    /// Keeps the finalized file only after `Complete()`; otherwise closes the handle and deletes it.
    internal sealed class AudioTap : IDisposable
    {
        private readonly object gate = new();
        private readonly string path;
        private readonly Pcm16WavWriter writer;
        private bool completed;
        private bool disposed;

        private AudioTap(string path, int sampleRate)
        {
            this.path = path;
            var dir = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            try
            {
                writer = new Pcm16WavWriter(path, sampleRate);
            }
            catch
            {
                TryDelete(path);
                throw;
            }
        }

        public static AudioTap? TryCreate(string? saveAudioWavPath, int sampleRate = Recognizer.SampleRate) =>
            string.IsNullOrWhiteSpace(saveAudioWavPath) ? null : new AudioTap(saveAudioWavPath, sampleRate);

        public void Write(float[] samples)
        {
            if (samples == null || samples.Length == 0) return;
            lock (gate)
            {
                if (disposed || completed) return;
                writer.Write(samples);
            }
        }

        public void Complete()
        {
            lock (gate)
            {
                if (disposed) return;
                disposed = true;
                try
                {
                    writer.Dispose();
                    completed = true;
                }
                catch
                {
                    TryDelete(path);
                    throw;
                }
            }
        }

        public void Dispose()
        {
            var shouldDelete = false;
            lock (gate)
            {
                if (disposed) return;
                disposed = true;
                shouldDelete = !completed;
                try { writer.Dispose(); }
                catch { }
            }
            if (shouldDelete) TryDelete(path);
        }

        private static void TryDelete(string filePath)
        {
            try
            {
                if (File.Exists(filePath)) File.Delete(filePath);
            }
            catch { }
        }
    }
}
