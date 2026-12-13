using System.Text.RegularExpressions;

namespace HuiYi.Speech;

/// What both desktop apps make of yt-dlp's failures when importing a video link.
public static class VideoLinkErrors
{
    /// Some Bilibili proxy exits get 412 while the same public video works directly: try once without the proxy.
    public static bool ShouldRetryDirect(Uri uri, string error) =>
        (uri.Host.Equals("bilibili.com", StringComparison.OrdinalIgnoreCase)
         || uri.Host.EndsWith(".bilibili.com", StringComparison.OrdinalIgnoreCase)
         || uri.Host.Equals("b23.tv", StringComparison.OrdinalIgnoreCase))
        && Regex.IsMatch(error, @"\b(?:HTTP Error|HTTP|server)\D{0,8}412\b", RegexOptions.IgnoreCase);

    /// A message for the user that never repeats the (possibly private) link.
    public static string FailureMessage(string error) => Failure(error).Localized;

    /// What yt-dlp's error output means, as the exception the download throws; it never repeats the link.
    public static MediaImportException Failure(string error)
    {
        var status = Regex.Match(error, @"\bHTTP(?: Error)?\s+(\d{3})\b", RegexOptions.IgnoreCase);
        if (status.Success) return new MediaImportException(MediaFailure.DownloadHttp, status.Groups[1].Value);
        if (error.Contains("ffmpeg", StringComparison.OrdinalIgnoreCase) || error.Contains("ffprobe", StringComparison.OrdinalIgnoreCase))
            return new MediaImportException(MediaFailure.AudioConversion);
        return new MediaImportException(MediaFailure.Download);
    }
}
