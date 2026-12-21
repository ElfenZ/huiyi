using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using HuiYi;
using HuiYi.Speech;
using EchoCompare;

Console.OutputEncoding = Encoding.UTF8;
Log.Disabled = true;
const string usage = "用法：EchoCompare.exe <取样目录> [--aec <已验证的 EchoAec.exe 路径>] [--mixes] [--transcripts] [--fixture | --diagnostic-only]";
if (args is ["--help"] or ["-h"])
{
    Console.WriteLine(usage);
    return 0;
}
if (args.Length == 0 || args[0].StartsWith('-'))
{
    Console.Error.WriteLine(usage);
    return 2;
}
var fixture = false;
var diagnosticOnly = false;
var mixes = false;
var transcripts = false;
string? aecPath = null;
for (var i = 1; i < args.Length; i++)
{
    switch (args[i])
    {
        case "--fixture" when !fixture && !diagnosticOnly: fixture = true; break;
        case "--diagnostic-only" when !diagnosticOnly && !fixture: diagnosticOnly = true; break;
        case "--mixes" when !mixes: mixes = true; break;
        case "--transcripts" when !transcripts: transcripts = true; break;
        case "--aec" when aecPath is null && i + 1 < args.Length && !args[i + 1].StartsWith('-'):
            aecPath = args[++i];
            break;
        default:
            Console.Error.WriteLine(usage);
            return 2;
    }
}

var resultName = diagnosticOnly ? "diagnostic-only.json" : "stats.json";
var sampleKind = diagnosticOnly ? Report.FailedScreeningKind : fixture ? "synthetic-fixture-not-recording" : "screened-capture";
string? resultDir = null;
var published = false;
try
{
    var sampleDir = LocalFiles.PathOnDisk(args[0]);
    if (!Directory.Exists(sampleDir) || sampleDir.Split(Path.DirectorySeparatorChar).Contains("Sessions", StringComparer.OrdinalIgnoreCase)
        || IsUnder(sampleDir, Paths.Recordings))
        throw new InvalidDataException("请提供正式会话和录音目录之外的本地取样目录。");
    var manifest = CaptureManifest.Read(sampleDir, fixture, diagnosticOnly);
    using var render = new CaptureTrack(sampleDir, "render.wav", manifest?.SamplesPerTrack, manifest?.RenderSha256);
    using var mic = new CaptureTrack(sampleDir, "mic.wav", render.Samples.Length, manifest?.MicSha256);
    using var aec = aecPath is null ? null : new AecRun(aecPath);
    var models = new ModelStore();
    CheckLocalModels(models);

    AecEvidence? aecEvidence = null;
    short[]? cleanMic = null;
    if (aec is not null)
    {
        resultDir = CreatePrivateResults(sampleDir, diagnosticOnly);
        Console.Error.WriteLine($"本次私有工作目录：{resultDir}（出现中断且没有 {resultName} 时，可删除整个目录。）");
        (cleanMic, aecEvidence) = aec.ProcessTracks(resultDir, render, mic);
    }

    using var recognizer = new Recognizer(models, model: AsrModel.SenseVoice);
    var listen = new OfflineListen(recognizer, models);
    var rawMix = Wav.Mix(render.Samples, mic.Samples);
    var groups = new List<Group>
    {
        Group.Dual("raw-dual", listen.Read(render.Samples, "render", mic.Samples), listen.Read(mic.Samples, "mic")),
        new("raw-mix", listen.Read(rawMix.Samples, "mix"), []),
    };
    (short[] Samples, int ClampedSamples)? cleanMix = null;
    if (cleanMic is not null)
    {
        groups.Add(Group.Dual("clean-dual", listen.Read(render.Samples, "render", cleanMic), listen.Read(cleanMic, "mic")));
        cleanMix = Wav.Mix(render.Samples, cleanMic);
    }

    resultDir ??= CreatePrivateResults(sampleDir, diagnosticOnly);
    if (mixes)
    {
        Wav.Write(Path.Combine(resultDir, "raw-mix.wav"), rawMix.Samples);
        if (cleanMix is { } mix) Wav.Write(Path.Combine(resultDir, "clean-mix.wav"), mix.Samples);
    }
    var groupArray = groups.ToArray();
    if (transcripts) WriteJson(resultDir, "transcripts.json", Report.Transcripts(groupArray, sampleKind));
    var report = diagnosticOnly
        ? Report.Diagnostic(manifest!.Diagnostic!, render.Samples.Length, groupArray, rawMix.ClampedSamples,
            cleanMix?.ClampedSamples, render.Sha256, mic.Sha256, aecEvidence)
        : Report.Stats(render.Samples.Length, groupArray, rawMix.ClampedSamples,
            cleanMix?.ClampedSamples, sampleKind, manifest is not null, render.Sha256, mic.Sha256, aecEvidence);
    WriteJson(resultDir, resultName + ".pending", report);
    File.Move(Path.Combine(resultDir, resultName + ".pending"), Path.Combine(resultDir, resultName));
    published = true;
    Console.WriteLine($"结果目录：{resultDir}");
    if (fixture) Console.WriteLine("合成夹具（非实录），不可用于实录结论。");
    if (diagnosticOnly) Console.WriteLine($"{sampleKind}：初筛失败，仅供离线排错，不作为验收依据。");
    foreach (var group in groups)
        Console.WriteLine($"{group.Name}: 终稿 {group.Kept.Length} 段，文本过滤 {group.RemovedByTextFilter.Length} 段");
    if (aec is null) Console.WriteLine("未指定 --aec，仅比较两组。");
    Console.WriteLine("请人工确认近端发言和双讲保真，不按重复候选数判优。");
    return 0;
}
catch (InvalidDataException e)
{
    // Only tool-authored diagnostics are displayed; never echo native messages or recognition text.
    Console.Error.WriteLine($"EchoCompare：{e.Message}");
    return 2;
}
catch (Exception e)
{
    Console.Error.WriteLine($"EchoCompare 未完成：{e.GetType().Name}。请检查本地文件、写入权限和模型安装状态。");
    return 1;
}
finally
{
    if (!published && resultDir is not null)
    {
        try { Directory.Delete(resultDir, recursive: true); }
        catch (IOException) { Console.Error.WriteLine($"请手动删除本次未完成的私有目录：{resultDir}"); }
        catch (UnauthorizedAccessException) { Console.Error.WriteLine($"请手动删除本次未完成的私有目录：{resultDir}"); }
    }
}

static void CheckLocalModels(ModelStore models)
{
    const string missingModels = "本机没有齐备且已由会译验证的 SenseVoice 和 Silero VAD。EchoCompare 不下载模型。";
    try
    {
        foreach (var path in new[] { models.SenseVoiceModel, models.SenseVoiceTokens, models.Vad })
        {
            LocalFiles.PathOnDisk(path);
            LocalFiles.PathOnDisk(path + ".ok");
        }
    }
    catch (IOException e) when (e is FileNotFoundException or DirectoryNotFoundException)
    {
        throw new InvalidDataException(missingModels);
    }
    if (!models.IsAsrReady(AsrModel.SenseVoice) || !models.IsVadReady)
        throw new InvalidDataException(missingModels);
}

static bool IsUnder(string path, string parent)
{
    var relative = Path.GetRelativePath(parent, path);
    return !Path.IsPathRooted(relative) && relative != ".." && !relative.StartsWith("..\\", StringComparison.Ordinal);
}

static string CreatePrivateResults(string sampleDir, bool diagnosticOnly)
{
    if (new DriveInfo(Path.GetPathRoot(sampleDir)!).DriveFormat is not ("NTFS" or "ReFS"))
        throw new InvalidDataException("结果目录需要支持 Windows 文件权限的本地 NTFS 或 ReFS 卷。");
    using var identity = WindowsIdentity.GetCurrent();
    var sid = identity.User!;
    var security = new DirectorySecurity();
    security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
    security.AddAccessRule(new FileSystemAccessRule(sid, FileSystemRights.FullControl,
        InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));
    var prefix = diagnosticOnly ? "DiagnosticOnly" : "EchoCompare";
    var directory = new DirectoryInfo(Path.Combine(sampleDir, $"{prefix}-{DateTime.Now:yyyyMMdd-HHmmss}-{Guid.NewGuid():N}"));
    directory.Create(security);
    return directory.FullName;
}

static void WriteJson(string dir, string file, object data)
{
    using var output = new FileStream(Path.Combine(dir, file), FileMode.CreateNew, FileAccess.Write, FileShare.None);
    JsonSerializer.Serialize(output, data, new JsonSerializerOptions
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    });
}
