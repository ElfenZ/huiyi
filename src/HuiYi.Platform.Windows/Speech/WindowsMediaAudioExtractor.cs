using System.ComponentModel;
using System.Diagnostics;
using System.IO.Compression;
using System.Runtime.InteropServices;
using HuiYi.Audio;
using HuiYi.Localization;
using NAudio.Wave;

namespace HuiYi.Speech;

public enum MediaExtractionStage { Downloading, Extracting, Recognizing }

/// Media Foundation is always tried first. The optional fallback requires consent before any download.
public sealed class WindowsMediaAudioExtractor(Func<long, CancellationToken, Task<bool>>? consent = null,
    IProgress<MediaExtractionStage>? stages = null, bool padForVad = true) : IMediaAudioExtractor
{
    private static readonly SemaphoreSlim InstallGate = new(1, 1);
    private const string Version = "9.1";
    private const string ArchiveName = "ffmpeg-9.1-essentials_build.zip";
    private static readonly ModelStore.ModelFile Component = new(ArchiveName,
        ["https://github.com/GyanD/codexffmpeg/releases/download/9.1/ffmpeg-9.1-essentials_build.zip"],
        119_467_219, "b9bbbb3acece000cbeec994f856649354e52c773807841e78908374b24d658fd");

    public async Task<MediaAudioInput> OpenAsync(string path, IProgress<double>? progress, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        double duration;
        try
        {
            using var reader = new MediaFoundationReader(path);
            duration = reader.TotalTime.TotalSeconds;
            if (duration <= 0) throw new InvalidDataException(L.T("文件没有可识别的音轨"));
        }
        catch (Exception e) when (IsDecoderError(e) && File.Exists(path))
        {
            var wave = await Extract(path, progress, token).ConfigureAwait(false);
            try
            {
                using var reader = new WaveFileReader(wave.Path);
                return new(new FileSource(wave.Path, realTime: false) { TemporaryWave = wave, PadForVad = padForVad }, reader.TotalTime.TotalSeconds);
            }
            catch { wave.Dispose(); throw; }
        }
        return new(new FileSource(path, realTime: false) { RecoverDecoder = ct => Extract(path, progress, ct), PadForVad = padForVad }, duration);
    }

    internal static bool IsDecoderError(Exception e) => e is COMException or InvalidDataException or NotSupportedException or
        InvalidOperationException or FormatException or Win32Exception;

    private async Task<TemporaryImportWave> Extract(string path, IProgress<double>? progress, CancellationToken token)
    {
        var executable = await EnsureComponent(progress, token).ConfigureAwait(false);
        var wave = new TemporaryImportWave(Path.Combine(Path.GetTempPath(), $"huiyi-decode-{Guid.NewGuid():N}.wav"));
        try
        {
            stages?.Report(MediaExtractionStage.Extracting);
            await EncodeWave(executable, path, wave.Path, token).ConfigureAwait(false);
            stages?.Report(MediaExtractionStage.Recognizing);
            progress?.Report(0);
            return wave;
        }
        catch { wave.Dispose(); throw; }
    }

    private async Task<string> EnsureComponent(IProgress<double>? progress, CancellationToken token)
    {
        var directory = Path.Combine(Paths.Local, "tools", "ffmpeg", Version);
        var executable = Path.Combine(directory, "ffmpeg.exe");
        if (File.Exists(executable)) return executable;
        await InstallGate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            if (File.Exists(executable)) return executable;
            if (consent == null || !await consent(Component.Size, token).ConfigureAwait(false))
                throw new InvalidOperationException(L.T("未下载 ffmpeg。可重新导入并同意下载，或先将文件转换为 MP4、WAV 等常见格式。"));
            token.ThrowIfCancellationRequested();
            stages?.Report(MediaExtractionStage.Downloading);
            using var http = new HttpClient { Timeout = Timeout.InfiniteTimeSpan };
            http.DefaultRequestHeaders.UserAgent.ParseAdd("HuiYi/0.1");
            var archive = Path.Combine(directory, ArchiveName);
            await ModelStore.EnsureVerifiedFileAsync(http, Component, archive,
                bytes => progress?.Report(bytes / (double)Component.Size), token).ConfigureAwait(false);
            const string entryName = "ffmpeg-9.1-essentials_build/bin/ffmpeg.exe";
            var staged = executable + ".part";
            try
            {
                using var zip = ZipFile.OpenRead(archive);
                var entry = zip.GetEntry(entryName) ?? throw new InvalidDataException("Missing ffmpeg executable in verified archive");
                await using (var input = entry.Open())
                await using (var output = File.Create(staged))
                    await input.CopyToAsync(output, token).ConfigureAwait(false);
                token.ThrowIfCancellationRequested();
                File.Move(staged, executable, overwrite: true);
            }
            finally
            {
                if (File.Exists(staged)) File.Delete(staged);
            }
            return executable;
        }
        finally { InstallGate.Release(); }
    }

    private static async Task EncodeWave(string executable, string input, string output, CancellationToken token)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromMinutes(30));
        var start = new ProcessStartInfo(executable)
        {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardError = true,
        };
        foreach (var argument in new[] { "-nostdin", "-hide_banner", "-loglevel", "error", "-protocol_whitelist", "file",
            "-i", Path.GetFullPath(input), "-map", "0:a:0", "-vn", "-ac", "1", "-ar", "16000", "-c:a", "pcm_s16le", "-f", "wav", output })
            start.ArgumentList.Add(argument);
        using var process = Process.Start(start) ?? throw new IOException(L.T("无法启动 ffmpeg，请重试导入。"));
        // Drain the pipe without retaining decoder diagnostics, which can include a private file name.
        var drain = process.StandardError.BaseStream.CopyToAsync(Stream.Null);
        try { await process.WaitForExitAsync(timeout.Token).ConfigureAwait(false); }
        catch (OperationCanceledException)
        {
            try { if (!process.HasExited) process.Kill(entireProcessTree: true); }
            catch (InvalidOperationException) { }
            await process.WaitForExitAsync().ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            throw new TimeoutException(L.T("提取音轨超时，请尝试较短的文件。"));
        }
        finally { await drain.ConfigureAwait(false); }
        if (process.ExitCode != 0) throw new InvalidDataException(L.T("ffmpeg 无法提取音轨。请确认文件可播放并含有音轨。"));
        using var reader = new WaveFileReader(output);
        if (reader.Length == 0) throw new InvalidDataException(L.T("文件没有可识别的音轨"));
    }
}

internal sealed class TemporaryImportWave(string path) : IDisposable
{
    internal string Path { get; } = path;
    public void Dispose()
    {
        try { File.Delete(Path); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        { Log.Debug($"import: temporary audio cleanup failed ({e.GetType().Name})"); }
    }
}
