using System.Globalization;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using NAudio.Wave;

namespace EchoProbe;

internal record SavedRun(string Directory, Diagnostic Diagnostic);

internal static class Output
{
    private static readonly JsonSerializerOptions Json = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) },
    };

    public static SavedRun Save(PrivateOutputDirectory output, CaptureRun run, IReadOnlyList<Phase> phases, bool synthetic = false)
    {
        var folder = output.Path;
        try
        {
            var count = (int)Math.Clamp(Math.Ceiling(ProbeClock.Seconds(run.End - run.Origin) * Timeline.Rate),
                0, phases[^1].End * Timeline.Rate);
            var render = Timeline.Build(run.Render, run.Origin, count);
            var mic = Timeline.Build(run.Mic, run.Origin, count);
            var diagnostic = Diagnostics.Evaluate(render, mic, phases, run.StopReason, run.Error);
            var renderSha256 = WriteWave("render.wav", render.Samples);
            var micSha256 = WriteWave("mic.wav", mic.Samples);
            WritePackets("render-packets.csv", run.Render);
            WritePackets("mic-packets.csv", run.Mic);
            WriteJson("diagnostic.json", new
            {
                schemaVersion = 1,
                synthetic,
                comparable = diagnostic.Comparable, // Legacy alias; this remains an automatic screening result.
                captureComplete = run.StopReason == "completed" && run.Error is null && count == phases[^1].End * Timeline.Rate,
                screeningPassed = diagnostic.Comparable,
                renderSha256,
                micSha256,
                diagnostic.Reasons,
                run.StopReason,
                run.Error,
                run.Source,
                plannedPhases = phases,
                playbackTiming = new
                {
                    sourceMarks = run.PlaybackMarks ?? [],
                    renderActivity = Diagnostics.RenderActivity(render),
                    interpretation = "plannedPhases are prompt boundaries on the capture timeline. Source marks log Play/Stop requests and source reads, not audible output. Render activity reports observed loopback signal in 100 ms blocks; it does not identify the speaker, material, or exact acoustic boundary.",
                },
                timeline = new
                {
                    run.StartedUtc, originQpc100ns = run.Origin, stopQpc100ns = run.End,
                    sampleRateHz = Timeline.Rate, channels = 1, bitsPerSample = 16, samplesPerTrack = count,
                    pcm = "signed little-endian; sample n = origin + n/16000 seconds",
                    padding = "All unobserved or overlapping output sample spans are zero-filled and listed as gaps; neither padding nor packet arrival is a sampling-clock observation. Silent WASAPI packets with valid timestamps are observed.",
                },
                render = TrackInfo(run.Render, render, run.RenderEndpoint),
                mic = TrackInfo(run.Mic, mic, run.MicEndpoint),
                stages = diagnostic.Stages,
                delay = diagnostic.Delay,
                clock = new
                {
                    diagnostic.MicMinusRenderClockRatePpm, diagnostic.ClockRateObservationSpanSec,
                    interpretation = "Per-run device frame rate vs WASAPI QPC, not the acoustic lag trend. Estimates can include driver timestamp error.",
                },
                screening = new
                {
                    offsetLimitMs = Diagnostics.OffsetLimitMs, lagTrendLimitMsPerMinute = Diagnostics.TrendLimitMsPerMinute,
                    lagSign = "Positive means the microphone echo follows system playback.",
                    lagOrigin = "Initial lag refers to the first accepted window in the far-only stage, not recording start.",
                    renderIdle = "No reliable render packets during near-only or quiet can be expected. The JSON still marks that span as unobserved, not measured silence.",
                    scope = "Timing and signal screening only. A person must confirm that the near-only stage contains only local speech and the double-talk stage contains both voices at the same time before AEC/ASR evaluation.",
                },
            });
            return new(folder, diagnostic);
        }
        catch (Exception ex)
        {
            throw new IOException($"保存失败，目录中的残留文件不可用于对照：{folder}\n{ex.Message}", ex);
        }

        FileStream CreateFile(string name) => new(Path.Combine(folder, name), FileMode.CreateNew, FileAccess.Write, FileShare.Read);

        string WriteWave(string name, float[] samples)
        {
            using (var file = CreateFile(name))
            using (var writer = new WaveFileWriter(file, new WaveFormat(Timeline.Rate, 16, 1)))
            {
                var block = new short[8192];
                for (var offset = 0; offset < samples.Length; offset += block.Length)
                {
                    var length = Math.Min(block.Length, samples.Length - offset);
                    for (var i = 0; i < length; i++)
                        block[i] = (short)Math.Clamp((int)Math.Round(samples[offset + i] * 32768), short.MinValue, short.MaxValue);
                    writer.Write(MemoryMarshal.AsBytes(block.AsSpan(0, length)));
                }
            }
            // WaveFileWriter finalizes RIFF lengths on dispose. Hash those complete bytes.
            using var verified = File.OpenRead(Path.Combine(folder, name));
            return Convert.ToHexString(SHA256.HashData(verified)).ToLowerInvariant();
        }

        void WritePackets(string name, CaptureData data)
        {
            using var file = CreateFile(name);
            using var writer = new StreamWriter(file, new UTF8Encoding(false));
            writer.WriteLine("packet,arrival_qpc_100ns,first_frame_qpc_100ns,device_frame,frames,flags,source_mono_index");
            for (var i = 0; i < data.Packets.Count; i++)
            {
                var p = data.Packets[i];
                writer.WriteLine(string.Create(CultureInfo.InvariantCulture,
                    $"{i},{p.Arrival100ns},{p.Qpc100ns},{p.DeviceFrame},{p.Frames},{(int)p.Flags},{p.SourceIndex}"));
            }
        }

        void WriteJson(string name, object value)
        {
            // Publish the manifest last. Consumers should require a complete, readable manifest.
            var temp = name + ".tmp";
            using (var file = CreateFile(temp))
            {
                JsonSerializer.Serialize(file, value, Json);
                file.Flush(flushToDisk: true);
            }
            File.Move(Path.Combine(folder, temp), Path.Combine(folder, name));
        }
    }

    private static object TrackInfo(CaptureData data, Track track, Endpoint endpoint) => new
    {
        endpoint,
        nativeFormat = data.Format,
        packetCount = data.Packets.Count,
        nativeFrameCount = data.Samples.Count,
        wasapiSilentPackets = data.Packets.Count(p => p.Flags.HasFlag(PacketFlags.Silent)),
        wasapiTimestampErrorPackets = data.Packets.Count(p => p.Flags.HasFlag(PacketFlags.TimestampError)),
        wasapiDiscontinuityPackets = data.Packets.Count(p => p.Flags.HasFlag(PacketFlags.Discontinuity)),
        track.FirstPacketArrivalSeconds,
        track.FirstReliableSampleSeconds,
        track.ArrivalAfterSampleP50Ms,
        track.ArrivalAfterSampleP95Ms,
        observedOutputSamples = track.Observed.Count(flag => flag == 1),
        paddedOutputSamples = track.Observed.Count(flag => flag != 1),
        track.Gaps,
        track.Runs,
        track.Events,
    };
}
