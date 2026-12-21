using HuiYi.Audio;

namespace HuiYi.Speech;

/// Opens a local media file as a finite 16 kHz mono source for transcription.
public interface IMediaAudioExtractor
{
    Task<MediaAudioInput> OpenAsync(string path, IProgress<double>? progress, CancellationToken token);
}

public sealed record MediaAudioInput(IFiniteAudioSource Source, double DurationSeconds) : IDisposable
{
    public void Dispose() => Source.Dispose();
}
