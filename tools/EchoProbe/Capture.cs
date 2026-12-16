using System.Diagnostics;
using System.Runtime.InteropServices;
using NAudio.CoreAudioApi;
using NAudio.Wave;

namespace EchoProbe;

internal record Endpoint(string Id, string Name, string? Controller, uint? FormFactor, bool IsDefault)
{
    public override string ToString()
    {
        var type = FormFactor switch
        {
            1 => "扬声器", 3 => "耳机", 4 => "麦克风", 5 => "耳麦", 9 => "显示器音频", _ => null,
        };
        var suffix = (type, IsDefault) switch
        {
            (not null, true) => $" · {type} / Windows 默认",
            (not null, false) => $" · {type}",
            (null, true) => " · Windows 默认",
            _ => "",
        };
        return Name + suffix;
    }
}

internal static class Devices
{
    public static Endpoint[] List(DataFlow flow)
    {
        using var enumerator = new MMDeviceEnumerator();
        var role = flow == DataFlow.Render ? Role.Multimedia : Role.Communications;
        using var defaultDevice = enumerator.HasDefaultAudioEndpoint(flow, role)
            ? enumerator.GetDefaultAudioEndpoint(flow, role) : null;
        var result = new List<Endpoint>();
        foreach (var device in enumerator.EnumerateAudioEndPoints(flow, DeviceState.Active))
        {
            using (device)
            {
                var endpoint = Describe(device, defaultDevice?.ID);
                if (Allowed(endpoint, flow)) result.Add(endpoint);
            }
        }
        return result.OrderByDescending(x => Preference(x, flow)).ThenByDescending(x => x.IsDefault).ThenBy(x => x.Name).ToArray();
    }

    public static int Pick(Endpoint[] endpoints, DataFlow flow, string? previouslySelected)
    {
        var selected = Array.FindIndex(endpoints, e => e.Id == previouslySelected);
        if (selected >= 0) return selected;
        var preferred = -1;
        var best = 0;
        for (var i = 0; i < endpoints.Length; i++)
        {
            var rank = Preference(endpoints[i], flow);
            if (rank == 0) continue;
            var score = rank * 2 + (endpoints[i].IsDefault ? 1 : 0);
            if (score <= best) continue;
            preferred = i;
            best = score;
        }
        return preferred;
    }

    private static int Preference(Endpoint endpoint, DataFlow flow)
    {
        var realtek = endpoint.Controller?.Contains("VEN_10EC", StringComparison.OrdinalIgnoreCase) == true
            || endpoint.Name.Contains("Realtek", StringComparison.OrdinalIgnoreCase);
        if (flow == DataFlow.Render)
        {
            if (endpoint.FormFactor != 1 || DisplayOrHeadphoneNames.Any(word => endpoint.Name.Contains(word, StringComparison.OrdinalIgnoreCase)))
                return 0;
            return realtek ? 2 : 1;
        }
        if (endpoint.FormFactor != 4) return 0;
        if (!realtek) return 1;
        return endpoint.Name.Contains("阵列", StringComparison.Ordinal) || endpoint.Name.Contains("陣列", StringComparison.Ordinal)
            || endpoint.Name.Contains("array", StringComparison.OrdinalIgnoreCase) ? 3 : 2;
    }

    private static readonly string[] DisplayOrHeadphoneNames = ["HDMI", "DisplayPort", "显示器", "顯示器", "headphone", "headset", "耳机", "耳機", "耳麦"];

    public static Endpoint Describe(MMDevice device, string? defaultId)
    {
        var properties = device.Properties;
        var controllerKey = PropertyKeys.PKEY_Device_ControllerDeviceId;
        var formKey = PropertyKeys.PKEY_AudioEndpoint_FormFactor;
        return new(device.ID, device.FriendlyName,
            properties.Contains(controllerKey) ? properties[controllerKey]?.Value as string : null,
            properties.Contains(formKey) ? properties[formKey]?.Value as uint? : null, device.ID == defaultId);
    }

    public static bool Allowed(Endpoint endpoint, DataFlow flow)
    {
        // Endpoints themselves are SWD\MMDEVAPI even for real hardware. Check the controller.
        // Unknown/software buses are intentionally not selectable; Windows names can be renamed.
        var controller = endpoint.Controller;
        if (controller is null) return false;
        // MMDevice may prefix the controller instance path with an audio association such as "{1}.".
        var separator = controller.IndexOf("}.", StringComparison.Ordinal);
        if (controller.StartsWith('{') && separator >= 0) controller = controller[(separator + 2)..];
        if (!HardwareBuses.Any(bus => controller.StartsWith(bus, StringComparison.OrdinalIgnoreCase))) return false;
        if (VirtualNames.Any(word => endpoint.Name.Contains(word, StringComparison.OrdinalIgnoreCase))) return false;
        return flow != DataFlow.Capture || endpoint.FormFactor is 4 or 5 or 6; // Microphone, headset, handset.
    }

    private static readonly string[] HardwareBuses = ["HDAUDIO\\", "INTELAUDIO\\", "USB\\", "PCI\\", "BTHHFENUM\\", "BTHENUM\\", "BTHLEDEVICE\\", "ACPI\\", "I2S\\", "SDW\\", "SOUNDWIRE\\"];
    private static readonly string[] VirtualNames = ["virtual", "vb-audio", "cable output", "stereo mix", "立体声混音", "立體聲混音", "voicemeeter", "loopback", "sonar", "blackhole", "虚拟", "虛擬"];
}

internal static class ProbeClock
{
    // WASAPI returns QPC converted to 100 ns units. This conversion uses the same Windows counter.
    public static long Now => (long)((Int128)Stopwatch.GetTimestamp() * TimeSpan.TicksPerSecond / Stopwatch.Frequency);
    public static double Seconds(long ticks) => ticks / (double)TimeSpan.TicksPerSecond;
}

[Flags]
internal enum PacketFlags { Discontinuity = 1, Silent = 2, TimestampError = 4 }
internal record Packet(long Arrival100ns, long DeviceFrame, long Qpc100ns, int Frames, PacketFlags Flags, int SourceIndex);
internal record CaptureData(string Name, int Rate, object Format)
{
    public List<Packet> Packets { get; } = [];
    public List<float> Samples { get; } = [];
}

internal interface ICaptureDevice : IDisposable
{
    CaptureData Data { get; }
    void Start();
    void Drain(long until, CaptureStop stop);
}

internal sealed class PacketCapture : ICaptureDevice
{
    private static readonly Guid Pcm = new("00000001-0000-0010-8000-00AA00389B71");
    private static readonly Guid Float = new("00000003-0000-0010-8000-00AA00389B71");
    private readonly MMDevice device;
    private readonly AudioClient audio;
    private readonly AudioCaptureClient packets;
    private readonly WaveFormat format;
    private readonly bool floating;
    private bool started;
    public CaptureData Data { get; }

    public PacketCapture(MMDeviceEnumerator enumerator, Endpoint endpoint, DataFlow flow, string name)
    {
        device = enumerator.GetDevice(endpoint.Id);
        AudioClient? openedAudio = null;
        try
        {
            if (device.State != DeviceState.Active || device.DataFlow != flow || !Devices.Allowed(Devices.Describe(device, null), flow))
                throw new InvalidOperationException($"端点已变化或无法确认是实体设备：{endpoint.Name}。请刷新后重选。");
            audio = openedAudio = device.AudioClient;
            format = audio.MixFormat;
            var encoding = format is WaveFormatExtensible extensible ? extensible.SubFormat
                : format.Encoding == WaveFormatEncoding.IeeeFloat ? Float
                : format.Encoding == WaveFormatEncoding.Pcm ? Pcm : Guid.Empty;
            floating = encoding == Float;
            if (!(floating && format.BitsPerSample == 32 || encoding == Pcm && format.BitsPerSample is 16 or 24 or 32)
                || format.BlockAlign != format.Channels * (format.BitsPerSample / 8))
                throw new NotSupportedException($"{endpoint.Name} 的 WASAPI 混合格式不支持：{format}。");
            Data = new(name, format.SampleRate, new { format.SampleRate, format.Channels, format.BitsPerSample,
                format.BlockAlign, floatingPoint = floating, subFormat = encoding });
            audio.Initialize(AudioClientShareMode.Shared,
                flow == DataFlow.Render ? AudioClientStreamFlags.Loopback : AudioClientStreamFlags.None,
                TimeSpan.TicksPerMillisecond * 100, 0, format, Guid.Empty);
            packets = audio.AudioCaptureClient;
        }
        catch
        {
            try { openedAudio?.Dispose(); }
            finally { device.Dispose(); }
            throw;
        }
    }

    public void Start()
    {
        audio.Start();
        started = true;
    }

    public unsafe void Drain(long until, CaptureStop stop)
    {
        while (!stop.IsRequested && ProbeClock.Now < until && packets.GetNextPacketSize() != 0)
        {
            var pointer = packets.GetBuffer(out var frames, out var flags, out var devicePosition, out var qpcPosition);
            var arrival = ProbeClock.Now;
            try
            {
                if (frames == 0) continue;
                var packetFlags = (PacketFlags)flags;
                var index = Data.Samples.Count;
                Data.Packets.Add(new(arrival, devicePosition, qpcPosition, frames, packetFlags, index));
                if (packetFlags.HasFlag(PacketFlags.Silent))
                {
                    for (var i = 0; i < frames; i++) Data.Samples.Add(0);
                    continue;
                }
                var source = (byte*)pointer;
                var width = format.BitsPerSample / 8;
                for (var frame = 0; frame < frames; frame++)
                {
                    float sum = 0;
                    for (var channel = 0; channel < format.Channels; channel++, source += width)
                    {
                        var value = floating ? *(float*)source : width switch
                        {
                            2 => *(short*)source / 32768f,
                            3 => (source[0] | source[1] << 8 | (sbyte)source[2] << 16) / 8388608f,
                            _ => *(int*)source / 2147483648f,
                        };
                        if (float.IsFinite(value)) sum += Math.Clamp(value, -1f, 1f);
                    }
                    Data.Samples.Add(sum / format.Channels);
                }
            }
            finally { packets.ReleaseBuffer(frames); }
        }
    }

    public void Dispose()
    {
        try { if (started) audio.Stop(); }
        finally
        {
            // MMDevice.AudioClient activates a separate object. AudioClient owns its capture service.
            try { audio.Dispose(); }
            finally { device.Dispose(); }
        }
    }
}

internal record Phase(string Id, string Title, string Instruction, int Start, int End);
internal static class Guide
{
    public static readonly Phase[] Phases =
    [
        new("prepare", "准备", "保持安静。下一段开始播放。", 0, 5),
        new("far", "仅远端", "现在播放非敏感人声；本人保持安静。", 5, 65),
        new("near", "仅本人", "暂停播放，用平时开会的音量朗读。", 65, 105),
        new("double", "同时说话", "恢复播放，同时继续朗读。", 105, 165),
        new("quiet", "安静", "暂停播放，保持安静。", 165, 185),
    ];
    public static int Duration => Phases[^1].End;
    public const string ReadAloud = "请用平时开会的音量循环朗读：我家附近有一个菜市场。最里面那家卖豆腐，旁边的小摊每天换三种水果。上周我买了几个梨，回家才发现篮子里还放着一袋红薯。晚上准备煮一锅粥，再切一点青菜。吃完晚饭，我打算把阳台上的花浇一遍。";
}

internal record CaptureRun(CaptureData Render, CaptureData Mic, long Origin, long End, DateTimeOffset StartedUtc,
    string StopReason, string? Error, Endpoint RenderEndpoint, Endpoint MicEndpoint, string? Source,
    PlaybackMark[]? PlaybackMarks = null);

internal sealed class CaptureStop : IDisposable
{
    private const int Ready = 0, StartingMic = 1, Stopping = 2;
    private readonly ManualResetEventSlim signal = new(false);
    private int state;
    public bool IsRequested => Volatile.Read(ref state) == Stopping;

    public void Request()
    {
        Interlocked.Exchange(ref state, Stopping);
        signal.Set();
    }

    public void StartMic(ICaptureDevice mic)
    {
        // Stop and the permission to enter native Start contend for the same state. If Start
        // already won and is in the driver, the request is honored immediately when it returns.
        if (Interlocked.CompareExchange(ref state, StartingMic, Ready) != Ready) throw new OperationCanceledException();
        ThrowIfRequested();
        mic.Start();
        ThrowIfRequested();
    }

    public void ThrowIfRequested()
    {
        if (IsRequested) throw new OperationCanceledException();
    }

    public void Pause() => signal.Wait(5);
    public void Dispose() => signal.Dispose();
}

internal static class CaptureSession
{
    public static CaptureRun Run(Endpoint render, Endpoint mic, CaptureStop stop, Action<long> started, string? builtInFile)
    {
        if (GuidePlayback.PreviousRunStillStopping)
            throw new InvalidOperationException("上一次播放设备尚未释放。请关闭本工具后重新打开。此次未开启采集。");
        return RunCore(render, mic, stop, started,
            () => OpenEndpoint(render, DataFlow.Render, "render"),
            () => OpenEndpoint(mic, DataFlow.Capture, "mic"),
            builtInFile is null ? null : () => GuidePlayback.Start(render, builtInFile));
    }

    private static ICaptureDevice OpenEndpoint(Endpoint endpoint, DataFlow flow, string name)
    {
        using var enumerator = new MMDeviceEnumerator();
        return new PacketCapture(enumerator, endpoint, flow, name);
    }

    internal static CaptureRun RunCore(Endpoint render, Endpoint mic, CaptureStop stop, Action<long> started,
        Func<ICaptureDevice> openRender, Func<ICaptureDevice> openMic, Func<PlaybackWorker>? startPlayback,
        TimeSpan? playbackStopTimeout = null)
    {
        var renderData = new CaptureData("render", 16000, new { opened = false });
        var micData = new CaptureData("mic", 16000, new { opened = false });
        var origin = ProbeClock.Now;
        var end = origin;
        var utc = DateTimeOffset.UtcNow;
        var reason = "error";
        string? error = null;
        var operation = "打开播放端点";
        ICaptureDevice? renderCapture = null, micCapture = null;
        PlaybackWorker? player = null;
        try
        {
            stop.ThrowIfRequested();
            renderCapture = openRender();
            renderData = renderCapture.Data;
            operation = "启动系统回环";
            stop.ThrowIfRequested();
            renderCapture.Start();
            stop.ThrowIfRequested();
            operation = "打开实体麦克风";
            micCapture = openMic();
            micData = micCapture.Data;
            operation = "启动实体麦克风";
            stop.StartMic(micCapture);
            origin = ProbeClock.Now;
            utc = DateTimeOffset.UtcNow;
            end = origin;
            var deadline = origin + Guide.Duration * TimeSpan.TicksPerSecond;
            started(origin);
            stop.ThrowIfRequested();
            player = startPlayback?.Invoke();
            operation = "读取 WASAPI 数据包";
            while (!stop.IsRequested && ProbeClock.Now < deadline)
            {
                end = ProbeClock.Now;
                renderCapture.Drain(deadline, stop);
                micCapture.Drain(deadline, stop);
                player?.ThrowIfFailed();
                stop.Pause();
            }
            end = Math.Min(deadline, ProbeClock.Now);
            reason = stop.IsRequested ? "userStopped" : "completed";
        }
        catch (OperationCanceledException) when (stop.IsRequested) { reason = "userStopped"; }
        catch (Exception ex) { Fail($"{operation}失败（0x{ex.HResult:X8}）：{ex.Message}"); }
        finally
        {
            player?.RequestStop();
            Release(micCapture, "麦克风");
            Release(renderCapture, "系统回环");
            if (player is not null)
            {
                if (!player.WaitForStop(playbackStopTimeout ?? TimeSpan.FromMilliseconds(750)))
                    Fail("播放设备未在限时内释放；两路采集已关闭。请关闭本工具后重新打开。");
                else if (player.Error is { } playerError) Fail($"内置人声播放失败：{playerError.Message}");
            }
        }
        return new(renderData, micData, origin, end, utc, reason, error, render, mic,
            startPlayback is null ? "manualLocalPlayback" : "builtInOfflineSpeech", player?.Marks);

        void Release(ICaptureDevice? capture, string label)
        {
            try { capture?.Dispose(); }
            catch (Exception ex) { Fail($"释放{label}失败（0x{ex.HResult:X8}）：{ex.Message}"); }
        }

        void Fail(string message)
        {
            reason = "error";
            if (error is null) error = message;
            else if (!error.Contains(message, StringComparison.Ordinal)) error += " " + message;
        }
    }
}
