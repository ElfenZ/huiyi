using System.Globalization;
using HuiYi.Localization;

namespace HuiYi;

public static class MeetingFileName
{
    private static readonly char[] InvalidNameChars = Path.GetInvalidFileNameChars().Concat("<>:\"/\\|?*").Distinct().ToArray();

    public static string Create(DateTime startedAt, string? title, string extension)
    {
        var date = startedAt.ToLocalTime().ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        return WithSuffix(title, $"_{date}{extension}");
    }

    internal static string ForDraft(string title, string draftLabel, string extension) =>
        WithSuffix(title, $"-{draftLabel}{extension}");

    private static string WithSuffix(string? title, string suffix)
    {
        var clean = new string((title ?? "").Where(c => !char.IsControl(c) && !InvalidNameChars.Contains(c)).ToArray())
            .Trim().TrimEnd('.', ' ');
        const int maxTitleLength = 100;
        if (clean.Length > maxTitleLength)
        {
            var elements = StringInfo.GetTextElementEnumerator(clean);
            var end = 0;
            while (elements.MoveNext())
            {
                var next = elements.ElementIndex + elements.GetTextElement().Length;
                if (next > maxTitleLength) break;
                end = next;
            }
            clean = clean[..end].TrimEnd('.', ' ');
        }
        var filename = $"{(clean.Length > 0 ? clean : L.T("未命名会议"))}{suffix}";
        // Even with a suffix, a dot in the title can leave a Windows device name (e.g. AUX.report).
        var dot = filename.IndexOf('.');
        var firstPart = (dot < 0 ? filename : filename[..dot]).TrimEnd().ToUpperInvariant();
        var reserved = firstPart is "CON" or "PRN" or "AUX" or "NUL"
            || firstPart.Length == 4 && (firstPart.StartsWith("COM", StringComparison.Ordinal) || firstPart.StartsWith("LPT", StringComparison.Ordinal))
                && "123456789¹²³".Contains(firstPart[3]);
        return reserved ? "_" + filename : filename;
    }

    public static string Numbered(string filename, int number) =>
        FormattableString.Invariant($"{Path.GetFileNameWithoutExtension(filename)} ({number}){Path.GetExtension(filename)}");
}
