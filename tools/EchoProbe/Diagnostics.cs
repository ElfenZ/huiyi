namespace EchoProbe;

internal record StageStats(string Id, string Title, double StartSec, double EndSec, bool Completed,
    double RenderObservedFraction, double MicObservedFraction, double RenderLargestGapMs, double MicLargestGapMs,
    double? RenderRmsDbfs, double? MicRmsDbfs, double? RenderActiveFraction, double? MicActiveFraction);
internal record DelayWindow(double RenderStartSec, double? LagMs, double? Correlation, double? CompetingAbsCorrelation, string Status);
internal record DelayResult(List<DelayWindow> Windows, double? InitialLagMs, double? InitialWindowSec,
    double? LagTrendMsPerMinute, double? LagJitterP95Ms, int AcceptedWindows, double? ObservationSpanSec);
internal record RenderActivitySpan(double StartSec, double EndSec);
internal record Diagnostic(bool Comparable, List<string> Reasons, StageStats[] Stages, DelayResult Delay,
    double? MicMinusRenderClockRatePpm, double? ClockRateObservationSpanSec);

internal static class Diagnostics
{
    public const double OffsetLimitMs = 200;
    public const double TrendLimitMsPerMinute = 5;
    private const int Rate = Timeline.Rate;
    private const int EdgeSeconds = 2;

    public static Diagnostic Evaluate(Track render, Track mic, IReadOnlyList<Phase> phases, string stopReason, string? error)
    {
        var reasons = new List<string>();
        if (error is not null) reasons.Add(error);
        if (stopReason != "completed") reasons.Add("采集提前停止，四种对照分段未完整覆盖。");
        var stats = new List<StageStats>();
        DelayResult delay = Summarize([]);
        foreach (var phase in phases)
        {
            var start = phase.Start * Rate;
            var end = phase.End * Rate;
            var last = Math.Min(end, render.Samples.Length);
            var completed = last == end;
            var trimStart = Math.Min(last, start + EdgeSeconds * Rate);
            var trimEnd = Math.Max(trimStart, last - EdgeSeconds * Rate);
            var r = DescribeStage(render, trimStart, trimEnd);
            var m = DescribeStage(mic, trimStart, trimEnd);
            stats.Add(new(phase.Id, phase.Title, phase.Start, Math.Max(phase.Start, last / (double)Rate), completed,
                r.Coverage, m.Coverage, r.LargestGapMs, m.LargestGapMs, r.RmsDbfs, m.RmsDbfs, r.ActiveFraction, m.ActiveFraction));
            if (phase.Id == "prepare") continue;
            if (!completed)
            {
                reasons.Add($"{phase.Title}段未录满。");
                continue;
            }
            if (m.Coverage < .995 || m.LargestGapMs > 40 || HasBreak(mic, trimStart, trimEnd))
                reasons.Add($"{phase.Title}段麦克风有缺口、数据中断或无法校时。");
            if (phase.Id is "far" or "double")
            {
                if (r.Coverage < .995 || r.LargestGapMs > 40 || HasBreak(render, trimStart, trimEnd))
                    reasons.Add($"{phase.Title}段播放轨有缺口、数据中断或无法校时。");
                if (r.ActiveFraction is null or < .15)
                    reasons.Add($"{phase.Title}段播放人声不足，请核对播放端点与音量。");
            }
            else if (r.ActiveFraction is > .05)
                reasons.Add($"{phase.Title}段仍检测到系统播放，请暂停其他声音。");
            if (phase.Id == "far") delay = FindDelay(render, mic, trimStart, trimEnd);
        }
        var near = stats.FirstOrDefault(p => p.Id == "near");
        var quiet = stats.FirstOrDefault(p => p.Id == "quiet");
        if (near is { Completed: true } && (near.MicActiveFraction is null or < .10
            || near.MicRmsDbfs is { } speech && quiet?.MicRmsDbfs is { } noise && speech - noise < 6))
            reasons.Add("仅本人段与安静段未拉开，确认麦克风位置、静音开关和朗读音量。");
        if (delay.InitialLagMs is null || delay.LagTrendMsPerMinute is null)
            reasons.Add("仅远端段中可用的相关窗口不足，无法稳定估算延迟与变化趋势。");
        else
        {
            if (Math.Abs(delay.InitialLagMs.Value) > OffsetLimitMs)
                reasons.Add($"初始回声延迟超出 ±{OffsetLimitMs} ms 的初筛范围。");
            if (Math.Abs(delay.LagTrendMsPerMinute.Value) > TrendLimitMsPerMinute)
                reasons.Add($"回声延迟变化超过 ±{TrendLimitMsPerMinute} ms/分钟。");
            if (delay.LagJitterP95Ms > 8)
                reasons.Add("回声延迟抖动过大，检查播放、采音和阶段操作后重录。");
        }
        var clockQuery = from r in render.Runs where r.Status == "qpcFit"
                         from m in mic.Runs where m.Status == "qpcFit"
                         let span = Math.Min(render.Samples.Length / (double)Rate, Math.Min(r.EndSeconds, m.EndSeconds))
                             - Math.Max(0, Math.Max(r.StartSeconds, m.StartSeconds))
                         where span >= 15
                         orderby span descending
                         select (ppm: m.RateErrorPpm - r.RateErrorPpm, span: (double?)span);
        var clock = clockQuery.FirstOrDefault();
        if (clock.span is null) reasons.Add("两轨缺少至少 15 秒重合的可靠采样时钟，不能判定双轨可比。");
        return new(reasons.Count == 0, reasons, stats.ToArray(), delay, clock.ppm, clock.span);
    }

    private static bool HasBreak(Track track, int start, int end) => track.Events.Any(e =>
        e.Kind != "initialDiscontinuity" && e.Seconds is { } t && t >= start / (double)Rate && t < end / (double)Rate);

    private static (double Coverage, double LargestGapMs, double? RmsDbfs, double? ActiveFraction) DescribeStage(Track track, int start, int end)
    {
        if (start == end) return (0, 0, null, null);
        var count = 0;
        var active = 0;
        var eligible = 0;
        var largestGap = 0;
        var consecutiveGap = 0;
        double sum = 0;
        const int block = Rate / 10;
        for (var i = start; i < end; i += block)
        {
            double energy = 0;
            var valid = 0;
            var right = Math.Min(end, i + block);
            for (var j = i; j < right; j++)
            {
                if (track.Observed[j] == 1)
                {
                    consecutiveGap = 0;
                    var value = track.Samples[j];
                    energy += value * value;
                    valid++;
                }
                else largestGap = Math.Max(largestGap, ++consecutiveGap);
            }
            count += valid;
            sum += energy;
            if (valid < (right - i) * .95) continue;
            eligible++;
            if (Dbfs(energy / valid) > -42) active++;
        }
        return (count / (double)(end - start), largestGap * 1000d / Rate,
            count == 0 ? null : Dbfs(sum / count), eligible == 0 ? null : active / (double)eligible);
    }

    public static List<RenderActivitySpan> RenderActivity(Track track)
    {
        const int block = Rate / 10;
        var activity = new List<RenderActivitySpan>();
        var start = -1;
        for (var i = 0; i < track.Samples.Length; i += block)
        {
            var stats = DescribeStage(track, i, Math.Min(i + block, track.Samples.Length));
            if (stats.ActiveFraction is > 0)
            {
                if (start < 0) start = i;
            }
            else if (start >= 0)
            {
                activity.Add(new(start / (double)Rate, i / (double)Rate));
                start = -1;
            }
        }
        if (start >= 0) activity.Add(new(start / (double)Rate, track.Samples.Length / (double)Rate));
        return activity;
    }

    private static double Dbfs(double meanSquares) => 10 * Math.Log10(Math.Max(1e-12, meanSquares));

    public static DelayResult FindDelay(Track render, Track mic, int from, int to)
    {
        const int decimation = 8;
        const int window = Rate * 3 / 2;
        const int limit = Rate * 400 / 1000;
        const int step = Rate * 4;
        var windows = new List<DelayWindow>();
        if (to - from < window + 2 * limit) return Summarize(windows);
        var coarseRender = Downsample(render, decimation);
        var coarseMic = Downsample(mic, decimation);
        var coarseY = new CorrelationTarget(coarseMic.Samples, coarseMic.Valid);
        var fullY = new CorrelationTarget(mic.Samples, mic.Observed);
        var start = ((from + limit + decimation - 1) / decimation) * decimation;
        for (; start + window + limit <= to; start += step)
        {
            var t = start / (double)Rate;
            if (render.Observed.AsSpan(start, window).ContainsAnyExcept((byte)1))
            {
                windows.Add(new(t, null, null, null, "renderGap"));
                continue;
            }
            var x = render.Samples.AsSpan(start, window);
            var coarseX = coarseRender.Samples.AsSpan(start / decimation, window / decimation);
            var fullNorm = Norm(x);
            var coarseNorm = Norm(coarseX);
            if (Dbfs(fullNorm.Variance / window) < -42 || coarseNorm.Variance <= 1e-9)
            {
                windows.Add(new(t, null, null, null, "quietRender"));
                continue;
            }
            var bins = limit / decimation;
            var scores = new double[2 * bins + 1];
            for (var d = -bins; d <= bins; d++)
                scores[d + bins] = coarseY.Score(coarseX, coarseNorm, start / decimation + d);
            var bestCoarseIndex = Enumerable.Range(0, scores.Length).MaxBy(i => Math.Abs(scores[i]));
            if (!double.IsFinite(scores[bestCoarseIndex]) || Math.Abs(scores[bestCoarseIndex]) < .05)
            {
                windows.Add(new(t, null, null, null, "noMatchingMic"));
                continue;
            }
            // Refine several independent peaks at full sample rate before accepting a lag.
            const int separation = Rate * 8 / 1000 / decimation;
            var peaks = new List<int>();
            foreach (var i in Enumerable.Range(0, scores.Length).OrderByDescending(i => Math.Abs(scores[i])))
            {
                if (!double.IsFinite(scores[i]) || peaks.Any(p => Math.Abs(p - i) < separation)) continue;
                peaks.Add(i);
                if (peaks.Count == 5) break;
            }
            var candidates = new List<(int lag, double score)>();
            foreach (var peak in peaks)
            {
                var candidate = Refine(peak, bins, x, fullNorm, fullY, start, limit, decimation);
                if (double.IsFinite(candidate.score)) candidates.Add(candidate);
            }
            var refined = candidates.OrderByDescending(p => Math.Abs(p.score)).ToArray();
            if (refined.Length == 0)
            {
                windows.Add(new(t, null, null, null, "noMatchingMic"));
                continue;
            }
            var (lag, score) = refined[0];
            var competitor = refined.Skip(1).Select(p => Math.Abs(p.score)).DefaultIfEmpty(0).Max();
            var status = Math.Abs(score) < .25 ? "weakCorrelation"
                : Math.Abs(score) - competitor < .045 ? "ambiguousLag"
                : Math.Abs(lag) == limit ? "searchBoundary" : "accepted";
            windows.Add(new(t, lag * 1000d / Rate, score, competitor, status));
        }
        return Summarize(windows);
    }

    private static (int lag, double score) Refine(int peak, int bins, ReadOnlySpan<float> x, SignalNorm norm, CorrelationTarget target,
        int start, int maxLag, int decimation)
    {
        var center = (peak - bins) * decimation;
        var best = (lag: center, score: double.NaN);
        for (var lag = Math.Max(-maxLag, center - decimation); lag <= Math.Min(maxLag, center + decimation); lag++)
        {
            var score = target.Score(x, norm, start + lag);
            if (double.IsFinite(score) && (!double.IsFinite(best.score) || Math.Abs(score) > Math.Abs(best.score)))
                best = (lag, score);
        }
        return best;
    }

    private static DelayResult Summarize(List<DelayWindow> windows)
    {
        var good = windows.Where(w => w.Status == "accepted").ToArray();
        if (good.Length == 0) return new(windows, null, null, null, null, 0, null);
        var span = good[^1].RenderStartSec - good[0].RenderStartSec;
        if (good.Length < 4 || span < 15)
            return new(windows, good[0].LagMs, good[0].RenderStartSec, null, null, good.Length, span);
        var slopes = new List<double>();
        for (var i = 0; i < good.Length; i++)
            for (var j = i + 1; j < good.Length; j++)
                slopes.Add((good[j].LagMs!.Value - good[i].LagMs!.Value) / (good[j].RenderStartSec - good[i].RenderStartSec));
        slopes.Sort();
        var slope = Timeline.Percentile(slopes, .5)!.Value;
        var baseline = good.Select(w => w.LagMs!.Value - slope * (w.RenderStartSec - good[0].RenderStartSec)).Order().ToArray();
        var initial = Timeline.Percentile(baseline, .5)!.Value;
        var residuals = baseline.Select(x => Math.Abs(x - initial)).Order().ToArray();
        return new(windows, initial, good[0].RenderStartSec, slope * 60, Timeline.Percentile(residuals, .95), good.Length, span);
    }

    private static (float[] Samples, byte[] Valid) Downsample(Track track, int factor)
    {
        var samples = new float[track.Samples.Length / factor];
        var valid = new byte[samples.Length];
        for (var i = 0; i < samples.Length; i++)
        {
            var start = factor * i;
            float sum = 0;
            for (var j = 0; j < factor; j++) sum += track.Samples[start + j];
            samples[i] = sum / factor;
            valid[i] = track.Observed.AsSpan(start, factor).ContainsAnyExcept((byte)1) ? (byte)0 : (byte)1;
        }
        return (samples, valid);
    }

    private record struct SignalNorm(double Sum, double Variance);
    private static SignalNorm Norm(ReadOnlySpan<float> values)
    {
        double sum = 0, power = 0;
        foreach (var value in values) { sum += value; power += value * value; }
        return new(sum, power - sum * sum / values.Length);
    }

    private sealed class CorrelationTarget
    {
        private readonly float[] samples;
        private readonly double[] sum;
        private readonly double[] power;
        private readonly int[] missing;

        public CorrelationTarget(float[] samples, byte[] valid)
        {
            this.samples = samples;
            sum = new double[samples.Length + 1];
            power = new double[samples.Length + 1];
            missing = new int[samples.Length + 1];
            for (var i = 0; i < samples.Length; i++)
            {
                var x = samples[i];
                sum[i + 1] = sum[i] + x;
                power[i + 1] = power[i] + x * x;
                missing[i + 1] = missing[i] + (valid[i] == 1 ? 0 : 1);
            }
        }

        public double Score(ReadOnlySpan<float> x, SignalNorm norm, int start)
        {
            var end = start + x.Length;
            if (missing[end] != missing[start]) return double.NaN;
            var ySum = sum[end] - sum[start];
            var yVariance = power[end] - power[start] - ySum * ySum / x.Length;
            if (yVariance / x.Length < 1e-9) return double.NaN;
            double dot = 0;
            var y = samples.AsSpan(start, x.Length);
            for (var i = 0; i < x.Length; i++) dot += x[i] * y[i];
            return Math.Clamp((dot - norm.Sum * ySum / x.Length) / Math.Sqrt(norm.Variance * yVariance), -1, 1);
        }
    }
}
