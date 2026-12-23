using System.Net;
using System.Text;
using HuiYi.Localization;

namespace HuiYi;

/// A standalone meeting record. All user and model output is plain text, including Markdown.
public static class HtmlExport
{
    public static string Create(Session s, SpeakerDisplayMode defaultDisplay = SpeakerDisplayMode.Name)
    {
        if (!TranscriptExport.CanExportMarkdown(s)) return "";

        var start = s.StartedAt.ToLocalTime();
        var mode = SpeakerLabels.DisplayModeOf(s, defaultDisplay);
        var names = SpeakerLabels.Names(s);
        var numbers = SpeakerLabels.Numbers(s);
        string At(double seconds) => NotesPrompt.ClockAt(start, seconds);
        string Numbered(int n) => L.F("发言人 {0}", n);
        static string E(string? text) => WebUtility.HtmlEncode(text) ?? "";

        var html = new StringBuilder();
        html.AppendLine($$"""
            <!doctype html>
            <html lang="{{E(L.Language)}}">
            <head>
            <meta charset="utf-8">
            <meta name="viewport" content="width=device-width, initial-scale=1">
            <meta http-equiv="Content-Security-Policy" content="default-src 'none'; style-src 'unsafe-inline'">
            <title>{{E(s.DisplayTitle)}}</title>
            <style>
            body { margin: auto; max-width: 52rem; padding: 2rem 5%; background: #f5f6fa;
                   color: #1e2235; font: 1rem/1.65 system-ui, sans-serif; overflow-wrap: anywhere }
            h1,h2,h3,h4 { line-height: 1.35; margin-bottom: .5rem; break-after: avoid }
            h2 { margin-top: 2rem; color: #4f5bd5 }
            p,li { white-space: pre-wrap; margin: .35rem 0 }
            article { background: white; margin: .75rem 0; padding: .85rem 1rem;
                      border-radius: .6rem; break-inside: avoid }
            small,.translation { color: #646b80 }
            time { font-variant-numeric: tabular-nums; color: #4f5bd5; margin-right: .6rem }
            @media print { body { background: white; padding: 0 } article { border-top: 1px solid #ddd } }
            </style>
            </head>
            <body>
            <h1>{{E(s.DisplayTitle)}}</h1>
            <small>{{start:yyyy-MM-dd HH:mm}} · {{E(L.T("时长"))}} {{TranscriptExport.Clock(s.Duration.TotalSeconds)}}</small>
            """);

        void Paragraph(string? text)
        {
            if (!string.IsNullOrWhiteSpace(text)) html.AppendLine($"<p>{E(text)}</p>");
        }

        void Sections(IEnumerable<NoteSection> sections, int level)
        {
            foreach (var part in sections.Where(p => p.Items.Count > 0))
            {
                html.AppendLine($"<h{level}>{E(part.Title)}</h{level}><ul>");
                foreach (var item in part.Items)
                {
                    var todo = part.Style == "todo";
                    var mark = todo ? (item.Done == true ? "☑ " : "☐ ") : "";
                    html.Append($"<li>{mark}{E(item.Text)}");
                    if ((!todo || part.Owner != false) && !string.IsNullOrWhiteSpace(item.Owner))
                        html.Append($" · {E(item.Owner)}");
                    if ((!todo || part.Due != false) && !string.IsNullOrWhiteSpace(item.Due))
                        html.Append($" · {E(item.Due)}");
                    if (part.Owner != null && item.T is { } t) html.Append($"（{E(At(t))}）");
                    html.AppendLine("</li>");
                }
                html.AppendLine("</ul>");
            }
        }

        if (s.Notes is { } written && TranscriptExport.HasNotesBody(written))
        {
            var notes = SpeakerLabels.FormatNotes(written, names, mode, Numbered);
            html.AppendLine($"<h2>{E(L.T("纪要"))}</h2>");
            Paragraph(notes.Summary);
            foreach (var topic in notes.Topics)
            {
                html.AppendLine($"<h3><time>{E(At(topic.Start))}</time>{E(topic.Title)}</h3>");
                Paragraph(topic.Summary);
                if (topic.Points.Count > 0)
                {
                    html.AppendLine("<ul>");
                    for (int i = 0; i < topic.Points.Count; i++)
                    {
                        var evidence = topic.PointTime(i) is { } t ? $"（{At(t)}）" : "";
                        html.AppendLine($"<li>{E(topic.Points[i])}{E(evidence)}</li>");
                    }
                    html.AppendLine("</ul>");
                }
                if (topic.Fishbone is { } fishbone)
                {
                    Paragraph(L.T("原因分析") + " · " + fishbone.Question);
                    foreach (var branch in fishbone.Branches) Paragraph(branch.Label + " · " + branch.Detail);
                }
                Sections(topic.Sections ?? [], 4);
            }
            Sections(notes.Parts(), 3);
        }

        if (!string.IsNullOrWhiteSpace(s.UserNotes))
        {
            html.AppendLine($"<h2>{E(L.T("我的笔记"))}</h2>");
            Paragraph(s.UserNotes);
        }
        if (s.Snapshots is { Count: > 0 })
        {
            html.AppendLine($"<h2>{E(L.T("会议截图"))}</h2>");
            foreach (var snap in s.Snapshots.OrderBy(x => x.T))
            {
                html.AppendLine($"<article><time>{E(At(snap.T))}</time>{E(snap.FileName)}");
                Paragraph(snap.Caption);
                html.AppendLine("</article>");
            }
        }

        void StartLine(double t, string who, bool starred = false) =>
            html.AppendLine($"<article><time>{E(At(t))}</time><strong>{(starred ? "★ " : "")}{E(who)}</strong>");

        if (s.Cleaned is { Paragraphs.Count: > 0 })
        {
            html.AppendLine($"<h2>{E(L.T("整理稿"))}</h2>");
            foreach (var p in s.Cleaned.Paragraphs)
            {
                StartLine(p.T, TranscriptExport.CleanedWho(s, p, numbers, names, mode, Numbered, L.T("我"), L.T("发言人")));
                Paragraph(p.Text);
                foreach (var flag in p.Flags ?? [])
                    Paragraph(L.F("待确认：{0}", flag.Text) + (flag.Note.Length > 0 ? " — " + flag.Note : ""));
                html.AppendLine("</article>");
            }
        }
        if (s.Lines.Count > 0) html.AppendLine($"<h2>{E(L.T("逐字稿"))}</h2>");
        foreach (var line in s.Lines)
        {
            StartLine(line.T, SpeakerLabels.Who(line, numbers, names, mode, Numbered, L.T("我"), L.T("发言人")), line.Starred == true);
            Paragraph(line.Src);
            if (!string.IsNullOrWhiteSpace(line.Dst)) html.AppendLine($"<p class=\"translation\">{E(line.Dst)}</p>");
            html.AppendLine("</article>");
        }
        return html.AppendLine("</body></html>").ToString();
    }
}
