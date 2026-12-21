#if WINDOWS
using System.Text.Json;

namespace HuiYi.Tests;

public sealed class QwenAlignerCommandTests
{
    [Fact]
    public void ParsesAnOptionalRangeAndRequiresAnOutputFile()
    {
        Assert.Equal(new("clip.wav", "lines.json", 0, null), QwenAlignerCommand.Parse(["clip.wav", "--out", "lines.json"]));
        Assert.Equal(new("clip.wav", "lines.json", 30.5, 90),
            QwenAlignerCommand.Parse(["clip.wav", "--out", "lines.json", "--from", "30.5", "--to", "90"]));
        Assert.Null(QwenAlignerCommand.Parse(["clip.wav", "--from", "30"]));
        Assert.Null(QwenAlignerCommand.Parse(["clip.wav", "--from", "30", "--to", "20", "--out", "lines.json"]));
        Assert.Null(QwenAlignerCommand.Parse(["clip.wav", "--to", "Infinity", "--out", "lines.json"]));
    }

    [Fact]
    public async Task RefusesToOverwriteAnExistingOutput()
    {
        var destination = Path.GetTempFileName();
        try
        {
            await File.WriteAllTextAsync(destination, "existing data");
            using var output = new StringWriter();
            var result = await QwenAlignerCommand.Run(["input.wav", "--out", destination], output, CancellationToken.None);
            Assert.Equal(2, result);
            Assert.Contains("Output path already exists.", output.ToString());
            Assert.Equal("existing data", await File.ReadAllTextAsync(destination));
        }
        finally { File.Delete(destination); }
    }

    [Fact]
    public void ExportsSourceTimesVoiceAndSegmentCounts()
    {
        var session = new Session { Lines = [new() { T = 0.5, End = 1.5, Voice = 2, Src = "韵达进来了吗？" }] };
        var result = QwenAlignerCommand.Describe(session, 30, 90, new(4, 1, 2, 1, 60, 0.9, false));
        using var json = JsonDocument.Parse(JsonSerializer.Serialize(result, QwenAlignerCommand.JsonFormat));
        var line = Assert.Single(json.RootElement.GetProperty("Lines").EnumerateArray());
        Assert.Equal(30.5, line.GetProperty("T").GetDouble());
        Assert.Equal(31.5, line.GetProperty("End").GetDouble());
        Assert.Equal(2, line.GetProperty("Voice").GetInt32());
        Assert.Equal("韵达进来了吗？", line.GetProperty("Src").GetString());
        var stats = json.RootElement.GetProperty("Statistics");
        Assert.Equal(4, stats.GetProperty("Segments").GetInt32());
        Assert.Equal(1, stats.GetProperty("FailedSegments").GetInt32());
        Assert.Equal(0.9, stats.GetProperty("ElapsedSeconds").GetDouble());
    }
}
#endif
