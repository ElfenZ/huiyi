using System.Runtime.InteropServices;

namespace EchoProbe;

internal record Gap(int StartSample, int EndSample, string Kind);
internal record TimingRun(int StartPacket, int EndPacketExclusive, long FirstFrame, int Frames,
    double StartSeconds, double EndSeconds, string Status, double? MeasuredRateHz, double? RateErrorPpm,
    double? QpcResidualP95Ms);
internal record TimingEvent(int PacketIndex, string Kind, double? Seconds, long? FrameDelta);
internal record Track(float[] Samples, byte[] Observed, List<Gap> Gaps, List<TimingRun> Runs,
    List<TimingEvent> Events, double? FirstPacketArrivalSeconds, double? FirstReliableSampleSeconds,
    double? ArrivalAfterSampleP50Ms, double? ArrivalAfterSampleP95Ms);

internal static class Timeline
{
    public const int Rate = 16000;
    private const double TicksPerSecond = TimeSpan.TicksPerSecond;

    public static Track Build(CaptureData data, long origin, int count)
    {
        var samples = new float[count];
        var observed = new byte[count];
        var runs = new List<TimingRun>();
        var events = new List<TimingEvent>();
        var arrivalDelays = new List<double>();
        double? firstReliableSample = null;
        var currentStart = -1;
        Packet? previous = null;
        var packets = data.Packets;
        for (var i = 0; i < packets.Count; i++)
        {
            var packet = packets[i];
            var usableTime = !packet.Flags.HasFlag(PacketFlags.TimestampError) && packet.Qpc100ns > 0
                && packet.Arrival100ns - packet.Qpc100ns is >= -1_000_000 and <= 20_000_000;
            if (!usableTime)
            {
                CloseRun(i);
                var projected = previous is null ? (double?)null
                    : ProbeClock.Seconds(previous.Qpc100ns - origin) + previous.Frames / (double)data.Rate;
                events.Add(new(i, "unreliableTimestamp", projected, null));
                previous = null;
                continue;
            }
            var seconds = ProbeClock.Seconds(packet.Qpc100ns - origin);
            firstReliableSample ??= seconds;
            arrivalDelays.Add((packet.Arrival100ns - packet.Qpc100ns) / 10000d);
            if (packet.Flags.HasFlag(PacketFlags.Discontinuity))
            {
                CloseRun(i);
                events.Add(new(i, i == 0 ? "initialDiscontinuity" : "deviceDiscontinuity", seconds, null));
            }
            if (previous is not null)
            {
                var delta = packet.DeviceFrame - (previous.DeviceFrame + previous.Frames);
                if (delta != 0 || packet.Qpc100ns <= previous.Qpc100ns)
                {
                    CloseRun(i);
                    events.Add(new(i, delta != 0 ? "deviceFrameJump" : "nonMonotonicQpc", seconds, delta));
                }
            }
            if (currentStart < 0) currentStart = i;
            previous = packet;
        }
        CloseRun(packets.Count);
        arrivalDelays.Sort();
        return new(samples, observed, FindGaps(observed), runs, events,
            packets.Count == 0 ? null : ProbeClock.Seconds(packets[0].Arrival100ns - origin), firstReliableSample,
            Percentile(arrivalDelays, 0.50), Percentile(arrivalDelays, 0.95));

        void CloseRun(int end)
        {
            if (currentStart < 0) return;
            PlaceRun(data, origin, currentStart, end, samples, observed, runs);
            currentStart = -1;
        }
    }

    private static void PlaceRun(CaptureData track, long origin, int from, int to,
        float[] output, byte[] observed, List<TimingRun> runs)
    {
        var first = track.Packets[from];
        var last = track.Packets[to - 1];
        var frames = last.SourceIndex + last.Frames - first.SourceIndex;
        var isMeasured = last.DeviceFrame - first.DeviceFrame >= 2L * track.Rate && to - from >= 20;
        var rate = (double)track.Rate;
        var start = ProbeClock.Seconds(first.Qpc100ns - origin);
        double? measuredRate = null, ppm = null, p95 = null;
        var status = "shortRunNominalRate";
        if (isMeasured)
        {
            double sumX = 0, sumY = 0, sumXX = 0, sumXY = 0;
            for (var i = from; i < to; i++)
            {
                var packet = track.Packets[i];
                var x = (packet.DeviceFrame - first.DeviceFrame) / (double)track.Rate;
                var y = ProbeClock.Seconds(packet.Qpc100ns - first.Qpc100ns);
                sumX += x;
                sumY += y;
                sumXX += x * x;
                sumXY += x * y;
            }
            var n = to - from;
            var slope = (sumXY - sumX * sumY / n) / (sumXX - sumX * sumX / n);
            var intercept = (sumY - slope * sumX) / n;
            rate /= slope;
            measuredRate = rate;
            ppm = (rate / track.Rate - 1) * 1e6;
            var residuals = new double[n];
            for (var i = from; i < to; i++)
            {
                var packet = track.Packets[i];
                var fit = intercept + slope * (packet.DeviceFrame - first.DeviceFrame) / track.Rate;
                residuals[i - from] = Math.Abs(ProbeClock.Seconds(packet.Qpc100ns - first.Qpc100ns) - fit) * 1000;
            }
            Array.Sort(residuals);
            p95 = Percentile(residuals, 0.95);
            if (!double.IsFinite(rate) || Math.Abs(ppm.Value) > 2000 || p95 > 4 || residuals[^1] > 15)
            {
                status = "rejectedClockFit";
                rate = track.Rate;
            }
            else
            {
                status = "qpcFit";
                start += intercept;
            }
        }
        else if (to - from > 1)
        {
            var endpointError = ProbeClock.Seconds(last.Qpc100ns - first.Qpc100ns)
                - (last.DeviceFrame - first.DeviceFrame) / (double)track.Rate;
            if (Math.Abs(endpointError) > 0.008) status = "rejectedShortClockRun";
        }
        var end = start + frames / rate;
        runs.Add(new(from, to, first.DeviceFrame, frames, start, end, status, measuredRate, ppm, p95));
        if (status.StartsWith("rejected", StringComparison.Ordinal)) return;
        var left = (int)Math.Clamp(Math.Ceiling(start * Rate), 0, output.Length);
        var right = (int)Math.Clamp(Math.Ceiling(end * Rate), 0, output.Length);
        if (left == right) return;
        var input = CollectionsMarshal.AsSpan(track.Samples).Slice(first.SourceIndex, frames);
        var step = rate / Rate;
        // This is an offline windowed-sinc resampler, with antialiasing when stepping down to 16 kHz.
        const int phases = 128;
        var radius = (int)Math.Ceiling(10 * Math.Max(1, step));
        var taps = radius * 2;
        var kernels = new double[phases * taps];
        var cutoff = 0.94 / Math.Max(1, step);
        for (var phase = 0; phase < phases; phase++)
        {
            double sum = 0;
            for (var tap = 0; tap < taps; tap++)
            {
                var x = tap - radius + 1 - phase / (double)phases;
                var angle = Math.PI * x * cutoff;
                var window = .5 + .5 * Math.Cos(Math.PI * x / radius);
                var weight = cutoff * (angle == 0 ? 1 : Math.Sin(angle) / angle) * window;
                kernels[phase * taps + tap] = weight;
                sum += weight;
            }
            for (var tap = 0; tap < taps; tap++) kernels[phase * taps + tap] /= sum;
        }
        for (var i = left; i < right; i++)
        {
            if (observed[i] != 0)
            {
                observed[i] = 2; // Two incompatible source spans claim the same sample.
                output[i] = 0;
                continue;
            }
            var at = Math.Max(0, (i / (double)Rate - start) * rate);
            var center = (int)at;
            var kernel = Math.Min(phases - 1, (int)((at - center) * phases)) * taps;
            double value = 0;
            for (var j = 0; j < taps; j++)
                value += input[Math.Clamp(center - radius + 1 + j, 0, frames - 1)] * kernels[kernel + j];
            observed[i] = 1;
            output[i] = (float)Math.Clamp(value, -1, 1);
        }
    }

    private static List<Gap> FindGaps(byte[] observed)
    {
        var gaps = new List<Gap>();
        for (var start = 0; start < observed.Length;)
        {
            var flag = observed[start];
            if (flag == 1) { start++; continue; }
            var end = start + 1;
            while (end < observed.Length && observed[end] == flag) end++;
            gaps.Add(new(start, end, flag == 2 ? "overlappingClockRuns" : "noReliableSamples"));
            start = end;
        }
        return gaps;
    }

    internal static double? Percentile(IReadOnlyList<double> sorted, double fraction) =>
        sorted.Count == 0 ? null : sorted[(int)Math.Round((sorted.Count - 1) * fraction)];
}
