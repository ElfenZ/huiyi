namespace HuiYi.Speech;

/// Windows media import backed by Media Foundation file probing and decoding.
public static class WindowsMediaImport
{
    public static async Task<Session> Recognize(string path, ISpeechRecognizer recognizer, ModelStore models,
        bool distinguishVoices, IProgress<double>? progress, CancellationToken token, string? saveAudioWavPath = null,
        Func<SpeechVocabulary>? vocabulary = null, IMediaAudioExtractor? extractor = null, Action? audioCopyFailed = null)
    {
        using var media = await (extractor ?? new WindowsMediaAudioExtractor()).OpenAsync(path, progress, token).ConfigureAwait(false);
        return await MediaImport.Recognize(Path.GetFileNameWithoutExtension(path), media.DurationSeconds, media.Source,
            recognizer, models, distinguishVoices, progress, token, saveAudioWavPath, vocabulary, audioCopyFailed).ConfigureAwait(false);
    }
}
