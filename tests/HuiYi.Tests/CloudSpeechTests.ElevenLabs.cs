using System.Buffers.Binary;
using System.Text;
using HuiYi.Speech;

namespace HuiYi.Tests;

public sealed partial class CloudSpeechTests
{
    [Theory]
    [InlineData("zh", "cmn", "zh-CN")]
    [InlineData("auto", "eng", "en")]
    public async Task ElevenLabsPostsPcmWithKeytermsAndReturnsFinalTranscript(string hint, string detected, string lang)
    {
        using var listener = Listen(out var endpoint);
        var handled = Task.Run(async () =>
        {
            var context = await listener.GetContextAsync();
            var request = context.Request;
            Assert.Equal("POST", request.HttpMethod);
            Assert.Equal("/v1/speech-to-text", request.RawUrl);
            Assert.Equal("fixture", request.Headers["xi-api-key"]);
            Assert.StartsWith("multipart/form-data; boundary=", request.ContentType);
            using var buffer = new MemoryStream();
            await request.InputStream.CopyToAsync(buffer);
            var bytes = buffer.ToArray();
            var body = Encoding.UTF8.GetString(bytes);
            Assert.Matches("name=\"?file\"?; filename=\"?speech\\.pcm", body);
            Assert.Matches("name=\"?file_format\"?\\r\\n\\r\\npcm_s16le_16", body);
            Assert.Matches("name=\"?model_id\"?\\r\\n\\r\\nscribe_v3", body);
            Assert.Matches("name=\"?tag_audio_events\"?\\r\\n\\r\\nfalse", body);
            if (hint == "auto") Assert.DoesNotContain("language_code", body);
            else Assert.Matches("name=\"?language_code\"?\\r\\n\\r\\nzh", body);
            Assert.Matches("name=\"?keyterms\"?\\r\\n\\r\\nHuiYi", body);
            Assert.Matches("name=\"?keyterms\"?\\r\\n\\r\\n会译", body);
            Assert.DoesNotContain("bad<term", body);
            Assert.DoesNotContain("name=keyterms\r\n\r\nhuiyi", body);
            Assert.DoesNotContain("term098", body);
            var binary = Encoding.Latin1.GetString(bytes);
            var file = binary.IndexOf("speech.pcm", StringComparison.Ordinal);
            var start = binary.IndexOf("\r\n\r\n", file, StringComparison.Ordinal) + 4;
            Assert.Equal(16383, BinaryPrimitives.ReadInt16LittleEndian(bytes.AsSpan(start)));
            Assert.Equal(3200, binary.IndexOf("\r\n--", start, StringComparison.Ordinal) - start);
            await Reply(context, 200, $$"""{"language_code":"{{detected}}","text":" HuiYi works. ","words":[{"type":"word","text":"HuiYi","start":0.01},{"type":"spacing","text":" ","start":0.04},{"type":"word","text":"works.","start":0.05}]}""");
        });
        using var recognizer = new ElevenLabsRecognizer(new Uri(endpoint, "v1/speech-to-text"), "fixture", "scribe_v3", hint,
            () => new[] { " HuiYi", "huiyi", "会译", "bad<term", "one two three four five six", new string('x', 51) }
                .Concat(Enumerable.Range(0, 100).Select(i => $"term{i:D3}")), null, null, null);
        var result = await Task.Run(() => recognizer.Recognize(Clip));
        await handled.WaitAsync(TimeSpan.FromSeconds(3));
        Assert.Equal("HuiYi works.", result.Text);
        Assert.Equal(lang, result.Lang);
        Assert.Equal(new[] { "HuiYi", "works." }, result.Tokens);
        Assert.Equal(new[] { 0.01f, 0.05f }, result.Times);
        using var engine = new ListenEngine(recognizer, new ModelStore());
        Assert.Equal(TimeSpan.Zero, engine.PartialEvery);
    }

    [Theory]
    [InlineData(false, 401)]
    [InlineData(true, 429)]
    public async Task ElevenLabsDoesNotRetryAuthOrTimeout(bool timeoutFirst, int status)
    {
        using var listener = Listen(out var endpoint);
        var timedOut = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var handled = Task.Run(async () =>
        {
            var first = await listener.GetContextAsync();
            if (timeoutFirst)
            {
                await timedOut.Task;
                first.Response.Abort();
                return;
            }
            var final = first;
            await Reply(final, status, "fixture error body");
        });
        var fallback = new Local();
        using var recognizer = new ElevenLabsRecognizer(endpoint, "fixture", "scribe_v3", null, null, fallback, null,
            TimeSpan.FromMilliseconds(700));
        Assert.Equal("local", (await Task.Run(() => recognizer.Recognize(Clip))).Text);
        timedOut.TrySetResult();
        await handled.WaitAsync(TimeSpan.FromSeconds(3));
        Assert.Equal(1, fallback.Count);
        Assert.False(listener.GetContextAsync().IsCompletedSuccessfully);
    }
}
