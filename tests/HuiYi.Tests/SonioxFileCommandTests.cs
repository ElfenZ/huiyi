#if WINDOWS
using HuiYi.Audio;
using HuiYi.Speech;

namespace HuiYi.Tests;

public sealed class SonioxFileCommandTests
{
    [Fact]
    public void ParseRequiresExplicitOutputAndOnlyEnablesUploadViaItsFlag()
    {
        var baseline = Assert.IsType<SonioxFileCommand.Options>(
            SonioxFileCommand.Parse(["some clip.mp4", "--out", "lines.json"]));
        Assert.Equal("some clip.mp4", baseline.Input);
        Assert.Equal("lines.json", baseline.Output);
        Assert.False(baseline.ConfirmUpload);
        Assert.False(baseline.NoGlossary);
        Assert.Empty(baseline.Terms);
        Assert.True(SonioxFileCommand.Parse(["some clip.mp4", "--confirm-upload", "--out", "lines.json"])!.ConfirmUpload);
        Assert.Null(SonioxFileCommand.Parse(["clip.mp4", "--out", "--confirm-upload"]));
        Assert.Null(SonioxFileCommand.Parse(["clip.mp4", "--out", "lines.json", "--confirm-uploads"]));
        Assert.Null(SonioxFileCommand.Parse(["clip.mp4", "--confirm-upload"]));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ParseOnlyDisablesGlossaryWhenAskedAndKeepsRepeatedTerms(bool noGlossary)
    {
        string[] args = ["clip.wav", "--term", " Felix ", "--out", "lines.json", "--term", "Team Name"];
        if (noGlossary) args = [.. args, "--no-glossary"];
        var options = Assert.IsType<SonioxFileCommand.Options>(SonioxFileCommand.Parse(args));
        Assert.Equal(noGlossary, options.NoGlossary);
        Assert.False(options.ConfirmUpload);
        Assert.Equal(new[] { "Felix", "Team Name" }, options.Terms);
    }

    [Fact]
    public void ParseRejectsMissingTermOrRepeatedGlossarySwitch()
    {
        Assert.Null(SonioxFileCommand.Parse(["clip.wav", "--out", "lines.json", "--term"]));
        Assert.Null(SonioxFileCommand.Parse(["clip.wav", "--out", "lines.json", "--term", "  "]));
        Assert.Null(SonioxFileCommand.Parse(["clip.wav", "--out", "lines.json", "--term", "--confirm-upload"]));
        Assert.Null(SonioxFileCommand.Parse(["clip.wav", "--out", "lines.json", "--no-glossary", "--no-glossary"]));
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
