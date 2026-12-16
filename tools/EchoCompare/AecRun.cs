using System.Diagnostics;
using System.Security.Cryptography;

namespace EchoCompare;

internal sealed record AecEvidence(string ProgramSha256, string RenderSha256, string MicSha256,
    string CleanMicSha256, int CompensatedDelaySamples);

internal sealed class AecRun : IDisposable
{
    // This is the reviewed Windows x64 EchoAec artifact (linear AEC3 with 64-sample compensation).
    private const string VerifiedSha256 = "9ba5fa9927976b132354af9db05401181e834bb3c69f6b592c16afabe73a246f";
    private const int CompensatedDelaySamples = 64;
    private readonly FileStream executable;
    private readonly string path;

    public AecRun(string executablePath)
    {
        try { path = LocalFiles.PathOnDisk(executablePath); }
        catch (FileNotFoundException) { throw new InvalidDataException("找不到 --aec 指定的 EchoAec.exe。"); }
        executable = LocalFiles.OpenRead(path);
        try
        {
            var hash = Convert.ToHexString(SHA256.HashData(executable));
            if (!hash.Equals(VerifiedSha256, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("--aec 指定的程序与已验证的 EchoAec.exe SHA-256 不符。");
        }
        catch { executable.Dispose(); throw; }
    }

    public (short[] Samples, AecEvidence Evidence) ProcessTracks(string resultDir, CaptureTrack render, CaptureTrack mic)
    {
        var work = Directory.CreateDirectory(Path.Combine(resultDir, "aec")).FullName;
        var renderCopy = Path.Combine(work, "render.wav");
        var micCopy = Path.Combine(work, "mic.wav");
        try
        {
            render.CopyOriginal(renderCopy);
            mic.CopyOriginal(micCopy);
            var start = new ProcessStartInfo(path)
            {
                WorkingDirectory = work,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            };
            start.ArgumentList.Add(work);
            using var process = Process.Start(start) ?? throw new InvalidDataException("无法启动 EchoAec.exe。");
            var drainOutput = process.StandardOutput.BaseStream.CopyToAsync(Stream.Null);
            var drainError = process.StandardError.BaseStream.CopyToAsync(Stream.Null);
            if (!process.WaitForExit(120_000))
            {
                if (!process.HasExited) process.Kill(entireProcessTree: true);
                process.WaitForExit(5_000);
                throw new InvalidDataException("EchoAec 超过 120 秒，未生成对照结果。");
            }
            if (process.ExitCode != 0)
                throw new InvalidDataException($"EchoAec 退出码 {process.ExitCode}，未生成对照结果。");
            Task.WhenAll(drainOutput, drainError).GetAwaiter().GetResult();

            using var clean = new CaptureTrack(work, "clean-mic.wav", render.Samples.Length);
            return (clean.Samples,
                new(VerifiedSha256, render.Sha256, mic.Sha256, clean.Sha256, CompensatedDelaySamples));
        }
        finally
        {
            File.Delete(renderCopy);
            File.Delete(micCopy);
        }
    }

    public void Dispose() => executable.Dispose();
}
