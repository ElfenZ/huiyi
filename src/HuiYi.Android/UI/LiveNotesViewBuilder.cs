using System.Text.RegularExpressions;
using Android.Content;
using Android.Graphics;
using Android.Graphics.Drawables;
using Android.Text;
using Android.Text.Style;
using Android.Util;
using Android.Views;
using Android.Widget;
using HuiYi.Localization;

namespace HuiYi.App.UI;

/// Renders live MeetingNotes into a vertical LinearLayout in the dark live panel (#1B1E2B),
/// matching the structure and speaker-color semantics of desktop NotesRenderer.
internal static class LiveNotesViewBuilder
{
    private static readonly int ColorText = Color.Rgb(0xE8, 0xEA, 0xF2);
    private static readonly int ColorMuted = Color.Rgb(0x8E, 0x94, 0xA8);
    private static readonly int ColorFaint = Color.Rgb(0x6E, 0x74, 0x88);
    private static readonly int ColorRule = Color.Rgb(0x33, 0x38, 0x4C);
    private static readonly int ColorSoft = Color.Rgb(0x2A, 0x2F, 0x45);
    private static readonly int ColorAccent = Color.Rgb(0x9C, 0xA5, 0xF2);
    private static readonly int ColorChipBack = Color.Rgb(0x25, 0x29, 0x39);
    private static readonly int ColorOnAir = Color.Rgb(0x22, 0xB0, 0x7D);
    private static readonly int ColorWarn = Color.Rgb(0xD9, 0x82, 0x2B);

    private static readonly int[] SpeakerPalette =
    [
        Color.Rgb(0x5B, 0x8D, 0xEF),
        Color.Rgb(0x2F, 0xB3, 0x8A),
        Color.Rgb(0xB0, 0x7C, 0xE8),
        Color.Rgb(0xE0, 0x9B, 0x3D),
        Color.Rgb(0x3B, 0xB4, 0xC9),
        Color.Rgb(0xE0, 0x6C, 0x9A),
    ];

    public static int SpeakerColor(int number) =>
        SpeakerPalette[Math.Max(0, number - 1) % SpeakerPalette.Length];

    public static void Populate(
        Context ctx,
        LinearLayout container,
        MeetingNotes rawNotes,
        DateTime startedAtUtc,
        IReadOnlyDictionary<int, string> names,
        bool localizeHeadings,
        bool hasAiKey,
        bool liveNotesOn)
    {
        container.RemoveAllViews();
        var dp = ctx.Resources!.DisplayMetrics!.Density;
        var availWidthPx = Math.Max((int)(280 * dp), ctx.Resources.DisplayMetrics.WidthPixels - (int)(32 * dp));

        if (rawNotes.IsEmpty)
        {
            var hint = new TextView(ctx)
            {
                TextSize = 13.5f,
                Text = !hasAiKey
                    ? L.T("在「设置 › AI 服务」里接入一个大模型，开会时就会自动整理纪要。")
                    : liveNotesOn
                        ? L.T("聊上几句后，AI 会在这里整理纪要，之后大约每 45 秒刷新一次。")
                        : L.T("开会时不实时整理纪要，会议结束后会整理一次（可以在「设置 › AI 服务」里打开）。"),
            };
            hint.SetTextColor(new Color(ColorMuted));
            hint.SetLineSpacing(0f, 1.4f);
            hint.SetPadding((int)(4 * dp), (int)(16 * dp), (int)(4 * dp), 0);
            container.AddView(hint);
            return;
        }

        var notes = names.Count > 0 ? SpeakerLabels.WithNames(rawNotes, names) : rawNotes;
        var localStart = startedAtUtc.ToLocalTime();

        AddOverview(ctx, container, notes, dp, availWidthPx);

        if (notes.Topics.Count > 0)
        {
            AddSection(ctx, container, L.T("议题"), notes.Topics.Count, dp, body =>
                AddTimeline(ctx, body, notes, localStart, dp));
        }

        foreach (var part in notes.Parts().Where(p => p.Items.Count > 0))
        {
            var title = localizeHeadings ? L.T(part.Title) : part.Title;
            AddSection(ctx, container, title, part.Items.Count, dp, body =>
            {
                for (var i = 0; i < part.Items.Count; i++)
                {
                    var item = part.Items[i];
                    var mark = CreateMark(ctx, part.Style, dp);
                    body.AddView(CreateItemRow(ctx, mark, item.Text, item.Owner, item.T, item.Due, localStart, names, dp, availWidthPx, topMarginDp: i == 0 ? 0 : 8));
                }
            });
        }

        if (notes.Terms.Count > 0)
        {
            AddSection(ctx, container, L.T("人名与术语"), notes.Terms.Count, dp, body =>
            {
                foreach (var term in NoteTerm.Ordered(notes.Terms))
                {
                    body.AddView(CreateTermCard(ctx, term, dp));
                }
            });
        }
    }

    private static void AddOverview(Context ctx, LinearLayout root, MeetingNotes notes, float dp, int availWidthPx)
    {
        var box = new LinearLayout(ctx) { Orientation = Orientation.Horizontal };
        box.Background = MakeRounded(ColorSoft, 8 * dp);
        var boxLp = new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent)
        {
            BottomMargin = (int)(16 * dp),
        };
        box.LayoutParameters = boxLp;

        var stripe = new View(ctx);
        stripe.SetBackgroundColor(new Color(ColorAccent));
        stripe.LayoutParameters = new LinearLayout.LayoutParams((int)(3 * dp), ViewGroup.LayoutParams.MatchParent);
        box.AddView(stripe);

        var inner = new LinearLayout(ctx) { Orientation = Orientation.Vertical };
        inner.SetPadding((int)(12 * dp), (int)(10 * dp), (int)(12 * dp), (int)(12 * dp));
        inner.LayoutParameters = new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 1f);

        if (notes.Summary.Length > 0)
        {
            inner.AddView(MakeLabel(ctx, L.T("概要"), dp, bottomDp: 6));
            var summary = new TextView(ctx)
            {
                Text = notes.Summary,
                TextSize = 14.5f,
            };
            summary.SetTextColor(new Color(ColorText));
            summary.SetLineSpacing(0f, 1.45f);
            inner.AddView(summary);
        }

        var counts = new List<string>();
        if (notes.Topics.Count > 0) counts.Add(L.F("{0} 个议题", notes.Topics.Count));
        if (notes.Conclusions.Count > 0) counts.Add(L.F("{0} 项结论", notes.Conclusions.Count));
        if (notes.Todos.Count > 0) counts.Add(L.F("{0} 项待办", notes.Todos.Count));
        var dated = notes.Todos.Count(t => t.Due != null);
        if (dated > 0) counts.Add(L.F("{0} 项有截止日期", dated));

        if (counts.Count > 0)
        {
            var chips = counts.Select(c => MakeChip(ctx, c, ColorAccent, ColorChipBack, dp, small: false)).ToList();
            var flow = CreateFlowRows(ctx, chips, availWidthPx - (int)(32 * dp), (int)(6 * dp), (int)(6 * dp));
            if (flow.LayoutParameters is ViewGroup.MarginLayoutParams lp) lp.TopMargin = (int)(10 * dp);
            else flow.LayoutParameters = new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent)
            {
                TopMargin = (int)(10 * dp),
            };
            inner.AddView(flow);
        }

        box.AddView(inner);
        root.AddView(box);
    }

    private static void AddTimeline(Context ctx, LinearLayout panel, MeetingNotes notes, DateTime localStart, float dp)
    {
        for (var i = 0; i < notes.Topics.Count; i++)
        {
            var topic = notes.Topics[i];
            var isLast = i == notes.Topics.Count - 1;

            var row = new LinearLayout(ctx) { Orientation = Orientation.Horizontal };
            row.LayoutParameters = new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent);

            // Left rail: clock pill + line down to next topic
            var rail = new LinearLayout(ctx)
            {
                Orientation = Orientation.Vertical,
            };
            rail.SetGravity(GravityFlags.CenterHorizontal);
            rail.LayoutParameters = new LinearLayout.LayoutParams((int)(56 * dp), ViewGroup.LayoutParams.MatchParent);

            var pill = MakeChip(ctx, NotesPrompt.ClockAt(localStart, topic.Start), ColorAccent, ColorSoft, dp, small: true);
            rail.AddView(pill);

            if (!isLast)
            {
                var line = new View(ctx);
                line.SetBackgroundColor(new Color(ColorRule));
                line.LayoutParameters = new LinearLayout.LayoutParams((int)(1.5f * dp), 0, 1f)
                {
                    TopMargin = (int)(4 * dp),
                    BottomMargin = (int)(4 * dp),
                };
                rail.AddView(line);
            }

            row.AddView(rail);

            // Right body: title, summary, points, fishbone
            var body = new LinearLayout(ctx) { Orientation = Orientation.Vertical };
            body.LayoutParameters = new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 1f)
            {
                LeftMargin = (int)(8 * dp),
                BottomMargin = isLast ? 0 : (int)(16 * dp),
            };

            var title = new TextView(ctx)
            {
                Text = topic.Title,
                TextSize = 15.5f,
            };
            title.SetTypeface(Typeface.DefaultBold, TypefaceStyle.Bold);
            title.SetTextColor(new Color(ColorText));
            body.AddView(title);

            if (topic.Summary.Length > 0)
            {
                var summary = new TextView(ctx)
                {
                    Text = topic.Summary,
                    TextSize = 13.5f,
                };
                summary.SetTextColor(new Color(ColorMuted));
                summary.SetLineSpacing(0f, 1.35f);
                summary.LayoutParameters = new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent)
                {
                    TopMargin = (int)(3 * dp),
                };
                body.AddView(summary);
            }

            for (var p = 0; p < topic.Points.Count; p++)
            {
                var pt = topic.Points[p];
                var ptTime = topic.PointTime(p);
                body.AddView(CreateItemRow(
                    ctx,
                    CreateMark(ctx, "dot", dp),
                    pt,
                    owner: null,
                    time: ptTime,
                    due: null,
                    localStart,
                    names: new Dictionary<int, string>(),
                    dp,
                    availWidthPx: (int)(260 * dp),
                    topMarginDp: p == 0 ? 7 : 4));
            }

            if (topic.Fishbone is { } f)
            {
                body.AddView(CreateFishboneCard(ctx, f, dp));
            }

            row.AddView(body);
            panel.AddView(row);
        }
    }

    private static View CreateFishboneCard(Context ctx, Fishbone f, float dp)
    {
        var card = new LinearLayout(ctx) { Orientation = Orientation.Vertical };
        card.Background = MakeRounded(ColorChipBack, 8 * dp);
        card.SetPadding((int)(12 * dp), (int)(9 * dp), (int)(12 * dp), (int)(10 * dp));
        card.LayoutParameters = new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent)
        {
            TopMargin = (int)(8 * dp),
        };

        var q = new TextView(ctx)
        {
            Text = L.T("原因分析 · ") + f.Question,
            TextSize = 13.5f,
        };
        q.SetTypeface(Typeface.DefaultBold, TypefaceStyle.Bold);
        q.SetTextColor(new Color(ColorText));
        card.AddView(q);

        foreach (var b in f.Branches)
        {
            var sb = new SpannableStringBuilder();
            sb.Append(b.Label);
            sb.SetSpan(new StyleSpan(TypefaceStyle.Bold), 0, b.Label.Length, SpanTypes.ExclusiveExclusive);
            if (b.Detail.Length > 0)
            {
                var start = sb.Length();
                sb.Append("  " + b.Detail);
                sb.SetSpan(new ForegroundColorSpan(new Color(b.Support == 0 ? ColorFaint : ColorMuted)),
                    start, sb.Length(), SpanTypes.ExclusiveExclusive);
            }

            var line = new TextView(ctx)
            {
                TextFormatted = sb,
                TextSize = 13f,
            };
            line.SetTextColor(new Color(b.Support == 0 ? ColorFaint : ColorText));
            line.SetLineSpacing(0f, 1.3f);
            line.LayoutParameters = new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent)
            {
                TopMargin = (int)(4 * dp),
            };
            card.AddView(line);
        }

        return card;
    }

    private static void AddSection(
        Context ctx,
        LinearLayout root,
        string title,
        int count,
        float dp,
        Action<LinearLayout> fill)
    {
        var section = new LinearLayout(ctx) { Orientation = Orientation.Vertical };
        section.LayoutParameters = new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent)
        {
            BottomMargin = (int)(16 * dp),
        };

        var header = new LinearLayout(ctx)
        {
            Orientation = Orientation.Horizontal,
        };
        header.SetGravity(GravityFlags.CenterVertical);
        header.LayoutParameters = new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent)
        {
            BottomMargin = (int)(8 * dp),
        };
        header.AddView(MakeLabel(ctx, title, dp, bottomDp: 0));

        var countView = new TextView(ctx)
        {
            Text = count.ToString(),
            TextSize = 11.5f,
        };
        countView.SetTextColor(new Color(ColorFaint));
        countView.LayoutParameters = new LinearLayout.LayoutParams(ViewGroup.LayoutParams.WrapContent, ViewGroup.LayoutParams.WrapContent)
        {
            LeftMargin = (int)(6 * dp),
        };
        header.AddView(countView);
        section.AddView(header);

        fill(section);
        root.AddView(section);
    }

    private static View CreateItemRow(
        Context ctx,
        View mark,
        string text,
        string? owner,
        double? time,
        string? due,
        DateTime localStart,
        IReadOnlyDictionary<int, string> names,
        float dp,
        int availWidthPx,
        int topMarginDp)
    {
        var row = new LinearLayout(ctx) { Orientation = Orientation.Horizontal };
        row.LayoutParameters = new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent)
        {
            TopMargin = (int)(topMarginDp * dp),
        };

        var markHost = new FrameLayout(ctx);
        markHost.LayoutParameters = new LinearLayout.LayoutParams((int)(22 * dp), ViewGroup.LayoutParams.WrapContent);
        markHost.AddView(mark);
        row.AddView(markHost);

        var body = new LinearLayout(ctx) { Orientation = Orientation.Vertical };
        body.LayoutParameters = new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 1f);

        var textView = new TextView(ctx)
        {
            Text = text,
            TextSize = 14f,
        };
        textView.SetTextColor(new Color(ColorText));
        textView.SetLineSpacing(0f, 1.38f);
        body.AddView(textView);

        if (owner != null || due != null)
        {
            var tags = new List<View>();
            if (owner != null)
            {
                var ownerColor = OwnerColor(owner, names);
                tags.Add(MakeWashTag(ctx, owner, ownerColor, dp));
            }
            if (due != null)
            {
                tags.Add(MakeWashTag(ctx, L.T("截止 ") + due, ColorWarn, dp));
            }

            var tagRows = CreateFlowRows(ctx, tags, availWidthPx - (int)(70 * dp), (int)(6 * dp), (int)(4 * dp));
            tagRows.LayoutParameters = new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent)
            {
                TopMargin = (int)(4 * dp),
            };
            body.AddView(tagRows);
        }

        row.AddView(body);

        if (time is { } t)
        {
            var when = new TextView(ctx)
            {
                Text = NotesPrompt.ClockAt(localStart, t),
                TextSize = 11.5f,
            };
            when.SetTextColor(new Color(ColorFaint));
            when.LayoutParameters = new LinearLayout.LayoutParams(ViewGroup.LayoutParams.WrapContent, ViewGroup.LayoutParams.WrapContent)
            {
                LeftMargin = (int)(10 * dp),
                TopMargin = (int)(2 * dp),
            };
            row.AddView(when);
        }

        return row;
    }

    private static View CreateTermCard(Context ctx, NoteTerm term, float dp)
    {
        var card = new LinearLayout(ctx) { Orientation = Orientation.Vertical };
        card.Background = MakeRounded(ColorChipBack, 8 * dp);
        card.SetPadding((int)(12 * dp), (int)(8 * dp), (int)(12 * dp), (int)(8 * dp));
        card.LayoutParameters = new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent)
        {
            BottomMargin = (int)(8 * dp),
        };

        var sb = new SpannableStringBuilder();
        sb.Append(term.Name);
        sb.SetSpan(new StyleSpan(TypefaceStyle.Bold), 0, term.Name.Length, SpanTypes.ExclusiveExclusive);
        if (term.Note.Length > 0)
        {
            var noteStart = sb.Length();
            sb.Append("  " + term.Note);
            sb.SetSpan(new ForegroundColorSpan(new Color(ColorMuted)), noteStart, sb.Length(), SpanTypes.ExclusiveExclusive);
        }
        if (term.Heard.Count > 0)
        {
            var heardStart = sb.Length();
            sb.Append(L.T("\n识别成 ") + string.Join("、", term.Heard));
            sb.SetSpan(new ForegroundColorSpan(new Color(ColorFaint)), heardStart, sb.Length(), SpanTypes.ExclusiveExclusive);
            sb.SetSpan(new RelativeSizeSpan(0.86f), heardStart, sb.Length(), SpanTypes.ExclusiveExclusive);
        }

        var tv = new TextView(ctx)
        {
            TextFormatted = sb,
            TextSize = 13.5f,
        };
        tv.SetTextColor(new Color(ColorText));
        tv.SetLineSpacing(0f, 1.3f);
        card.AddView(tv);
        return card;
    }

    private static View CreateMark(Context ctx, string style, float dp)
    {
        return style switch
        {
            "check" => MakeBadgeMark(ctx, ColorOnAir, "✓", dp),
            "warn" => MakeBadgeMark(ctx, ColorWarn, "!", dp),
            "todo" => MakeTodoBox(ctx, dp),
            _ => MakeDotMark(ctx, dp),
        };
    }

    private static View MakeDotMark(Context ctx, float dp)
    {
        var dot = new View(ctx);
        var d = new GradientDrawable();
        d.SetShape(ShapeType.Oval);
        d.SetColor(ColorAccent);
        dot.Background = d;
        dot.LayoutParameters = new FrameLayout.LayoutParams((int)(6 * dp), (int)(6 * dp))
        {
            TopMargin = (int)(7 * dp),
            LeftMargin = (int)(2 * dp),
        };
        return dot;
    }

    private static View MakeTodoBox(Context ctx, float dp)
    {
        var box = new View(ctx);
        var d = new GradientDrawable();
        d.SetCornerRadius(4 * dp);
        d.SetStroke((int)Math.Max(1, 1.5f * dp), new Color(ColorAccent));
        box.Background = d;
        box.LayoutParameters = new FrameLayout.LayoutParams((int)(15 * dp), (int)(15 * dp))
        {
            TopMargin = (int)(3 * dp),
        };
        return box;
    }

    private static View MakeBadgeMark(Context ctx, int fillColor, string glyph, float dp)
    {
        var tv = new TextView(ctx)
        {
            Text = glyph,
            TextSize = 10f,
            Gravity = GravityFlags.Center,
        };
        tv.SetTypeface(Typeface.DefaultBold, TypefaceStyle.Bold);
        tv.SetTextColor(Color.White);
        var d = new GradientDrawable();
        d.SetShape(ShapeType.Oval);
        d.SetColor(fillColor);
        tv.Background = d;
        tv.LayoutParameters = new FrameLayout.LayoutParams((int)(16 * dp), (int)(16 * dp))
        {
            TopMargin = (int)(2 * dp),
        };
        return tv;
    }

    private static TextView MakeLabel(Context ctx, string text, float dp, int bottomDp)
    {
        var tv = new TextView(ctx)
        {
            Text = text,
            TextSize = 12.5f,
        };
        tv.SetTypeface(Typeface.DefaultBold, TypefaceStyle.Bold);
        tv.SetTextColor(new Color(ColorAccent));
        tv.LayoutParameters = new LinearLayout.LayoutParams(ViewGroup.LayoutParams.WrapContent, ViewGroup.LayoutParams.WrapContent)
        {
            BottomMargin = (int)(bottomDp * dp),
        };
        return tv;
    }

    private static TextView MakeChip(Context ctx, string text, int fg, int bg, float dp, bool small)
    {
        var tv = new TextView(ctx)
        {
            Text = text,
            TextSize = small ? 11f : 12f,
        };
        tv.SetTypeface(Typeface.DefaultBold, TypefaceStyle.Bold);
        tv.SetTextColor(new Color(fg));
        tv.Background = MakeRounded(bg, 10 * dp);
        tv.SetPadding(
            (int)((small ? 7 : 9) * dp),
            (int)((small ? 2 : 3) * dp),
            (int)((small ? 7 : 9) * dp),
            (int)((small ? 2 : 3) * dp));
        return tv;
    }

    private static TextView MakeWashTag(Context ctx, string text, int fg, float dp)
    {
        var c = new Color(fg);
        var wash = Color.Argb(0x2E, c.R, c.G, c.B);
        var tv = new TextView(ctx)
        {
            Text = text,
            TextSize = 11.5f,
        };
        tv.SetTypeface(Typeface.DefaultBold, TypefaceStyle.Bold);
        tv.SetTextColor(c);
        tv.Background = MakeRounded(wash, 5 * dp);
        tv.SetPadding((int)(7 * dp), (int)(2 * dp), (int)(7 * dp), (int)(2 * dp));
        return tv;
    }

    private static LinearLayout CreateFlowRows(Context ctx, IReadOnlyList<View> children, int maxWidthPx, int hGapPx, int vGapPx)
    {
        var root = new LinearLayout(ctx) { Orientation = Orientation.Vertical };
        LinearLayout? currentRow = null;
        var rowWidth = 0;

        foreach (var child in children)
        {
            child.Measure(
                View.MeasureSpec.MakeMeasureSpec(0, MeasureSpecMode.Unspecified),
                View.MeasureSpec.MakeMeasureSpec(0, MeasureSpecMode.Unspecified));
            var childWidth = child.MeasuredWidth;

            if (currentRow == null || (rowWidth + hGapPx + childWidth > maxWidthPx && currentRow.ChildCount > 0))
            {
                currentRow = new LinearLayout(ctx) { Orientation = Orientation.Horizontal };
                currentRow.LayoutParameters = new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent)
                {
                    TopMargin = root.ChildCount > 0 ? vGapPx : 0,
                };
                root.AddView(currentRow);
                rowWidth = 0;
            }

            var lp = new LinearLayout.LayoutParams(ViewGroup.LayoutParams.WrapContent, ViewGroup.LayoutParams.WrapContent);
            if (currentRow.ChildCount > 0)
            {
                lp.LeftMargin = hGapPx;
                rowWidth += hGapPx;
            }
            child.LayoutParameters = lp;
            currentRow.AddView(child);
            rowWidth += childWidth;
        }

        return root;
    }

    private static int OwnerColor(string owner, IReadOnlyDictionary<int, string> names)
    {
        var m = Regex.Match(owner, @"(?:发言人|说话人)\s*(\d+)");
        if (m.Success && int.TryParse(m.Groups[1].Value, out var parsed))
            return SpeakerColor(parsed);
        foreach (var (number, name) in names)
        {
            if (name.Length > 0 && name == owner) return SpeakerColor(number);
        }
        return owner is "你" or "我" ? ColorOnAir : ColorAccent;
    }

    private static GradientDrawable MakeRounded(int color, float radiusPx)
    {
        var d = new GradientDrawable();
        d.SetColor(color);
        d.SetCornerRadius(radiusPx);
        return d;
    }
}
