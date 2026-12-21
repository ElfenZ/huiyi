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
    public void LegacyNotesKeepTodosButExportProofreadingOnlyInJson()
    {
        var s = Odds();
        s.Notes = new MeetingNotes
        {
            Summary = "小王负责后续报告",
            Todos = [new() { Text = "写报告", Owner = "小王", Done = true }],
            Terms = [new() { Name = "小王", Note = "姓名校对说明", Heard = ["小汪"] }],
        };
        foreach (var text in new[] { CliFormat.Notes(s, "md"), CliFormat.Notes(s, "txt"), CliFormat.Transcript(s, "md") })
        {
            Assert.Contains("小王负责后续报告", text);
            Assert.DoesNotContain("人名与术语", text);
            Assert.DoesNotContain("姓名校对说明", text);
            Assert.DoesNotContain("小汪", text);
        }
        Assert.Contains("[x] 写报告（小王）", CliFormat.Notes(s, "md"));
        Assert.Contains("[x] 写报告（小王）", CliFormat.Notes(s, "txt"));
        Assert.Equal("", CliFormat.Notes(Odds(), "md"));

        using var json = JsonDocument.Parse(CliFormat.Notes(s, "json"));
        var term = Assert.Single(json.RootElement.GetProperty("terms").EnumerateArray());
        Assert.Equal("小王", term.GetProperty("name").GetString());
        Assert.Equal("姓名校对说明", term.GetProperty("note").GetString());
        Assert.Equal("小汪", term.GetProperty("heard")[0].GetString());
    }

    [Fact]
    public void ProofreadingOnlyNotesHaveNoTextBodyButKeepTheirJson()
    {
        var s = Odds();
        s.Notes = new MeetingNotes { Terms = [new() { Name = "SLA", Note = "仅供校对" }] };
        Assert.False(s.Notes.IsEmpty);
        Assert.False(TranscriptExport.HasNotesBody(s.Notes));
        Assert.Empty(CliFormat.Notes(s, "md"));
        Assert.Empty(CliFormat.Notes(s, "txt"));
        Assert.Contains("SLA", CliFormat.Notes(s, "json"));
        var combined = CliFormat.Transcript(s, "md");
        Assert.DoesNotContain("## 纪要", combined);
        Assert.DoesNotContain("SLA", combined);
        Assert.Contains(Odd, combined);

        s.Notes.Sections = [new() { Title = "人名与术语", Items = [new() { Text = "CUSTOM-ONLY-BODY" }] }];
        foreach (var text in new[] { CliFormat.Notes(s, "md"), CliFormat.Notes(s, "txt"), CliFormat.Transcript(s, "md") })
        {
            Assert.Contains("人名与术语", text);
            Assert.Contains("CUSTOM-ONLY-BODY", text);
            Assert.DoesNotContain("SLA", text);
        }
    }

    [Fact]
    public void MeetingRowIsTabSeparated()
    {
        var row = CliFormat.MeetingRow(Odds(), new SessionGroup("g", "周会"));
        Assert.Equal(5, row.Split('\t').Length);
        Assert.Contains("周会", row);
    }
}
