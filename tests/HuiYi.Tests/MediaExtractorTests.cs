using System.Net;
using System.Security.Cryptography;
using HuiYi.Audio;
using HuiYi.Speech;

namespace HuiYi.Tests;

public sealed class MediaExtractorTests : IDisposable
{
    private readonly string root = Directory.CreateTempSubdirectory("huiyi-media-test-").FullName;
    private static readonly byte[] Expected = [1, 3, 5, 7, 9];
    private static ModelStore.ModelFile Pin() => new("asset.zip", ["https://unit.test/asset.zip"], Expected.Length,
        Convert.ToHexString(SHA256.HashData(Expected)).ToLowerInvariant());

#if WINDOWS
    [Fact]
    public async Task NativeWavTakesPrecedenceWithoutConsent()
    {
        var file = Path.Combine(root, "有 空格的音频.wav");
        using (var writer = new Pcm16WavWriter(file)) writer.Write(new float[16_000]);
        IMediaAudioExtractor extractor = new WindowsMediaAudioExtractor((_, _) => throw new InvalidOperationException("WAV asked for ffmpeg"));
        using var result = await extractor.OpenAsync(file, null, CancellationToken.None);
        Assert.InRange(result.DurationSeconds, 0.99, 1.01);
    }

#endif

    [Fact]
    public async Task WrongHashDoesNotPublishAnAsset()
    {
        using var http = new HttpClient(new Handler((_, _) => Task.FromResult(Response([2, 4, 6, 8, 10]))));
        var target = Path.Combine(root, "asset.zip");
        var error = await Assert.ThrowsAsync<IOException>(() => ModelStore.EnsureVerifiedFileAsync(http, Pin(), target, null, CancellationToken.None));
        Assert.IsType<InvalidDataException>(error.InnerException);
        Assert.False(File.Exists(target));
        Assert.False(File.Exists(target + ".part"));
    }

    [Fact]
    public async Task ValidExistingAssetIsVerifiedAndReusedWithoutNetwork()
    {
        using var http = new HttpClient(new Handler((_, _) => throw new InvalidOperationException("download should be skipped")));
        var target = Path.Combine(root, "asset.zip");
        await File.WriteAllBytesAsync(target, Expected);
        await ModelStore.EnsureVerifiedFileAsync(http, Pin(), target, null, CancellationToken.None);
        Assert.True(File.Exists(target + ".ok"));
        Assert.Equal(Expected, await File.ReadAllBytesAsync(target));
    }

    [Fact]
    public async Task CancellationDoesNotPublishAndAnExistingPartialResumes()
    {
        var target = Path.Combine(root, "asset.zip");
        await File.WriteAllBytesAsync(target + ".part", Expected[..2]);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var waiting = new HttpClient(new Handler(async (_, token) =>
        {
            started.TrySetResult();
            await Task.Delay(Timeout.Infinite, token);
            return Response(Expected);
        }));
        using var cancel = new CancellationTokenSource();
        var task = ModelStore.EnsureVerifiedFileAsync(waiting, Pin(), target, null, cancel.Token);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        cancel.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => task);
        Assert.False(File.Exists(target));
        using var retry = new HttpClient(new Handler((request, _) =>
        {
            Assert.Equal("bytes=2-4", request.Headers.Range?.ToString());
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.PartialContent)
            {
                Content = new ByteArrayContent(Expected[2..]) { Headers = { ContentRange = new(2, 4, Expected.Length) } },
            });
        }));
        await ModelStore.EnsureVerifiedFileAsync(retry, Pin(), target, null, CancellationToken.None);
        Assert.Equal(Expected, await File.ReadAllBytesAsync(target));
    }

    private static HttpResponseMessage Response(byte[] bytes) => new(HttpStatusCode.OK) { Content = new ByteArrayContent(bytes) };

    private sealed class Handler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) => send(request, cancellationToken);
    }

    public void Dispose() => Directory.Delete(root, recursive: true);
}
