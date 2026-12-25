using System.Buffers.Binary;
using System.Net;
using System.Text;
using System.Text.RegularExpressions;
using HuiYi.Speech;

namespace HuiYi.Tests;

public sealed partial class CloudSpeechTests
{
    [Fact]
    public async Task CompatibleEndpointPostsMultipartWavAndAcceptsOptionalWordTimes()
    {
        using var listener = Listen(out var endpoint);
        var handled = Task.Run(async () =>
        {
            var context = await listener.GetContextAsync();
            var request = context.Request;
            Assert.Equal("POST", request.HttpMethod);
            Assert.Equal("/v1/audio/transcriptions", request.Url!.AbsolutePath);
            Assert.Equal("Bearer fixture", request.Headers["Authorization"]);
            Assert.StartsWith("multipart/form-data; boundary=", request.ContentType);
            using var buffer = new MemoryStream();
            await request.InputStream.CopyToAsync(buffer);
            var bytes = buffer.ToArray();
            var body = Encoding.Latin1.GetString(bytes);
            Assert.Matches("name=\"?file\"?; filename=\"?speech\\.wav", body);
            Assert.Contains("Content-Type: audio/wav", body);
            Assert.Matches("name=\"?model\"?\\r\\n\\r\\ncustom-model", body);
            Assert.Matches("name=\"?language\"?\\r\\n\\r\\nen", body);
            Assert.Matches("name=\"?response_format\"?\\r\\n\\r\\njson", body);
            AssertWave(bytes, body.IndexOf("RIFF", StringComparison.Ordinal));
            await Reply(context, 200, """{"text":"Huiyi works.","language":"en","words":[{"word":"Huiyi","start":0.15},{"word":"works.","start":0.43}]}""");
        });
        using var recognizer = new OpenAiSpeechRecognizer(new Uri(endpoint, "/v1/").AbsoluteUri, "fixture", "custom-model", "en-US")
        {
            Fix = text => (text.Replace("Huiyi", "HuiYi"), []),
        };
        var result = await Task.Run(() => recognizer.Recognize(Clip));
        await handled.WaitAsync(TimeSpan.FromSeconds(3));
        Assert.Equal("HuiYi works.", result.Text);
        Assert.Equal("en", result.Lang);
        Assert.Equal(new[] { 0.15f, 0.43f }, result.Times);
        using var engine = new ListenEngine(recognizer, new ModelStore());
        Assert.Equal(TimeSpan.Zero, engine.PartialEvery);
    }

    [Fact]
    public async Task CompatibleEndpointTimesOutAndFallsBackWithoutResending()
    {
        using var listener = Listen(out var endpoint);
        var timedOut = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var handled = Task.Run(async () =>
        {
            var first = await listener.GetContextAsync();
            using var drain = new StreamReader(first.Request.InputStream);
            Assert.DoesNotContain("name=language", await drain.ReadToEndAsync());
            await timedOut.Task;
            first.Response.Abort();
        });
        var fallback = new Local();
        var notices = new List<bool>();
        using var recognizer = new OpenAiSpeechRecognizer(endpoint.AbsoluteUri, "fixture", "model", "auto", fallback,
            notices.Add, TimeSpan.FromMilliseconds(700));
        var result = await Task.Run(() => recognizer.Recognize(Clip));
        timedOut.SetResult();
        await handled.WaitAsync(TimeSpan.FromSeconds(3));
        Assert.False(listener.GetContextAsync().IsCompletedSuccessfully);
        Assert.Equal("local", result.Text);
        Assert.Equal(1, fallback.Count);
        Assert.Equal(new[] { true }, notices);
    }

    [Theory]
    [InlineData("https://example.test/v1/", true)]
    [InlineData("http://127.0.0.1:1234/v1", true)]
    [InlineData("http://example.test/v1", false)]
    [InlineData("https://user:secret@example.test/v1", false)]
    [InlineData("https://example.test/v1?key=fixture", false)]
    [InlineData("https://example.test/v1/audio/transcriptions", false)]
    public void CompatibleBaseUrlRejectsInsecureOrCredentialBearingAddresses(string address, bool accepted) =>
        Assert.Equal(accepted, OpenAiSpeechRecognizer.TryBaseUrl(address, out _));

    private static void AssertWave(byte[] bytes, int start)
    {
        Assert.True(start >= 0);
        var header = bytes.AsSpan(start, 44);
        Assert.Equal("WAVE", Encoding.ASCII.GetString(header[8..12]));
        Assert.Equal(1, BinaryPrimitives.ReadInt16LittleEndian(header[22..]));
        Assert.Equal(16000, BinaryPrimitives.ReadInt32LittleEndian(header[24..]));
        Assert.Equal(16, BinaryPrimitives.ReadInt16LittleEndian(header[34..]));
        Assert.Equal(3200, BinaryPrimitives.ReadInt32LittleEndian(header[40..]));
        Assert.Equal(16383, BinaryPrimitives.ReadInt16LittleEndian(bytes.AsSpan(start + 44)));
    }

    private static async Task Reply(HttpListenerContext request, int status, string body)
    {
        request.Response.StatusCode = status;
        request.Response.ContentType = "application/json";
        var bytes = Encoding.UTF8.GetBytes(body);
        request.Response.ContentLength64 = bytes.Length;
        await request.Response.OutputStream.WriteAsync(bytes);
        request.Response.Close();
    }
}
