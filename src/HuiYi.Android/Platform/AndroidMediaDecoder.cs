using Android.Content;
using Android.Media;
using Android.OS;
using Android.Provider;
using HuiYi.Audio;
using HuiYi.Localization;
using HuiYi.Speech;
using Encoding = Android.Media.Encoding;
using Uri = Android.Net.Uri;

namespace HuiYi.App.Platform;

/// Opens local audio or video documents via MediaExtractor + MediaCodec and streams
/// 16 kHz mono float audio chunks into HuiYi's offline recognition pipeline.
public sealed class AndroidMediaDecoder
{
    private const int Pcm24BitPackedEncodingValue = 21; // AudioFormat.ENCODING_PCM_24BIT_PACKED (API 31+)
    private const int Pcm32BitEncodingValue = 22;       // AudioFormat.ENCODING_PCM_32BIT (API 31+)
    private const long CodecTimeoutUs = 10_000;
    private const int MaxEosDrainTimeouts = 1_000;      // 10s guard after input EOS

    private AndroidMediaDecoder() { }

    /// Resolves a user-facing title from OpenableColumns.DisplayName (stripping file extension).
    public static string ResolveTitle(Context context, Uri uri)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(uri);

        string? displayName = null;
        try
        {
            using var cursor = context.ContentResolver?.Query(
                uri,
                [IOpenableColumns.DisplayName],
                null,
                null,
                null);
            if (cursor != null && cursor.MoveToFirst())
            {
                var col = cursor.GetColumnIndex(IOpenableColumns.DisplayName);
                if (col >= 0 && !cursor.IsNull(col))
                    displayName = cursor.GetString(col);
            }
        }
        catch
        {
            // Fall back to file URI path or default localized title.
        }

        if (string.IsNullOrWhiteSpace(displayName)
            && string.Equals(uri.Scheme, ContentResolver.SchemeFile, StringComparison.OrdinalIgnoreCase))
        {
            displayName = uri.Path;
        }

        if (!string.IsNullOrWhiteSpace(displayName))
        {
            var stripped = Path.GetFileNameWithoutExtension(displayName.Trim());
            if (!string.IsNullOrWhiteSpace(stripped))
                return stripped.Trim();
        }

        return L.T("导入音视频");
    }

    /// Probes the first audio track from `uri` and returns its display title, duration in seconds,
    /// and a finite 16 kHz mono float audio source. Throws InvalidOperationException if no audio track exists.
    public static (string Title, double Duration, IFiniteAudioSource Source) Open(Context context, Uri uri)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(uri);

        var appContext = context.ApplicationContext ?? context;
        var resolver = appContext.ContentResolver
            ?? throw new InvalidOperationException(L.T("文件没有可识别的音轨"));

        var title = ResolveTitle(appContext, uri);
        var fd = resolver.OpenFileDescriptor(uri, "r")
            ?? throw new FileNotFoundException("Unable to open selected document descriptor.");
        return Open(fd, title);
    }

    /// Probes the first audio track from a pre-opened `ParcelFileDescriptor` (taking ownership of `fd`
    /// and closing it on error or source disposal). Used for external share intents so temporary URI
    /// grants captured on the Activity survive background handoff on OEM ROMs.
    public static (string Title, double Duration, IFiniteAudioSource Source) Open(ParcelFileDescriptor fd, string title)
    {
        ArgumentNullException.ThrowIfNull(fd);
        var resolvedTitle = string.IsNullOrWhiteSpace(title) ? L.T("导入音视频") : title.Trim();
        ParcelFileDescriptor? ownedFd = fd;
        MediaExtractor? extractor = null;
        MediaFormat? selectedFormat = null;
        string? selectedMime = null;
        var selectedTrack = -1;

        try
        {
            var nativeFd = ownedFd.FileDescriptor
                ?? throw new IOException("Invalid native file descriptor.");

            extractor = new MediaExtractor();
            try
            {
                extractor.SetDataSource(nativeFd);
            }
            catch (Java.Lang.Exception ex)
            {
                Log.Debug($"media-decoder: extractor SetDataSource failed ({ex.GetType().Name})");
                throw new InvalidOperationException(L.T("文件没有可识别的音轨"), ex);
            }

            var trackCount = extractor.TrackCount;
            for (var i = 0; i < trackCount; i++)
            {
                var trackFormat = extractor.GetTrackFormat(i);
                var mime = trackFormat.GetString(MediaFormat.KeyMime);
                if (!string.IsNullOrWhiteSpace(mime)
                    && mime.StartsWith("audio/", StringComparison.OrdinalIgnoreCase))
                {
                    selectedTrack = i;
                    selectedFormat = trackFormat;
                    selectedMime = mime;
                    break;
                }
                trackFormat.Dispose();
            }

            if (selectedTrack < 0 || selectedFormat == null || string.IsNullOrWhiteSpace(selectedMime))
                throw new InvalidOperationException(L.T("文件没有可识别的音轨"));

            var durationUs = selectedFormat.ContainsKey(MediaFormat.KeyDuration)
                ? selectedFormat.GetLong(MediaFormat.KeyDuration)
                : 0L;
            if (durationUs <= 0)
                throw new InvalidOperationException(L.T("文件没有可识别的音轨"));

            extractor.SelectTrack(selectedTrack);

            var sampleRate = ReadPositiveInt(selectedFormat, MediaFormat.KeySampleRate, Recognizer.SampleRate);
            var channelCount = ReadPositiveInt(selectedFormat, MediaFormat.KeyChannelCount, 1);
            var (bitsPerSample, isFloat) = ReadPcmFormat(selectedFormat, defaultBits: 16, defaultFloat: false);

            var source = new AndroidMediaFileSource(
                ownedFd,
                extractor,
                selectedFormat,
                selectedMime,
                sampleRate,
                channelCount,
                bitsPerSample,
                isFloat);

            // Ownership transferred to AndroidMediaFileSource.
            ownedFd = null;
            extractor = null;
            selectedFormat = null;

            return (resolvedTitle, durationUs / 1_000_000.0, source);
        }
        catch
        {
            try { selectedFormat?.Dispose(); } catch { }
            try { extractor?.Release(); } catch { }
            try { extractor?.Dispose(); } catch { }
            try { ownedFd?.Close(); } catch { }
            try { ownedFd?.Dispose(); } catch { }
            throw;
        }
    }

    private static int ReadPositiveInt(MediaFormat format, string key, int fallback)
    {
        if (!format.ContainsKey(key)) return fallback;
        var val = format.GetInteger(key);
        return val > 0 ? val : fallback;
    }

    private static (int BitsPerSample, bool IsFloat) ReadPcmFormat(
        MediaFormat format,
        int defaultBits,
        bool defaultFloat)
    {
        if (!format.ContainsKey(MediaFormat.KeyPcmEncoding))
            return (defaultBits, defaultFloat);

        var raw = format.GetInteger(MediaFormat.KeyPcmEncoding);
        var enc = (Encoding)raw;
        if (enc == Encoding.PcmFloat) return (32, true);
        if (enc == Encoding.Pcm16bit) return (16, false);
        if (enc == Encoding.Pcm8bit) return (8, false);
        if (raw == Pcm24BitPackedEncodingValue) return (24, false);
        if (raw == Pcm32BitEncodingValue) return (32, false);
        return (defaultBits, defaultFloat);
    }

    private sealed class AndroidMediaFileSource(
        ParcelFileDescriptor fd,
        MediaExtractor extractor,
        MediaFormat format,
        string mime,
        int sampleRate,
        int channelCount,
        int bitsPerSample,
        bool isFloat) : IFiniteAudioSource
    {
        public bool CanWait => true;
        public event Action<float[]>? Samples;
        public event Action<string>? Failed;
        public event Action? Finished;

        private readonly object lifecycleGate = new();
        private readonly CancellationTokenSource cts = new();
        private ParcelFileDescriptor? fd = fd;
        private MediaExtractor? extractor = extractor;
        private MediaFormat? format = format;
        private Task? workerTask;
        private bool started;
        private bool disposed;

        public void Start()
        {
            lock (lifecycleGate)
            {
                ObjectDisposedException.ThrowIf(disposed, this);
                if (started) return;
                started = true;
                var token = cts.Token;
                workerTask = Task.Run(() => DecodeLoop(token));
            }
        }

        public void Stop()
        {
            try { cts.Cancel(); } catch (ObjectDisposedException) { }
        }

        public void Dispose()
        {
            Task? running;
            lock (lifecycleGate)
            {
                if (disposed) return;
                disposed = true;
                running = workerTask;
            }

            Stop();

            if (running == null)
            {
                ReleaseExtractorAndFd();
                try { cts.Dispose(); } catch { }
            }
            else if (Looper.MainLooper?.IsCurrentThread != true)
            {
                try { running.Wait(5000); } catch { }
                if (running.IsCompleted)
                {
                    try { cts.Dispose(); } catch { }
                }
            }
        }

        private void DecodeLoop(CancellationToken token)
        {
            MediaCodec? codec = null;
            MediaCodec.BufferInfo? info = null;
            var codecStarted = false;

            try
            {
                if (extractor == null || format == null || fd == null)
                    throw new InvalidOperationException(L.T("文件没有可识别的音轨"));

                codec = MediaCodec.CreateDecoderByType(mime);
                codec.Configure(format, surface: null, crypto: null, flags: MediaCodecConfigFlags.None);
                codec.Start();
                codecStarted = true;

                var currentRate = sampleRate;
                var currentChannels = channelCount;
                var currentBits = bitsPerSample;
                var currentFloat = isFloat;
                var resampler = new Resampler(currentRate);

                info = new MediaCodec.BufferInfo();
                var pcmScratch = Array.Empty<byte>();
                var inputDone = false;
                var outputDone = false;
                var eosTimeouts = 0;

                while (!outputDone && !token.IsCancellationRequested)
                {
                    var fedInput = false;
                    if (!inputDone)
                    {
                        var inIdx = codec.DequeueInputBuffer(0);
                        if (inIdx >= 0)
                        {
                            fedInput = true;
                            using var inputBuffer = codec.GetInputBuffer(inIdx);
                            inputBuffer?.Clear();
                            var sampleSize = inputBuffer != null ? extractor.ReadSampleData(inputBuffer, 0) : -1;
                            if (sampleSize < 0)
                            {
                                codec.QueueInputBuffer(inIdx, 0, 0, 0, MediaCodecBufferFlags.EndOfStream);
                                inputDone = true;
                            }
                            else
                            {
                                var pts = extractor.SampleTime;
                                if (pts < 0) pts = 0;
                                codec.QueueInputBuffer(inIdx, 0, sampleSize, pts, MediaCodecBufferFlags.None);
                                extractor.Advance();
                            }
                        }
                    }

                    var waitUs = fedInput ? 0L : CodecTimeoutUs;
                    while (!outputDone && !token.IsCancellationRequested)
                    {
                        var outIdx = codec.DequeueOutputBuffer(info, waitUs);
                        waitUs = 0;

                        if (outIdx == (int)MediaCodecInfoState.TryAgainLater)
                        {
                            if (inputDone && ++eosTimeouts >= MaxEosDrainTimeouts)
                                throw new TimeoutException("MediaCodec timed out waiting for output EOS.");
                            break;
                        }

                        eosTimeouts = 0;

                        if (outIdx == (int)MediaCodecInfoState.OutputFormatChanged)
                        {
                            using var newFormat = codec.OutputFormat;
                            UpdateOutputFormat(
                                newFormat,
                                ref currentRate,
                                ref currentChannels,
                                ref currentBits,
                                ref currentFloat,
                                ref resampler);
                            continue;
                        }

                        if (outIdx == (int)MediaCodecInfoState.OutputBuffersChanged)
                            continue;

                        if (outIdx < 0)
                            continue;

                        try
                        {
                            if ((info.Flags & MediaCodecBufferFlags.CodecConfig) == 0 && info.Size > 0)
                            {
                                using var outBuf = codec.GetOutputBuffer(outIdx);
                                if (outBuf != null)
                                {
                                    EmitOutputPcm(
                                        outBuf,
                                        info.Offset,
                                        info.Size,
                                        currentChannels,
                                        currentBits,
                                        currentFloat,
                                        resampler,
                                        ref pcmScratch);
                                }
                            }
                        }
                        finally
                        {
                            codec.ReleaseOutputBuffer(outIdx, false);
                        }

                        if ((info.Flags & MediaCodecBufferFlags.EndOfStream) != 0)
                        {
                            outputDone = true;
                            break;
                        }
                    }
                }

                if (outputDone && !token.IsCancellationRequested)
                {
                    // Append 2 seconds of silence so ListenEngine flushes the final sentence.
                    for (var i = 0; i < 20 && !token.IsCancellationRequested; i++)
                    {
                        Samples?.Invoke(new float[Recognizer.SampleRate / 10]);
                    }
                    if (!token.IsCancellationRequested)
                    {
                        Finished?.Invoke();
                    }
                }
            }
            catch (System.OperationCanceledException)
            {
                // Stopped or disposed before EOF.
            }
            catch (Exception ex)
            {
                if (!token.IsCancellationRequested)
                {
                    Log.Debug($"media-decoder: decode failed ({ex.GetType().Name})");
                    Failed?.Invoke(L.T("无法解码该音视频文件"));
                }
            }
            finally
            {
                try { info?.Dispose(); } catch { }
                if (codec != null)
                {
                    if (codecStarted)
                    {
                        try { codec.Stop(); } catch { }
                    }
                    try { codec.Release(); } catch { }
                    try { codec.Dispose(); } catch { }
                }
                ReleaseExtractorAndFd();
            }
        }

        private void EmitOutputPcm(
            Java.Nio.ByteBuffer outBuf,
            int offset,
            int size,
            int channels,
            int bits,
            bool floatPcm,
            Resampler resampler,
            ref byte[] scratch)
        {
            var capacity = outBuf.Capacity();
            if (offset < 0 || size <= 0 || offset >= capacity) return;
            var readable = Math.Min(size, capacity - offset);
            if (readable <= 0) return;

            if (scratch.Length < readable)
                scratch = new byte[readable];

            outBuf.Clear();
            outBuf.Limit(offset + readable);
            outBuf.Position(offset);
            outBuf.Get(scratch, 0, readable);

            var span = scratch.AsSpan(0, readable);
            var mono = ConvertToMonoFloat(span, channels, bits, floatPcm);
            if (mono.Length == 0) return;

            var resampled = resampler.Process(mono);
            if (resampled.Length > 0)
                Samples?.Invoke(resampled);
        }

        private static float[] ConvertToMonoFloat(ReadOnlySpan<byte> buffer, int channels, int bits, bool floatPcm)
        {
            if (channels <= 0) return [];
            if ((bits == 16 && !floatPcm) || bits == 32)
                return Resampler.ToMonoFloat(buffer, channels, bits, floatPcm);

            if (bits == 8 && !floatPcm)
            {
                var frames = buffer.Length / channels;
                var mono = new float[frames];
                for (var f = 0; f < frames; f++)
                {
                    float sum = 0;
                    var row = f * channels;
                    for (var c = 0; c < channels; c++)
                        sum += (buffer[row + c] - 128) / 128f;
                    mono[f] = sum / channels;
                }
                return mono;
            }

            if (bits == 24 && !floatPcm)
            {
                var frames = buffer.Length / 3 / channels;
                var mono = new float[frames];
                for (var f = 0; f < frames; f++)
                {
                    float sum = 0;
                    for (var c = 0; c < channels; c++)
                    {
                        var idx = (f * channels + c) * 3;
                        int sample = buffer[idx] | (buffer[idx + 1] << 8) | ((sbyte)buffer[idx + 2] << 16);
                        sum += sample / 8388608f;
                    }
                    mono[f] = sum / channels;
                }
                return mono;
            }

            throw new NotSupportedException($"Unsupported decoded audio format {channels} ch {bits}-bit {(floatPcm ? "float" : "pcm")}");
        }

        private static void UpdateOutputFormat(
            MediaFormat? newFormat,
            ref int currentRate,
            ref int currentChannels,
            ref int currentBits,
            ref bool currentFloat,
            ref Resampler resampler)
        {
            if (newFormat == null) return;

            var nextRate = ReadPositiveInt(newFormat, MediaFormat.KeySampleRate, currentRate);
            var nextChannels = ReadPositiveInt(newFormat, MediaFormat.KeyChannelCount, currentChannels);
            var (nextBits, nextFloat) = ReadPcmFormat(newFormat, currentBits, currentFloat);

            if (nextRate != currentRate)
            {
                currentRate = nextRate;
                resampler = new Resampler(currentRate);
            }
            currentChannels = nextChannels;
            currentBits = nextBits;
            currentFloat = nextFloat;
        }

        private void ReleaseExtractorAndFd()
        {
            MediaFormat? localFormat;
            MediaExtractor? localExtractor;
            ParcelFileDescriptor? localFd;

            lock (lifecycleGate)
            {
                localFormat = format;
                format = null;
                localExtractor = extractor;
                extractor = null;
                localFd = fd;
                fd = null;
            }

            try { localFormat?.Dispose(); } catch { }
            try { localExtractor?.Release(); } catch { }
            try { localExtractor?.Dispose(); } catch { }
            try { localFd?.Close(); } catch { }
            try { localFd?.Dispose(); } catch { }
        }
    }
}
