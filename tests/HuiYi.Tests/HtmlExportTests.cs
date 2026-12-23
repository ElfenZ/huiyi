namespace HuiYi.Tests;

public sealed class HtmlExportTests
{
    [Fact]
    public void UntrustedContentStaysTextEvenInTitleAndCaptions()
    {
        var meeting = new Session
        {
            Title = "</title><script>alert(1)</script>",
            StartedAt = DateTime.UtcNow,
            UserNotes = "A & B\n下一行",
            Snapshots = [new() { FileName = "a.png", Caption = "<img src=x>" }],
            Lines = [new() { Src = "1 < 2", Dst = "二 > 一", Starred = true }],
        };

        var html = HtmlExport.Create(meeting);
        Assert.StartsWith("<!doctype html>", html);
        Assert.Contains("&lt;/title&gt;&lt;script&gt;", html);
        Assert.DoesNotContain("<script", html);
        Assert.DoesNotContain("<img", html);
        Assert.Contains("&lt;img src=x&gt;", html);
        Assert.Contains("A &amp; B\n下一行", html);
        Assert.Contains("1 &lt; 2", html);
        Assert.Contains("二 &gt; 一", html);
        Assert.Contains("★", html);
    }

    [Fact]
    public void HonorsSpeakerOverrideAndHiddenColumnsAcrossMeetingSections()
    {
        var meeting = new Session
        {
            StartedAt = DateTime.UtcNow,
            VoiceNames = new() { ["7"] = "王敏" },
            SpeakerDisplay = SpeakerDisplayMode.NumberOnly,
            Lines = [new() { Id = "l1", Voice = 7, Src = "原话" }],
            Cleaned = new() { Paragraphs = [new() { Lines = ["l1"], Text = "整理后的内容" }] },
            Notes = new()
            {
                Summary = "发言人1确认了安排。",
                Sections = [new() { Title = "任务", Style = "todo", Owner = false,
                    Items = [new() { Text = "写报告", Owner = "隐藏负责人", Due = "周五", Done = true }] }],
                Terms = [new() { Name = "校对专用" }],
            },
        };

        var html = HtmlExport.Create(meeting);
        Assert.DoesNotContain("王敏", html);
        Assert.DoesNotContain("隐藏负责人", html);
        Assert.DoesNotContain("校对专用", html);
        Assert.Contains("整理后的内容", html);
        Assert.Contains("☑ 写报告", html);
        Assert.Contains("周五", html);
        meeting.SpeakerDisplay = null;
        Assert.Contains("王敏", HtmlExport.Create(meeting));
    }

    [Fact]
    public void SkipsProofreadingOnlyMeeting()
    {
        var meeting = new Session { Notes = new() { Terms = [new() { Name = "校对专用" }] } };
        Assert.Empty(HtmlExport.Create(meeting));
    }
}
