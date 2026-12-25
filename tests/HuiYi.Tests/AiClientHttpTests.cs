using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using HuiYi.Localization;

namespace HuiYi.Tests;

[Collection("AI key store")]
public sealed class AiClientHttpTests : IDisposable
{
    private readonly IKeyStore? originalBackend = AIKey.Backend;
    private readonly string originalLang = L.Language;
    private readonly InMemoryKeyStore keyStore = new();

    public AiClientHttpTests()
    {
        AIKey.Backend = keyStore;
        L.SetLanguage("zh-CN");
    }

    public void Dispose()
    {
        AIKey.Backend = originalBackend;
        L.SetLanguage(originalLang);
    }

    private AiProvider MakeCustomProvider(string id = "custom-test")
    {
        var p = new AiProvider
        {
            Id = id,
            Preset = "custom",
            Name = "自定义中转",
            BaseUrl = "https://relay.example.com/v1",
            Model = "qwen3.8-flash",
        };
        AIKey.Save(p.Id, "sk-test-1234567890");
        return p;
    }

    [Fact]
    public async Task ScopedGlossaryReachesTheTranslationAndNotesRequests()
    {
        var root = Directory.CreateTempSubdirectory("huiyi-glossary-prompts-");
        try
        {
            var store = new SessionStore(Path.Combine(root.FullName, "sessions"));
            var project = store.CreateGroup("Anchor").Id;
            var glossary = new Glossary(Path.Combine(root.FullName, "glossary.json"), store.HasGroup);
            Assert.Equal(GlossaryWriteResult.Saved, glossary.SaveIn(project,
                new() { Text = "航标平台", Misheard = ["航标平抬"], Translations = new() { ["en"] = "Beacon" } }));
            var start = DateTime.UtcNow.AddMinutes(-2);
            const string raw = "请确认航标平抬能否上线。";
            var id = store.Import(new() { StartedAt = start, EndedAt = start.AddMinutes(1), Lines = [new() { Id = "line", Src = raw }] }, project);
            var prompts = new List<string>();
            using var http = AiClient.CreateDefaultHttpClient(new StubHandler(req =>
            {
                using var body = req.Content!.ReadAsStream();
                var prompt = JsonNode.Parse(body)!["messages"]![0]!["content"]!.GetValue<string>();
                prompts.Add(prompt);
                var answer = prompt.Contains("Subtitle:") ? "Confirm whether Beacon is ready." : "{\"summary\":\"航标平台上线待确认。\",\"topics\":[]}";
                return JsonResponse(HttpStatusCode.OK, JsonSerializer.Serialize(new { choices = new[] { new { message = new { content = answer }, finish_reason = "stop" } } }));
            }));
            var provider = MakeCustomProvider("scoped-glossary-test");
            var ai = new AiClient(http) { Provider = () => provider };
            var translator = new TranslationService(ai) { Terms = glossary, Catalog = [] };
            var notes = new NotesEngine(ai, store) { Terms = glossary, GlossaryProject = _ => project };
            Assert.Equal("Confirm whether Beacon is ready.", await translator.Translate(raw, "zh", "en", TranslationService.Kind.Sentence,
                context: new(NoteTemplates.BuiltIn[0].Id, project)));
            await notes.Update(id, final: true);
            Assert.Contains("航标平台 (written as 航标平抬 in this subtitle) → Beacon", prompts[0]);
            Assert.Contains("航标平台 (the transcript writes it 航标平抬)", prompts[1]);
            Assert.Equal("航标平台上线待确认。", store.Get(id)!.Notes?.Summary);
            Assert.Equal(raw, store.Get(id)!.Lines.Single().Src);
        }
        finally { root.Delete(true); }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CleanupReplacesThePriorDraftOnlyIfAtLeastOneChunkIsUsable(bool usableFirstChunk)
    {
        var root = Directory.CreateTempSubdirectory("huiyi-cleanup-recovery-");
        try
        {
            var store = new SessionStore(root.FullName);
            var meeting = store.Begin();
            var first = "进度5台" + new string('甲', 3100);
            var second = "计划9台" + new string('乙', 3100);
            meeting.Lines = [new() { Id = "a", T = 0, Src = first }, new() { Id = "b", T = 60, Src = second }];
            const string prior = "用户原有整理稿";
            meeting.Cleaned = new() { Covered = 2, UpdatedAt = DateTime.UtcNow, Paragraphs = [new() { Lines = ["a", "b"], Text = prior }] };
            store.End();
            using var http = AiClient.CreateDefaultHttpClient(new StubHandler(req =>
            {
                using var body = req.Content!.ReadAsStream();
                var prompt = JsonNode.Parse(body)!["messages"]![0]!["content"]!.GetValue<string>();
                var answer = prompt.Contains("[P1 ", StringComparison.Ordinal) && usableFirstChunk
                    ? JsonSerializer.Serialize(new { paragraphs = new[] { new { id = 1, text = first + "。" } } })
                    : """{"paragraphs":[{"id":2,"text":"计划8台"}]}""";
                return JsonResponse(HttpStatusCode.OK, JsonSerializer.Serialize(new { choices = new[] { new { message = new { content = answer }, finish_reason = "stop" } } }));
            }));
            var provider = MakeCustomProvider("cleanup-recovery-test");
            var cleanup = new CleanupEngine(new AiClient(http) { Provider = () => provider }, store);
            var ended = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            cleanup.Changed += () => { if (cleanup.WorkingId == null) ended.TrySetResult(); };
            cleanup.Generate(meeting.Id);
            await ended.Task.WaitAsync(TimeSpan.FromSeconds(12));
            var saved = new SessionStore(root.FullName).Snapshot(meeting.Id)!.Cleaned!;
            if (usableFirstChunk)
            {
                Assert.Equal(CleanupEngine.State.Idle, cleanup.Status);
                Assert.Equal(first + "。", saved.Paragraphs[0].Text);
                Assert.Equal(second, saved.Paragraphs[1].Text);
                Assert.True(saved.Paragraphs[1].Kept);
            }
            else
            {
                Assert.Equal(CleanupEngine.State.Failed, cleanup.Status);
                Assert.Equal(meeting.Id, cleanup.LastFailedId);
                Assert.Equal(prior, Assert.Single(saved.Paragraphs).Text);
            }
        }
        finally { root.Delete(true); }
    }

    [Fact]
    public void DesktopTranslationSourceFollowsTheDefaultForLegacyAiAndResetsADeletedPinnedService()
    {
        var normal = ProviderPreset.Find("deepseek").Create();
        var pinned = ProviderPreset.Find("deepseek").Create();
        var settings = new AppSettings { Providers = [normal, pinned], ActiveProviderId = normal.Id };
        settings.MachineTranslator = MachineTranslators.Ai;
        Assert.Null(settings.SelectedTranslationProvider());
        settings.MachineTranslator = MachineTranslators.AiSource(pinned.Id);
        Assert.Same(pinned, settings.SelectedTranslationProvider());
        settings.Providers.Remove(pinned);
        Assert.Null(settings.SelectedTranslationProvider());
        Assert.True(settings.ResetMissingTranslationService());
        Assert.Equal(MachineTranslators.Auto, settings.MachineTranslator);
        Assert.Null(settings.SelectedTranslationProvider());
        Assert.False(settings.ResetMissingTranslationService());
    }

    [Fact]
    public async Task TranslationAndDefault_UseSeparateModelKeyAndCheckState_ForSamePreset()
    {
        var preset = ProviderPreset.Find("deepseek");
        var normal = preset.Create();
        var translation = preset.Create();
        translation.Model = "deepseek-v4-pro";
        Assert.NotEqual(normal.Id, translation.Id);
        Assert.True(AIKey.Save(normal.Id, "default-test"));
        Assert.True(AIKey.Save(translation.Id, "translation-test"));
        AIKey.Backend = keyStore; // Verify persisted key lookup, not just AIKey's cache.
        var original = new AppSettings { Providers = [normal, translation], ActiveProviderId = normal.Id,
            MachineTranslator = MachineTranslators.AiSource(translation.Id) };
        var serialized = JsonSerializer.Serialize(original, HuiYi.Json.Options);
        Assert.DoesNotContain("default-test", serialized);
        Assert.DoesNotContain("translation-test", serialized);
        var settings = JsonSerializer.Deserialize<AppSettings>(serialized, HuiYi.Json.Options)!;
        Assert.Equal(2, settings.Providers.Count);
        var seen = new List<(string? Key, JsonObject Body)>();
        using var http = AiClient.CreateDefaultHttpClient(new StubHandler(req =>
        {
            using var content = req.Content!.ReadAsStream();
            var body = JsonNode.Parse(content)!.AsObject();
            seen.Add((req.Headers.Authorization?.Parameter, body));
            return req.Headers.Authorization?.Parameter == "default-test"
                ? JsonResponse(HttpStatusCode.Unauthorized, "{}")
                : JsonResponse(HttpStatusCode.OK, """{"choices":[{"message":{"content":"Bonjour"},"finish_reason":"stop"}]}""");
        }));
        var ai = new AiClient(http) { Provider = settings.ActiveProvider };
        var translationAi = ai.CreateSibling(settings.SelectedTranslationProvider);
        var translator = new TranslationService(ai, translationAi) { Catalog = [], Machine = () => settings.MachineTranslator };
        await ai.Check();
        Assert.Equal(AiClient.KeyState.Invalid, ai.State);
        Assert.Equal(AiClient.KeyState.Unchecked, translationAi.State);
        await translationAi.Check();
        Assert.Equal(AiClient.KeyState.Ok, translationAi.State);
        foreach (var kind in Enum.GetValues<TranslationService.Kind>())
            Assert.Equal("Bonjour", await translator.Translate("Hello", "en", "fr", kind));
        Assert.Equal(new[] { "default-test", "translation-test", "translation-test", "translation-test", "translation-test" }, seen.Select(r => r.Key));
        Assert.Equal(normal.Model, seen[0].Body["model"]!.GetValue<string>());
        Assert.All(seen.Skip(1), request => Assert.Equal(translation.Model, request.Body["model"]!.GetValue<string>()));
        Assert.All(seen, request =>
        {
            Assert.False(request.Body.ContainsKey("max_tokens"));
            Assert.False(request.Body.ContainsKey("max_completion_tokens"));
            Assert.Equal("disabled", request.Body["thinking"]!["type"]!.GetValue<string>());
        });
        Assert.All(seen.Skip(2), request =>
        {
            var messages = request.Body["messages"]!.AsArray();
            Assert.Equal("system", messages[0]!["role"]!.GetValue<string>());
            Assert.Contains("Subtitle: Hello", messages[0]!["content"]!.GetValue<string>());
            Assert.Equal("Translate.", messages[1]!["content"]!.GetValue<string>());
        });
    }

    [Fact]
    public async Task DefaultHttpClient_AlwaysSendsHuiYiUserAgent_OnCheckAndListModels()
    {
        var seenUserAgents = new List<string>();
        var handler = new StubHandler(req =>
        {
            seenUserAgents.Add(req.Headers.UserAgent.ToString());
            if (req.Method == HttpMethod.Get)
            {
                return JsonResponse(HttpStatusCode.OK, """{"data":[{"id":"qwen3.8-flash"}]}""");
            }
            return JsonResponse(HttpStatusCode.OK, """{"choices":[{"message":{"content":"ok"},"finish_reason":"stop"}]}""");
        });

        using var http = AiClient.CreateDefaultHttpClient(handler);
        var provider = MakeCustomProvider();
        var client = new AiClient(http) { Provider = () => provider };

        var models = await AiClient.ListModels(provider, http);
        await client.Check();

        Assert.Single(models);
        Assert.Equal(AiClient.KeyState.Ok, client.State);
        Assert.Equal(2, seenUserAgents.Count);
        Assert.All(seenUserAgents, ua =>
        {
            Assert.False(string.IsNullOrWhiteSpace(ua));
            Assert.StartsWith("HuiYi/", ua, StringComparison.Ordinal);
        });
    }

    [Fact]
    public async Task Check_On401Unauthorized_MarksKeyInvalid()
    {
        var handler = new StubHandler(_ => JsonResponse(HttpStatusCode.Unauthorized, """{"error":{"message":"Invalid API key"}}"""));
        using var http = AiClient.CreateDefaultHttpClient(handler);
        var provider = MakeCustomProvider("p-401");
        var client = new AiClient(http) { Provider = () => provider };

        await client.Check();

        Assert.Equal(AiClient.KeyState.Invalid, client.State);
        Assert.Null(client.CheckError);
    }

    [Fact]
    public async Task Check_On403ForbiddenWithJsonMessage_MarksUnreachableAndSurfacesServerMessage()
    {
        var handler = new StubHandler(_ => JsonResponse(
            HttpStatusCode.Forbidden,
            """{"error":{"message":"不支持当前工具，请切换其他工具。","code":"abuse_rule_rejected"}}"""));
        using var http = AiClient.CreateDefaultHttpClient(handler);
        var provider = MakeCustomProvider("p-403-json");
        var client = new AiClient(http) { Provider = () => provider };

        await client.Check();

        Assert.Equal(AiClient.KeyState.Unreachable, client.State);
        Assert.True(client.Usable);
        Assert.NotNull(client.CheckError);
        Assert.Contains("403", client.CheckError);
        Assert.Contains("不支持当前工具，请切换其他工具。", client.CheckError);
    }

    [Fact]
    public async Task Check_On403ForbiddenWithHtmlBody_FallsBackToFriendlyMessageWithoutLeakingHtml()
    {
        var handler = new StubHandler(_ => new HttpResponseMessage(HttpStatusCode.Forbidden)
        {
            Content = new StringContent("<html><body>403 Forbidden by WAF</body></html>", Encoding.UTF8, "text/html"),
        });
        using var http = AiClient.CreateDefaultHttpClient(handler);
        var provider = MakeCustomProvider("p-403-html");
        var client = new AiClient(http) { Provider = () => provider };

        await client.Check();

        Assert.Equal(AiClient.KeyState.Unreachable, client.State);
        Assert.NotNull(client.CheckError);
        Assert.Contains("403", client.CheckError);
        Assert.DoesNotContain("<html>", client.CheckError, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task ListModels_Distinguishes401InvalidKeyFrom403Forbidden()
    {
        var provider = MakeCustomProvider("p-models");

        using var http401 = AiClient.CreateDefaultHttpClient(new StubHandler(_ => JsonResponse(HttpStatusCode.Unauthorized, """{"error":"bad key"}""")));
        var ex401 = await Assert.ThrowsAsync<AiException>(() => AiClient.ListModels(provider, http401));
        Assert.Equal(AiFailure.InvalidKey, ex401.Failure);

        using var http403 = AiClient.CreateDefaultHttpClient(new StubHandler(_ => JsonResponse(
            HttpStatusCode.Forbidden,
            """{"message":"当前 user agent 已经限制,请切换工具重试","code":"abuse_rule_rejected"}""")));
        var ex403 = await Assert.ThrowsAsync<AiException>(() => AiClient.ListModels(provider, http403));
        Assert.Equal(AiFailure.Forbidden, ex403.Failure);
        Assert.Equal(403, ex403.StatusCode);
        Assert.Equal("当前 user agent 已经限制,请切换工具重试", ex403.Detail);
    }

    [Fact]
    public void ParseHeaders_ParsesValidLinesAndSkipsInvalidOrFramingHeaders()
    {
        var raw = """
            # comment line

            x-opencode-session: abc:123:def
            User-Agent: opencode/1.0
            Bad Name: nope
            NoColonLine
            Host: evil.example
            Content-Length: 999
            Content-Type: text/plain
            Transfer-Encoding: chunked
            Connection: close
            X-Custom-Title: HuiYi
            """;

        var parsed = AiProvider.ParseHeaders(raw);

        Assert.Equal(
        [
            ("x-opencode-session", "abc:123:def"),
            ("User-Agent", "opencode/1.0"),
            ("X-Custom-Title", "HuiYi"),
        ], parsed);
    }

    [Fact]
    public async Task CustomHeaders_SentOnListModelsAndPostAndOverrideUserAgent()
    {
        var seen = new List<(string? Ua, string? Session)>();
        var handler = new StubHandler(req =>
        {
            var ua = req.Headers.TryGetValues("User-Agent", out var uas) ? string.Join(" ", uas) : null;
            var sess = req.Headers.TryGetValues("x-opencode-session", out var ss) ? string.Join(",", ss) : null;
            seen.Add((ua, sess));
            return req.Method == HttpMethod.Get
                ? JsonResponse(HttpStatusCode.OK, """{"data":[{"id":"demo-model"}]}""")
                : JsonResponse(HttpStatusCode.OK, """{"choices":[{"message":{"content":"ok"}}]}""");
        });
        using var http = AiClient.CreateDefaultHttpClient(handler);
        var provider = MakeCustomProvider("p-custom-headers");
        provider.CustomHeaders = "User-Agent: CustomClient/2.0\nx-opencode-session: s-42";

        var models = await AiClient.ListModels(provider, http);
        Assert.Equal(["demo-model"], models);

        var client = new AiClient(http) { Provider = () => provider };
        await client.Check();

        Assert.Equal(2, seen.Count);
        Assert.All(seen, item =>
        {
            Assert.Equal("CustomClient/2.0", item.Ua);
            Assert.Equal("s-42", item.Session);
        });
    }

    [Fact]
    public async Task Check_On400UnsupportedTemperature_RetriesWithoutTemperatureAndCachesModel()
    {
        var bodies = new List<string>();
        var handler = new AsyncStubHandler(async req =>
        {
            var body = await req.Content!.ReadAsStringAsync();
            bodies.Add(body);
            if (body.Contains("\"temperature\""))
            {
                return JsonResponse(
                    HttpStatusCode.BadRequest,
                    """{"error":{"message":"Unsupported value: 'temperature' does not support 0.2 with this model. Only the default (1) value is supported.","type":"invalid_request_error","param":"temperature"}}""");
            }
            return JsonResponse(HttpStatusCode.OK, """{"choices":[{"message":{"content":"hi"}}]}""");
        });
        using var http = AiClient.CreateDefaultHttpClient(handler);
        var provider = MakeCustomProvider("p-temp-fallback");
        provider.Preset = "openai";
        provider.BaseUrl = "https://api.openai.com/v1";
        provider.Model = "gpt-6-temp-test";
        var client = new AiClient(http) { Provider = () => provider };

        await client.Check();
        Assert.Equal(AiClient.KeyState.Ok, client.State);
        Assert.Equal(2, bodies.Count);
        Assert.Contains("\"temperature\"", bodies[0]);
        Assert.DoesNotContain("\"temperature\"", bodies[1]);

        // Second check skips temperature immediately without wasting a 400 round-trip.
        await client.Check();
        Assert.Equal(AiClient.KeyState.Ok, client.State);
        Assert.Equal(3, bodies.Count);
        Assert.DoesNotContain("\"temperature\"", bodies[2]);
    }

    [Fact]
    public async Task Check_On400WithOtherDetail_SurfacesServerErrorMessage()
    {
        var handler = new StubHandler(_ => JsonResponse(
            HttpStatusCode.BadRequest,
            """{"error":{"message":"The model does not exist or you do not have access to it."}}"""));
        using var http = AiClient.CreateDefaultHttpClient(handler);
        var provider = MakeCustomProvider("p-400-detail");
        provider.Model = "bad-model-400-detail";
        var client = new AiClient(http) { Provider = () => provider };

        await client.Check();

        Assert.Equal(AiClient.KeyState.Unreachable, client.State);
        Assert.NotNull(client.CheckError);
        Assert.Contains("400", client.CheckError);
        Assert.Contains("The model does not exist", client.CheckError);
    }

    [Fact]
    public void ExtractErrorMessage_CompactsWhitespaceAndTruncatesLongMessages()
    {
        var longMsg = new string('a', 200);
        var extracted = AiClient.ExtractErrorMessage($"{{\"error\":{{\"message\":\"line1\\n  {longMsg}\"}}}}");

        Assert.NotNull(extracted);
        Assert.DoesNotContain("\n", extracted);
        Assert.EndsWith("…", extracted);
        Assert.True(extracted.Length <= 141);
    }

    private static HttpResponseMessage JsonResponse(HttpStatusCode code, string json) =>
        new(code) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

    private sealed class StubHandler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(respond(request));
    }

    private sealed class AsyncStubHandler(Func<HttpRequestMessage, Task<HttpResponseMessage>> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            respond(request);
    }

    private sealed class InMemoryKeyStore : IKeyStore
    {
        private readonly Dictionary<string, string> keys = new(StringComparer.Ordinal);
        public string? Read(string providerId) => keys.TryGetValue(providerId, out var k) ? k : null;
        public bool Save(string providerId, string key) { keys[providerId] = key; return true; }
        public void Remove(string providerId) => keys.Remove(providerId);
    }
}
