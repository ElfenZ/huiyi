using HuiYi.Localization;
using System.Security.Cryptography;

namespace HuiYi.Speech;

public enum AsrModel
{
    SenseVoice,
    WhisperBase,
    WhisperSmall,
    Qwen3Asr06B,
    Qwen3Asr17B,
}

public sealed record AsrModelInfo(AsrModel Model, string Id, string NameKey, string DescKey, long EngineBytes, bool IsMultilingual);

public static class AsrModels
{
    /// Shared catalog, including models that must still resolve in old settings and on other platforms.
    public static readonly AsrModelInfo[] All =
    [
        new(AsrModel.SenseVoice, "sensevoice", "SenseVoice（默认）", "中/英/日/韩/粤首选 · 标点完整、极速实时 · 约 240 MB", 239_549_735, false),
        new(AsrModel.WhisperBase, "whisper-base", "Whisper Base（多语轻量）", "适合俄/德/法等小语种 · 轻量较快（手机推荐）· 约 160 MB", 160_609_290, true),
        new(AsrModel.WhisperSmall, "whisper-small", "Whisper Small（多语高精度）", "适合俄/德/法等小语种 · 精度更高（电脑推荐）· 约 375 MB", 375_485_327, true),
        new(AsrModel.Qwen3Asr06B, "qwen3-asr-0.6b", "Qwen3-ASR 0.6B", "本机多语转录，实时只显示终稿 · 约 987 MB", 987_015_347, true),
        new(AsrModel.Qwen3Asr17B, "qwen3-asr-1.7b", "Qwen3-ASR 1.7B", "本机多语转录，内存占用较高 · 约 2.4 GB", 2_404_222_421, true),
    ];

    public static AsrModel Parse(string? id) => id?.Trim().ToLowerInvariant() switch
    {
        "whisper-base" or "whisper_base" or "whisperbase" => AsrModel.WhisperBase,
        "whisper-small" or "whisper_small" or "whispersmall" => AsrModel.WhisperSmall,
        "qwen3-asr-0.6b" => AsrModel.Qwen3Asr06B,
        "qwen3-asr-1.7b" => AsrModel.Qwen3Asr17B,
        _ => AsrModel.SenseVoice,
    };

    public static string IdOf(AsrModel model) => model switch
    {
        AsrModel.WhisperBase => "whisper-base",
        AsrModel.WhisperSmall => "whisper-small",
        AsrModel.Qwen3Asr06B => "qwen3-asr-0.6b",
        AsrModel.Qwen3Asr17B => "qwen3-asr-1.7b",
        _ => "sensevoice",
    };

    public static bool IsQwen(AsrModel model) => model is AsrModel.Qwen3Asr06B or AsrModel.Qwen3Asr17B;
    public static bool IsWhisper(AsrModel model) => model is AsrModel.WhisperBase or AsrModel.WhisperSmall;
    public static AsrModelInfo InfoOf(AsrModel model) => All.First(m => m.Model == model);
}

/// The on-device models: SenseVoice (speech recognition for zh/en/ja/ko/yue, k2-fsa, Apache-2.0),
/// optional Whisper multilingual models (99 languages, MIT), Silero VAD (MIT), and CAM++ voiceprints.
/// Downloaded on first use, never bundled, each checked against a pinned SHA-256 before use.
/// Hugging Face first, then its mirror for networks that can't reach it.
public sealed partial class ModelStore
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
    private const string WhisperBase = "csukuangfj/sherpa-onnx-whisper-base/resolve/main/";
    private const string WhisperSmall = "csukuangfj/sherpa-onnx-whisper-small/resolve/main/";

    public static readonly ModelFile[] WhisperBaseFiles =
    [
        new("whisper-base/base-encoder.int8.onnx",
            [$"https://huggingface.co/{WhisperBase}base-encoder.int8.onnx", $"https://hf-mirror.com/{WhisperBase}base-encoder.int8.onnx"],
            29_120_534, "0b8fb1304b6109976038efff5ace81720e00386f3ff6b54ee8c75291ca0a1e11"),
        new("whisper-base/base-decoder.int8.onnx",
            [$"https://huggingface.co/{WhisperBase}base-decoder.int8.onnx", $"https://hf-mirror.com/{WhisperBase}base-decoder.int8.onnx"],
            130_672_026, "9759d217388a01b3a4c7c15533201067b48ae819c4daafc8624e64b9409dc02d"),
        new("whisper-base/base-tokens.txt",
            [$"https://huggingface.co/{WhisperBase}base-tokens.txt", $"https://hf-mirror.com/{WhisperBase}base-tokens.txt"],
            816_730, "b34b360dbb493e781e479794586d661700670d65564001f23024971d1f2fa126"),
    ];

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
    public string WhisperBaseEncoder => PathOf("whisper-base/base-encoder.int8.onnx");
    public string WhisperBaseDecoder => PathOf("whisper-base/base-decoder.int8.onnx");
    public string WhisperBaseTokens => PathOf("whisper-base/base-tokens.txt");
    public string WhisperSmallEncoder => PathOf("whisper-small/small-encoder.int8.onnx");
    public string WhisperSmallDecoder => PathOf("whisper-small/small-decoder.int8.onnx");
    public string WhisperSmallTokens => PathOf("whisper-small/small-tokens.txt");
    public string Vad => PathOf("silero_vad.onnx");
    public string Speaker => PathOf(SpeakerFile);

    /// Only the ASR-specific model files (excluding shared Silero VAD and CAM++ voiceprint models).
    public static IReadOnlyList<ModelFile> AsrFilesOf(AsrModel model) => model switch
    {
        AsrModel.WhisperBase => WhisperBaseFiles,
        AsrModel.WhisperSmall => WhisperSmallFiles,
        AsrModel.Qwen3Asr06B => Qwen06BFiles,
        AsrModel.Qwen3Asr17B => Qwen17BFiles,
        _ => Files.Where(f => f.RelativePath.StartsWith("sense-voice/", StringComparison.Ordinal)).ToArray(),
    };

    public static IReadOnlyList<ModelFile> FilesFor(AsrModel model) => model == AsrModel.SenseVoice ? Files :
        [.. AsrFilesOf(model), .. Files.Where(f => !f.RelativePath.StartsWith("sense-voice/", StringComparison.Ordinal))];

    public long TotalBytes => Files.Sum(f => f.Size);
    public long TotalBytesFor(AsrModel model) => FilesFor(model).Sum(f => f.Size);

    /// Verified bytes already present on disk for a given ASR model (including shared files).
    public long VerifiedBytesFor(AsrModel model)
    {
        long verified = 0;
        foreach (var f in FilesFor(model))
        {
            var path = PathOf(f.RelativePath);
            if (new FileInfo(path) is { Exists: true } i && f.Fits(i.Length) && File.Exists(path + ".ok"))
                verified += f.Size;
        }
        return verified;
    }

    /// Present with the right size; the hash is checked once after download and remembered.
    public bool Ready => IsReady(AsrModel.SenseVoice);
    public bool IsAsrReady(AsrModel model) => AsrFilesOf(model).All(Verified);
    public bool IsVadReady => Verified(Files.First(f => f.RelativePath == "silero_vad.onnx"));
    public bool IsSpeakerReady => Verified(Files.First(f => f.RelativePath == SpeakerFile));
    private bool Verified(ModelFile file)
    {
        var path = PathOf(file.RelativePath);
        return new FileInfo(path) is { Exists: true } info && file.Fits(info.Length) && File.Exists(path + ".ok");
    }
    public bool IsReady(AsrModel model) => FilesFor(model).All(Verified);

    /// Ensures only the lightweight (~1.8 MB) Silero VAD model is present, for remote ASR mode without local ASR weights.
    public Task EnsureVadAsync(IProgress<(long Done, long Total)>? progress = null, CancellationToken ct = default)
    {
        var vadFiles = Files.Where(f => f.RelativePath == "silero_vad.onnx").ToArray();
        return DownloadFilesAsync(vadFiles, progress, ct, PreferChinaMirror);
    }

    /// Deletes only the ASR-specific files for `model`, keeping shared VAD & voiceprint models intact.
    public void DeleteAsr(AsrModel model)
    {
        foreach (var f in AsrFilesOf(model))
        {
            var path = PathOf(f.RelativePath);
            foreach (var p in new[] { path, path + ".ok", path + ".part" })
                try { if (File.Exists(p)) File.Delete(p); } catch { }
        }
    }

    /// Downloads what is missing. `progress` gets (bytes done, bytes total).
    public Task Download(IProgress<(long Done, long Total)>? progress, CancellationToken ct) =>
        Download(AsrModel.SenseVoice, progress, ct, PreferChinaMirror);

    /// Downloads what is missing using the specified channel preference (China mirror first vs official first).
    public Task Download(IProgress<(long Done, long Total)>? progress, CancellationToken ct, bool preferChinaMirror) =>
        Download(AsrModel.SenseVoice, progress, ct, preferChinaMirror);

    /// Downloads all required files for the chosen ASR model (including shared VAD & voiceprint models).
    /// Windows refuses retired models before any request; their pinned files remain readable.
    public Task Download(AsrModel model, IProgress<(long Done, long Total)>? progress, CancellationToken ct, bool? preferChinaMirror = null) =>
        OperatingSystem.IsWindows() && !AsrModelPolicy.IsOffered(model)
            ? Task.FromException(new InvalidOperationException(L.F("{0} 已不再提供下载。", L.T(AsrModels.InfoOf(model).NameKey))))
            : DownloadFilesAsync(FilesFor(model), progress, ct, preferChinaMirror ?? PreferChinaMirror, AsrModels.IsQwen(model));

    private async Task DownloadFilesAsync(IReadOnlyList<ModelFile> files, IProgress<(long Done, long Total)>? progress, CancellationToken ct, bool mirror, bool allowQwenResume = false)
    {
        var totalBytes = files.Sum(f => f.Size);
        using var http = new HttpClient { Timeout = Timeout.InfiniteTimeSpan };
        http.DefaultRequestHeaders.UserAgent.ParseAdd("HuiYi/0.1");
        long doneBefore = 0;
        foreach (var f in files)
        {
            await EnsureVerifiedFileAsync(http, f with { Urls = OrderUrls(f.Urls, mirror).ToArray() }, PathOf(f.RelativePath),
                got => progress?.Report((doneBefore + got, totalBytes)), ct,
                resume: allowQwenResume && f.Size > QwenDownloadChunk, bustRangeCache: allowQwenResume);
            doneBefore += f.Size;
        }
    }

    /// Download to a resumable staging file and verify the pinned length and SHA-256 before publishing.
    public static async Task EnsureVerifiedFileAsync(HttpClient http, ModelFile f, string target,
        Action<long>? progress, CancellationToken ct, bool resume = true, bool bustRangeCache = false)
    {
        ct.ThrowIfCancellationRequested();
        if (new FileInfo(target) is { Exists: true } info && f.Fits(info.Length))
        {
            if (File.Exists(target + ".ok") || f.Matches(info.Length, await Sha256Of(target, ct)))
            {
                if (!File.Exists(target + ".ok")) await File.WriteAllTextAsync(target + ".ok", f.Sha256, ct);
                progress?.Invoke(f.Size);
                return;
            }
        }
        Directory.CreateDirectory(Path.GetDirectoryName(target)!);
        Exception? last = null;
        foreach (var url in f.Urls)
        {
            var part = target + ".part";
            try
            {
                if (resume)
                    await DownloadRanges(http, url, part, f.Size, got => progress?.Invoke(got), ct, bustRangeCache);
                else
                {
                    using var resp = await GetModelResponse(http, url, null, ct);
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
                        progress?.Invoke(got);
                    }
                }
                var hash = await Sha256Of(part, ct);
                var length = new FileInfo(part).Length;
                if (!f.Matches(length, hash))
                {
                    File.Delete(part);
                    throw new InvalidDataException($"checksum mismatch for {f.RelativePath}: {length} bytes, {hash}");
                }
                ct.ThrowIfCancellationRequested();
                File.Move(part, target, true);
                await File.WriteAllTextAsync(target + ".ok", hash, ct);
                progress?.Invoke(f.Size);
                Log.Debug($"download: {f.RelativePath} downloaded from {new Uri(url).Host}");
                return;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (Exception e)
            {
                last = e;
                Log.Debug($"download: {f.RelativePath} from {new Uri(url).Host} failed ({e.GetType().Name})");
            }
        }
        throw new IOException(L.F("下载 {0} 失败", f.RelativePath), last);
    }

    private static async Task<string> Sha256Of(string file, CancellationToken ct)
    {
        await using var s = File.OpenRead(file);
        return Convert.ToHexString(await SHA256.HashDataAsync(s, ct)).ToLowerInvariant();
    }
}
