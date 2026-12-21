using System.Text.Json;
using System.Text.Json.Serialization;

namespace EchoPressure;

internal static class Stats
{
    public static readonly JsonSerializerOptions Options = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.Never,
        NumberHandling = JsonNumberHandling.AllowNamedFloatingPointLiterals,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    public static object Build(Tracks.Built built, double echoMs,
        IReadOnlyList<(string File, string Sha256)> material, RunResult[] runs, Verdict verdict) => new
    {
        schemaVersion = 1,
        kind = "synthetic-not-recording",
        note = "合成音频；不开麦、不播放、不联网、不写正文。只用于离线复现 queue full dropped 300 chunk(s) 造成的样本与时间轴损失。",
        inputs = new
        {
            material = material.Select(m => new { file = m.File, sha256 = m.Sha256 }),
            sampleRate = Tracks.Rate,
            blockSamples = LiveChunkSource.ChunkSamples,
            trackSeconds = built.Pc.Length / (double)Tracks.Rate,
            echoDelaySeconds = built.EchoDelay,
            echoGain = built.EchoGain,
            markers = Tracks.Markers.Select(m => new { m.Name, atSeconds = m.At, m.Hz, seconds = Tracks.MarkerSeconds }),
            far = Tracks.Far.Select(s => new { atSeconds = s.At, fromSeconds = s.From, seconds = s.Length }),
            near = Tracks.Near.Select(s => new { atSeconds = s.At, fromSeconds = s.From, seconds = s.Length }),
        },
        runs = runs.Select(r => new
        {
            r.Name,
            r.Description,
            r.DropTargetChunks,
            r.QueueCapacityChunks,
            r.WallMs,
            r.StallFromSeconds,
            r.StallBlockedAtSeconds,
            r.StallReleasedAtSeconds,
            r.DropFromSeconds,
            r.DropToSeconds,
            r.CountedDrops,
            measuredDroppedChunks = r.DroppedChunks,
            measuredDroppedSeconds = r.DroppedSamples / (double)Tracks.Rate,
            r.QueueFullLines,
            r.EchoChecks,
            r.EchoDropped,
            r.MicDecodes,
            r.PcDecodes,
            r.MicBusyMs,
            r.PcBusyMs,
            r.PcLines,
            r.MicLines,
            pairs = r.Pairs.Select(p => new
            {
                pcStartSeconds = p.PcStart,
                micStartSeconds = p.MicStart,
                gapSeconds = p.GapSeconds,
                overlap = p.Overlap,
                p.PcChars,
                p.MicChars,
            }),
            medianPairGapSeconds = r.MedianGapSeconds(r.Pairs),
            pairsBeforeDrop = r.PairsBeforeDrop.Select(p => p.GapSeconds),
            pairsAfterDrop = r.PairsAfterDrop.Select(p => p.GapSeconds),
            medianPairGapBeforeDropSeconds = r.MedianGapSeconds(r.PairsBeforeDrop),
            medianPairGapAfterDropSeconds = r.MedianGapSeconds(r.PairsAfterDrop),
            nearOnsets = r.NearOnsets.Select(n => new
            {
                expectedSeconds = double.IsNaN(n.ExpectedSeconds) ? (double?)null : n.ExpectedSeconds,
                lineStartSeconds = double.IsNaN(n.LineStartSeconds) ? (double?)null : n.LineStartSeconds,
                n.DeviationMs,
                n.Chars,
            }),
            channels = r.Channels.Select(c => new
            {
                c.Index,
                c.Channel,
                c.SourceSamples,
                c.PushedSamples,
                c.ReceivedSamples,
                c.AudioEvents,
                c.MaxChunkSamples,
                c.FirstGapSample,
                c.MissingSamples,
                c.MissingChunks,
                c.ResidualMismatches,
                markers = c.Markers.Select(m => new
                {
                    m.Name,
                    m.AtSeconds,
                    m.SourceSample,
                    m.ReceivedSample,
                    m.DeviationMs,
                    m.Peak,
                    found = m.ReceivedSample is not null,
                }),
            }),
            r.Notes,
        }),
        verdict,
    };
}

internal sealed record Verdict(bool Passed, string Text);
