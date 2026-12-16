using System.Security.Cryptography;
using System.Text.Json;

namespace EchoCompare;

internal sealed record CapturePhase(string Id, int StartSeconds, int EndSeconds);
internal sealed record FailedScreening(string[] Reasons, CapturePhase[] Phases);

internal sealed record CaptureManifest(int SamplesPerTrack, string RenderSha256, string MicSha256, FailedScreening? Diagnostic)
{
    public static CaptureManifest? Read(string directory, bool fixture, bool diagnosticOnly)
    {
        try
        {
            using var stream = LocalFiles.OpenRead(Path.Combine(directory, "diagnostic.json"));
            if (stream.Length > 8 * 1024 * 1024)
                throw new InvalidDataException("diagnostic.json 超过 8 MiB。");
            using var document = JsonDocument.Parse(stream);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object || !IsTrue(root, "captureComplete"))
                throw new InvalidDataException("diagnostic.json 必须明确标记 captureComplete 为 true。");
            if (diagnosticOnly)
            {
                if (!root.TryGetProperty("synthetic", out var synthetic) || synthetic.ValueKind != JsonValueKind.False)
                    throw new InvalidDataException("--diagnostic-only 仅接受明确标记 synthetic 为 false 的真实采样。");
                if (!root.TryGetProperty("screeningPassed", out var passed) || passed.ValueKind != JsonValueKind.False)
                    throw new InvalidDataException("--diagnostic-only 仅接受明确标记 screeningPassed 为 false 的采样。");
                if (!root.TryGetProperty("stopReason", out var stop) || stop.ValueKind != JsonValueKind.String ||
                    stop.GetString() != "completed" || (root.TryGetProperty("error", out var error) && error.ValueKind != JsonValueKind.Null))
                    throw new InvalidDataException("--diagnostic-only 不接受提前停止或采集出错的目录。");
            }
            else if (!IsTrue(root, "screeningPassed"))
                throw new InvalidDataException("diagnostic.json 必须明确标记 captureComplete 和 screeningPassed 均为 true。");
            if (!fixture && IsTrue(root, "synthetic"))
                throw new InvalidDataException("合成清单仅能用 --fixture 运行。");
            if (!root.TryGetProperty("timeline", out var timeline) || timeline.ValueKind != JsonValueKind.Object ||
                !timeline.TryGetProperty("samplesPerTrack", out var count) || count.ValueKind != JsonValueKind.Number ||
                !count.TryGetInt32(out var samples) || samples <= 0 || samples > Wav.MaxSamples)
                throw new InvalidDataException($"diagnostic.json 的 timeline.samplesPerTrack 必须是正整数，且不超过 {Wav.MaxDurationSeconds} 秒的样本数。");
            var diagnostic = diagnosticOnly ? ReadDiagnostic(root, samples) : null;
            return new(samples, ReadHash(root, "renderSha256"), ReadHash(root, "micSha256"), diagnostic);
        }
        catch (FileNotFoundException) when (fixture) { return null; }
        catch (FileNotFoundException)
        {
            throw new InvalidDataException("缺少已完整发布的 diagnostic.json；裸 WAV 仅能用 --fixture 运行，不作为实录证据。");
        }
        catch (JsonException) { throw new InvalidDataException("diagnostic.json 不完整或不是有效 JSON。"); }
    }

    private static FailedScreening ReadDiagnostic(JsonElement root, int samples)
    {
        if (!root.TryGetProperty("reasons", out var reasons) || reasons.ValueKind != JsonValueKind.Array || reasons.GetArrayLength() == 0 ||
            reasons.EnumerateArray().Any(reason => reason.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(reason.GetString())))
            throw new InvalidDataException("diagnostic.json 缺少原始初筛失败原因。");
        if (!root.TryGetProperty("plannedPhases", out var phases) || phases.ValueKind != JsonValueKind.Array)
            throw new InvalidDataException("diagnostic.json 缺少 plannedPhases 时间窗。");
        var windows = new List<CapturePhase>();
        var previousEnd = 0;
        foreach (var phase in phases.EnumerateArray())
        {
            if (phase.ValueKind != JsonValueKind.Object || !phase.TryGetProperty("id", out var id) ||
                id.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(id.GetString()) ||
                !phase.TryGetProperty("start", out var from) || from.ValueKind != JsonValueKind.Number || !from.TryGetInt32(out var start) ||
                !phase.TryGetProperty("end", out var to) || to.ValueKind != JsonValueKind.Number || !to.TryGetInt32(out var end) ||
                start != previousEnd || end <= start || end > Wav.MaxDurationSeconds)
                throw new InvalidDataException("diagnostic.json 的 plannedPhases 时间窗不连续或超出上限。");
            windows.Add(new(id.GetString()!, start, end));
            previousEnd = end;
        }
        if (previousEnd * HuiYi.Speech.Recognizer.SampleRate != samples ||
            new[] { "far", "near", "double" }.Any(id => windows.Count(window => window.Id == id) != 1))
            throw new InvalidDataException("plannedPhases 必须覆盖完整音轨，并含仅远端、仅本人和双讲三个阶段。");
        return new([.. reasons.EnumerateArray().Select(reason => reason.GetString()!)], [.. windows]);
    }

    private static bool IsTrue(JsonElement item, string name) =>
        item.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.True;

    private static string ReadHash(JsonElement root, string key)
    {
        if (!root.TryGetProperty(key, out var property) || property.ValueKind != JsonValueKind.String ||
            property.GetString() is not { Length: 64 } value || !value.All(Uri.IsHexDigit))
            throw new InvalidDataException($"diagnostic.json 的 {key} 必须是 64 位十六进制 SHA-256。");
        return value;
    }
}

internal sealed class CaptureTrack : IDisposable
{
    private readonly FileStream input;
    public short[] Samples { get; }
    public string Sha256 { get; }

    public CaptureTrack(string directory, string file, int? expectedSamples = null, string? expectedHash = null)
    {
        try { input = LocalFiles.OpenRead(Path.Combine(directory, file)); }
        catch (FileNotFoundException) { throw new InvalidDataException($"缺少 {file}。"); }
        try
        {
            Samples = Wav.Read(input, expectedSamples);
            input.Position = 0;
            Sha256 = Convert.ToHexString(SHA256.HashData(input)).ToLowerInvariant();
            if (expectedHash is not null && !Sha256.Equals(expectedHash, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("完整 WAV 的 SHA-256 与 diagnostic.json 不符。");
        }
        catch (InvalidDataException e)
        {
            input.Dispose();
            throw new InvalidDataException($"{file}：{e.Message}");
        }
        catch { input.Dispose(); throw; }
    }

    // Same open handle used for PCM and SHA-256; its share mode denies writers and replacement.
    public void CopyOriginal(string destination)
    {
        input.Position = 0;
        using var output = new FileStream(destination, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        input.CopyTo(output);
    }

    public void Dispose() => input.Dispose();
}

internal static class LocalFiles
{
    public static FileStream OpenRead(string path) => new(PathOnDisk(path), FileMode.Open, FileAccess.Read, FileShare.Read);

    public static string PathOnDisk(string path)
    {
        var fullPath = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        var root = Path.GetPathRoot(fullPath)!;
        if (root.Length != 3 || root[1] != ':' || (new DriveInfo(root).DriveType is not (DriveType.Fixed or DriveType.Removable)))
            throw new InvalidDataException("只支持本机磁盘路径，不能使用网络路径。");
        const FileAttributes redirected = FileAttributes.ReparsePoint | FileAttributes.Offline
            | (FileAttributes)0x40000 | (FileAttributes)0x400000; // Windows recall-on-open/data-access
        var componentPath = root;
        foreach (var component in fullPath[root.Length..].Split(Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries))
        {
            componentPath = Path.Combine(componentPath, component);
            if ((File.GetAttributes(componentPath) & redirected) != 0)
                throw new InvalidDataException("不读取指向其他位置的链接、重解析点或云文件占位符。");
        }
        return fullPath;
    }
}
