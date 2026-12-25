using System.IO;
using HuiYi.Speech;

namespace HuiYi.App;

public static partial class Snapshot
{
    private static async Task VerifyFfmpegConsent(string folder)
    {
        // Supply a real media fixture in the chosen snapshot output directory to opt in to this check.
        var clip = Path.Combine(folder, "ffmpeg-consent-input.mkv");
        if (!File.Exists(clip)) return;
        var approval = 0;
        var extractor = new WindowsMediaAudioExtractor((bytes, _) =>
        {
            approval++;
            System.Windows.Application.Current.Dispatcher.Invoke(() =>
                Save(MediaImportWindow.PreviewFfmpegConsent(bytes), folder, "media-import-ffmpeg-consent"));
            return Task.FromResult(false);
        });
        long decodedSamples = 0;
        string? decoderFailure = null;
        try
        {
            using var media = await extractor.OpenAsync(clip, null, CancellationToken.None);
            var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            media.Source.Failed += error => { decoderFailure = error; done.TrySetResult(); };
            media.Source.Samples += samples => decodedSamples += samples.Length;
            media.Source.Finished += () => done.TrySetResult();
            media.Source.Start();
            await done.Task.WaitAsync(TimeSpan.FromSeconds(10));
        }
        catch (InvalidOperationException) when (approval == 1) { }
        SyncCheck(approval == 1 && !Directory.Exists(Path.Combine(Paths.Local, "tools", "ffmpeg")),
            $"Matroska approvals: {approval}, decoded samples: {decodedSamples}, decoder error: {decoderFailure ?? "none"}");
        File.WriteAllText(Path.Combine(folder, "ffmpeg-consent-verification.txt"),
            "Real Media Foundation rejected the Matroska audio fixture. The consent callback declined before component download.");
    }
}
