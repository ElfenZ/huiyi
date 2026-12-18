using HuiYi.Localization;

namespace HuiYi.Speech;

/// The ways importing or transcribing a file or video link fails that the user can do something about.
public enum MediaFailure
{
    /// The file has no audio track (or one with no length).
    NoAudioTrack,
    /// The audio was read but no speech was recognized in it.
    NoSpeech,
    /// The text is not an http(s) link.
    InvalidLink,
    /// Windows: video links need FFmpeg on PATH.
    FfmpegMissing,
    /// Mac: this container needs FFmpeg to be read.
    FormatNeedsFfmpeg,
    /// The file could not be decoded; `Detail` is its extension.
    Unreadable,
    /// The site answered a video download with an HTTP error; `Detail` is the status code.
    DownloadHttp,
    /// The download worked but its audio could not be converted (FFmpeg trouble).
    AudioConversion,
    /// The video download failed for another reason.
    Download,
    /// Qwen Aligner's configured service could not be reached; `Detail` is its address.
    QwenAlignerUnreachable,
}

/// An import or transcription failure of a known kind. `Message` is fixed English, for the command-line tool (it never
/// holds a path or a link); the apps' import windows show `Localized`, the text they have always shown.
public sealed class MediaImportException(MediaFailure failure, string? detail = null)
    : InvalidOperationException(English(failure, detail))
{
    /// Which failure this is.
    public MediaFailure Failure { get; } = failure;

    /// The status code, file extension, or service address some failures mention.
    public string? Detail { get; } = detail;

    /// The message in the user's language, worked out each time it is read so a language switch shows.
    public string Localized => Failure switch
    {
        MediaFailure.NoAudioTrack => L.T("文件没有可识别的音轨"),
        MediaFailure.NoSpeech => L.T("文件中未识别到语音"),
        MediaFailure.InvalidLink => L.T("请输入有效的视频链接"),
        MediaFailure.FfmpegMissing => L.T("请先安装 FFmpeg 并将其加入 PATH，再导入视频链接"),
        MediaFailure.FormatNeedsFfmpeg => L.T("这种格式需要 FFmpeg 才能读取：在「终端」里运行 brew install ffmpeg 后再试"),
        MediaFailure.Unreadable => L.T("无法读取这个音频文件：") + Detail,
        MediaFailure.DownloadHttp => L.F("网站下载请求失败（HTTP {0}），请稍后重试或下载文件后导入", Detail ?? ""),
        MediaFailure.AudioConversion => L.T("音轨转换失败，请检查 FFmpeg 是否安装完整"),
        MediaFailure.QwenAlignerUnreachable => QwenAlignerMessage(Detail ?? "") + " " + L.T("网络恢复后，请重新开始转录。"),
        _ => L.T("视频下载失败，请检查链接或网络"),
    };

    public static string QwenAlignerMessage(string address) =>
        L.F("无法连接 Qwen Aligner 服务（{0}）。请确认当前网络能访问该地址，或改用本机 Qwen3-ASR 0.6B / Soniox 整份识别。", address);

    private static string English(MediaFailure failure, string? detail) => failure switch
    {
        MediaFailure.NoAudioTrack => "the file has no audio track",
        MediaFailure.NoSpeech => "no speech was recognized in the file",
        MediaFailure.InvalidLink => "not a valid video link",
        MediaFailure.FfmpegMissing => "video links need FFmpeg installed and on PATH",
        MediaFailure.FormatNeedsFfmpeg => "this format needs FFmpeg (brew install ffmpeg)",
        MediaFailure.Unreadable => "could not read this audio file" + (detail is { Length: > 0 } ext ? $" ({ext})" : ""),
        MediaFailure.DownloadHttp => $"video download failed (HTTP {detail})",
        MediaFailure.AudioConversion => "audio conversion failed; check the FFmpeg installation",
        MediaFailure.QwenAlignerUnreachable => "Qwen Aligner service is unreachable",
        _ => "video download failed; check the link or network",
    };
}
