using System.Text.Json;
using HuiYi.Cli;

namespace HuiYi.Tests;

public sealed class CliFormatTests
{
    private const string Odd = "\"引号\" \n 换行 😀";

    private static Session Odds() => new()
    {
        Id = "20261201-100000-aaaa", Title = "t", StartedAt = DateTime.UtcNow, EndedAt = DateTime.UtcNow,
        Lines = [new TranscriptLine { Id = "l0", Src = Odd, T = 1.0 }],
    };

    [Fact]
    public void JsonAndSrtSurviveOddText()
    {
        var json = CliFormat.Transcript(Odds(), "json");
        using var doc = JsonDocument.Parse(json);
        Assert.Equal(Odd, doc.RootElement[0].GetProperty("text").GetString());

        var srt = CliFormat.Transcript(Odds(), "srt");
        Assert.StartsWith("1\n00:00:01,000 --> ", srt);
        Assert.Contains("\"引号\"   换行 😀", srt);
    }

    [Fact]
    public void JsonKeepsCjkReadable() => Assert.Contains("中文", CliFormat.Json(new { Name = "中文" }));

    [Fact]
    public void NotesRenderTodoBoxes()
    {
        var s = Odds();
        s.Notes = new MeetingNotes { Summary = "摘要", Todos = [new() { Text = "写报告", Owner = "小王", Done = true }] };
        var md = CliFormat.Notes(s, "md");
        Assert.Contains("[x] 写报告（小王）", md);
        Assert.Equal("", CliFormat.Notes(Odds(), "md"));
    }

    [Fact]
    public void MeetingRowIsTabSeparated()
    {
        var row = CliFormat.MeetingRow(Odds(), new SessionGroup("g", "周会"));
        Assert.Equal(5, row.Split('\t').Length);
        Assert.Contains("周会", row);
    }
}
