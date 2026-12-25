using HuiYi.Localization;
using System.Collections.Concurrent;
using System.Diagnostics;
using HuiYi.Audio;
using SherpaOnnx;

namespace HuiYi.Speech;

/// A finished stretch of speech. `Start`/`End`: seconds of audio since listening began. `Cut`: the
/// line was ended because it ran long, not at a pause, so the next one may carry it on.
/// `Samples`: the stretch's audio (16 kHz mono), for telling whose voice it is. `NewSpeaker`: it was
/// cut off the stretch before it because the voice changed there, so it never joins that line.
/// `Channel`: where it was heard (0: what the PC plays, 1: the microphone).
/// `Fixes`: what the user's glossary corrected in it (shown underlined in the transcript).
public sealed record HeardSegment(string Text, string Lang, double Start, double End, bool Cut, float[]? Samples = null,
    bool NewSpeaker = false, int Channel = 0, IReadOnlyList<LineFix>? Fixes = null)
{
    internal bool StartsAfterPause { get; init; }
    internal int? InputEpoch { get; init; }
    internal bool KeepSeparate { get; init; }
    internal object? ListeningRun { get; init; }
}

/// Audio → Silero VAD → SenseVoice. A sentence ends at a pause (or after 12 s of unbroken speech);
/// while someone is talking, the speech so far is decoded again every ~0.6 s for the live (partial)
/// line. With `BothEnds`, what the PC plays and the microphone are heard as two channels, each
/// with its own VAD on its own thread, sharing the recognizer: two people talking at once (the far
/// side in the video, me in the room) are two lines, never one garbled one. Events fire on the
/// channels' threads.
public sealed partial class ListenEngine : IDisposable
{
    public event Action<string, string>? Partial;   // text, lang ("" clears)
    internal event Action<string, string, int, int?, string?>? PartialWithEpoch;
    public event Action<HeardSegment>? Final;
    internal Action<long, float[]>? CollectArchiveSegment { get; init; }
    internal bool IsMediaImport { get; init; }
    internal MediaImportException? ImportFailure { get; private set; }

    private Recognized Decode(float[] samples, CancellationToken token, SpeechVocabulary? vocabulary) =>
        IsMediaImport && recognizer is QwenAlignerRecognizer aligner
            ? aligner.RecognizeImport(samples, token, vocabulary)
            : recognizer.Recognize(samples, token, vocabulary);
    public event Action<string>? Failed;
    /// Every chunk dequeued by recognition, 16 kHz mono, per channel, on that channel's thread.
    /// A full live recognition queue can make this stream shorter than the capture stream.
    public event Action<int, float[]>? Audio;

    private volatile bool isRunning;
    public bool IsRunning => isRunning;
    public bool IsPaused => (Volatile.Read(ref inputPhase) & 1) != 0;
    /// Where another person starts talking inside a stretch of speech (sample offsets; empty: one
    /// voice, or speakers aren't told apart). Each part becomes its own line: in a quick exchange
    /// with no pause the VAD hands over both people at once.
    /// Gets the stretch and its recognition (with sentence ends).
    public Func<float[], Recognized, IReadOnlyList<int>>? Turns { get; set; }
    /// Seconds of audio processed since Start (the first channel's clock).
    public double FedSeconds => channels.Count == 0 ? 0 : Interlocked.Read(ref channels[0].Fed) / (double)Recognizer.SampleRate;

    private const float MaxSpeech = 12f;
    private static readonly TimeSpan DefaultPartialEvery = TimeSpan.FromMilliseconds(600);
    private const int HistorySeconds = 40;
    /// The live line decodes only the last few seconds: a long stretch (a reverberant room has no
    /// pauses) would cost more on every refresh, and the finished line is decoded whole anyway.
    private const int PartialSeconds = 6;

    private readonly ISpeechRecognizer recognizer;
    /// Decoder used for the overlapping playback check, even when no free model is available.
    internal ISpeechRecognizer EchoRecognizer { get; }

    /// Keep the legacy remote turn splitting without scheduling extra decodes for new cloud adapters.
    internal bool CanSplitTurns => CanRedecodeWithTimestamps || recognizer is RemoteAsrRecognizer;
    /// One decode already holds every piece timed: the clip is laid out as several lines from that
    /// answer, with no second request and no live draft.
    internal bool SplitsTimedLines => recognizer.Capabilities.HasFlag(SpeechCapabilities.TimedSegments);
    /// Whether the local speaker splitter is asked where someone else starts talking. A timed-segment
    /// decoder needs it even though it can never re-decode: the change only moves a line start inside
    /// the one answer it already has. The legacy paths still wait for `CanSplitTurns`, because there a
    /// part means another request — `CanSplitTurns` must not be widened to cover both.
    internal bool FindsTurns => CanSplitTurns || SplitsTimedLines;
    private readonly ModelStore models;
    internal TimeSpan PartialEvery { get; }
    private bool CanRedecodeWithTimestamps => recognizer.Capabilities.HasFlag(
        SpeechCapabilities.RepeatedDecoding | SpeechCapabilities.WordTimestamps);
    private readonly float vadThreshold;
    private readonly float maxSpeech;
    /// A file pass (import or re-transcription) of a decoder that takes long windows
    /// (SpeechCapabilities.LongWindows) hands it up to LongWindowSeconds of speech at once, split
    /// only at a real pause. Live meetings keep the short utterance window so subtitles keep flowing.
    private bool LongFilePass => (IsMediaImport || CollectArchiveSegment != null)
        && recognizer.Capabilities.HasFlag(SpeechCapabilities.LongWindows);
    /// The longest clip given to a long-window decoder. The self-hosted aligner service refuses
    /// clips over 60 seconds; Silero is capped a little lower so its own cut comes first.
    internal const float LongWindowSeconds = 57f;
    /// Silero's own hardest stretch in a long file window (it overshoots by up to about a second).
    private const float LongVadSeconds = 55f;
    /// The pause that separates two long windows of a file pass.
    internal const float LongPauseSeconds = 2f;
    /// Extra ring samples kept beyond a window so a forced cut can read its whole audio back.
    private const int HistorySlackSeconds = 10;
    private List<Channel> channels = [];
    private TaskCompletionSource completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private CancellationTokenSource cancellation = new();
    private readonly object partialGate = new();
    private readonly object inputGate = new();
    private LiveRecordingQueue? recording;
    private Task? stopCleanup;
    private TaskCompletionSource? sourcesStarted;
    // Odd while paused. The pause and its following resume share one new draft epoch.
    private int inputPhase;
    internal int InputEpoch => (Volatile.Read(ref inputPhase) + 1) >> 1;
    private const int QueueCapacity = 2000;
    // Null samples mark a pause. An offset jump marks recognition loss, not synthetic audio.
    private readonly record struct InputBlock(float[]? Samples, long StartSample, bool SourceGap = false);
    /// Completes after queued audio and the trailing sentence have been decoded.
    public Task Completion => completion.Task;
    /// File EOF closes input without dropping queued speech.
    public void CompleteInput()
    {
        lock (inputGate) CloseInput();
    }

    private void CloseInput()
    {
        foreach (var c in channels)
        {
            Volatile.Write(ref c.InputEnded, true);
            c.Soniox?.Stream?.Close();
            c.CompleteRecognition();
        }
        recording?.CompleteInput();
        recording = null;
    }
    public void CancelInput()
    {
        lock (inputGate)
        {
            if (!IsRunning) return;
            _ = cancellation.CancelAsync();
            foreach (var c in channels)
            {
                c.Soniox?.Stream?.Abort();
                if (c.Soniox is { } legacy)
                    foreach (var paused in legacy.PausedStreams.Values) paused.Abort();
                c.LiveStream?.Session?.Abort();
            }
            CloseInput();
        }
    }

    /// Pauses or resumes audio ingestion across all active channels without dropping the session.
    /// Pausing enqueues a flush marker so any in-progress utterance finishes cleanly and audio/VAD
    /// timestamps stay aligned with recorded audio when resumed.
    public void SetPaused(bool paused)
    {
        lock (inputGate)
        {
            if (!IsRunning || IsPaused == paused) return;
            Interlocked.Increment(ref inputPhase);
            if (!paused)
            {
                foreach (var c in channels) OpenSoniox(c);
                return;
            }
            foreach (var c in channels)
            {
                if (c.Soniox is { Stream: { } stream } path)
                {
                    path.PausedStreams.Add(InputEpoch - 1, stream);
                    path.Stream = null;
                    stream.Close();
                }
                // A full audio backlog must not swallow the pause boundary.
                try { c.Queue.TryAdd(new InputBlock(null, c.CapturedSamples)); }
                catch (InvalidOperationException) { }
            }
        }
    }

    private sealed class Channel(int index, IAudioSource source, Func<SpeechVocabulary>? vocabulary, object? listeningRun,
        int historySamples)
    {
        public readonly int Index = index;
        public bool StartsAfterPause;
        public bool StartsAfterGap;
        public bool InputEnded;
        public long CapturedSamples;
        public SonioxPath? Soniox;
        public SonioxRecognizer? RealtimeSoniox;
        public bool OwnsRealtimeSoniox;
        public LiveStreamPath? LiveStream;
        public Task? StreamWork;
        public readonly Func<SpeechVocabulary>? Vocabulary = vocabulary;
        public readonly IAudioSource Source = source;
        public readonly BlockingCollection<InputBlock> Queue = new(new ConcurrentQueue<InputBlock>());
        public readonly SemaphoreSlim? FileQueueSlots = source.CanWait ? new(QueueCapacity, QueueCapacity) : null;
        private readonly CancellationTokenSource closeInput = new();
        public CancellationToken InputClosed => closeInput.Token;
        public void CompleteRecognition() { Queue.CompleteAdding(); closeInput.Cancel(); }
        public int WorkerEpoch;
        public int PartialEpoch;
        public readonly object? ListeningRun = listeningRun;
        public readonly RecognitionHistory History = new(historySamples);
        public long Fed;
        public long QueuedSamples;
        private long droppedChunks;
        private long reportedDrops;
        private int dropLogScheduled;
        public Thread? Worker;

        public void DropChunk()
        {
            var count = Interlocked.Increment(ref droppedChunks);
            if ((count == 1 || count % 50 == 0) && Interlocked.Exchange(ref dropLogScheduled, 1) == 0)
                _ = Task.Run(LogDrops);
        }

        private long DropLogTarget()
        {
            var count = Interlocked.Read(ref droppedChunks);
            return count < 50 ? Math.Min(count, 1) : count / 50 * 50;
        }

        private void LogDrops()
        {
            do
            {
                var target = DropLogTarget();
                while (Interlocked.Read(ref reportedDrops) < target)
                {
                    var previous = Interlocked.Read(ref reportedDrops);
                    var next = previous == 0 ? 1 : previous == 1 ? 50 : previous + 50;
                    Log.Debug($"listen: [{Index}] queue full, dropped {next} chunk(s)");
                    Interlocked.Exchange(ref reportedDrops, next);
                }
                // Preserve sampled counts without doing disk I/O on the capture callback or
                // building a second backlog if writing the debug log becomes slow.
                Volatile.Write(ref dropLogScheduled, 0);
            }
            while (DropLogTarget() > Interlocked.Read(ref reportedDrops) && Interlocked.Exchange(ref dropLogScheduled, 1) == 0);
        }
        public Action<float[]>? Feed;
        public Action<string>? SourceFailed;
        public string Partial = "", PartialLang = "";
        public string? PartialTranslationSource;
    }

    /// Builds live recognition with an optional free decoder for echo checks.
    public ListenEngine(ISpeechRecognizer recognizer, ModelStore models, TimeSpan? partialEvery = null,
        float vadThreshold = 0.5f, float maxSpeech = MaxSpeech, ISpeechRecognizer? echoRecognizer = null)
    {
        this.recognizer = recognizer;
        EchoRecognizer = recognizer;
        if (recognizer.Capabilities.HasFlag(SpeechCapabilities.Metered) &&
            echoRecognizer?.Capabilities.HasFlag(SpeechCapabilities.Metered) == false)
            EchoRecognizer = echoRecognizer;
        this.models = models;
        PartialEvery = recognizer.Capabilities.HasFlag(SpeechCapabilities.RepeatedDecoding)
            ? partialEvery ?? DefaultPartialEvery : TimeSpan.Zero;
        this.vadThreshold = Math.Clamp(vadThreshold, 0.1f, 0.9f);
        this.maxSpeech = Math.Clamp(maxSpeech, 4f, 25f);
    }

    public void Start(IAudioSource audio, Func<SpeechVocabulary>? vocabulary = null) => Start(audio, vocabulary, null);

    internal void Start(IAudioSource audio, Func<SpeechVocabulary>? vocabulary, LiveRecordingQueue? recording = null,
        object? listeningRun = null, bool continuousSoniox = false, Func<IReadOnlyList<string>>? recentTranscript = null,
        RealtimeAsrProfile? realtimeProfile = null, int sonioxTimeoutSeconds = 0)
    {
        var installed = false;
        var sourcesReady = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        try
        {
            var both = audio as BothEnds;
            var pc = both == null ? audio : both.Pc;
            var historySamples = (LongFilePass
                ? (int)Math.Ceiling(LongWindowSeconds) + HistorySlackSeconds : HistorySeconds) * Recognizer.SampleRate;
            var list = new List<Channel>();
            if (pc != null) list.Add(new Channel(0, pc, vocabulary, listeningRun, historySamples));
            if (both?.Mic != null) list.Add(new Channel(1, both.Mic, vocabulary, listeningRun, historySamples));
            if (realtimeProfile is { Protocol: not RealtimeAsrProtocol.FileOrLocal } && !realtimeProfile.CanSave())
                throw new ArgumentException("Invalid realtime ASR profile.", nameof(realtimeProfile));
            var key = realtimeProfile is { Protocol: not RealtimeAsrProtocol.FileOrLocal }
                ? realtimeProfile.ReadKey() ?? throw new InvalidOperationException("Missing realtime ASR credential.") : null;
            if (realtimeProfile is { Mode: not RealtimeAsrMode.LocalSegmentation } && list.Any(c => c.Source.CanWait))
                throw new InvalidOperationException("Continuous realtime ASR requires a live audio source.");
            var running = list.Count;
            var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            if (list.Count == 0) done.TrySetResult();
            var cancel = new CancellationTokenSource();
            var token = cancel.Token;
            var legacySoniox = realtimeProfile == null && continuousSoniox ? recognizer as SonioxRecognizer : null;
            lock (inputGate)
            {
                if (IsRunning || IsStopping)
                {
                    cancel.Dispose();
                    throw new InvalidOperationException("The previous listening run has not stopped.");
                }
                var epoch = Interlocked.Add(ref inputPhase, 2) >> 1;
                // A previous run may have ended mid-sentence with its channel still showing.
                lock (partialGate)
                {
                    showing = null;
                    pcSaid = "";
                }
                channels = list;
                completion = done;
                cancellation = cancel;
                sourcesStarted = sourcesReady;
                this.recording = recording;
                sonioxWarned = false;
                isRunning = true;
                installed = true;
                foreach (var c in list)
                {
                    c.WorkerEpoch = epoch;
                    ConfigureRealtimeChannel(c, realtimeProfile, key, legacySoniox, recentTranscript, sonioxTimeoutSeconds);
                }
                UsesSonioxContinuousStream = list.Any(c => c.Soniox != null || c.LiveStream?.ModelEndpointing == true);
                UsesContinuousStream = UsesSonioxContinuousStream || list.Any(c => c.LiveStream != null);
            }

            var workersStarted = 0;
            try
            {
                foreach (var c in list)
                {
                    c.Worker = new Thread(() =>
                    {
                        try
                        {
                            if (c.LiveStream?.ModelEndpointing == true) RunModelStream(c, token);
                            else Run(c, token, c.Source.CanWait);
                        }
                        finally
                        {
                            lock (inputGate)
                            {
                                c.CompleteRecognition();
                                if (!c.InputEnded && c.Soniox is { } stream)
                                {
                                    stream.SourceUnavailable = true;
                                    stream.Stream?.Close();
                                }
                            }
                            if (Interlocked.Decrement(ref running) == 0) done.TrySetResult();
                        }
                    }) { IsBackground = true, Name = "listen-" + c.Index, Priority = ThreadPriority.AboveNormal };
                    c.Worker.Start();
                    workersStarted++;
                }
            }
            finally
            {
                if (Interlocked.Add(ref running, workersStarted - list.Count) == 0) done.TrySetResult();
            }

            foreach (var c in list)
            {
                var mute = c.Index == 1 ? both?.MuteMic : both?.MutePc;
                c.Feed = samples =>
                {
                    var phase = Volatile.Read(ref inputPhase);
                    if ((phase & 1) != 0 || token.IsCancellationRequested) return;
                    // Do not record push-to-talk or our own monitored playback.
                    if (mute?.Invoke() == true) samples = new float[samples.Length];
                    Feed(c, samples, token, phase);
                };
                c.Source.Samples += c.Feed;

                var optional = c.Index == 1 && pc != null;
                var starting = true;
                string? startError = null;
                var startGate = new object();
                c.SourceFailed = message =>
                {
                    lock (inputGate)
                    {
                        if (Volatile.Read(ref c.InputEnded)) return;
                        if (c.Soniox is { } path)
                        {
                            path.SourceUnavailable = true;
                            path.Stream?.Close();
                        }
                        if (c.LiveStream != null && !c.Queue.IsAddingCompleted)
                            c.Queue.Add(new InputBlock(null, c.CapturedSamples, SourceGap: true));
                    }
                    if (optional)
                    {
                        Log.Debug($"listen: microphone left out ({message})");
                        return;
                    }
                    if (listeningRun != null)
                    {
                        lock (startGate)
                        {
                            if (starting) { startError ??= message; return; }
                        }
                    }
                    if (IsRunning && !Volatile.Read(ref c.InputEnded) && !token.IsCancellationRequested) OnFailed(message);
                };
                c.Source.Failed += c.SourceFailed;
                lock (inputGate) OpenSoniox(c);
                try { c.Source.Start(); }
                finally { lock (startGate) starting = false; }
                if (startError != null) throw new IOException(startError);
            }
        }
        catch
        {
            if (installed)
            {
                CancelInput();
                Stop();
            }
            else DisposeSource(audio);
            throw;
        }
        finally { sourcesReady.TrySetResult(); }
    }

    private void OnFailed(string message) => Failed?.Invoke(message);

    private void Feed(Channel c, float[] samples, CancellationToken token, int phase)
    {
        // A stalled decoder must never back up live audio. A file source can wait, but never
        // while holding the gate that queues a pause marker.
        var slots = c.FileQueueSlots;
        try { slots?.Wait(c.InputClosed); }
        catch (OperationCanceledException) { return; }
        samples = SanitizeChunk(samples);
        lock (inputGate)
        {
            if (!IsRunning || phase != inputPhase || c.InputEnded || token.IsCancellationRequested)
            {
                slots?.Release();
                return;
            }
            var start = c.CapturedSamples;
            if (samples.Length != 0 && !c.Queue.IsAddingCompleted && c.Soniox is { SourceUnavailable: true } recovered)
            {
                recovered.SourceUnavailable = false;
                OpenSoniox(c);
            }
            c.CapturedSamples += samples.Length;
            recording?.Enqueue(c.Index, samples);
            // A failed recognition worker must not cut short the independent live recording.
            if (c.Queue.IsAddingCompleted)
            {
                slots?.Release();
                return;
            }
            if (c.Soniox is { Disabled: false, SourceUnavailable: false, Stream: { } stream }) stream.Feed(start, samples);
            if (slots != null || c.Queue.Count < QueueCapacity)
            {
                Interlocked.Add(ref c.QueuedSamples, samples.Length);
                c.Queue.Add(new InputBlock(samples, start));
                return;
            }
        }
        c.DropChunk();
    }

    public bool IsStopping => !StopCompletion.IsCompleted;
    internal Task StopCompletion => Volatile.Read(ref stopCleanup) ?? Task.CompletedTask;

    public void Stop() => RequestStop();

    internal async Task StopAsync()
    {
        RequestStop();
        await StopCompletion.ConfigureAwait(false);
    }

    internal void RequestStop()
    {
        lock (inputGate)
        {
            if (!IsRunning) return;
            isRunning = false;
            if (IsPaused) Interlocked.Increment(ref inputPhase);
            CloseInput(); // Seals recording independently of recognition and device shutdown.
            var old = channels;
            var done = Completion;
            var cancel = cancellation;
            var tailBudget = StopTailBudget;
            var started = sourcesStarted!.Task;
            Volatile.Write(ref stopCleanup, Task.Run(async () =>
            {
                var closeSources = Task.Run(async () =>
                {
                    await started.ConfigureAwait(false);
                    foreach (var c in old)
                    {
                        if (c.Feed != null) c.Source.Samples -= c.Feed;
                        c.Source.Failed -= c.SourceFailed;
                        DisposeSource(c.Source);
                    }
                });
                try
                {
                    // Leave time for stream close and a short ordinary fallback; never keep a
                    // network request alive for its full per-clip timeout during meeting shutdown.
                    if (await Task.WhenAny(done, Task.Delay(tailBudget)).ConfigureAwait(false) != done)
                    {
                        await cancel.CancelAsync().ConfigureAwait(false);
                        foreach (var c in old.Where(c => c.LiveStream != null && c.Worker?.IsAlive == true))
                            RealtimeGap(c, "tail_budget");
                    }
                }
                finally
                {
                    await Task.WhenAll(done, closeSources).ConfigureAwait(false);
                    await Task.WhenAll(old.Select(c => c.StreamWork).OfType<Task>()).ConfigureAwait(false);
                    if (old.Any(c => c.Soniox != null))
                    {
                        var unassigned = old.Sum(c => (c.Soniox?.UnassignedTokens ?? 0) + (c.Soniox?.Stream?.UnassignedTokens ?? 0));
                        Log.Debug($"asr: soniox continuous ended with {unassigned} unassigned token(s)");
                    }
                    foreach (var c in old) if (c.OwnsRealtimeSoniox) c.RealtimeSoniox?.Dispose();
                    cancel.Dispose();
                }
            }));
        }
    }

    internal void DrainTailBriefly()
    {
        // A Final handler may itself request stop. It cannot wait for its own worker.
        if (channels.Any(c => c.Worker == Thread.CurrentThread)) return;
        if (channels.Any(c => c.Worker == Thread.CurrentThread)) return;
        Completion.Wait(200);
    }

    private static void DisposeSource(IAudioSource source)
    {
        try { source.Dispose(); }
        catch (Exception error) { Log.Debug($"listen: source close failed ({error.GetType().Name})"); }
    }

    /// Text kept and text heard after it: a space between them unless they are written without one.
    private static string Glue(string kept, string next) =>
        kept.Length > 0 && kept[^1] < 128 && next.Length > 0 && !char.IsWhiteSpace(next[0]) ? kept + " " + next : kept + next;

    private static bool ClauseEnd(char ch) => ch is '。' or '？' or '！' or '，' or '、' or '；' or '?' or '!' or '.' or ',' or ';';
    private static bool SentenceEnd(char ch) => ch is '。' or '？' or '！' or '?' or '!' or '.';

    /// A line being said this long is ended at its last sentence end (else clause end), as Cicada does:
    /// the live line stays a sentence or so, and only that much can still change on screen.
    internal static bool LongLine(string text) =>
        HeardText.IsCjk(text) ? text.Count(char.IsLetterOrDigit) >= 24 : text.Split(' ', StringSplitOptions.RemoveEmptyEntries).Length >= 10;

    /// Where the live line may be cut for good: just after the last clause end heard before `before`
    /// seconds into the clip (the start of the word after it), and how much of the text that is.
    /// Null when there is none.
    internal static (int Chars, double Seconds)? KeepUpTo(Recognized r, double before, bool sentences = false)
    {
        if (r.Tokens == null || r.Times == null || r.Tokens.Length != r.Times.Length) return null;
        Func<char, bool> ClauseEnd = sentences ? SentenceEnd : ListenEngine.ClauseEnd;
        (int Chars, double Seconds)? best = null;
        var marks = 0;
        for (var i = 0; i + 1 < r.Tokens.Length; i++)
        {
            var t = r.Tokens[i].Trim();
            if (t.Length == 0 || !t.Any(ClauseEnd)) continue;
            marks += t.Count(ClauseEnd);
            var j = i + 1;
            while (j < r.Tokens.Length && r.Tokens[j].Trim().All(ch => char.IsPunctuation(ch) || char.IsWhiteSpace(ch)))
            {
                marks += r.Tokens[j].Count(ClauseEnd);
                j++;
            }
            if (j >= r.Tokens.Length || r.Times[j] > before) break;
            // The same number of clause ends into the text (its glossary fixes keep the punctuation).
            var seen = 0;
            for (var k = 0; k < r.Text.Length; k++)
                if (ClauseEnd(r.Text[k]) && ++seen == marks)
                {
                    best = (k + 1, r.Times[j]);
                    break;
                }
            i = j - 1;
        }
        return best;
    }

    /// Picks a clean sentence (else clause) boundary inside a long unbroken stretch so forced
    /// max-speech flushes never chop mid-word. Leaves at least 0.8 s of trailing audio so we do
    /// not trust an end-of-clip period placed right before the next word.
    internal static (int Chars, int CutSamples, bool IsSentence)? FindSmartCut(Recognized r, int sampleCount, int sampleRate)
    {
        if (r.Tokens == null || r.Times == null || r.Tokens.Length != r.Times.Length || sampleCount <= sampleRate)
            return null;
        var lenSec = sampleCount / (double)sampleRate;
        var minSec = Math.Min(4.0, lenSec * 0.4);
        var maxSec = lenSec - 0.8;
        if (maxSec <= minSec) return null;

        (int Chars, int CutSamples, bool IsSentence)? bestSent = null;
        (int Chars, int CutSamples, bool IsSentence)? bestClause = null;
        var clauseMarks = 0;
        var sentMarks = 0;

        for (var i = 0; i + 1 < r.Tokens.Length; i++)
        {
            var t = r.Tokens[i].Trim();
            if (t.Length == 0 || !t.Any(ClauseEnd)) continue;
            var isSent = t.Any(SentenceEnd);
            clauseMarks += t.Count(ClauseEnd);
            sentMarks += t.Count(SentenceEnd);
            var j = i + 1;
            while (j < r.Tokens.Length && r.Tokens[j].Trim().All(ch => char.IsPunctuation(ch) || char.IsWhiteSpace(ch)))
            {
                if (r.Tokens[j].Any(SentenceEnd)) isSent = true;
                clauseMarks += r.Tokens[j].Count(ClauseEnd);
                sentMarks += r.Tokens[j].Count(SentenceEnd);
                j++;
            }
            if (j >= r.Tokens.Length) break;
            var cutSec = Math.Clamp((r.Times[i] + r.Times[j]) / 2.0, r.Times[i], r.Times[j]);
            if (cutSec > maxSec) break;
            if (cutSec >= minSec)
            {
                var target = isSent ? sentMarks : clauseMarks;
                Func<char, bool> pred = isSent ? SentenceEnd : ClauseEnd;
                var seen = 0;
                for (var k = 0; k < r.Text.Length; k++)
                {
                    if (pred(r.Text[k]) && ++seen == target)
                    {
                        var cutSamples = Math.Clamp((int)Math.Round(cutSec * sampleRate), sampleRate, sampleCount - 1);
                        var candidate = (k + 1, cutSamples, isSent);
                        if (isSent) bestSent = candidate;
                        bestClause = candidate;
                        break;
                    }
                }
            }
            i = j - 1;
        }
        return bestSent ?? bestClause;
    }

    /// Finds the center of the quietest 100 ms acoustic energy valley in the trailing ~3.5 s of a
    /// long clip (stopping 0.35 s before the end), so Whisper or unpunctuated speech cuts at a
    /// natural breath/word gap instead of slicing mid-syllable.
    internal static int FindEnergyValley(float[] samples, int sampleRate)
    {
        var win = Math.Max(1, sampleRate / 10); // 100 ms
        var hop = Math.Max(1, sampleRate / 50); // 20 ms
        var minCut = Math.Min(samples.Length, sampleRate * 4);
        var searchStart = Math.Max(minCut, samples.Length - (int)(sampleRate * 3.5));
        var searchEnd = samples.Length - (int)(sampleRate * 0.35);
        if (searchStart + win > searchEnd) return samples.Length;

        var bestEnergy = double.MaxValue;
        var bestMid = samples.Length - sampleRate / 2;
        for (var i = searchStart; i + win <= searchEnd; i += hop)
        {
            double energy = 0;
            for (var j = 0; j < win; j++)
            {
                var v = samples[i + j];
                energy += v * v;
            }
            if (energy < bestEnergy)
            {
                bestEnergy = energy;
                bestMid = i + win / 2;
            }
        }
        return Math.Clamp(bestMid, sampleRate, samples.Length);
    }

    /// Slices an already-decoded result down to its leading `chars` / `cutSec` without running the
    /// recognizer a second time.
    private static Recognized TrimRecognizedHead(Recognized whole, int chars, double cutSec)
    {
        var text = whole.Text[..Math.Clamp(chars, 0, whole.Text.Length)].Trim();
        string[]? tokens = null;
        float[]? times = null;
        if (whole.Tokens != null && whole.Times != null && whole.Tokens.Length == whole.Times.Length)
        {
            var count = 0;
            while (count < whole.Times.Length && whole.Times[count] <= cutSec) count++;
            tokens = whole.Tokens[..count];
            times = whole.Times[..count];
        }
        return new Recognized(text, whole.Lang, tokens, times, whole.Fixes);
    }

    /// The channel whose words the live line shows, and what the PC said last (its echo comes in on the
    /// microphone a moment later, heard a little differently).
    private Channel? showing;
    private string pcSaid = "";
    private int shownEpoch;

    /// The live line: the channel that started talking keeps it until it goes quiet; then the other's
    /// shows, unless it is only the PC's words coming back through the microphone. Each partial taking
    /// the line as it came, the two versions of one sentence (speakers and their echo) took turns on
    /// screen, a different sentence every moment.
    private void SetPartial(Channel c, string text, string lang, string? translationSource = null)
    {
        lock (partialGate)
        {
            var epoch = c.WorkerEpoch;
            if (!IsRunning || IsPaused || epoch != InputEpoch) return;
            if (shownEpoch != epoch)
            {
                shownEpoch = epoch;
                showing = null;
                pcSaid = "";
            }
            c.Partial = text;
            c.PartialLang = lang;
            c.PartialTranslationSource = translationSource;
            c.PartialEpoch = epoch;
            // What the PC said lately, not only its line now: the microphone hears the speakers a moment
            // late, still on words the PC's line has already handed to the transcript.
            if (c.Index == 0 && text.Length > 0)
            {
                pcSaid = pcSaid.EndsWith(text, StringComparison.Ordinal) ? pcSaid : pcSaid + " " + text;
                // A sentence or two: longer, my own words would share enough letters with it to pass for echo.
                if (pcSaid.Length > 150) pcSaid = pcSaid[^150..];
            }
            // The PC's words back through the microphone are not someone talking: they never hold the line.
            bool Talking(Channel o) => o.PartialEpoch == epoch && o.Partial.Length > 0
                && !(o.Index == 1 && EchoCheck.IsEcho(o.Partial, pcSaid));
            if (showing != null && !channels.Contains(showing)) showing = null;
            var was = showing;
            if (showing == null || !Talking(showing)) showing = Talking(c) ? c : channels.FirstOrDefault(Talking);
            if (showing == null || showing == c || showing != was)
            {
                var shownText = showing?.Partial ?? "";
                var shownLang = showing?.PartialLang ?? "";
                // Only streaming drafts are full snapshots; the chosen channel owns that snapshot.
                PartialWithEpoch?.Invoke(shownText, shownLang, epoch, UsesContinuousStream ? showing?.Index : null,
                    showing?.PartialTranslationSource);
                if (!IsPaused && epoch == InputEpoch) Partial?.Invoke(shownText, shownLang);
            }
        }
    }

    /// Live partial refresh runs only when enough speech is buffered, the interval elapsed, and the
    /// worker is near the live edge (<= 250 ms queued). Skipping partials while backlogged lets slower
    /// mobile CPUs drain queued chunks into VAD instead of spiralling into higher latency.
    internal static bool ShouldDecodePartial(TimeSpan elapsed, TimeSpan every, long speechSamples, long queuedSamples, int sampleRate) =>
        elapsed >= every && speechSamples >= sampleRate / 2 && queuedSamples <= sampleRate / 4;

    /// The uncommitted real samples in a pause-flushed VAD segment, excluding any window padding.
    internal static (long Start, float[] Samples) TrimPauseFlush(float[] samples, long start, long consumed, long fed)
    {
        var from = Math.Max(start, consumed);
        var end = Math.Min(start + samples.Length, fed);
        if (end <= from) return (from, []);
        if (from == start && end == start + samples.Length) return (start, samples);
        return (from, samples[(int)(from - start)..(int)(end - start)]);
    }

    private void Run(Channel c, CancellationToken token, bool offline)
    {
        var longPass = LongFilePass;
        var config = new VadModelConfig();
        config.SileroVad.Model = models.Vad;
        config.SileroVad.Threshold = vadThreshold;
        // 0.4 s of quiet ends a line without chopping English mid-breath or mid-phrase. A long file
        // window keeps short pauses inside the clip so one request holds a whole stretch of talk.
        config.SileroVad.MinSilenceDuration = longPass ? LongPauseSeconds : 0.4f;
        config.SileroVad.MinSpeechDuration = 0.25f;
        // Keep Silero's hard ceiling well above maxSpeech so ListenEngine's smart-cut (sentence/clause
        // boundary or acoustic energy valley) runs first instead of Silero blindly slicing mid-word.
        // A long file window is itself capped by that same cut just above Silero's ceiling.
        var vadMaxSpeech = longPass ? LongVadSeconds : Math.Clamp(maxSpeech + 12f, 20f, 30f);
        config.SileroVad.MaxSpeechDuration = vadMaxSpeech;
        config.SileroVad.WindowSize = 512;
        config.SampleRate = Recognizer.SampleRate;
        config.NumThreads = 1;
        config.Provider = "cpu";
        var window = longPass ? LongWindowSeconds : maxSpeech;
        VoiceActivityDetector vad;
        try { vad = new VoiceActivityDetector(config, 60); }
        catch (Exception e)
        {
            Log.Debug($"listen: VAD failed {e.Message}");
            Failed?.Invoke(L.T("语音检测模型加载失败"));
            return;
        }

        var rate = Recognizer.SampleRate;
        var history = c.History;
        long fed = 0;
        long intervalStart = 0;
        long speechStart = -1;
        // Silero's own 12 s limit does not hold when there is never a pause (a reverberant room, a
        // video over music): a stretch running past it is handed on here, and what the VAD later
        // hands over up to `consumed` is left out.
        long consumed = 0, runStart = -1;
        var lastPartial = Stopwatch.StartNew();
        var partialShown = false;
        var streamDraft = c.Soniox != null && !offline ? new SonioxDraftState() : null;
        var realtimeCommit = c.LiveStream != null;
        string lastPartialText = "";
        // The live line of a long stretch of talk: only its last PartialSeconds are decoded again each
        // time. Sliding that window anywhere cut a word in two and the line read differently every
        // time (another sentence on screen each second); it moves only to a clause end of what was
        // heard last, and the words before it stay as they were.
        long keptTo = -1;
        var kept = "";
        Recognized? lastHeard = null;
        long lastFrom = 0;

        void StartInterval(long nextSample)
        {
            // Finish the old interval using real samples only. Window padding belongs to VAD;
            // it must not reach recognition, history or the recording.
            var remainder = (int)((fed - intervalStart) % config.SileroVad.WindowSize);
            if (remainder != 0) vad.AcceptWaveform(new float[config.SileroVad.WindowSize - remainder]);
            vad.Flush();
            while (!vad.IsEmpty())
            {
                var seg = vad.Front();
                var (start, samples) = TrimPauseFlush(seg.Samples, intervalStart + seg.Start, consumed, fed);
                vad.Pop();
                if (samples.Length == 0) continue;
                Finish(c, samples, start, cut: false, token);
                consumed = start + samples.Length;
            }
            if (realtimeCommit)
            {
                CommitRealtimeTail(c, fed);
                CloseRealtime(c, token);
            }
            vad.Reset();
            if (nextSample > fed)
            {
                // The recording still has these samples. Recognition skips their span and must
                // never read stale ring contents or join speech from opposite sides of the loss.
                c.StartsAfterGap = true;
                if (partialShown) SetPartial(c, "", "");
                if (UsesContinuousStream) SetStreamingDraft(c, "", "");
                if (realtimeCommit) RealtimeGap(c, "capture_gap");
            }
            intervalStart = consumed = fed = nextSample;
            speechStart = runStart = -1;
            lastPartialText = kept = "";
            keptTo = -1;
            lastHeard = null;
            partialShown = false;
        }

        try
        {
            var input = realtimeCommit ? RealtimeInput(c, token) : c.Queue.GetConsumingEnumerable(token);
            foreach (var block in input)
            {
                if (block.Samples is not { } chunk)
                {
                    StartInterval(block.StartSample);
                    if (block.SourceGap)
                    {
                        c.StartsAfterGap = true;
                        RealtimeGap(c, "capture_gap");
                        continue;
                    }
                    if (c.Soniox is { } paused)
                    {
                        SonioxStreamClient? retired;
                        lock (inputGate) paused.PausedStreams.Remove(c.WorkerEpoch, out retired);
                        if (retired != null) FinishSonioxTail(c, retired, block.StartSample, token);
                    }
                    c.WorkerEpoch++;
                    c.StartsAfterPause = true;
                    lock (partialGate)
                    {
                        // Do not clear a live line another channel has already shown after resuming.
                        if (c.WorkerEpoch == InputEpoch && shownEpoch != c.WorkerEpoch && showing != null)
                        {
                            showing = null;
                            Partial?.Invoke("", "");
                        }
                    }
                    continue;
                }

                c.FileQueueSlots?.Release();
                Interlocked.Add(ref c.QueuedSamples, -chunk.Length);
                if (block.StartSample > fed) StartInterval(block.StartSample);
                if (c.Soniox is { } streamBefore) lock (inputGate) streamBefore.VadIsQuiet = false;
                Audio?.Invoke(c.Index, chunk);
                history.Append(fed, chunk);
                fed += chunk.Length;
                Interlocked.Exchange(ref c.Fed, fed);
                if (realtimeCommit) FeedRealtime(c, block.StartSample, chunk);
                vad.AcceptWaveform(chunk);

                while (!vad.IsEmpty())
                {
                    var seg = vad.Front();
                    var samples = seg.Samples;
                    long start = intervalStart + seg.Start;
                    vad.Pop();
                    if (start + samples.Length <= consumed + rate / 5) continue;
                    if (start < consumed)
                    {
                        samples = samples[(int)(consumed - start)..];
                        start = consumed;
                    }
                    var cut = samples.Length >= (vadMaxSpeech - 0.5f) * rate;
                    // Prefer the next VAD span over the gap rule when both are already known.
                    var nextStart = c.Soniox != null && !vad.IsEmpty() ? intervalStart + vad.Front().Start : (long?)null;
                    var said = Finish(c, samples, start, cut, token, nextStart: nextStart);
                    consumed = Math.Max(consumed, start + samples.Length);
                    // The live line continues from where this piece ended.
                    speechStart = vad.IsSpeechDetected() ? start + samples.Length : -1;
                    runStart = speechStart;
                    lastPartialText = "";
                    keptTo = -1;
                    kept = "";
                    lastHeard = null;
                    if (!said && partialShown) SetPartial(c, "", "");
                    partialShown = false;
                }

                var speaking = vad.IsSpeechDetected();
                if (speaking)
                {
                    if (runStart < 0) runStart = Math.Max(Math.Max(consumed, intervalStart), fed - (long)(0.6 * rate));
                    if (fed - runStart >= (long)(window * rate))
                    {
                        var full = history.Read(runStart, fed)!;
                        long cutAt;
                        if (realtimeCommit)
                        {
                            // A commit closes the current server buffer; the already appended suffix
                            // cannot be moved into the next item or billed again as a separate clip.
                            Finish(c, full, runStart, cut: true, token);
                            cutAt = fed;
                        }
                        else if (c.RealtimeSoniox == null && CollectArchiveSegment == null && CanRedecodeWithTimestamps)
                        {
                            var whole = Decode(full, token, c.Vocabulary?.Invoke());
                            if (FindSmartCut(whole, full.Length, rate) is { } smart)
                            {
                                var head = full[..smart.CutSamples];
                                var headRec = TrimRecognizedHead(whole, smart.Chars, smart.CutSamples / (double)rate);
                                Finish(c, head, runStart, cut: !smart.IsSentence, token: token, predecoded: headRec);
                                cutAt = runStart + smart.CutSamples;
                            }
                            else
                            {
                                var cutSamples = FindEnergyValley(full, rate);
                                var head = cutSamples < full.Length ? full[..cutSamples] : full;
                                Finish(c, head, runStart, cut: true, token: token);
                                cutAt = runStart + head.Length;
                            }
                        }
                        else
                        {
                            var cutSamples = FindEnergyValley(full, rate);
                            var head = cutSamples < full.Length ? full[..cutSamples] : full;
                            Finish(c, head, runStart, cut: true, token: token);
                            cutAt = runStart + head.Length;
                        }
                        consumed = Math.Max(consumed, cutAt);
                        runStart = speechStart = cutAt;
                        lastPartialText = "";
                        keptTo = -1;
                        kept = "";
                        lastHeard = null;
                    }
                }
                else
                {
                    runStart = -1;
                    if (c.Soniox is { } streamAtGap) lock (inputGate) streamAtGap.VadIsQuiet = true;
                }

                if (streamDraft != null) RefreshSonioxDraft(c, streamDraft, speaking);

                if (!realtimeCommit && c.RealtimeSoniox == null && !offline && PartialEvery > TimeSpan.Zero && !IsPaused && c.WorkerEpoch == InputEpoch && vad.IsSpeechDetected())
                {
                    // Silero needs ~0.3 s of speech to say so: start the live line a little earlier.
                    if (speechStart < 0) speechStart = Math.Max(intervalStart, fed - (long)(0.6 * rate));
                    // Both ends talking at once share the recognizer: refresh half as often.
                    var every = channels.Count > 1 && channels.Any(o => o != c && o.PartialEpoch == c.WorkerEpoch && o.Partial.Length > 0) ? PartialEvery * 2 : PartialEvery;
                    // The microphone hearing only the PC's words from the speakers: its live line is
                    // never shown, so it looks again seldom and leaves the recognizer to the PC's.
                    if (c.Index == 1 && c.PartialEpoch == c.WorkerEpoch && c.Partial.Length > 0 && EchoCheck.IsEcho(c.Partial, pcSaid)) every = PartialEvery * 5;
                    if (ShouldDecodePartial(lastPartial.Elapsed, every, fed - speechStart, Interlocked.Read(ref c.QueuedSamples), rate))
                    {
                        try
                        {
                            var from = Math.Max(speechStart, keptTo);
                            // A clause that ended two seconds ago is done: kept as it reads now, so the words
                            // already read stop changing (decoded again, earlier words came out differently).
                            if (lastHeard != null
                                && KeepUpTo(lastHeard, (fed - 2 * rate - lastFrom) / (double)rate) is { } keep
                                && lastFrom + (long)(keep.Seconds * rate) > from)
                            {
                                kept = HeardText.Clean(Glue(kept, lastHeard.Text[..keep.Chars]));
                                keptTo = from = lastFrom + (long)(keep.Seconds * rate);
                            }
                            // No clause end to move to: slide as before.
                            if (fed - from > (PartialSeconds + 3) * rate)
                            {
                                Log.Debug($"listen: [{c.Index}] live line slid: {(fed - from) / (double)rate:0.0} s since {(keptTo > 0 ? "a clause end" : "it began")}, tokens {(lastHeard?.Tokens?.Length ?? -1)}");
                                from = fed - PartialSeconds * rate;
                            }
                            var slice = history.Read(from, fed)!;
                            var r = Decode(slice, token, c.Vocabulary?.Invoke());
                            if (IsPaused || c.WorkerEpoch != InputEpoch) continue;
                            lastHeard = r;
                            lastFrom = from;
                            var text = HeardText.Clean(Glue(kept, r.Text));
                            // Long enough: commit completed sentences immediately; only fall back to a
                            // comma cut once unbroken speech has run >= 8 s so short English clauses
                            // are not sliced in half mid-sentence.
                            var heardFor = (fed - rate / 2 - from) / (double)rate;
                            var sentence = true;
                            var ending = LongLine(text) ? KeepUpTo(r, heardFor, sentences: true) : null;
                            if (ending == null && LongLine(text) && fed - speechStart >= 8 * rate)
                            {
                                ending = KeepUpTo(r, heardFor);
                                sentence = false;
                            }
                            if (ending is { } end && from + (long)(end.Seconds * rate) - speechStart >= rate)
                            {
                                // Back off 40 ms before the next token's onset so its initial consonant is not clipped.
                                var cutAt = Math.Max(speechStart + rate, from + (long)(end.Seconds * rate) - rate / 25);
                                var rest = HeardText.Clean(r.Text[end.Chars..]);
                                Finish(c, history.Read(speechStart, cutAt)!, speechStart, cut: !sentence, token: token);
                                consumed = Math.Max(consumed, cutAt);
                                runStart = speechStart = cutAt;
                                keptTo = -1;
                                kept = "";
                                lastHeard = null;
                                lastPartialText = rest;
                                partialShown = rest.Length > 0;
                                SetPartial(c, rest, rest.Length > 0 ? r.Lang : "");
                                continue;
                            }
                            if (text.Length > 0 && text != lastPartialText)
                            {
                                lastPartialText = text;
                                partialShown = true;
                                SetPartial(c, text, r.Lang);
                            }
                        }
                        finally
                        {
                            // Measure the next refresh interval after decoding finishes so a slow mobile
                            // decode/Finish never immediately triggers another partial on the next chunk.
                            lastPartial.Restart();
                        }
                    }
                }
                else
                {
                    speechStart = -1;
                }
            }
            // Listening stopped: whatever was being said still counts (skip audio already flushed).
            vad.Flush();
            while (!vad.IsEmpty())
            {
                var seg = vad.Front();
                var samples = seg.Samples;
                long start = intervalStart + seg.Start;
                vad.Pop();
                if (start + samples.Length <= consumed + rate / 5) continue;
                if (start < consumed)
                {
                    samples = samples[(int)(consumed - start)..];
                    start = consumed;
                }
                Finish(c, samples, start, false, token);
                consumed = Math.Max(consumed, start + samples.Length);
            }
            if (realtimeCommit)
            {
                CommitRealtimeTail(c, fed);
                CloseRealtime(c, token);
                if (c.CapturedSamples > fed) RealtimeGap(c, "capture_gap");
            }
            else
            {
                SonioxStreamClient? tail;
                lock (inputGate) tail = c.InputEnded ? c.Soniox?.Stream : null;
                if (tail != null) FinishSonioxTail(c, tail, fed, token);
            }
        }
        catch (OperationCanceledException) { }
        catch (MediaImportException e) when (IsMediaImport && e.Failure == MediaFailure.QwenAlignerUnreachable)
        {
            ImportFailure = e;
            Failed?.Invoke(e.Localized);
        }
        catch (Exception e)
        {
            if (realtimeCommit) RealtimeGap(c, e.GetType().Name);
            else
            {
                Log.Debug($"listen: worker {c.Index} failed {e}");
                Failed?.Invoke(L.T("识别出错：") + e.Message);
            }
        }
        finally
        {
            if (realtimeCommit) CloseRealtime(c, token, abort: true);
            vad.Dispose();
        }
    }

    /// Replaces non-finite samples (NaN/Infinity) with silence so a single bad decoder frame
    /// can never poison Silero VAD's recurrent LSTM state for the rest of a recording.
    private static float[] SanitizeChunk(float[] chunk)
    {
        var dirty = false;
        for (var i = 0; i < chunk.Length; i++)
        {
            if (!float.IsFinite(chunk[i])) { dirty = true; break; }
        }
        if (!dirty) return chunk;
        var clean = new float[chunk.Length];
        for (var i = 0; i < chunk.Length; i++)
        {
            var v = chunk[i];
            clean[i] = float.IsFinite(v) ? Math.Clamp(v, -1f, 1f) : 0f;
        }
        return clean;
    }

    /// The microphone hearing the speakers: the PC played the same words a moment before, so it is
    /// the far side again, not someone in the room.
    private bool IsEcho(Channel c, long start, int length, string heard, CancellationToken token)
    {
        if (c.Index == 0 || channels.Count < 2 || EchoRecognizer is SonioxRecognizer ||
            c.RealtimeSoniox != null && !ReferenceEquals(c.RealtimeSoniox, recognizer)) return false;
        var pc = channels[0];
        var rate = Recognizer.SampleRate;
        var from = Math.Max(0, start - (long)(EchoCheck.MaxLag * rate));
        var to = start + length + rate / 4;
        // The PC's channel may be behind on its own thread (it decodes too): wait for it, up to 2 s.
        // A finished line on the microphone can wait; a half-heard echo would pass as new words.
        for (var i = 0; i < 40 && IsRunning && !pc.Queue.IsCompleted && Interlocked.Read(ref pc.Fed) < to; i++) Thread.Sleep(50);
        var played = pc.History.Read(from, to, minimum: rate / 2);
        if (played == null) return false;
        if (!EchoCheck.Playing(played)) return false;
        var said = HeardText.Clean(EchoRecognizer.Recognize(played, token, c.Vocabulary?.Invoke()).Text);
        var overlap = EchoCheck.Overlap(heard, said);
        Log.Debug($"listen: microphone {length / (double)rate:F1} s, {overlap:P0} of its words also played on the PC");
        return EchoCheck.IsEcho(heard, said);
    }

    /// Recognizes a stretch of speech, cut where the speaker changes, and hands on each part with
    /// words in it. A clip from a timed-segment decoder is laid out as several lines from that one
    /// answer, also when the speaker splitter is off. True when anything was said.
    private bool Finish(Channel c, float[] samples, long start, bool cut, CancellationToken token,
        Recognized? predecoded = null, long? nextStart = null)
    {
        if (CollectArchiveSegment is { } collect)
        {
            token.ThrowIfCancellationRequested();
            collect(start, samples);
            return false;
        }
        if (c.LiveStream != null) return CommitRealtime(c, start, samples);
        var rate = Recognizer.SampleRate;
        var watch = Stopwatch.StartNew();
        var vocabulary = c.Vocabulary?.Invoke();
        var startsAfterPause = c.StartsAfterPause;
        var startsAfterGap = c.StartsAfterGap;
        var workerEpoch = c.WorkerEpoch;
        var whole = predecoded;
        if (whole == null && c.Soniox != null)
        {
            whole = RecognizeSoniox(c, start, start + samples.Length, nextStart, cut, vocabulary, token, out var useLocal);
            if (whole == null)
            {
                SetStreamingDraft(c, "", "");
                if (useLocal)
                {
                    whole = c.Soniox.Recognizer.TryRecognizeLocally(samples, token, vocabulary, notifyUnavailable: false);
                    if (whole == null)
                    {
                        RealtimeGap(c, "soniox_unconfirmed");
                        whole = new("", ""); // Reached the socket, so never retry this audio as a paid clip.
                    }
                }
            }
        }
        whole ??= c.RealtimeSoniox is { } realtimeClip ? realtimeClip.Recognize(samples, token, vocabulary) : Decode(samples, token, vocabulary);
        token.ThrowIfCancellationRequested();
        IReadOnlyList<int> points = [];
        // Sub-splits need timestamps and another decode per piece. With Whisper or a paid
        // recognizer, tag the whole utterance and let the after-meeting check refine it. A
        // timed-segment decoder is exempt: its change moves a line start inside the answer it has.
        if (c.RealtimeSoniox == null && Turns != null && FindsTurns && samples.Length >= 2 * TurnFinder.MinSentence * rate)
        {
            try { points = Turns(samples, whole); }
            catch (Exception e) { Log.Debug($"listen: turn split failed {e.Message}"); }
        }
        // Everything this answer holds, timed: one decode, several lines, no extra request. The
        // local speaker changes (if any) only decide where inside that layout a line starts.
        if (c.RealtimeSoniox == null && SplitsTimedLines)
        {
            var timed = TimedLines.Split(whole, samples.Length, rate, vocabulary, points)
                ?? [TimedLines.WholeClip(whole, samples.Length, rate, vocabulary)];
            return EmitTimed(c, samples, start, cut, timed, whole.Lang, token, watch);
        }
        var edges = new List<int> { 0 };
        edges.AddRange(points);
        edges.Add(samples.Length);
        var said = false;
        for (var k = 0; k + 1 < edges.Count; k++)
        {
            var piece = points.Count == 0 ? samples : samples[edges[k]..edges[k + 1]];
            // One part: the whole decode serves; parts are decoded on their own.
            var r = points.Count == 0 ? whole : Decode(piece, token, c.Vocabulary?.Invoke());
            var text = HeardText.Clean(r.Text);
            var last = k + 2 == edges.Count;
            Log.Debug($"listen: final [{c.Index}] {piece.Length / (double)rate:F1} s audio, {text.Length} chars, {r.Lang}" +
                      (points.Count > 0 ? $", part {k + 1}/{edges.Count - 1} (speaker changed)" : "") +
                      $", {watch.ElapsedMilliseconds} ms{(cut && last ? " (cut)" : "")}");
            if (!text.Any(char.IsLetterOrDigit)) continue;
            // Each part on its own: one stretch on the microphone can be the speakers' echo and then
            // me answering over it.
            if (IsEcho(c, start + edges[k], piece.Length, text, token))
            {
                Log.Debug($"listen: {piece.Length / (double)rate:F1} s on the microphone is the speakers' echo, left out");
                continue;
            }
            token.ThrowIfCancellationRequested();
            said = true;
            Final?.Invoke(new HeardSegment(text, r.Lang, (start + edges[k]) / (double)rate, (start + edges[k + 1]) / (double)rate,
                cut && last, piece, NewSpeaker: k > 0, Channel: c.Index, Fixes: LineFix.Kept(r.Fixes, text))
                { StartsAfterPause = startsAfterPause, InputEpoch = workerEpoch, KeepSeparate = startsAfterGap, ListeningRun = c.ListeningRun });
            c.StartsAfterPause = c.StartsAfterGap = startsAfterPause = startsAfterGap = false;
        }
        if (c.Soniox != null) SetStreamingDraft(c, "", "");
        return said;
    }

    /// A line with something to read: a word or a number. A line holding only a mark ("——", "…")
    /// or a breath is not speech, but a line holding "12345" is and must never be dropped.
    private static bool HasContent(string text) => text.Any(char.IsLetterOrDigit);

    /// Hands on one line per timed segment, each with its own absolute span and its own audio (so
    /// the voiceprint is taken from that line alone). Gaps between lines and a bad clock never cost
    /// speech: a line that cannot be trusted is kept whole, timed by the clip.
    private bool EmitTimed(Channel c, float[] samples, long start, bool cut, IReadOnlyList<TimedLine> lines,
        string lang, CancellationToken token, Stopwatch watch)
    {
        var rate = Recognizer.SampleRate;
        var said = false;
        for (var i = 0; i < lines.Count; i++)
        {
            var line = lines[i];
            // Anything with a word or a number is speech; a line that is only a mark or a breath is not.
            if (!HasContent(line.Text)) continue;
            var from = line.FromSample;
            var to = line.ToSample;
            var piece = samples[from..to];
            var last = i + 1 == lines.Count;
            if (IsEcho(c, start + from, piece.Length, line.Text, token))
            {
                Log.Debug($"listen: {piece.Length / (double)rate:F1} s on the microphone is the speakers' echo, left out");
                continue;
            }
            token.ThrowIfCancellationRequested();
            said = true;
            // A new voice gets its own line even in a quick exchange: the clip was cut where the
            // speaker changed, and two people never share a line.
            Log.Debug($"listen: final [{c.Index}] {piece.Length / (double)rate:F1} s audio, {line.Text.Length} chars, {lang}" +
                      $", line {i + 1}/{lines.Count}{(cut && last ? " (cut)" : "")}, {watch.ElapsedMilliseconds} ms");
            Final?.Invoke(new HeardSegment(line.Text, lang, (start + from) / (double)rate, (start + to) / (double)rate,
                cut && last, piece, NewSpeaker: line.NewSpeaker, Channel: c.Index, Fixes: line.Fixes)
                { StartsAfterPause = c.StartsAfterPause, InputEpoch = c.WorkerEpoch, KeepSeparate = true, ListeningRun = c.ListeningRun });
            c.StartsAfterPause = c.StartsAfterGap = false;
        }
        return said;
    }

    public void Dispose() => Stop();
}
