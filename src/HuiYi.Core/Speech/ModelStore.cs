using HuiYi.Localization;
using System.Security.Cryptography;

namespace HuiYi.Speech;

public enum AsrModel
{
    SenseVoice,
    WhisperSmall,
}

public static class AsrModels
{
    public static AsrModel Parse(string? id) => id?.Trim().ToLowerInvariant() switch
    {
        "whisper-small" or "whisper_small" or "whispersmall" => AsrModel.WhisperSmall,
        _ => AsrModel.SenseVoice,
    };

    public static string IdOf(AsrModel model) => model switch
    {
        AsrModel.WhisperSmall => "whisper-small",
        _ => "sensevoice",
    };
}

/// The on-device models: SenseVoice (speech recognition for zh/en/ja/ko/yue, k2-fsa, Apache-2.0),
/// optional Whisper multilingual models (99 languages, MIT), Silero VAD (MIT), and CAM++ voiceprints.
/// Downloaded on first use, never bundled, each checked against a pinned SHA-256 before use.
/// Hugging Face first, then its mirror for networks that can't reach it.
public sealed class ModelStore
{
    /// `Also`: the same model as published again upstream (re-exported, same weights), any of which
    /// is accepted: the hosts serve only the latest, so pinning one alone fails every new install.
    public sealed record ModelFile(string RelativePath, string[] Urls, long Size, string Sha256, params (long Size, string Sha256)[] Also)
    {
        public IEnumerable<(long Size, string Sha256)> Versions => Also.Prepend((Size, Sha256));
        public bool Fits(long length) => Versions.Any(v => v.Size == length);
        public bool Matches(long length, string sha256) => Versions.Any(v => v.Size == length && v.Sha256 == sha256);
    }

    private const string SenseVoice = "csukuangfj/sherpa-onnx-sense-voice-zh-en-ja-ko-yue-2024-07-17/resolve/main/";
    private const string WhisperSmall = "csukuangfj/sherpa-onnx-whisper-small/resolve/main/";

    public static readonly ModelFile[] WhisperSmallFiles =
    [
        new("whisper-small/small-encoder.int8.onnx",
            [$"https://huggingface.co/{WhisperSmall}small-encoder.int8.onnx", $"https://hf-mirror.com/{WhisperSmall}small-encoder.int8.onnx"],
            112_442_483, "4cbe7b22fa9026b843b60a68640c747de05bafb1a11b57edc0e66c232d9f33a9"),
        new("whisper-small/small-decoder.int8.onnx",
            [$"https://huggingface.co/{WhisperSmall}small-decoder.int8.onnx", $"https://hf-mirror.com/{WhisperSmall}small-decoder.int8.onnx"],
            262_226_114, "acad50b5c782696e91b55914cc5ab4f756f1532f76e22aa6fc615f39fb69a8ee"),
        new("whisper-small/small-tokens.txt",
            [$"https://huggingface.co/{WhisperSmall}small-tokens.txt", $"https://hf-mirror.com/{WhisperSmall}small-tokens.txt"],
            816_730, "b34b360dbb493e781e479794586d661700670d65564001f23024971d1f2fa126"),
    ];

    public static readonly ModelFile[] Files =
    [
        new("sense-voice/model.int8.onnx",
            [$"https://huggingface.co/{SenseVoice}model.int8.onnx", $"https://hf-mirror.com/{SenseVoice}model.int8.onnx"],
            239_233_841, "c71f0ce00bec95b07744e116345e33d8cbbe08cef896382cf907bf4b51a2cd51"),
        new("sense-voice/tokens.txt",
            [$"https://huggingface.co/{SenseVoice}tokens.txt", $"https://hf-mirror.com/{SenseVoice}tokens.txt"],
            315_894, "f449eb28dc567533d7fa59be34e2abca8784f771850c78a47fb731a31429a1dc"),
        // Silero VAD from Hugging Face, so the mirror serves the very same file.
        new("silero_vad.onnx",
            ["https://huggingface.co/csukuangfj/vad/resolve/main/silero_vad.onnx",
             "https://hf-mirror.com/csukuangfj/vad/resolve/main/silero_vad.onnx"],
            1_807_522, "a35ebf52fd3ce5f1469b2a36158dba761bc47b973ea3382b3186ca15b1f5af28"),
        // Voiceprints for telling speakers apart: 3D-Speaker CAM++, trained on ~200k Chinese speakers
        // (Apache-2.0). Cicada's WeSpeaker model (English VoxCeleb) put two Chinese hosts of a
        // Bilibili interview into one voice at every threshold; CAM++ told them apart (huiyi-cli speakers).
        new(SpeakerFile,
            [$"https://github.com/k2-fsa/sherpa-onnx/releases/download/speaker-recongition-models/{SpeakerFile}",
             $"https://hf-mirror.com/csukuangfj/speaker-embedding-models/resolve/main/{SpeakerFile}"],
            28_281_139, "e6af4d4c444f3dab01d991bb9b7d5af98eb979e329f6c8880a19d5553561ed25",
            // The November 2026 re-export changed only AveragePool's count_include_pad flag; its
            // voiceprints equal the earlier file's (1.0000 on 120 clips), so voices kept from it still match.
            (28_281_138, "f682b514c05d947ee3fa91cd6ec6c5c7543479a128373fa29b1faedccd21fd11")),
    ];

    private const string SpeakerFile = "3dspeaker_speech_campplus_sv_zh-cn_16k-common.onnx";

    public string Root { get; }
    /// When true, tries China mirror hosts (e.g. hf-mirror.com) before official Hugging Face / GitHub hosts.
    public bool PreferChinaMirror { get; set; } = true;
    public ModelStore(string? root = null) => Root = root ?? Paths.Models;

    public static bool IsChinaMirrorUrl(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri)) return false;
        var host = uri.Host;
        return host.Equals("hf-mirror.com", StringComparison.OrdinalIgnoreCase)
            || host.EndsWith(".hf-mirror.com", StringComparison.OrdinalIgnoreCase)
            || host.Equals("modelscope.cn", StringComparison.OrdinalIgnoreCase)
            || host.EndsWith(".modelscope.cn", StringComparison.OrdinalIgnoreCase);
    }

    /// Orders candidate download URLs so the preferred channel is tried first while keeping all others as fallback.
    public static string[] OrderUrls(string[] urls, bool preferChinaMirror) =>
        preferChinaMirror
            ? urls.OrderByDescending(IsChinaMirrorUrl).ToArray()
            : urls.OrderBy(IsChinaMirrorUrl).ToArray();

    public string PathOf(string relative) => Path.Combine(Root, relative.Replace('/', Path.DirectorySeparatorChar));
    public string SenseVoiceModel => PathOf("sense-voice/model.int8.onnx");
    public string SenseVoiceTokens => PathOf("sense-voice/tokens.txt");
    public string WhisperSmallEncoder => PathOf("whisper-small/small-encoder.int8.onnx");
    public string WhisperSmallDecoder => PathOf("whisper-small/small-decoder.int8.onnx");
    public string WhisperSmallTokens => PathOf("whisper-small/small-tokens.txt");
    public string Vad => PathOf("silero_vad.onnx");
    public string Speaker => PathOf(SpeakerFile);

    public static IReadOnlyList<ModelFile> FilesFor(AsrModel model) => model switch
    {
        AsrModel.WhisperSmall => [.. WhisperSmallFiles, .. Files.Where(f => !f.RelativePath.StartsWith("sense-voice/", StringComparison.Ordinal))],
        _ => Files,
    };

    public long TotalBytes => Files.Sum(f => f.Size);
    public long TotalBytesFor(AsrModel model) => FilesFor(model).Sum(f => f.Size);

    /// Present with the right size; the hash is checked once after download and remembered.
    public bool Ready => IsReady(AsrModel.SenseVoice);
    public bool IsReady(AsrModel model) => FilesFor(model).All(f => new FileInfo(PathOf(f.RelativePath)) is { Exists: true } i && f.Fits(i.Length)
                                                                    && File.Exists(PathOf(f.RelativePath) + ".ok"));

    /// Downloads what is missing. `progress` gets (bytes done, bytes total).
    public Task Download(IProgress<(long Done, long Total)>? progress, CancellationToken ct) =>
        Download(AsrModel.SenseVoice, progress, ct, PreferChinaMirror);

    /// Downloads what is missing using the specified channel preference (China mirror first vs official first).
    public Task Download(IProgress<(long Done, long Total)>? progress, CancellationToken ct, bool preferChinaMirror) =>
        Download(AsrModel.SenseVoice, progress, ct, preferChinaMirror);

    /// Downloads all required files for the chosen ASR model (including shared VAD & voiceprint models).
    public async Task Download(AsrModel model, IProgress<(long Done, long Total)>? progress, CancellationToken ct, bool? preferChinaMirror = null)
    {
        var mirror = preferChinaMirror ?? PreferChinaMirror;
        var files = FilesFor(model);
        var totalBytes = files.Sum(f => f.Size);
        using var http = new HttpClient { Timeout = Timeout.InfiniteTimeSpan };
        http.DefaultRequestHeaders.UserAgent.ParseAdd("HuiYi/0.1");
        long doneBefore = 0;
        foreach (var f in files)
        {
            var target = PathOf(f.RelativePath);
            if (new FileInfo(target) is { Exists: true } info && f.Fits(info.Length) && File.Exists(target + ".ok"))
            {
                doneBefore += f.Size;
                progress?.Report((doneBefore, totalBytes));
                continue;
            }
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            // A file already there (put by hand, or from before) only needs its hash checked.
            if (File.Exists(target) && new FileInfo(target).Length is var have && f.Fits(have)
                && await Sha256Of(target, ct) is var haveHash && f.Matches(have, haveHash))
            {
                await File.WriteAllTextAsync(target + ".ok", haveHash, ct);
                doneBefore += f.Size;
                progress?.Report((doneBefore, totalBytes));
                continue;
            }
            Exception? last = null;
            var ok = false;
            foreach (var url in OrderUrls(f.Urls, mirror))
            {
                try
                {
                    var part = target + ".part";
                    using var headerCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    headerCts.CancelAfter(TimeSpan.FromSeconds(15));
                    using (var resp = await http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, headerCts.Token))
                    {
                        resp.EnsureSuccessStatusCode();
                        await using var src = await resp.Content.ReadAsStreamAsync(ct);
                        await using var dst = File.Create(part);
                        var buffer = new byte[1 << 16];
                        long got = 0;
                        int n;
                        while ((n = await src.ReadAsync(buffer, ct)) > 0)
                        {
                            await dst.WriteAsync(buffer.AsMemory(0, n), ct);
                            got += n;
                            progress?.Report((doneBefore + got, totalBytes));
                        }
                    }
                    var hash = await Sha256Of(part, ct);
                    var length = new FileInfo(part).Length;
                    if (!f.Matches(length, hash)) throw new InvalidDataException($"checksum mismatch for {f.RelativePath}: {length} bytes, {hash}");
                    File.Move(part, target, true);
                    await File.WriteAllTextAsync(target + ".ok", hash, ct);
                    ok = true;
                    Log.Debug($"models: {f.RelativePath} downloaded from {new Uri(url).Host}");
                    break;
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
                catch (Exception e)
                {
                    last = e;
                    Log.Debug($"models: {f.RelativePath} from {new Uri(url).Host} failed: {e.Message}");
                }
            }
            if (!ok) throw new IOException(L.F("下载 {0} 失败", f.RelativePath), last);
            doneBefore += f.Size;
        }
    }

    private static async Task<string> Sha256Of(string file, CancellationToken ct)
    {
        await using var s = File.OpenRead(file);
        return Convert.ToHexString(await SHA256.HashDataAsync(s, ct)).ToLowerInvariant();
    }
}
