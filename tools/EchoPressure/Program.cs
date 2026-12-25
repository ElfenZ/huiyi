using System.Globalization;
using System.Text;
using EchoPressure;
using HuiYi;
using HuiYi.Speech;

Console.OutputEncoding = Encoding.UTF8;
// The tool's product-log lines are the evidence (queue full, echo decisions): keep them, but write
// them into this run's own directory rather than the app's debug log.
const string usage =
    "用法：EchoPressure.exe [--out <目录>] [--voice <远端素材 16 kHz 单声道 PCM16 WAV>] " +
    "[--near <本端素材，默认同目录的另一段合成中文>] [--echo-ms 170] [--drops 300] [--seconds 41.5] " +
    "[--stall-at 6] [--profile both|control|stall]\n" +
    "      EchoPressure.exe --sequence --out <目录>";
if (args is ["--help"] or ["-h"])
{
    Console.WriteLine(usage);
    return 0;
}

if (args is ["--sequence", ..])
{
    if (args is ["--sequence", "--out", var sequenceOutput] && !IsSessionsOrRecordings(sequenceOutput))
        return SequencePressure.Run(sequenceOutput);
    Console.Error.WriteLine(usage);
    return 2;
}

var echoMs = 170.0;
var drops = 300;
var seconds = 41.5;
var stallAt = 6.0;
var profile = "both";
// The repository's own synthesized Mandarin clip: 7.1 s, 16 kHz mono, made by Windows TTS offline.
var repoRoot = RepositoryRoot() ?? throw new InvalidOperationException("找不到仓库根目录（含 src/HuiYi.Core/HuiYi.Core.csproj 的上级目录）。");
var voicePath = Path.GetFullPath(Path.Combine(repoRoot, "tools", "EchoProbe", "CalibrationSpeech.wav"));
var nearPath = Path.GetFullPath(Path.Combine(repoRoot, "tools", "EchoProbe", "SpeakerPreview.wav"));
var outRoot = Path.GetFullPath(Path.Combine(repoRoot, "artifacts", "EchoPressure"));
try
{
    for (var i = 0; i < args.Length; i++)
    {
        switch (args[i])
        {
            case "--out": outRoot = args[++i]; break;
            case "--voice": voicePath = args[++i]; break;
            case "--near": nearPath = args[++i]; break;
            case "--echo-ms": echoMs = Number(args[++i]); break;
            case "--drops": drops = (int)Number(args[++i]); break;
            case "--seconds": seconds = Number(args[++i]); break;
            case "--stall-at": stallAt = Number(args[++i]); break;
            case "--profile": profile = args[++i]; break;
            case "--rebuild-wav": break; // kept so an older command line still runs
            default: throw new ArgumentException("未知参数：" + args[i]);
        }
    }
}
catch (Exception e) when (e is ArgumentException or FormatException or IndexOutOfRangeException)
{
    Console.Error.WriteLine(e.Message);
    Console.Error.WriteLine(usage);
    return 2;
}
if (profile is not ("both" or "control" or "stall") || drops < 0 || seconds < 10 || stallAt < 1 || echoMs < 0 || echoMs > 1000)
{
    Console.Error.WriteLine(usage);
    return 2;
}

var runDir = Path.TrimEndingDirectorySeparator(Path.GetFullPath(
    Path.Combine(outRoot, $"run-{DateTime.Now:yyyyMMdd-HHmmss}-{Guid.NewGuid():N}")));
if (IsSessionsOrRecordings(runDir))
{
    Console.Error.WriteLine("请把结果写到正式会话和录音目录之外。");
    return 2;
}
// The app's own verified models: read from where the app keeps them, before the log path is moved.
var models = new ModelStore(Paths.Models);
Directory.CreateDirectory(runDir);
// Product logging (queue-full counts, echo decisions, final line timings) is the evidence; it goes
// into this run's own directory, never the app's debug log.
Paths.Local = runDir;
string modelsMissing;
try
{
    modelsMissing = LocalModelsError(models);
}
catch (Exception e) when (e is IOException or UnauthorizedAccessException)
{
    modelsMissing = e.Message;
}
if (modelsMissing.Length > 0)
{
    Console.Error.WriteLine($"本机没有齐备且已由会译验证的 SenseVoice 和 Silero VAD：{modelsMissing}。本工具不下载模型。");
    return 2;
}

var far = Tracks.ReadWav(voicePath);
var near = Tracks.ReadWav(nearPath);
var built = Tracks.Build(far, near, seconds, echoMs / 1000.0, echoGain: 0.7);
var pcSource = Path.Combine(runDir, "pc-source.wav");
var micSource = Path.Combine(runDir, "mic-source.wav");
Tracks.WriteWav(pcSource, built.Pc);
Tracks.WriteWav(micSource, built.Mic);
Console.WriteLine($"运行目录：{runDir}");
Console.WriteLine($"远端素材：{Path.GetFileName(voicePath)}（{Tracks.Sha256(voicePath)[..12]}…）；" +
                  $"本端素材：{Path.GetFileName(nearPath)}（{Tracks.Sha256(nearPath)[..12]}…），均 16 kHz 单声道。" +
                  $"两路各 {seconds:F1} s，10 ms 块 {LiveChunkSource.ChunkSamples} 样本，回声 {echoMs:F0} ms × {built.EchoGain:F2}。");
Console.WriteLine($"校准音：{string.Join("、", Tracks.Markers.Select(m => $"{m.Name} {m.At:F1} s/{m.Hz:F0} Hz"))}（两路同一采样位置）。");

var watchdog = new Watchdog(idleSeconds: 90);
watchdog.Start();
using var recognizer = new Recognizer(models, model: AsrModel.SenseVoice);
var runs = new List<RunResult>();
if (profile is "both" or "control")
{
    Console.WriteLine("— 对照：双路实时队列，麦克风识别消费不阻塞 —");
    runs.Add(new PressureSession("control", "双路实时队列，麦克风识别消费全程不阻塞（对照）",
        built, models, recognizer, watchdog, stallAt, 0, stall: false, runDir).Run());
}
if (profile is "both" or "stall")
{
    Console.WriteLine($"— 复现：仅麦克风识别消费自 {stallAt:F1} s 起被阻塞，接收端按产品自身计数丢 {drops} 块 —");
    runs.Add(new PressureSession("stall", $"麦克风识别消费自 {stallAt:F1} s 起被阻塞，直到产品自己的计数丢到 {drops} 块",
        built, models, recognizer, watchdog, stallAt, drops, stall: true, runDir).Run());
}

var verdict = Judge(runs, drops, seconds);
var stats = Stats.Build(built, echoMs,
    new[] { (Path.GetFileName(voicePath), Tracks.Sha256(voicePath)), (Path.GetFileName(nearPath), Tracks.Sha256(nearPath)) },
    [.. runs], verdict);
File.WriteAllText(Path.Combine(runDir, "stats.json"),
    System.Text.Json.JsonSerializer.Serialize(stats, Stats.Options) + "\n", new UTF8Encoding(false));
File.WriteAllText(Path.Combine(runDir, "run.txt"),
        $"EchoPressure --profile {profile} --drops {drops} --stall-at {stallAt.ToString(CultureInfo.InvariantCulture)} " +
        $"--echo-ms {echoMs.ToString(CultureInfo.InvariantCulture)} --seconds {seconds.ToString(CultureInfo.InvariantCulture)}\n",
        new UTF8Encoding(false));

foreach (var run in runs)
{
    Console.WriteLine();
    Console.WriteLine($"[{run.Name}] 实际用时 {run.WallMs / 1000.0:F1} s；产品丢块日志：{run.QueueFullLines.Length} 条" +
                      (run.QueueFullLines.Length > 0 ? $"，最后一条「{run.QueueFullLines[^1].Trim()}」" : ""));
    foreach (var c in run.Channels)
    {
        Console.WriteLine($"  [{c.Index}] {c.Channel}：推送 {Seconds(c.PushedSamples)}，Audio 事件收到 {Seconds(c.ReceivedSamples)}" +
                          $"（{c.AudioEvents} 次，最大块 {c.MaxChunkSamples} 样本），缺 {Seconds(c.MissingSamples)} = {c.MissingChunks} 块；" +
                          $"首处失配 {Seconds(c.FirstGapSample)}，尾部残差失配 {c.ResidualMismatches}");
        foreach (var m in c.Markers)
            Console.WriteLine($"      标记 {m.Name}（原位 {m.AtSeconds:F2} s）：" +
                              (m.ReceivedSample is { } at
                                  ? $"接收位置 {Seconds(at)}，偏差 {m.DeviationMs:+0.0;-0.0;0.0} ms（峰 {m.Peak:F0}）"
                                  : $"未找到（峰 {m.Peak:F0}）"));
    }
    Console.WriteLine($"  终稿：PC {run.PcLines} 行，麦克风 {run.MicLines} 行；回声检查 {run.EchoChecks} 次，挡掉 {run.EchoDropped} 次；" +
                      $"跨路重复对 {run.Pairs.Length}");
    Console.WriteLine($"  近端（只出现在麦克风的）片段：{run.NearOnsets.Count(n => n.DeviationMs is not null)}/" +
                      $"{run.NearOnsets.Length} 段有独立行；" +
                      (run.NearOnsets.Count(n => n.DeviationMs is not null) == 0
                          ? "—"
                          : "时差 " + string.Join("，", run.NearOnsets.Where(n => n.DeviationMs is not null)
                              .Select(n => $"{n.DeviationMs:+0;-0;0} ms"))));
    if (run.Pairs.Length > 0)
    {
        Console.WriteLine($"  回声重复对时差（PC 起 − 麦克风起）：中位 {run.MedianGapSeconds(run.Pairs):+0.000;-0.000;0.000} s；" +
                          $"丢弃前 {run.PairsBeforeDrop.Length} 对/中位 {Nullable(run.MedianGapSeconds(run.PairsBeforeDrop))}；" +
                          $"丢弃后 {run.PairsAfterDrop.Length} 对/中位 {Nullable(run.MedianGapSeconds(run.PairsAfterDrop))}");
    }
}
Console.WriteLine();
Console.WriteLine($"结论：{verdict.Text}");
Console.WriteLine($"结果：{Path.Combine(runDir, "stats.json")}");
return runs.Any(r => r.Notes.Length > 0) ? 1 : 0;

static string Nullable(double? value) => value is { } v ? $"{v:+0.000;-0.000;0.000}" + " s" : "无";
static string Seconds(double samples) => $"{samples / Tracks.Rate:F3} s";
static double Number(string text) => double.Parse(text, CultureInfo.InvariantCulture);

static string? RepositoryRoot()
{
    for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        if (File.Exists(Path.Combine(dir.FullName, "src", "HuiYi.Core", "HuiYi.Core.csproj"))) return dir.FullName;
    return null;
}

static string LocalModelsError(ModelStore models)
{
    foreach (var path in new[] { models.SenseVoiceModel, models.SenseVoiceTokens, models.Vad })
    {
        if (!File.Exists(path)) return "缺少 " + path;
        if (!File.Exists(path + ".ok")) return "缺少校验标记 " + path + ".ok";
    }
    return models.IsAsrReady(AsrModel.SenseVoice) && models.IsVadReady ? "" : "模型大小或校验标记与会译登记不符";
}

static bool IsSessionsOrRecordings(string path)
{
    var full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
    var parts = full.Split(Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries);
    if (parts.Any(part => part.Equals("Sessions", StringComparison.OrdinalIgnoreCase))) return true;
    var relative = Path.GetRelativePath(Paths.Recordings, full);
    return !Path.IsPathRooted(relative) && relative != ".." && !relative.StartsWith("..\\", StringComparison.Ordinal);
}

/// The pass condition is measured, not asserted: the control run must lose nothing and keep both
/// markers exact; the stalled run must lose exactly the requested chunks on the microphone only, and
/// must show both markers — the one after the loss moved by exactly the missing audio.
static Verdict Judge(List<RunResult> runs, int drops, double seconds)
{
    var problems = new List<string>();
    var facts = new List<string>();
    var control = runs.FirstOrDefault(r => r.Name == "control");
    var stall = runs.FirstOrDefault(r => r.Name == "stall");
    if (control is not null)
    {
        if (control.Mic.MissingSamples != 0) problems.Add($"对照运行麦克风仍缺 {control.Mic.MissingSamples} 样本");
        if (control.Pc.MissingSamples != 0) problems.Add($"对照运行 PC 缺 {control.Pc.MissingSamples} 样本");
        if (control.Mic.MarkerA.DeviationMs is not { } a || Math.Abs(a) > 20)
            problems.Add($"对照运行标记 A 偏差 {control.Mic.MarkerA.DeviationMs?.ToString() ?? "未找到"} ms，超过 ±20 ms");
        if (control.Mic.MarkerB.DeviationMs is not { } b || Math.Abs(b) > 20)
            problems.Add($"对照运行标记 B 偏差 {control.Mic.MarkerB.DeviationMs?.ToString() ?? "未找到"} ms，超过 ±20 ms");
        if (control.Pc.MarkerB.DeviationMs is not { } p || Math.Abs(p) > 20)
            problems.Add($"对照运行 PC 标记 B 偏差 {control.Pc.MarkerB.DeviationMs?.ToString() ?? "未找到"} ms，超过 ±20 ms");
        // Both channels receive everything the device pushed: the Audio event count is the whole track.
        if (control.Mic.ReceivedSamples != control.Mic.SourceSamples || control.Pc.ReceivedSamples != control.Pc.SourceSamples)
            problems.Add("对照运行收到样本与合成轨不等长");
        facts.Add($"对照：两路各收 {control.Mic.ReceivedSamples} 样本（{control.Mic.ReceivedSamples / (double)Tracks.Rate:F3} s），" +
                  $"标记 A {control.Mic.MarkerA.DeviationMs:+0.0;-0.0;0.0} ms、B {control.Mic.MarkerB.DeviationMs:+0.0;-0.0;0.0} ms");
    }
    if (stall is not null)
    {
        if (stall.DroppedChunks != drops) problems.Add($"复现运行实际丢 {stall.DroppedChunks} 块，不是 {drops}");
        if (stall.Pc.MissingSamples != 0) problems.Add($"复现运行 PC 也缺了 {stall.Pc.MissingSamples} 样本");
        if (stall.DroppedSamples == 0) problems.Add("复现运行没有丢样本：堵塞未压住队列");
        var expected = stall.DroppedSamples * 1000.0 / Tracks.Rate;
        if (stall.Mic.MarkerA.DeviationMs is not { } a || Math.Abs(a) > 20)
            problems.Add($"复现运行标记 A（丢块之前）偏差 {stall.Mic.MarkerA.DeviationMs?.ToString() ?? "未找到"} ms，超过 ±20 ms");
        if (stall.Mic.MarkerB.DeviationMs is not { } b)
            problems.Add("复现运行丢块之后找不到标记 B");
        else if (Math.Abs(b - expected) > 20)
            problems.Add($"复现运行标记 B 偏差 {b:+0.0;-0.0;0.0} ms，与丢掉的 {expected:+0.0;-0.0;0.0} ms 不符（容差 ±20 ms）");
        facts.Add($"复现：麦克风丢 {stall.DroppedChunks} 块 = {stall.DroppedSamples} 样本 = {stall.DroppedSamples / (double)Tracks.Rate:F3} s；" +
                  $"标记 A {stall.Mic.MarkerA.DeviationMs:+0.0;-0.0;0.0} ms，标记 B {stall.Mic.MarkerB.DeviationMs:+0.0;-0.0;0.0} ms");
    }
    var text = problems.Count == 0
        ? "通过。" + string.Join("；", facts) + "。"
        : "未通过：" + string.Join("；", problems) + "。已测得：" + string.Join("；", facts) + "。";
    return new(problems.Count == 0 && runs.Count >= 2, text);
}
