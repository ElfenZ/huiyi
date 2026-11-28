using Android.Content;
using Android.Graphics;
using Android.Runtime;
using Android.Text;
using Android.Util;
using AndroidX.AppCompat.Widget;
using HuiYi.Localization;

namespace HuiYi.App.UI;

/// TextView that highlights glossary-corrected phrases with an indigo dashed underline matching desktop SelectableText.
[Register("io.github.lingyichen.huiyi.UI.GlossaryTextView")]
public sealed class GlossaryTextView : AppCompatTextView
{
    private Paint? dashPaint;
    private Android.Graphics.Path? dashPath;

    public GlossaryTextView(Context context) : base(context) { }

    public GlossaryTextView(Context context, IAttributeSet? attrs) : base(context, attrs) { }

    public GlossaryTextView(Context context, IAttributeSet? attrs, int defStyleAttr)
        : base(context, attrs, defStyleAttr) { }

    private GlossaryTextView(IntPtr javaReference, JniHandleOwnership transfer)
        : base(javaReference, transfer) { }

    public string? FixesSummary { get; private set; }

    public void SetTranscriptText(string text, IReadOnlyList<LineFix>? fixes)
    {
        var marks = fixes?.Where(m => m.To.Length > 0)
            .OrderByDescending(m => m.To.Length)
            .ToList();

        if (marks is not { Count: > 0 })
        {
            FixesSummary = null;
            Text = text;
            return;
        }

        var spannable = new SpannableString(text);
        var descriptions = new List<string>();
        var i = 0;
        while (i < text.Length)
        {
            var hit = marks.FirstOrDefault(m => string.CompareOrdinal(text, i, m.To, 0, m.To.Length) == 0);
            if (hit == null)
            {
                i++;
                continue;
            }

            var froms = string.Join("、", marks.Where(m => m.To == hit.To).Select(m => m.From).Distinct());
            spannable.SetSpan(new GlossaryFixSpan(), i, i + hit.To.Length, SpanTypes.ExclusiveExclusive);
            var desc = L.F("识别为「{0}」，已按词库改成「{1}」", froms, hit.To);
            if (!descriptions.Contains(desc)) descriptions.Add(desc);
            i += hit.To.Length;
        }

        FixesSummary = descriptions.Count > 0 ? string.Join("\n", descriptions) : null;
        TextFormatted = spannable;
    }

    protected override void OnDraw(Canvas canvas)
    {
        base.OnDraw(canvas);
        if (TextFormatted is not ISpanned spanned || Layout is not { } layout) return;

        var spans = spanned.GetSpans(0, spanned.Length(), Java.Lang.Class.FromType(typeof(GlossaryFixSpan)));
        if (spans == null || spans.Length == 0) return;

        var dp = Resources?.DisplayMetrics?.Density ?? 1f;
        if (dashPaint == null)
        {
            dashPaint = new global::Android.Graphics.Paint(PaintFlags.AntiAlias)
            {
                Color = Color.Rgb(0x7E, 0x8B, 0xFF),
                StrokeWidth = 1.5f * dp,
            };
            dashPaint.SetStyle(global::Android.Graphics.Paint.Style.Stroke);
            dashPaint.SetPathEffect(new DashPathEffect([3f * dp, 2.5f * dp], 0f));
        }
        dashPath ??= new Android.Graphics.Path();

        canvas.Save();
        canvas.Translate(TotalPaddingLeft, TotalPaddingTop);

        foreach (var spanObj in spans)
        {
            var spanStart = spanned.GetSpanStart(spanObj);
            var spanEnd = spanned.GetSpanEnd(spanObj);
            if (spanStart < 0 || spanEnd <= spanStart) continue;

            var startLine = layout.GetLineForOffset(spanStart);
            var endLine = layout.GetLineForOffset(spanEnd);
            for (var line = startLine; line <= endLine; line++)
            {
                var segStart = line == startLine ? spanStart : layout.GetLineStart(line);
                var lineVisibleEnd = layout.GetLineVisibleEnd(line);
                var segEnd = line == endLine ? Math.Min(spanEnd, lineVisibleEnd) : lineVisibleEnd;
                if (segEnd <= segStart) continue;

                var x1 = layout.GetPrimaryHorizontal(segStart);
                var x2 = segEnd >= lineVisibleEnd
                    ? (layout.GetParagraphDirection(line) < 0 ? layout.GetLineLeft(line) : layout.GetLineRight(line))
                    : layout.GetPrimaryHorizontal(segEnd);

                var left = Math.Min(x1, x2);
                var right = Math.Max(x1, x2);
                if (right - left < 1f) continue;

                var y = layout.GetLineBaseline(line) + 2.5f * dp;
                dashPath.Reset();
                dashPath.MoveTo(left, y);
                dashPath.LineTo(right, y);
                canvas.DrawPath(dashPath, dashPaint);
            }
        }

        canvas.Restore();
    }

    private sealed class GlossaryFixSpan : Java.Lang.Object
    {
    }
}
