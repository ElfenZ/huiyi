using System.Globalization;

namespace HuiYi;

public sealed partial class VoiceHistoryLearning
{
    public sealed record MeetingPreview(string Id, int Learn, int Recognize, int NoRecording, int ShortSpeech, int LearnFromAudio, int RecognizeFromAudio)
    {
        public int NeedsAudio => LearnFromAudio + RecognizeFromAudio;
    }
    public sealed record Suggestion(int Voice, int Number, string Name);
    public sealed record MeetingResult(int Learned, int Skipped, IReadOnlyList<Suggestion> Suggestions);
    private sealed record MeetingVoice(int Voice, int Number, string? Name, string Label, bool HasVector, IReadOnlyList<Clip> Clips)
    {
        public string Key => Voice.ToString(CultureInfo.InvariantCulture);
    }

    public MeetingPreview ScanMeeting(string id)
    {
        var (_, voices, audio) = MeetingInputs(id);
        return new(id, voices.Count(v => v.Name != null && (v.HasVector || audio != null && v.Clips.Count >= 2)),
            voices.Count(v => v.Name == null && (v.HasVector || audio != null && v.Clips.Count >= 2)),
            voices.Count(v => !v.HasVector && audio == null),
            voices.Count(v => !v.HasVector && audio != null && v.Clips.Count < 2),
            voices.Count(v => v.Name != null && !v.HasVector && audio != null && v.Clips.Count >= 2),
            voices.Count(v => v.Name == null && !v.HasVector && audio != null && v.Clips.Count >= 2));
    }

    private (Session Session, MeetingVoice[] Voices, string? Audio) MeetingInputs(string id)
    {
        var session = store.Snapshot(id);
        if (session == null || id == store.LiveId) throw new InvalidOperationException("Meeting unavailable for voice learning.");
        var learned = library.LearnedHistory();
        var names = HumanNames(session).ToDictionary();
        var candidates = new List<MeetingVoice>();
        foreach (var (voice, number) in SpeakerLabels.VoiceNumbers(session).OrderBy(v => v.Value))
        {
            var key = voice.ToString(CultureInfo.InvariantCulture);
            var name = names.GetValueOrDefault(key);
            if (name != null && learned.Contains(new(id, key))) continue;
            var hasVector = session.VoiceVectors?.GetValueOrDefault(key) is { } vector && VoiceLibrary.Normalize(vector) != null;
            candidates.Add(new(voice, number, name, StoredLabel(session, key), hasVector, hasVector ? [] : SelectClips(Lines(session, key))));
        }
        return (session, candidates.ToArray(), AudioArchive.FindAudioFile(store.SessionFolder(id)));
    }

    public Task<MeetingResult> RunMeeting(MeetingPreview preview, bool canExtract, Func<string, IAudio> openAudio,
        Func<float[], float[]?> embed, IProgress<(int Done, int Total)>? progress = null, CancellationToken token = default)
    {
        var completion = new TaskCompletionSource<MeetingResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        new Thread(() =>
        {
            try { completion.SetResult(LearnMeeting(preview.Id, canExtract, openAudio, embed, progress, token)); }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { completion.SetCanceled(token); }
            catch (Exception ex) { completion.SetException(ex); }
        }) { IsBackground = true, Priority = ThreadPriority.BelowNormal, Name = "Meeting voice learning" }.Start();
        return completion.Task;
    }

    private MeetingResult LearnMeeting(string id, bool canExtract, Func<string, IAudio> openAudio, Func<float[], float[]?> embed,
        IProgress<(int Done, int Total)>? progress, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var (session, voices, audio) = MeetingInputs(id);
        var reference = library.Profiles;
        var prepared = new Dictionary<string, (string Name, float[] Vector)>();
        var done = 0;
        progress?.Report((done, voices.Length));
        using (var decoder = canExtract && audio != null && voices.Any(v => v.Clips.Count >= 2) ? openAudio(audio) : null)
        {
            foreach (var v in voices)
            {
                token.ThrowIfCancellationRequested();
                if (decoder != null && v.Clips.Count >= 2 && Extract(decoder, v.Clips, embed, token) is { } vector)
                    prepared.Add(v.Key, (v.Label, vector));
                progress?.Report((++done, voices.Length));
            }
        }
        // The cancellable phase is read-only. Once confirmed work is ready, persist each result without a cancellation gap.
        token.ThrowIfCancellationRequested();
        session = store.SaveExtractedVoiceVectors(id, prepared) ?? throw new InvalidOperationException("Meeting unavailable for voice learning.");
        var centered = Center(session);
        var suggestions = new List<Suggestion>();
        int learned = 0, skipped = 0;
        foreach (var v in voices)
        {
            if (StoredLabel(session, v.Key) != v.Label || session.VoiceVectors?.GetValueOrDefault(v.Key) is not { } vector
                || VoiceLibrary.Normalize(vector) == null) { skipped++; continue; }
            if (v.Name != null)
            {
                if (library.EnrollHistory(new(id, v.Key), v.Name, vector, centered.GetValueOrDefault(v.Key))) learned++;
            }
            else if (VoiceLibrary.Compare(reference, vector, centered.GetValueOrDefault(v.Key)) is { Automatic: true, Name: { } name })
            {
                suggestions.Add(new(v.Voice, v.Number, name));
            }
        }
        return new(learned, skipped, suggestions);
    }

    public int ApplySuggestions(MeetingPreview preview, IEnumerable<Suggestion> selected)
    {
        var count = 0;
        foreach (var suggestion in selected)
        {
            if (store.TrySetVoiceName(preview.Id, suggestion.Voice, suggestion.Name,
                s => s.Id != store.LiveId && SpeakerLabels.VoiceNumbers(s).ContainsKey(suggestion.Voice)
                    && !HumanNames(s).Any(n => n.Voice == suggestion.Voice.ToString(CultureInfo.InvariantCulture)))) count++;
        }
        return count;
    }

    internal static string StoredLabel(Session session, string key) => session.VoiceNames?.GetValueOrDefault(key)?.Trim() ?? "";
}
