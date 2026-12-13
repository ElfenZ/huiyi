using System.Text.Json;
using HuiYi.Speech;

namespace HuiYi.Tests;

public sealed partial class CloudSpeechTests
{
    [Theory]
    [InlineData("zh", true)]
    [InlineData("auto", false)]
    public async Task DashScopePostsWavAndInstantVocabularyAndUsesFullFinalText(string language, bool singleSentence)
    {
        using var listener = Listen(out var endpoint);
        var handled = Task.Run(async () =>
        {
            var context = await listener.GetContextAsync();
            var request = context.Request;
            Assert.Equal("POST", request.HttpMethod);
            Assert.Equal("Bearer fixture", request.Headers["Authorization"]);
            Assert.Equal("disable", request.Headers["X-DashScope-SSE"]);
            using var body = await JsonDocument.ParseAsync(request.InputStream);
            var root = body.RootElement;
            Assert.Equal("qwen-audio-3.1-asr-flash", root.GetProperty("model").GetString());
            var message = Assert.Single(root.GetProperty("input").GetProperty("messages").EnumerateArray());
            Assert.Equal("user", message.GetProperty("role").GetString());
            var content = Assert.Single(message.GetProperty("content").EnumerateArray());
            Assert.Equal("input_audio", content.GetProperty("type").GetString());
            var audio = content.GetProperty("input_audio").GetProperty("data").GetString()!;
            const string prefix = "data:audio/wav;base64,";
            Assert.StartsWith(prefix, audio);
            AssertWave(Convert.FromBase64String(audio[prefix.Length..]), 0);
            var parameters = root.GetProperty("parameters");
            Assert.Equal("wav", parameters.GetProperty("format").GetString());
            Assert.Equal("16000", parameters.GetProperty("sample_rate").GetString());
            if (language == "auto") Assert.False(parameters.TryGetProperty("language_hints", out _));
            else Assert.Equal("zh", Assert.Single(parameters.GetProperty("language_hints").EnumerateArray()).GetString());
            var vocab = parameters.GetProperty("vocabulary");
            Assert.Equal(2, vocab.EnumerateObject().Count());
            Assert.Equal(4, vocab.GetProperty("HuiYi").GetInt32());
            Assert.Equal(4, vocab.GetProperty("会译").GetInt32());
            await Reply(context, 200, singleSentence
                ? """{"output":{"text":"会译。","sentence":{"text":"会译。","sentence_end":true,"words":[{"text":"会译","punctuation":"。","fixed":true,"begin_time":50}]}}}"""
                : """{"output":{"text":"没问题。会译。","sentence":{"text":"会译。","sentence_end":true,"words":[{"text":"会译","punctuation":"。","fixed":true,"begin_time":50}]}}}""");
        });
        using var recognizer = new DashScopeSpeechRecognizer(endpoint, "fixture", language,
            () => ["  HuiYi", "huiyi", "会译", "  ", new string('中', 16), "a b c d e f g h"], null, null, null);
        var result = await Task.Run(() => recognizer.Recognize(Clip));
        await handled.WaitAsync(TimeSpan.FromSeconds(3));
        Assert.Equal(singleSentence ? "会译。" : "没问题。会译。", result.Text);
        Assert.Equal("zh-CN", result.Lang);
        if (singleSentence)
        {
            Assert.Equal(new[] { "会译。" }, result.Tokens);
            Assert.Equal(new[] { 0.05f }, result.Times);
        }
        else Assert.Null(result.Times);
    }

    [Theory]
    [InlineData(false, 401, "InvalidApiKey")]
    [InlineData(false, 429, "Throttling.AllocationQuota")]
    [InlineData(true, 429, "Throttling.RateQuota")]
    public async Task DashScopeHandlesTimeoutRateLimitsAuthAndExhaustedQuota(bool timeoutFirst, int httpStatus, string code)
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
            await Reply(final, httpStatus, $$"""{"code":"{{code}}","message":"fixture error body"}""");
        });
        var fallback = new Local();
        using var recognizer = new DashScopeSpeechRecognizer(endpoint, "fixture", null, null, fallback, null, TimeSpan.FromMilliseconds(700));
        Assert.Equal("local", (await Task.Run(() => recognizer.Recognize(Clip))).Text);
        timedOut.TrySetResult();
        await handled.WaitAsync(TimeSpan.FromSeconds(3));
        Assert.Equal(1, fallback.Count);
        Assert.False(listener.GetContextAsync().IsCompletedSuccessfully);
    }

    [Theory]
    [InlineData("llm-abcd", "cn-beijing", "llm-abcd.cn-beijing.maas.aliyuncs.com")]
    [InlineData("llm-abcd", "ap-southeast-1", "llm-abcd.ap-southeast-1.maas.aliyuncs.com")]
    [InlineData("llm-abcd.evil.test", "cn-beijing", null)]
    [InlineData("llm-abcd/", "cn-beijing", null)]
    [InlineData("llm-abcd", "invalid", null)]
    public void DashScopeWorkspaceEndpointUsesOfficialDomains(string workspace, string region, string? host)
    {
        var endpoint = DashScopeSpeechRecognizer.WorkspaceEndpoint(workspace, region);
        Assert.Equal(host, endpoint?.Host);
        if (endpoint == null) return;
        Assert.Equal("https", endpoint.Scheme);
        Assert.Equal("/api/v1/services/aigc/multimodal-generation/generation", endpoint.AbsolutePath);
    }
}
