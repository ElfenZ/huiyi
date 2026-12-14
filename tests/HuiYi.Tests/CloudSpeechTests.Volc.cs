using System.Text.Json;
using HuiYi.Speech;

namespace HuiYi.Tests;

public sealed partial class CloudSpeechTests
{
    [Theory]
    [InlineData("fixture", "en", "en-US")]
    [InlineData("123:fixture", "auto", null)]
    public async Task VolcAuthenticatesPostsWavAndHotwordsAndReadsFinalText(string key, string language, string? wireLanguage)
    {
        using var listener = Listen(out var endpoint);
        endpoint = new(endpoint, "api/v3/auc/bigmodel/recognize/flash");
        var handled = Task.Run(async () =>
        {
            var context = await listener.GetContextAsync();
            var request = context.Request;
            Assert.Equal("POST", request.HttpMethod);
            Assert.Equal(endpoint.AbsolutePath, request.RawUrl);
            Assert.Equal("volc.bigasr.auc_turbo", request.Headers["X-Api-Resource-Id"]);
            Assert.Equal("-1", request.Headers["X-Api-Sequence"]);
            Assert.True(Guid.TryParse(request.Headers["X-Api-Request-Id"], out _));
            var legacy = key.Contains(':');
            Assert.Equal(legacy ? null : "fixture", request.Headers["X-Api-Key"]);
            Assert.Equal(legacy ? "123" : null, request.Headers["X-Api-App-Key"]);
            Assert.Equal(legacy ? "fixture" : null, request.Headers["X-Api-Access-Key"]);
            using var body = await JsonDocument.ParseAsync(request.InputStream);
            var audio = body.RootElement.GetProperty("audio");
            AssertWave(audio.GetProperty("data").GetBytesFromBase64(), 0);
            Assert.Equal("wav", audio.GetProperty("format").GetString());
            Assert.Equal("raw", audio.GetProperty("codec").GetString());
            Assert.Equal(16000, audio.GetProperty("rate").GetInt32());
            Assert.Equal(16, audio.GetProperty("bits").GetInt32());
            Assert.Equal(1, audio.GetProperty("channel").GetInt32());
            Assert.Equal(wireLanguage, audio.TryGetProperty("language", out var lang) ? lang.GetString() : null);
            var options = body.RootElement.GetProperty("request");
            Assert.Equal("bigmodel", options.GetProperty("model_name").GetString());
            Assert.True(options.GetProperty("show_utterances").GetBoolean());
            Assert.False(options.TryGetProperty("enable_auto_lang", out _));
            using var corpus = JsonDocument.Parse(options.GetProperty("corpus").GetProperty("context").GetString()!);
            Assert.Equal("HuiYi", Assert.Single(corpus.RootElement.GetProperty("hotwords").EnumerateArray()).GetProperty("word").GetString());
            context.Response.Headers["X-Api-Status-Code"] = "20000000";
            await Reply(context, 200, """{"result":{"text":" HuiYi works. ","utterances":[{"text":"HuiYi","words":[{"text":"HuiYi","start_time":10}]},{"text":"works.","words":[{"text":"works.","start_time":50}]}]}}""");
        });
        using var recognizer = new VolcSpeechRecognizer(endpoint, key, language, () => [" HuiYi", "huiyi", " "], null, null, null);
        var result = await Task.Run(() => recognizer.Recognize(Clip));
        await handled.WaitAsync(TimeSpan.FromSeconds(3));
        Assert.Equal("HuiYi works.", result.Text);
        Assert.Equal("en", result.Lang);
        Assert.Equal(new[] { 0.01f, 0.05f }, result.Times);
    }

    [Theory]
    [InlineData(false, 401, null, "local")]
    [InlineData(false, 200, "45000001", "local")]
    [InlineData(false, 200, "20000003", "")]
    [InlineData(true, 200, "55000031", "local")]
    public async Task VolcHonorsHttpAndProviderStatusIncludingTimeoutAndSilence(bool timeoutFirst, int httpStatus, string? code, string text)
    {
        using var listener = Listen(out var endpoint);
        var timedOut = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var handled = HandleRequest();
        var fallback = new Local();
        // Status tests should reach the provider response even under parallel test load. Only the
        // timeout case holds the response open and uses a shorter request budget.
        using var recognizer = new VolcSpeechRecognizer(endpoint, "fixture", null, null, fallback, null,
            timeoutFirst ? TimeSpan.FromSeconds(3) : null);
        Recognized result;
        try { result = await Task.Run(() => recognizer.Recognize(Clip)).WaitAsync(TimeSpan.FromSeconds(15)); }
        finally { timedOut.TrySetResult(); }
        await handled.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(text, result.Text);
        Assert.Equal(text.Length > 0 ? 1 : 0, fallback.Count);
        Assert.False(listener.GetContextAsync().IsCompletedSuccessfully);

        async Task HandleRequest()
        {
            var request = await listener.GetContextAsync();
            if (timeoutFirst)
            {
                await timedOut.Task;
                request.Response.Abort();
                return;
            }
            if (code != null) request.Response.Headers["X-Api-Status-Code"] = code;
            await Reply(request, httpStatus, "fixture error body");
        }
    }
}
