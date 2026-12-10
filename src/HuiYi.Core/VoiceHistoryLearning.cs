using System.Globalization;
using HuiYi.Speech;

namespace HuiYi;

public sealed record VoiceHistoryPerson(string Name, bool Known, int Meetings, double Seconds, bool NeedsAudio);
public sealed record VoiceHistoryProgress(int Done, int Total, int Enrolled, int Skipped);

public sealed partial class VoiceHistoryLearning(SessionStore store, VoiceLibrary library)
{
    private static readonly StringComparer Names = StringComparer.CurrentCultureIgnoreCase;
    internal sealed record Clip(double Start, double Seconds);
    internal sealed record Sample(string Id, string Voice, string Name, bool Extract, IReadOnlyList<Clip> Clips, double Seconds);
    public sealed class Preview
    {
        internal IReadOnlyList<Sample> Samples { get; }
        public IReadOnlyList<VoiceHistoryPerson> People { get; }
        public int Meetings { get; }
        public int SkippedMeetings { get; }
        internal Preview(IReadOnlyList<Sample> samples, IReadOnlyList<VoiceHistoryPerson> people, int meetings, int skipped)
            => (Samples, People, Meetings, SkippedMeetings) = (samples, people, meetings, skipped);
        public bool NeedsAudio(IEnumerable<string> selected) => Samples.Any(s => s.Extract && selected.Contains(s.Name, Names));
    }

    public interface IAudio : IDisposable
    {
        float[] Read(double start, double seconds, CancellationToken token);
    }

    public Preview Scan(CancellationToken token = default)
    {
        var learned = library.LearnedHistory();
        var existing = library.Profiles.Select(p => p.Name).ToHashSet(Names);
        var samples = new List<Sample>();
        int skipped = 0;
        foreach (var item in store.All)
        {
            token.ThrowIfCancellationRequested();
            if (item.Id == store.LiveId || store.Snapshot(item.Id) is not { } s) continue;
            var names = HumanNames(s).ToArray();
            if (names.Length == 0) { skipped++; continue; }
            bool? hasAudio = null;
            var missingAudio = false;
            var before = samples.Count;
            foreach (var (voice, name) in names)
            {
                if (learned.Contains(new(s.Id, voice))) continue;
                var lines = Lines(s, voice).ToArray();
                if (s.VoiceVectors?.GetValueOrDefault(voice) is { } vector && VoiceLibrary.Normalize(vector) != null)
                {
                    samples.Add(new(s.Id, voice, name, false, [], lines.Sum(c => c.Seconds)));
                    continue;
                }
                hasAudio ??= AudioArchive.FindAudioFile(store.SessionFolder(s.Id)) != null;
                var clips = hasAudio.Value ? SelectClips(lines) : [];
                if (clips.Count >= 2) samples.Add(new(s.Id, voice, name, true, clips, clips.Sum(c => c.Seconds)));
                else if (!hasAudio.Value) missingAudio = true;
            }
            if (before == samples.Count && missingAudio) skipped++;
        }
        var people = samples.GroupBy(s => s.Name, Names).Select(g => new VoiceHistoryPerson(g.Key, existing.Contains(g.Key),
            g.Select(s => s.Id).Distinct().Count(), g.Sum(s => s.Seconds), g.Any(s => s.Extract))).OrderBy(p => p.Name, Names).ToArray();
        return new(samples, people, samples.Select(s => s.Id).Distinct().Count(), skipped);
    }

    public Task<VoiceHistoryProgress> Run(Preview preview, IEnumerable<string> selected, Func<string, IAudio> openAudio,
        Func<float[], float[]?> embed, IProgress<VoiceHistoryProgress>? progress = null, CancellationToken token = default)
    {
        var selectedNames = selected.ToHashSet(Names);
        var completion = new TaskCompletionSource<VoiceHistoryProgress>(TaskCreationOptions.RunContinuationsAsynchronously);
        new Thread(() =>
        {
            try { completion.SetResult(Learn(preview, selectedNames, openAudio, embed, progress, token)); }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { completion.SetCanceled(token); }
            catch (Exception ex) { completion.SetException(ex); }
        }) { IsBackground = true, Priority = ThreadPriority.BelowNormal, Name = "Voice history learning" }.Start();
        return completion.Task;
    }

    private VoiceHistoryProgress Learn(Preview preview, HashSet<string> selected, Func<string, IAudio> openAudio,
        Func<float[], float[]?> embed, IProgress<VoiceHistoryProgress>? progress, CancellationToken token)
    {
        var learned = library.LearnedHistory();
        var meetings = preview.Samples.Where(s => selected.Contains(s.Name) && !learned.Contains(new(s.Id, s.Voice))).GroupBy(s => s.Id).ToArray();
        var status = new VoiceHistoryProgress(0, meetings.Length, 0, 0);
        progress?.Report(status);
        foreach (var meeting in meetings)
        {
            token.ThrowIfCancellationRequested();
            var enrolled = 0;
            if (store.LiveId != meeting.Key && store.Snapshot(meeting.Key) is { } session)
            {
                var named = HumanNames(session).ToDictionary();
                var samples = meeting.Where(s => named.GetValueOrDefault(s.Voice) == s.Name).ToArray();
                var toExtract = samples.Where(s => s.Extract && session.VoiceVectors?.GetValueOrDefault(s.Voice) == null).ToArray();
                var extracted = new Dictionary<string, (string Name, float[] Vector)>();
                if (toExtract.Length > 0 && AudioArchive.FindAudioFile(store.SessionFolder(session.Id)) is { } path)
                {
                    try
                    {
                        using var decoder = openAudio(path);
                        foreach (var item in toExtract)
                        {
                            if (Extract(decoder, SelectClips(Lines(session, item.Voice)), embed, token) is { } centroid)
                                extracted.Add(item.Voice, (item.Name, centroid));
                        }
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or FormatException or NotSupportedException or System.Runtime.InteropServices.COMException)
                    {
                        Log.Debug($"voice history: unreadable recording ({ex.GetType().Name})");
                    }
                }
                token.ThrowIfCancellationRequested();
                session = store.SaveExtractedVoiceVectors(session.Id, extracted);
                if (session != null)
                {
                    var centered = Center(session);
                    foreach (var item in samples)
                    {
                        token.ThrowIfCancellationRequested();
                        if (session.VoiceNames?.GetValueOrDefault(item.Voice)?.Trim() == item.Name
                            && session.VoiceVectors?.GetValueOrDefault(item.Voice) is { } vector
                            && library.EnrollHistory(new(item.Id, item.Voice), item.Name, vector, centered.GetValueOrDefault(item.Voice))) enrolled++;
                    }
                }
            }
            status = new(status.Done + 1, status.Total, status.Enrolled + enrolled, status.Skipped + meeting.Count() - enrolled);
            progress?.Report(status);
        }
        return status;
    }

    private static IEnumerable<(string Voice, string Name)> HumanNames(Session session)
    {
        foreach (var (voice, label) in session.VoiceNames ?? [])
        {
            var name = label?.Trim();
            if (!string.IsNullOrEmpty(name) && !NumberedPlaceholder(name) && int.TryParse(voice, NumberStyles.None, CultureInfo.InvariantCulture, out var id)
                && id.ToString(CultureInfo.InvariantCulture) == voice) yield return (voice, name);
        }
    }

    private static bool NumberedPlaceholder(string name)
    {
        foreach (var prefix in new[] { "发言人", "發言人", "说话人", "說話人", "Speaker", "話者", "発言者", "화자", "발언자" })
            if (name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)
                && int.TryParse(name.AsSpan(prefix.Length).Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out _)) return true;
        return false;
    }

    private static IEnumerable<Clip> Lines(Session session, string voice) => session.Lines
        .Where(l => l.Voice?.ToString(CultureInfo.InvariantCulture) == voice
            && double.IsFinite(l.T) && l.T >= 0 && l.End is { } end && double.IsFinite(end) && end > l.T)
        .Select(l => new Clip(l.T, l.End!.Value - l.T));

    private static IReadOnlyList<Clip> SelectClips(IEnumerable<Clip> clips)
    {
        var chosen = new List<Clip>();
        double budget = 60;
        foreach (var clip in clips.Where(c => c.Seconds is >= 3 and <= 15).OrderByDescending(c => c.Seconds).ThenBy(c => c.Start))
        {
            if (clip.Seconds > budget || chosen.Any(c => c.Start < clip.Start + clip.Seconds && clip.Start < c.Start + c.Seconds)) continue;
            chosen.Add(clip);
            budget -= clip.Seconds;
        }
        return chosen.OrderBy(c => c.Start).ToArray();
    }

    private static Dictionary<string, float[]> Center(Session session)
    {
        var stable = VoiceCentering.StableFrom(session);
        foreach (var (voice, vector) in session.VoiceVectors ?? [])
            if (!stable.ContainsKey(voice) && Lines(session, voice).Skip(1).Any()) stable.Add(voice, vector);
        return VoiceCentering.Center(stable);
    }

    private static float[]? Extract(IAudio decoder, IReadOnlyList<Clip> clips, Func<float[], float[]?> embed, CancellationToken token)
    {
        var segments = new List<(float[] Vector, double Seconds)>();
        foreach (var clip in clips)
        {
            token.ThrowIfCancellationRequested();
            var audio = decoder.Read(clip.Start, clip.Seconds, token);
            var active = ActiveSeconds(audio);
            if (active >= 2 && embed(audio) is { } vector) segments.Add((vector, active));
        }
        return Centroid(segments);
    }

    private static double ActiveSeconds(float[] audio)
    {
        const int frame = Recognizer.SampleRate / 50;
        int active = 0;
        for (int i = 0; i + frame <= audio.Length; i += frame)
        {
            double square = 0;
            for (var j = i; j < i + frame; j++) square += audio[j] * audio[j];
            if (square >= frame * 0.005 * 0.005) active++;
        }
        return active / 50.0;
    }

    internal static float[]? Centroid(IReadOnlyList<(float[] Vector, double Seconds)> input)
    {
        var samples = input.Select(s => (Vector: VoiceLibrary.Normalize(s.Vector), s.Seconds)).Where(s => s.Vector != null).ToArray();
        if (samples.Length < 2) return null;
        // Anchor on the most supported clip; a noisy segment should not drag the initial mean towards itself.
        var seed = samples.OrderByDescending(a => samples.Count(b => Cosine(a.Vector!, b.Vector!) >= VoiceClusterer.Join)).First().Vector!;
        var inliers = samples.Where(s => Cosine(seed, s.Vector!) >= VoiceClusterer.Join).ToArray();
        if (inliers.Length <= samples.Length / 2) return null;
        var center = Mean(inliers.Select(s => s.Vector!), seed.Length);
        if (center == null) return null;
        var accepted = inliers.Where(s => Cosine(center, s.Vector!) >= VoiceClusterer.Join).ToArray();
        return accepted.Length >= 2 && accepted.Sum(s => s.Seconds) >= 6 ? Mean(accepted.Select(s => s.Vector!), seed.Length) : null;
    }

    private static float Cosine(float[] a, float[] b)
    {
        if (a.Length != b.Length) return -1;
        float score = 0;
        for (var i = 0; i < a.Length; i++) score += a[i] * b[i];
        return score;
    }

    private static float[]? Mean(IEnumerable<float[]> vectors, int size)
    {
        var sum = new float[size];
        foreach (var vector in vectors)
            for (var i = 0; i < size; i++) sum[i] += vector[i];
        return VoiceLibrary.Normalize(sum);
    }
}
