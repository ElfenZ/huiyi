using System.Net;
using HuiYi.Localization;

namespace HuiYi;

/// A standalone meeting record. All user and model output is plain text, including Markdown.
public static class HtmlExport
{
    // A null folder means text only. Never resolve an attachment relative to the working directory.
    public static byte[] Create(Session s, SpeakerDisplayMode defaultDisplay = SpeakerDisplayMode.Name, string? sessionFolder = null)
    {
        using var buffer = new MemoryStream();
        using (var writer = new StreamWriter(buffer)) Write(writer, s, defaultDisplay, sessionFolder);
        return buffer.ToArray();
    }

    public static void Write(TextWriter html, Session s, SpeakerDisplayMode defaultDisplay, string? sessionFolder)
    {
        if (!TranscriptExport.CanExportMarkdown(s)) return;

        var start = s.StartedAt.ToLocalTime();
        var mode = SpeakerLabels.DisplayModeOf(s, defaultDisplay);
        var names = SpeakerLabels.Names(s);
        var numbers = SpeakerLabels.Numbers(s);
        string At(double seconds) => NotesPrompt.ClockAt(start, seconds);
        string Numbered(int n) => L.F("发言人 {0}", n);
        static string E(string? text) => WebUtility.HtmlEncode(text) ?? "";

        var imagePolicy = sessionFolder == null ? "" : " img-src data:;";
        html.WriteLine($$"""
            <!doctype html>
            <html lang="{{E(L.Language)}}">
            <head>
            <meta charset="utf-8">
            <meta name="viewport" content="width=device-width, initial-scale=1">
            <meta http-equiv="Content-Security-Policy" content="default-src 'none'; style-src 'unsafe-inline';{{imagePolicy}}">
            <title>{{E(s.DisplayTitle)}}</title>
            <style>
            body { margin: auto; max-width: 52rem; padding: 2rem 5%; background: #f5f6fa;
                   color: #1e2235; font: 1rem/1.65 system-ui, sans-serif; overflow-wrap: anywhere }
            h1,h2,h3,h4 { line-height: 1.35; margin-bottom: .5rem; break-after: avoid }
            h2 { margin-top: 2rem; color: #4f5bd5 }
            p,li { white-space: pre-wrap; margin: .35rem 0 }
            article { background: white; margin: .75rem 0; padding: .85rem 1rem;
                      border-radius: .6rem; break-inside: avoid }
            img { display: block; max-width: 100%; height: auto; margin: .75rem auto }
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
            if (!string.IsNullOrWhiteSpace(text)) html.WriteLine($"<p>{E(text)}</p>");
        }

        void Sections(IEnumerable<NoteSection> sections, int level)
        {
            foreach (var part in sections.Where(p => p.Items.Count > 0))
            {
                html.WriteLine($"<h{level}>{E(part.Title)}</h{level}><ul>");
                foreach (var item in part.Items)
                {
                    var todo = part.Style == "todo";
                    var mark = todo ? (item.Done == true ? "☑ " : "☐ ") : "";
                    html.Write($"<li>{mark}{E(item.Text)}");
                    if ((!todo || part.Owner != false) && !string.IsNullOrWhiteSpace(item.Owner))
                        html.Write($" · {E(item.Owner)}");
                    if ((!todo || part.Due != false) && !string.IsNullOrWhiteSpace(item.Due))
                        html.Write($" · {E(item.Due)}");
                    if (part.Owner != null && item.T is { } t) html.Write($"（{E(At(t))}）");
                    html.WriteLine("</li>");
                }
                html.WriteLine("</ul>");
            }
        }

        if (s.Notes is { } written && TranscriptExport.HasNotesBody(written))
        {
            var notes = SpeakerLabels.FormatNotes(written, names, mode, Numbered);
            html.WriteLine($"<h2>{E(L.T("纪要"))}</h2>");
            Paragraph(notes.Summary);
            foreach (var topic in notes.Topics)
            {
                html.WriteLine($"<h3><time>{E(At(topic.Start))}</time>{E(topic.Title)}</h3>");
                Paragraph(topic.Summary);
                if (topic.Points.Count > 0)
                {
                    html.WriteLine("<ul>");
                    for (int i = 0; i < topic.Points.Count; i++)
                    {
                        var evidence = topic.PointTime(i) is { } t ? $"（{At(t)}）" : "";
                        html.WriteLine($"<li>{E(topic.Points[i])}{E(evidence)}</li>");
                    }
                    html.WriteLine("</ul>");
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
            html.WriteLine($"<h2>{E(L.T("我的笔记"))}</h2>");
            Paragraph(s.UserNotes);
        }
        if (s.Snapshots is { Count: > 0 })
        {
            html.WriteLine($"<h2>{E(L.T("会议截图"))}</h2>");
            foreach (var snap in s.Snapshots.OrderBy(x => x.T))
            {
                html.WriteLine($"<article><time>{E(At(snap.T))}</time>{E(snap.FileName)}");
                if (sessionFolder != null && ImageData(sessionFolder, s.Id, snap.FileName) is { } data)
                {
                    html.Write("<img alt=\"");
                    html.Write(E(snap.FileName));
                    html.Write("\" src=\"");
                    html.Write(data);
                    html.WriteLine("\">");
                }
                Paragraph(snap.Caption);
                html.WriteLine("</article>");
            }
        }

        void StartLine(double t, string who, bool starred = false) =>
            html.WriteLine($"<article><time>{E(At(t))}</time><strong>{(starred ? "★ " : "")}{E(who)}</strong>");

        if (s.Cleaned is { Paragraphs.Count: > 0 })
        {
            html.WriteLine($"<h2>{E(L.T("整理稿"))}</h2>");
            foreach (var p in s.Cleaned.Paragraphs)
            {
                StartLine(p.T, TranscriptExport.CleanedWho(s, p, numbers, names, mode, Numbered, L.T("我"), L.T("发言人")));
                Paragraph(p.Text);
                foreach (var flag in p.Flags ?? [])
                    Paragraph(L.F("待确认：{0}", flag.Text) + (flag.Note.Length > 0 ? " — " + flag.Note : ""));
                html.WriteLine("</article>");
            }
        }
        if (s.Lines.Count > 0) html.WriteLine($"<h2>{E(L.T("逐字稿"))}</h2>");
        foreach (var line in s.Lines)
        {
            StartLine(line.T, SpeakerLabels.Who(line, numbers, names, mode, Numbered, L.T("我"), L.T("发言人")), line.Starred == true);
            Paragraph(line.Src);
            if (!string.IsNullOrWhiteSpace(line.Dst)) html.WriteLine($"<p class=\"translation\">{E(line.Dst)}</p>");
            html.WriteLine("</article>");
        }
        html.WriteLine("</body></html>");
    }

    // Imported metadata is untrusted. Only read a direct, non-linked file in this meeting's snapshots folder.
    private static string? ImageData(string folder, string id, string name)
    {
        static bool SafeName(string value) => !string.IsNullOrWhiteSpace(value) &&
            value is not "." and not ".." && value.IndexOfAny(['/', '\\', ':', '\0']) < 0 &&
            !value.EndsWith('.') && !value.EndsWith(' ');

        if (!SafeName(id) || !SafeName(name) || Path.GetFileName(folder) != id) return null;
        try
        {
            var dir = Path.Combine(folder, "snapshots");
            var path = Path.Combine(dir, name);
            if (new DirectoryInfo(folder).LinkTarget != null || new DirectoryInfo(dir).LinkTarget != null ||
                new FileInfo(path).LinkTarget != null) return null;

            // Desktop captures are PNG, Android photos are JPEG. Never embed markup as an image.
            var bytes = File.ReadAllBytes(path);
            string mime;
            if (bytes is [137, 80, 78, 71, 13, 10, 26, 10, ..]) mime = "image/png";
            else if (bytes is [0xff, 0xd8, 0xff, ..]) mime = "image/jpeg";
            else return null;
            return $"data:{mime};base64," + Convert.ToBase64String(bytes);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            // Synced meetings can have captions without the local attachment.
            return null;
        }
    }
}
