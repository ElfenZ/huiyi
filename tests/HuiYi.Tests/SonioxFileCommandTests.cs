#if WINDOWS
using HuiYi.Audio;
using HuiYi.Speech;

namespace HuiYi.Tests;

public sealed class SonioxFileCommandTests
{
    [Fact]
    public void ParseRequiresExplicitOutputAndOnlyEnablesUploadViaItsFlag()
    {
        Assert.Equal(new SonioxFileCommand.Options("some clip.mp4", "lines.json", false),
            SonioxFileCommand.Parse(["some clip.mp4", "--out", "lines.json"]));
        Assert.Equal(new SonioxFileCommand.Options("some clip.mp4", "lines.json", true),
            SonioxFileCommand.Parse(["some clip.mp4", "--confirm-upload", "--out", "lines.json"]));
        Assert.Null(SonioxFileCommand.Parse(["clip.mp4", "--out", "--confirm-upload"]));
        Assert.Null(SonioxFileCommand.Parse(["clip.mp4", "--out", "lines.json", "--confirm-uploads"]));
        Assert.Null(SonioxFileCommand.Parse(["clip.mp4", "--confirm-upload"]));
    }

    [Fact]
    public async Task NoConfirmationMeasuresMediaWithoutSubmittingOrWritingOutput()
    {
        var root = Directory.CreateTempSubdirectory("huiyi-soniox-command-");
        try
        {
            var input = Path.Combine(root.FullName, "clip.wav");
            var output = Path.Combine(root.FullName, "lines.json");
            using (var wav = new Pcm16WavWriter(input)) wav.Write(new float[Recognizer.SampleRate]);
            using var text = new StringWriter();
            var calls = 0;
            var exit = await SonioxFileCommand.Run([input, "--out", output], text, CancellationToken.None,
                (_, _) => { calls++; return Task.CompletedTask; });
            Assert.Equal(0, exit);
            Assert.Equal(0, calls);
            Assert.False(File.Exists(output));
            Assert.Contains("1.000 s", text.ToString());
            Assert.Contains("Nothing was uploaded", text.ToString());
        }
        finally { root.Delete(recursive: true); }
    }
}
#endif
