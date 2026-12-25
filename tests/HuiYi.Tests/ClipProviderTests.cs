using System.Net;
using System.Text;
using HuiYi.Speech;

namespace HuiYi.Tests;

public sealed class ClipProviderTests
{
    private static readonly float[] Clip = Enumerable.Repeat(.25f, 2400).ToArray();
    private static readonly SpeechVocabulary Vocabulary = new([new() { Text = "A&B 诊断" }, new() { Text = "Northwind" }], text => (text, []));

    [Theory]
    [InlineData("nova-3", "multi", "keyterm")]
    [InlineData("nova-2", "auto", "keywords")]
    public async Task DeepgramSendsWavAndParsesWordsWithoutSharingTermsDuringProbe(string model, string language, string termField)
    {
        int count = 0;
        using var http = new HttpClient(new Handler(async (request, token) =>
        {
            var query = request.RequestUri!.Query;
            Assert.Equal("https://api.deepgram.com/v1/listen", request.RequestUri.GetLeftPart(UriPartial.Path));
            Assert.Equal(HttpMethod.Post, request.Method);
            Assert.Equal("Token fixture", request.Headers.Authorization!.ToString());
            Assert.Equal("audio/wav", request.Content!.Headers.ContentType!.MediaType);
            Assert.Equal("RIFF", Encoding.ASCII.GetString((await request.Content.ReadAsByteArrayAsync(token))[..4]));
            Assert.Contains("model=" + model, query);
            Assert.Contains(language == "multi" ? "language=multi" : "detect_language=true", query);
            if (count++ == 0)
            {
                Assert.Contains(termField + "=A%26B%20", query);
                Assert.Contains(termField + "=Northwind", query);
                Assert.Contains("redact_usage=true", query);
            }
            else Assert.DoesNotContain("Northwind", query);
            Assert.DoesNotContain("fixture", query);
            return Reply("""{"results":{"channels":[{"detected_language":"en","alternatives":[{"transcript":" Hello. ","words":[{"word":"hello","punctuated_word":"Hello.","start":0.2}]}]}]}}""");
        }));
        using var asr = new DeepgramSpeechRecognizer("fixture", model, language, http: http);
        var text = asr.Recognize(Clip, default, Vocabulary);
        Assert.Equal("Hello.", text.Text);
        Assert.Equal("en", text.Lang);
        Assert.Equal(new[] { "Hello." }, text.Tokens);
        Assert.Equal(new[] { .2f }, text.Times);
        Assert.True((await asr.TestConnectionAsync(default)).Ok);
        Assert.Equal(2, count);
    }

    [Theory]
    [InlineData(MistralSpeechRecognizer.DefaultModel, true)]
    [InlineData("voxtral-mini-2507", false)]
    public async Task MistralUploadsMultipartAndOnlySendsTermsForSupportedModels(string model, bool supportsTerms)
    {
        int count = 0;
        using var http = new HttpClient(new Handler(async (request, token) =>
        {
            Assert.Equal(MistralSpeechRecognizer.Endpoint, request.RequestUri);
            Assert.Equal(HttpMethod.Post, request.Method);
            Assert.Equal("Bearer fixture", request.Headers.Authorization!.ToString());
            var form = Assert.IsType<MultipartFormDataContent>(request.Content);
            string Name(HttpContent part) => part.Headers.ContentDisposition!.Name!.Trim('"');
            var audio = form.Single(p => Name(p) == "file");
            Assert.Equal("audio/wav", audio.Headers.ContentType!.MediaType);
            Assert.Equal("RIFF", Encoding.ASCII.GetString((await audio.ReadAsByteArrayAsync(token))[..4]));
            Assert.Equal(model, await form.Single(p => Name(p) == "model").ReadAsStringAsync(token));
            Assert.Equal("fr", await form.Single(p => Name(p) == "language").ReadAsStringAsync(token));
            Assert.Equal(count++ == 0 && supportsTerms ? 2 : 0, form.Count(p => Name(p) == "context_bias"));
            Assert.DoesNotContain(form, p => Name(p) is "diarize" or "api_key");
            return Reply("""{"text":" Bonjour. ","language":null}""");
        }));
        using var asr = new MistralSpeechRecognizer("fixture", model, "fr", http: http);
        var text = asr.Recognize(Clip, default, Vocabulary);
        Assert.Equal("Bonjour.", text.Text);
        Assert.Equal("fr", text.Lang);
        Assert.True((await asr.TestConnectionAsync(default)).Ok);
        Assert.Equal(2, count);
    }

    [Fact]
    public async Task ProbeDoesNotRetryApplyGlossaryOrInvokeFailureFallback()
    {
        int count = 0, failures = 0;
        using var http = new HttpClient(new Handler((_, _) =>
        {
            count++;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable)
                { Content = new StringContent("upstream body must stay private") });
        }));
        using var asr = new DeepgramSpeechRecognizer("fixture", "nova-3", failed: _ => failures++, http: http);
        var result = await asr.TestConnectionAsync(default);
        Assert.False(result.Ok);
        Assert.Equal("HTTP 503", result.Message);
        Assert.Equal(1, count);
        Assert.Equal(0, failures);
    }

    private static HttpResponseMessage Reply(string json) => new(HttpStatusCode.OK)
        { Content = new StringContent(json, Encoding.UTF8, "application/json") };

    private sealed class Handler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> invoke) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) => invoke(request, cancellationToken);
    }
}
