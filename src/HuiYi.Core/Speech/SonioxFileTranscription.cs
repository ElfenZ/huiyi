using System.Buffers.Binary;
using HuiYi.Audio;

namespace HuiYi.Speech;

public sealed record SonioxFileDiagnostics(int TokenCount, int OverlappingTokenPairs, double MaximumMergedAnchorSeconds,
    int LineCount, int WindowCount);

/// The import and recording-preview flows use the same decoded audio and whole-file job.
public static class SonioxFileTranscription
{
    public const SpeechCapabilities Capabilities = SpeechCapabilities.TimedSegments | SpeechCapabilities.Metered;

    public static async Task<Session> RunAsync(string title, Func<string, CancellationToken, Task<int>> prepareAudio,
        SonioxAsyncClient client, Func<bool> confirmUpload, string? language,
        SpeechVocabulary? vocabulary, IProgress<SonioxFileProgress>? progress, CancellationToken token,
        string? saveAudioWavPath = null)
    {
        token.ThrowIfCancellationRequested();
        if (!confirmUpload()) throw new OperationCanceledException(token);
        token.ThrowIfCancellationRequested();

        var started = DateTime.UtcNow;
        var wav = saveAudioWavPath ?? Path.Combine(Path.GetTempPath(), $"huiyi-soniox-{Guid.NewGuid():N}.wav");
        var keep = false;
        try
        {
            var count = await prepareAudio(wav, token).ConfigureAwait(false);
            if (count <= 0) throw new MediaImportException(MediaFailure.NoAudioTrack);
            var seconds = count / (double)Recognizer.SampleRate;
            Stream OpenAudio() => new FileStream(wav, FileMode.Open, FileAccess.Read, FileShare.Read, 64 * 1024,
                FileOptions.Asynchronous | FileOptions.SequentialScan);
            var words = await client.RecognizeAsync(OpenAudio, new FileInfo(wav).Length, seconds,
                language, vocabulary, progress, token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            var lines = MakeLines(words, count, vocabulary, token);
            if (lines.Count == 0) throw new SonioxFileException(SonioxFileFailure.NoText);
            keep = saveAudioWavPath != null;
            return new Session
            {
                Title = title, Renamed = true,
                StartedAt = started, EndedAt = started.AddSeconds(seconds), Lines = [.. lines],
            };
        }
        finally
        {
            if (!keep)
            {
                try { File.Delete(wav); }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException)
                { Log.Debug($"soniox async: temporary audio cleanup failed ({e.GetType().Name})"); }
            }
        }
    }

    public static async Task<Session> RunAsync(string path, IMediaAudioExtractor extractor, SonioxAsyncClient client,
        string? language, SpeechVocabulary? vocabulary, IProgress<SonioxFileProgress>? progress, CancellationToken token,
        Action<string>? prepareArchive = null, ModelStore? speakerModels = null, VoiceLibrary? library = null, Action<SonioxFileDiagnostics>? diagnostics = null)
    {
        token.ThrowIfCancellationRequested();
        var session = MediaImport.CreateSession(Path.GetFileNameWithoutExtension(path));
        progress?.Report(new(SonioxFileStage.Preparing));
        // One seekable, canonical PCM16 file on disk. No VAD, whole-file float array, or second decode.
        var wav = Path.Combine(Path.GetTempPath(), $"huiyi-soniox-{Guid.NewGuid():N}.wav");
        try
        {
            var count = await PrepareAudio(path, extractor, wav, token).ConfigureAwait(false);
            var seconds = count / (double)Recognizer.SampleRate;
            // The optional local archive needs only the completed local decode, regardless of what
            // the recognizer later returns. It is published with the meeting, never by the client.
            prepareArchive?.Invoke(wav);
            Stream OpenAudio() => new FileStream(wav, FileMode.Open, FileAccess.Read, FileShare.Read, 64 * 1024,
                FileOptions.Asynchronous | FileOptions.SequentialScan);
            var words = await client.RecognizeAsync(OpenAudio, new FileInfo(wav).Length, seconds,
                language, vocabulary, progress, token).ConfigureAwait(false);
            session.Lines.AddRange(MakeLines(words, count, vocabulary, token, diagnostics));
            if (session.Lines.Count == 0) throw new SonioxFileException(SonioxFileFailure.NoText);
            if (speakerModels != null)
            {
                progress?.Report(new(SonioxFileStage.IdentifyingSpeakers));
                try
                {
                    using var prints = new Voiceprints(speakerModels);
                    LabelLocally(session, wav, count, prints.Embed, library, token);
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException or DllNotFoundException
                    or EntryPointNotFoundException or BadImageFormatException or System.Runtime.InteropServices.ExternalException)
                { Log.Debug($"soniox async: local voice analysis stopped ({e.GetType().Name})"); }
            }
            token.ThrowIfCancellationRequested();
            session.EndedAt = session.StartedAt.AddSeconds(seconds);
            return session;
        }
        finally
        {
            try { File.Delete(wav); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            { Log.Debug($"soniox async: temporary audio cleanup failed ({e.GetType().Name})"); }
        }
    }

    private static async Task<int> PrepareAudio(string path, IMediaAudioExtractor extractor, string wav, CancellationToken token)
    {
        using var media = await extractor.OpenAsync(path, null, token).ConfigureAwait(false);
        SonioxAsyncClient.CheckDuration(media.DurationSeconds);
        using var writer = new Pcm16WavWriter(wav);
        var complete = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var gate = new object();
        var stopped = false;
        var count = 0;

        void Samples(float[] samples)
        {
            lock (gate)
            {
                if (stopped || complete.Task.IsCompleted) return;
                if (!FitsDuration(count, samples.Length))
                {
                    complete.TrySetException(new SonioxFileException(SonioxFileFailure.DurationLimit));
                    return;
                }
                try { writer.Write(samples); count += samples.Length; }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException) { complete.TrySetException(e); }
            }
        }
        void Finished() => complete.TrySetResult();
        void Failed(string message) => complete.TrySetException(new InvalidOperationException(message));
        media.Source.Samples += Samples;
        media.Source.Finished += Finished;
        media.Source.Failed += Failed;
        try
        {
            token.ThrowIfCancellationRequested();
            media.Source.Start();
            await complete.Task.WaitAsync(token).ConfigureAwait(false);
        }
        finally
        {
            // Stop and synchronize with any sample already being written before closing the file.
            media.Source.Samples -= Samples;
            media.Source.Finished -= Finished;
            media.Source.Failed -= Failed;
            media.Source.Stop();
            lock (gate) stopped = true;
        }
        token.ThrowIfCancellationRequested();
        if (count == 0) throw new MediaImportException(MediaFailure.NoAudioTrack);
        return count;
    }

    internal static IReadOnlyList<TranscriptLine> MakeLines(IReadOnlyList<SonioxFileToken> tokens, int sampleCount,
        SpeechVocabulary? vocabulary, CancellationToken token = default, Action<SonioxFileDiagnostics>? diagnostics = null)
    {
        // Soniox piece text already carries its spaces. Only delimit at a change of speaker;
        // TimedLines, not the wire adapter, owns all sentence/pause boundaries inside each turn.
        var lines = new List<TranscriptLine>();
        var overlappingPairs = 0;
        var maxMergedSpan = 0;
        var windows = 0;
        int? previousWordEndMs = null;
        var runs = new List<(string? Speaker, List<SonioxFileToken> Tokens)>();
        foreach (var piece in tokens)
        {
            if (piece?.Text is not { Length: > 0 } text || text is "<end>" or "<fin>" || piece.TranslationStatus == "translation") continue;
            if (diagnostics != null && IsTimed(piece))
            {
                if (piece.StartMs < previousWordEndMs) overlappingPairs++;
                previousWordEndMs = piece.EndMs;
            }
            if (runs.Count == 0 || piece.Speaker != null && text.Any(char.IsLetterOrDigit) && piece.Speaker != runs[^1].Speaker)
                runs.Add((piece.Speaker, []));
            runs[^1].Tokens.Add(piece);
        }
        var occupied = runs.Select(run => ParseSpeaker(run.Speaker)).OfType<int>().ToHashSet();
        var aliases = new Dictionary<string, int>(StringComparer.Ordinal);
        int NextVoice()
        {
            var next = 0;
            while (!occupied.Add(next)) next++;
            return next;
        }
        var nextStarts = new int[runs.Count];
        var next = sampleCount;
        for (var i = runs.Count - 1; i >= 0; i--)
        {
            nextStarts[i] = next;
            var first = runs[i].Tokens.FirstOrDefault(IsTimed);
            if (first != null) next = ToSample(first.StartMs!.Value, sampleCount);
        }
        var previousEnd = 0;
        for (var i = 0; i < runs.Count; i++)
        {
            token.ThrowIfCancellationRequested();
            var (speaker, pieces) = runs[i];
            if (!pieces.Any(Readable)) continue;
            var voice = ParseSpeaker(speaker);
            if (voice == null && speaker != null)
            {
                if (!aliases.TryGetValue(speaker, out var id)) aliases.Add(speaker, id = NextVoice());
                voice = id;
            }
            var anchors = Align(pieces, previousEnd, nextStarts[i], sampleCount, ref maxMergedSpan);
            if (anchors.Count == 0)
            {
                // No room to replay an overlapping turn; don't manufacture a one-sample line.
                var gap = nextStarts[i] - previousEnd;
                if (gap < 2 || pieces.Any(IsTimed)) continue;
                var end = previousEnd + Math.Min(Rate, gap / 2);
                var text = string.Concat(pieces.Select(p => p.Text));
                var heard = new Recognized(text, DominantLanguage(pieces, text)) { Raw = text };
                AddLine(TimedLines.WholeClip(heard, end - previousEnd, Rate, vocabulary), previousEnd, heard.Lang, voice, lines);
                previousEnd = end;
                continue;
            }

            windows += MakeWindowLines(pieces, anchors, voice, vocabulary, token, lines);
            previousEnd = anchors[^1].To;
        }
        diagnostics?.Invoke(new(tokens.Count, overlappingPairs, maxMergedSpan / (double)Rate, lines.Count, windows));
        return lines;
    }

    private const int Rate = Recognizer.SampleRate;
    private const int WindowSamples = 600 * Rate;
    private const int WindowCutSearchSamples = 30 * Rate;
    private const int MaxMergedSamples = 30 * Rate;

    private sealed record Anchor(int First, int Last, int From, int To);
    private static bool Readable(SonioxFileToken token) => token.Text!.Any(char.IsLetterOrDigit);
    private static bool IsTimed(SonioxFileToken token) => token.StartMs is >= 0 && token.EndMs > token.StartMs && Readable(token);
    private static int ToSample(int ms, int maximum) => (int)Math.Min(maximum, (long)ms * (Rate / 1000));

    private static List<Anchor> Align(List<SonioxFileToken> pieces, int runStart, int nextStart, int sampleCount, ref int maxMergedSpan)
    {
        var anchors = new List<Anchor>();
        // Preserve word boundaries across small overlaps; de-duplicate overlapping subword clocks.
        for (var i = 0; i < pieces.Count; i++)
        {
            if (!IsTimed(pieces[i])) continue;
            var from = Math.Max(runStart, ToSample(pieces[i].StartMs!.Value, sampleCount));
            var to = ToSample(pieces[i].EndMs!.Value, sampleCount);
            if (to <= from) continue;
            if (anchors.Count > 0 && from < anchors[^1].To)
            {
                var last = anchors[^1];
                var overlap = Math.Min(last.To, to) - from;
                var merged = Math.Max(to, last.To) - last.From;
                var subword = i == last.Last + 1 && IsSubwordSplit(pieces[last.Last].Text![^1], pieces[i].Text![0]);
                if (merged <= MaxMergedSamples && (subword || overlap * 2L > Math.Min(to - from, last.To - last.From)))
                {
                    anchors[^1] = last with { Last = i, To = Math.Max(last.To, to) };
                    maxMergedSpan = Math.Max(maxMergedSpan, merged);
                    continue;
                }
                from = last.To;
            }
            if (to > from) anchors.Add(new(i, i, from, to));
        }
        if (anchors.Count == 0) return anchors;

        // Fill gaps with evenly spaced clocks for text-only and zero-duration tokens. If they
        // share a boundary with another clock, keep the text with its nearest timed anchor.
        var aligned = new List<Anchor>(anchors.Count);
        var missing = new List<int>();
        var begin = 0;
        for (var a = 0; a <= anchors.Count; a++)
        {
            var upper = a < anchors.Count ? anchors[a].First : pieces.Count;
            var from = aligned.Count > 0 ? aligned[^1].To : runStart;
            var to = a < anchors.Count ? anchors[a].From : nextStart;
            missing.Clear();
            for (var i = begin; i < upper; i++) if (Readable(pieces[i])) missing.Add(i);
            if (missing.Count > 0)
            {
                if (to - from >= missing.Count)
                {
                    // Do not stretch trailing/leading unclocked words across minutes of silence.
                    var slack = (long)missing.Count * (Rate / 4);
                    if (a == 0) from = (int)Math.Max(from, to - slack);
                    if (a == anchors.Count) to = (int)Math.Min(to, from + slack);
                    for (var i = 0; i < missing.Count; i++)
                        aligned.Add(new(missing[i], missing[i], from + (int)((long)(to - from) * i / missing.Count),
                            from + (int)((long)(to - from) * (i + 1) / missing.Count)));
                }
                else if (aligned.Count == 0)
                    anchors[a] = anchors[a] with { First = missing[0] };
                else
                    aligned[^1] = aligned[^1] with { Last = missing[^1] };
            }
            if (a >= anchors.Count) break;
            aligned.Add(anchors[a]);
            begin = anchors[a].Last + 1;
        }
        return aligned;
    }

    private static bool IsCjk(char c) => c is >= '぀' and <= 'ヿ' or >= '㐀' and <= '鿿'
        or >= '가' and <= '힯';

    private static bool IsSubwordSplit(char before, char after) =>
        char.IsLetterOrDigit(before) && char.IsLetterOrDigit(after) && !IsCjk(before) && !IsCjk(after);

    private static int MakeWindowLines(List<SonioxFileToken> pieces, List<Anchor> anchors, int? voice,
        SpeechVocabulary? vocabulary, CancellationToken token, List<TranscriptLine> lines)
    {
        var offsets = new int[pieces.Count + 1];
        for (var i = 0; i < pieces.Count; i++) offsets[i + 1] = offsets[i] + pieces[i].Text!.Length;
        var text = string.Concat(pieces.Select(p => p.Text));
        var windows = 0;
        bool CanCut(int cut, bool preferred)
        {
            var at = offsets[anchors[cut].First];
            var before = text[at - 1];
            var next = text[at];
            if (char.IsWhiteSpace(next) || IsCjk(next)) return true;
            if (preferred || IsSubwordSplit(before, next)) return false;
            // A version/decimal split immediately after its dot is never a window seam.
            return !(before == '.' && char.IsAsciiDigit(next) && at >= 2 && char.IsAsciiDigit(text[at - 2]));
        }

        for (var first = 0; first < anchors.Count;)
        {
            token.ThrowIfCancellationRequested();
            var start = anchors[first].From;
            var after = first + 1;
            while (after < anchors.Count && anchors[after].To - start <= WindowSamples) after++;
            if (after < anchors.Count)
            {
                // Look back near the boundary, preferring the latest sentence end, then the longest gap.
                var best = -1;
                var longest = -1;
                for (var cut = after; cut > first; cut--)
                {
                    if (anchors[after - 1].To - anchors[cut - 1].To > WindowCutSearchSamples) break;
                    if (!CanCut(cut, preferred: true)) continue;
                    var before = offsets[anchors[cut].First] - 1;
                    while (before >= offsets[anchors[cut - 1].First] && (char.IsWhiteSpace(text[before]) || text[before] is '”' or '’' or '」' or '』' or '"' or ')')) before--;
                    if (before >= offsets[anchors[cut - 1].First] && text[before] is '。' or '！' or '？' or '!' or '?' or '.')
                    { best = cut; break; }
                    var gap = anchors[cut].From - anchors[cut - 1].To;
                    if (gap > longest) (longest, best) = (gap, cut);
                }
                if (best < 0)
                {
                    // A window is a numeric working range, never a reason to break a word.
                    for (var cut = after; cut > first; cut--)
                        if (CanCut(cut, preferred: false)) { best = cut; break; }
                    if (best < 0)
                    {
                        best = after + 1;
                        while (best < anchors.Count && !CanCut(best, preferred: false)) best++;
                    }
                }
                after = best;
            }
            var firstPiece = first == 0 ? 0 : anchors[first].First;
            var afterPiece = after < anchors.Count ? anchors[after].First : pieces.Count;
            var raw = text[offsets[firstPiece]..offsets[afterPiece]];
            var window = anchors.GetRange(first, after - first);
            var duration = anchors[after - 1].To - start;
            var lang = DominantLanguage(pieces.GetRange(firstPiece, afterPiece - firstPiece), raw);
            var heard = new Recognized(raw, lang,
                window.Select(a => text[offsets[a.First]..offsets[a.Last + 1]]).ToArray(),
                window.Select(a => (float)((a.From - start) / (double)Rate)).ToArray())
                { Raw = raw, Ends = window.Select(a => (float)((a.To - start) / (double)Rate)).ToArray() };
            var layout = TimedLines.Split(heard, duration, Rate, vocabulary)
                ?? [TimedLines.WholeClip(heard, duration, Rate, vocabulary)];
            var at = first;
            foreach (var part in layout)
            {
                var fromAnchor = at;
                while (at < after && anchors[at].From < start + part.ToSample) at++;
                var lineLanguage = at == fromAnchor ? lang : DominantLanguage(pieces.GetRange(anchors[fromAnchor].First,
                    anchors[at - 1].Last - anchors[fromAnchor].First + 1), part.Text);
                AddLine(part, start, lineLanguage, voice, lines);
            }
            windows++;
            first = after;
        }
        return windows;
    }

    private static void AddLine(TimedLine part, int start, string language, int? voice, List<TranscriptLine> lines)
    {
        if (!part.Text.Any(char.IsLetterOrDigit)) return;
        lines.Add(new TranscriptLine
        {
            Id = Guid.NewGuid().ToString("N"), T = (start + part.FromSample) / (double)Rate,
            End = (start + part.ToSample) / (double)Rate, Voice = voice, Src = part.Text,
            SrcLang = language, Fixes = part.Fixes?.ToList(),
        });
    }

    private static int? ParseSpeaker(string? value) => int.TryParse(value, System.Globalization.NumberStyles.None,
        System.Globalization.CultureInfo.InvariantCulture, out var id) ? id : null;

    private static string DominantLanguage(IEnumerable<SonioxFileToken> pieces, string text)
    {
        var hint = pieces.Where(p => CloudSpeechRecognizer.LanguageHint(p.Language) != null)
            .GroupBy(p => p.Language!, StringComparer.OrdinalIgnoreCase)
            .OrderByDescending(group => group.Sum(p => p.Text!.Count(char.IsLetter)))
            .Select(group => group.Key).FirstOrDefault();
        return hint == null ? Languages.FromRecognizer(null, text, multilingual: true) : Languages.TranslationCode(hint);
    }

    internal static bool FitsDuration(int used, int next) => next <= SonioxAsyncClient.MaximumSeconds * Rate - used;

    internal static void LabelLocally(Session session, string wav, int sampleCount, Func<float[], float[]?> embed,
        VoiceLibrary? library, CancellationToken token)
    {
        var local = new Dictionary<TranscriptLine, int>();
        var named = new Dictionary<int, string>();
        using var input = File.OpenRead(wav);
        var tagger = new SpeakerTagger(() => null);
        tagger.Merged += (from, into) =>
        {
            foreach (var line in local.Where(pair => pair.Value == from).Select(pair => pair.Key).ToArray()) local[line] = into;
        };
        const int maxSamples = (int)(Voiceprints.MaxSeconds * Rate);
        const int bucket = Rate / 8;
        var pcm = new byte[maxSamples * sizeof(short)];
        // Sherpa takes a whole float array. Reuse up to four recent sizes, padding less than
        // 125 ms with silence instead of allocating an exact-length LOH array for every line.
        var buffers = new float[4][];
        var nextBuffer = 0;
        var failedEmbeddings = new HashSet<TranscriptLine>();
        foreach (var line in session.Lines)
        {
            token.ThrowIfCancellationRequested();
            if (!SpeakerLabels.Substantive(line.Src)) continue;
            var start = (int)Math.Round(line.T * Rate);
            var end = Math.Min(sampleCount, (int)Math.Round(line.End!.Value * Rate));
            var length = Math.Min(end - start, maxSamples);
            if (length < Voiceprints.MinSeconds * Rate) continue;
            var size = (length + bucket - 1) / bucket * bucket;
            var samples = Array.Find(buffers, buffer => buffer?.Length == size);
            if (samples == null) buffers[nextBuffer++ % buffers.Length] = samples = new float[size];
            input.Position = 44L + start * sizeof(short);
            input.ReadExactly(pcm.AsSpan(0, length * sizeof(short)));
            for (var i = 0; i < length; i++) samples[i] = BinaryPrimitives.ReadInt16LittleEndian(pcm.AsSpan(i * sizeof(short))) / 32768f;
            Array.Clear(samples, length, samples.Length - length);
            float[]? vector;
            try { vector = embed(samples); }
            catch (Exception e) when (e is not (OperationCanceledException or OutOfMemoryException))
            {
                if (failedEmbeddings.Count == 0) Log.Debug($"soniox async: line voiceprint failed ({e.GetType().Name})");
                failedEmbeddings.Add(line);
                continue;
            }
            if (vector != null && tagger.LabelEmbedding(vector, length / (double)Rate) is { } id) local[line] = id;
        }
        if (library?.Profiles is { Count: > 0 } profiles)
        {
            var vectors = new Dictionary<string, float[]>();
            foreach (var id in local.Values.Distinct())
                if (tagger.CentroidOf(id) is { } vector) vectors[id.ToString()] = vector;
            var centered = VoiceCentering.Center(vectors);
            foreach (var id in local.Values.Distinct())
            {
                var key = id.ToString();
                if (vectors.TryGetValue(key, out var vector) && VoiceLibrary.Compare(profiles, vector, centered.GetValueOrDefault(key))
                    is { Automatic: true, Name: { } name }) named[id] = name;
            }
        }

        // Keep unresolved cloud IDs in a separate namespace; adopt a local ID for their short lines
        // only if every line with local evidence agreed about that cloud speaker.
        var matching = local.Where(kv => kv.Key.Voice.HasValue).GroupBy(kv => kv.Key.Voice!.Value)
            .Select(g => (g.Key, Voices: g.Select(kv => kv.Value).Distinct().ToArray()))
            .Where(g => g.Voices.Length == 1).ToDictionary(g => g.Key, g => g.Voices[0]);
        var taken = session.Lines.Select(line => line.Voice).OfType<int>().ToHashSet();
        var ids = new Dictionary<int, int>();
        var next = 0;
        foreach (var id in local.Values.Distinct())
        {
            while (!taken.Add(next)) next++;
            ids[id] = next;
            if (named.TryGetValue(id, out var name)) (session.VoiceNames ??= new())[next.ToString()] = name;
        }
        foreach (var line in session.Lines)
        {
            if (failedEmbeddings.Contains(line)) continue;
            if (local.TryGetValue(line, out var id) || line.Voice is { } cloud && matching.TryGetValue(cloud, out id))
                line.Voice = ids[id];
        }
    }
}
