using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using HuiYi.Speech;

namespace HuiYi.Tests;

/// What the user's two word lists — the one for every meeting and the one of the meeting's group —
/// actually send to each service, and what each service's own limits do to them. Every test here
/// talks to a loopback stand-in through the real recognizer; no paid service is called.
///
/// `AppModel.Vocabulary` (the Windows assembly, not referenced here) builds the vocabulary in two
/// steps that `Scoped` reproduces: the merged list for this meeting's template and group, and a
/// correction closed over the same scope. The frozen variant (import, re-transcription) differs only
/// in which `TermFixer` instance runs, never in which terms are selected.
public sealed class GlossaryInjectionTests : IDisposable
{
    private static readonly float[] Clip = Enumerable.Repeat(.4f, Recognizer.SampleRate).ToArray();
    private readonly string root = Path.Combine(Path.GetTempPath(), "huiyi-inject-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        try { Directory.Delete(root, true); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }

    private sealed record Libraries(Glossary Glossary, SessionStore Store, string Alpha, string Beta);

    /// The two lists as the app holds them: a term of every meeting, one limited to the weekly
    /// template, each group's own term, and the same misheard spelling saved in both groups — which
    /// belongs to the group it was saved in.
    private Libraries TwoLibraries()
    {
        var store = new SessionStore(Path.Combine(root, "sessions"));
        var alpha = store.CreateGroup("Alpha").Id;
        var beta = store.CreateGroup("Beta").Id;
        var glossary = new Glossary(Path.Combine(root, "glossary.json"), store.HasGroup);
        glossary.Save(new() { Text = "云效", Misheard = ["云云效"], Translations = new() { ["en"] = "Yunxiao" } });
        glossary.Save(new() { Text = "帆船", Misheard = ["犯成"] });
        glossary.Save(new() { Text = "网关", Misheard = ["网管"], Group = "weekly-only" });
        glossary.SetTemplates("weekly-only", ["weekly"]);
        glossary.SaveIn(alpha, new() { Text = "支付网关", Misheard = ["支付网管"], Translations = new() { ["en"] = "payment gateway" } });
        glossary.SaveIn(alpha, new() { Text = "陈佩娜" });
        glossary.SaveIn(beta, new() { Text = "BetaTerm", Misheard = ["支付网管"] });
        return new(glossary, store, alpha, beta);
    }

    /// The vocabulary the app hands a decoder — built by the same Core entry the Windows app calls,
    /// which takes one snapshot for both lists, so these tests move with production instead of
    /// copying it.
    private static SpeechVocabulary Scoped(Glossary glossary, string? template, string? project)
    {
        var (terms, hotwords) = glossary.InjectionScope(template, project);
        return new(terms, text => glossary.FixWithDetails(text, template, project))
        {
            HotwordTerms = hotwords,
        };
    }

    private static string[] Sorted(IEnumerable<string?> values) => [.. values.OfType<string>().OrderBy(v => v, StringComparer.Ordinal)];

    // ── what each service receives ──

    [Fact]
    public async Task VolcGetsBothListsAndNothingOfAnotherGroup()
    {
        var libs = TwoLibraries();
        using var listener = TestHttpListener.Start(out var prefix);
        var wire = Capture(listener, """{"result":{"text":"好的。","utterances":[]}}""");
        using var recognizer = new VolcSpeechRecognizer(new Uri(prefix + "api/v3/auc/bigmodel/recognize/flash"),
            "fixture", "zh", null, null, null, null);
        var result = recognizer.Recognize(Clip, default, Scoped(libs.Glossary, "weekly", libs.Alpha));
        var sent = Terms(await wire, "request.corpus.context", "hotwords", "word");
        Assert.Equal("好的。", result.Text);
        // The group's own term and every global term this meeting may use.
        Assert.Equal(Sorted(["支付网关", "云效", "帆船", "网关", "陈佩娜"]), Sorted(sent));
        Assert.DoesNotContain("BetaTerm", sent);
    }

    [Fact]
    public async Task DashScopeGetsBothListsAsInstantVocabulary()
    {
        var libs = TwoLibraries();
        using var listener = TestHttpListener.Start(out var prefix);
        var wire = Capture(listener, """{"output":{"text":"会译。"}}""");
        using var recognizer = new DashScopeSpeechRecognizer(new Uri(prefix), "fixture", "zh", null, null, null, null);
        recognizer.Recognize(Clip, default, Scoped(libs.Glossary, "weekly", libs.Alpha));
        using var body = JsonDocument.Parse(await wire);
        var vocabulary = body.RootElement.GetProperty("parameters").GetProperty("vocabulary");
        var sent = vocabulary.EnumerateObject().Select(p => (Name: p.Name, Weight: p.Value.GetInt32())).ToList();
        Assert.Equal(Sorted(["支付网关", "云效", "帆船", "网关", "陈佩娜"]), Sorted(sent.Select(s => s.Name)));
        Assert.All(sent, s => Assert.Equal(4, s.Weight));
        Assert.DoesNotContain(sent, s => s.Name == "BetaTerm");
    }

    [Fact]
    public async Task ElevenLabsGetsBothListsAsKeyterms()
    {
        var libs = TwoLibraries();
        using var listener = TestHttpListener.Start(out var prefix);
        var wire = Capture(listener, """{"language_code":"cmn","text":"好的。","words":[{"type":"word","text":"好的。","start":0.1}]}""");
        using var recognizer = new ElevenLabsRecognizer(new Uri(new Uri(prefix), "v1/speech-to-text"), "fixture", "scribe_v3", "zh",
            null, null, null, null);
        recognizer.Recognize(Clip, default, Scoped(libs.Glossary, "weekly", libs.Alpha));
        var body = await wire;
        Assert.Equal(Sorted(["支付网关", "云效", "帆船", "网关", "陈佩娜"]), Sorted(Keyterms(body)));
        Assert.DoesNotContain("BetaTerm", body);
    }

    [Theory]
    [InlineData("nova-3", "keyterm")]
    [InlineData("nova-2", "keywords")]
    public async Task DeepgramGetsBothListsAsItsOwnKeywordField(string model, string field)
    {
        var libs = TwoLibraries();
        var seen = new List<string>();
        using var http = new HttpClient(new Handler((request, _) =>
        {
            lock (seen) seen.Add(Uri.UnescapeDataString(request.RequestUri!.Query));
            return Task.FromResult(Json("""{"results":{"channels":[{"detected_language":"zh","alternatives":[{"transcript":"好的。","words":[{"word":"好的","start":0.1}]}]}]}}"""));
        }));
        using var recognizer = new DeepgramSpeechRecognizer("fixture", model, "zh", http: http);
        recognizer.Recognize(Clip, default, Scoped(libs.Glossary, "weekly", libs.Alpha));
        var query = Assert.Single(seen);
        Assert.Equal(5, Regex.Matches(query, $@"(?:^|&){field}=").Count);
        foreach (var term in new[] { "支付网关", "云效", "帆船", "网关", "陈佩娜" }) Assert.Contains($"{field}={term}", query);
        Assert.DoesNotContain("BetaTerm", query);
    }

    [Fact]
    public async Task MistralGetsBothListsAsContextBias()
    {
        var libs = TwoLibraries();
        var bodies = new List<string>();
        using var http = new HttpClient(new Handler(async (request, token) =>
        {
            var body = await request.Content!.ReadAsStringAsync(token);
            lock (bodies) bodies.Add(body);
            return Json("""{"text":"好的。","language":"zh"}""");
        }));
        using var recognizer = new MistralSpeechRecognizer("fixture", MistralSpeechRecognizer.DefaultModel, "zh", http: http);
        recognizer.Recognize(Clip, default, Scoped(libs.Glossary, "weekly", libs.Alpha));
        var body = Assert.Single(bodies);
        Assert.Equal(Sorted(["支付网关", "云效", "帆船", "网关", "陈佩娜"]), Sorted(MultipartValues(body, "context_bias")));
        Assert.DoesNotContain("BetaTerm", body);
    }

    /// Soniox's request carries exactly the `SonioxContext` the recognizer serializes (its wire shape
    /// is already pinned by CloudSpeechTests); this pins which terms go into it.
    [Fact]
    public void SonioxContextHoldsBothListsWithinItsByteBudget()
    {
        var libs = TwoLibraries();
        var context = SonioxContext.Build(Scoped(libs.Glossary, "weekly", libs.Alpha).Terms, "en")!;
        Assert.Equal(Sorted(["支付网关", "云效", "帆船", "网关", "陈佩娜"]), Sorted(context.Terms));
        Assert.DoesNotContain("BetaTerm", context.Terms);
        // A fixed translation travels with its own term, from either list.
        Assert.Contains(context.TranslationTerms!, t => t is { Source: "支付网关", Target: "payment gateway" });
        Assert.Contains(context.TranslationTerms!, t => t is { Source: "云效", Target: "Yunxiao" });
        Assert.DoesNotContain(context.TranslationTerms!, t => t.Source == "帆船");
    }

    [Fact]
    public void ATemplateLimitedGroupStaysOutOfAMeetingOfAnotherTemplate()
    {
        var libs = TwoLibraries();
        var monthly = SonioxContext.Build(Scoped(libs.Glossary, "monthly", libs.Alpha).Terms, "en")!;
        Assert.DoesNotContain("网关", monthly.Terms);
        // Everything else still applies: the limit is the group's, not the meeting's.
        Assert.Equal(Sorted(["支付网关", "云效", "帆船", "陈佩娜"]), Sorted(monthly.Terms));
    }

    [Fact]
    public void AnotherGroupsTermNeverReachesThisMeeting()
    {
        var libs = TwoLibraries();
        var alpha = Scoped(libs.Glossary, "weekly", libs.Alpha);
        var beta = Scoped(libs.Glossary, "weekly", libs.Beta);
        Assert.DoesNotContain(alpha.Terms, t => t.Text == "BetaTerm");
        Assert.DoesNotContain(beta.Terms, t => t.Text == "支付网关");
        // The misheard spelling each group saved stays with that group.
        Assert.Equal("支付网关", alpha.Fix("支付网管").Text);
        Assert.Equal("BetaTerm", beta.Fix("支付网管").Text);
        // Ungrouped: only the global list.
        Assert.Equal(Sorted(["云效", "帆船", "网关"]), Sorted(Scoped(libs.Glossary, "weekly", null).Terms.Select(t => t.Text)));
    }

    [Fact]
    public async Task ASwitchedOffGlossarySendsNoTermsAndCorrectsNothing()
    {
        // What `AppModel.Vocabulary` returns when 词库 is off.
        var off = new SpeechVocabulary([], text => (text, []));
        using var listener = TestHttpListener.Start(out var prefix);
        var wire = Capture(listener, """{"result":{"text":"今天先看支付网管配置。","utterances":[]}}""");
        using var recognizer = new VolcSpeechRecognizer(new Uri(prefix + "api/v3/auc/bigmodel/recognize/flash"),
            "fixture", "zh", null, null, null, null);
        var result = recognizer.Recognize(Clip, default, off);
        using var body = JsonDocument.Parse(await wire);
        Assert.False(body.RootElement.GetProperty("request").TryGetProperty("corpus", out _));
        Assert.Equal("今天先看支付网管配置。", result.Text);
        Assert.Null(result.Fixes);
    }

    // ── capacity: each service's own limit, and what it costs ──

    [Fact]
    public async Task DeepgramKeepsItsTwentyFiveAndATermItCannotSendCostsNoSlot()
    {
        // One term the service will not take (: inside), then 25 it will: the invalid one must not
        // displace a real keyword.
        var terms = new List<GlossaryTerm> { new() { Text = "bad:term" } };
        terms.AddRange(Enumerable.Range(0, 25).Select(i => new GlossaryTerm { Text = $"term{i:D2}" }));
        var sent = await DeepgramTerms(new SpeechVocabulary(terms, text => (text, [])));
        Assert.Equal(25, sent.Count);
        Assert.DoesNotContain("bad:term", sent);
        Assert.Contains("term24", sent);
    }

    /// A group of `groupCount` words plus `globalCount` words for every meeting, all through the real
    /// store and glossary, so the selection under test is the one production does.
    private (SpeechVocabulary Vocabulary, string Alpha) SizedLibraries(int groupCount, int globalCount)
    {
        var store = new SessionStore(Path.Combine(root, "sized-" + Guid.NewGuid().ToString("N")));
        var alpha = store.CreateGroup("Sized").Id;
        var glossary = new Glossary(Path.Combine(root, "sized-" + Guid.NewGuid().ToString("N") + ".json"), store.HasGroup);
        for (var i = 0; i < groupCount; i++)
            Assert.Equal(GlossaryWriteResult.Saved, glossary.SaveIn(alpha, new() { Text = $"group{i:D2}" }));
        for (var i = 0; i < globalCount; i++)
            Assert.Equal(GlossaryWriteResult.Saved, glossary.SaveIn(null, new() { Text = $"global{i}" }));
        return (Scoped(glossary, "weekly", alpha), alpha);
    }

    [Fact]
    public async Task ATrimmedDeckgramRequestTakesFromBothLibraries()
    {
        // 25 group words and 5 global ones against Deepgram's 25: alternating means all five global
        // words fit and twenty group words do — instead of the global list being dropped whole.
        var (vocabulary, _) = SizedLibraries(groupCount: 25, globalCount: 5);
        var sent = await DeepgramTerms(vocabulary);
        Assert.Equal(25, sent.Count);
        Assert.All(Enumerable.Range(0, 5), i => Assert.Contains($"global{i}", sent));
        Assert.All(Enumerable.Range(0, 20), i => Assert.Contains($"group{i:D2}", sent));
        Assert.DoesNotContain("group20", sent);
    }

    [Fact]
    public async Task BothSidesBeyondTheLimitAreBothCutAndTheGroupGoesFirst()
    {
        // 30 + 30 against 25: the cap bites each list evenly, and the group's words are the ones
        // that start (its first word goes out before the global list's first).
        var (vocabulary, _) = SizedLibraries(groupCount: 30, globalCount: 30);
        var sent = await DeepgramTerms(vocabulary);
        Assert.Equal(25, sent.Count);
        Assert.Equal(13, sent.Count(t => t.StartsWith("group")));
        Assert.Equal(12, sent.Count(t => t.StartsWith("global")));
        Assert.Equal("group00", sent[0]);
        Assert.Equal("global0", sent[1]);
    }

    [Fact]
    public async Task OneLibraryAloneFillsTheWholeAllowance()
    {
        // The group on its own: twenty-five go out, since there is nothing to share with.
        var (groupOnly, _) = SizedLibraries(groupCount: 25, globalCount: 0);
        Assert.Equal(25, (await DeepgramTerms(groupOnly)).Count);
        // The global list on its own, in a meeting with no group.
        var (globalOnly, _) = SizedLibraries(groupCount: 0, globalCount: 25);
        Assert.Equal(25, (await DeepgramTerms(globalOnly)).Count);
    }

    [Fact]
    public async Task AWordTheServiceCannotTakeCostsNeitherListASlot()
    {
        // A colon is refused by Deepgram and a six-word phrase by ElevenLabs. Filtered out before the
        // cap, they displace nothing, so both lists still get their full share.
        var store = new SessionStore(Path.Combine(root, "filter-" + Guid.NewGuid().ToString("N")));
        var alpha = store.CreateGroup("Filter").Id;
        var glossary = new Glossary(Path.Combine(root, "filter-" + Guid.NewGuid().ToString("N") + ".json"), store.HasGroup);
        Assert.Equal(GlossaryWriteResult.Saved, glossary.SaveIn(alpha, new() { Text = "bad:group" }));
        Assert.Equal(GlossaryWriteResult.Saved, glossary.SaveIn(null, new() { Text = "bad global phrase here" }));
        for (var i = 0; i < 12; i++) Assert.Equal(GlossaryWriteResult.Saved, glossary.SaveIn(alpha, new() { Text = $"group{i:D2}" }));
        for (var i = 0; i < 12; i++) Assert.Equal(GlossaryWriteResult.Saved, glossary.SaveIn(null, new() { Text = $"global{i}" }));
        var sent = await DeepgramTerms(Scoped(glossary, "weekly", alpha));
        Assert.DoesNotContain("bad:group", sent);
        Assert.All(Enumerable.Range(0, 12), i => Assert.Contains($"group{i:D2}", sent));
        Assert.All(Enumerable.Range(0, 12), i => Assert.Contains($"global{i}", sent));
    }

    [Fact]
    public void TheSameIdInBothLibrariesKeepsBothWords()
    {
        // Nothing stops a group entry and a global one from carrying the same id (a moved entry, a
        // revived cloud copy). `SaveIn` refuses a duplicate id within one library, so this is only
        // reachable through a file that came from elsewhere — which is exactly why the read side must
        // not assume the two libraries never collide. Partitioning by the library an entry came from
        // keeps both words; the earlier id-subtraction dropped the global one as if it were the
        // group's own.
        var view = GroupAndGlobalWithOneId();
        Assert.Equal(["GroupWord", "GlobalWord"], view.Terms.Select(t => t.Term.Text));
        // The two entries really do share one id — the case that broke id subtraction.
        Assert.Single(view.Terms.Select(t => t.Term.Id).Distinct());
        // And they are told apart by the library each came from, which is what the order relies on:
        // one from the group, one from every meeting, despite the shared id.
        Assert.Equal(2, view.Terms.Select(t => t.Project).Distinct().Count());
        Assert.Equal(["GroupWord", "GlobalWord"], Glossary.HotwordScope(view).Select(t => t.Term.Text));
    }

    /// A group entry and a global entry written with the same id, side by side in one glossary.
    private GlossaryScopeView GroupAndGlobalWithOneId()
    {
        const string id = "sharedid0001";
        var store = new SessionStore(Path.Combine(root, "pair-" + Guid.NewGuid().ToString("N")));
        var alpha = store.CreateGroup("Pair").Id;
        var path = Path.Combine(root, "pair-" + Guid.NewGuid().ToString("N") + ".json");
        var glossary = new Glossary(path, store.HasGroup);
        Assert.Equal(GlossaryWriteResult.Saved, glossary.SaveIn(alpha, new() { Id = id, Text = "GroupWord" }));
        Assert.Equal(GlossaryWriteResult.Saved, glossary.SaveIn(null, new() { Id = "globalsaved1", Text = "GlobalWord" }));
        // Rewrite the global file so the two libraries really share one id.
        var terms = glossary.Terms;
        terms[0].Id = id;
        File.WriteAllText(path, JsonSerializer.Serialize(terms, HuiYi.Json.Options));
        return new Glossary(path, store.HasGroup).ScopeView("weekly", alpha);
    }

    [Fact]
    public void BothListsComeFromOneSnapshot()
    {
        // `InjectionScope` reads the glossary once. A save landing between two separate reads used to
        // be able to leave the correction list and the decoder list describing different libraries.
        var store = new SessionStore(Path.Combine(root, "snap-" + Guid.NewGuid().ToString("N")));
        var alpha = store.CreateGroup("Snap").Id;
        var glossary = new Glossary(Path.Combine(root, "snap-" + Guid.NewGuid().ToString("N") + ".json"), store.HasGroup);
        Assert.Equal(GlossaryWriteResult.Saved, glossary.SaveIn(alpha, new() { Text = "GroupWord" }));
        Assert.Equal(GlossaryWriteResult.Saved, glossary.SaveIn(null, new() { Text = "GlobalWord" }));
        var (terms, hotwords) = glossary.InjectionScope("weekly", alpha);
        Assert.Equal(terms.Select(t => t.Text).Order(), hotwords.Select(t => t.Text).Order());
        Assert.Equal(["GroupWord", "GlobalWord"], hotwords.Select(t => t.Text));
    }

    [Fact]
    public void TheHotwordOrderNeverChangesWhatGetsCorrected()
    {
        // The two orders differ, and the set does not: corrections, hints and every other reader keep
        // the same list and the same order they have always had.
        var libs = TwoLibraries();
        var active = libs.Glossary.ActiveTerms("weekly", libs.Alpha).Select(t => t.Text).ToList();
        var hotwords = libs.Glossary.HotwordTerms("weekly", libs.Alpha);
        Assert.Equal(active.Order(), hotwords.Select(t => t.Text).Order());
        Assert.NotEqual(active, hotwords.Select(t => t.Text));
        Assert.Equal("支付网关", hotwords[0].Text);     // the group's, first
        Assert.Equal("云效", hotwords[1].Text);         // then the global list's
    }

    [Fact]
    public async Task MistralStopsAtTwentyFive()
    {
        var terms = Enumerable.Range(0, 30).Select(i => new GlossaryTerm { Text = $"term{i:D2}" }).ToList();
        var bodies = new List<string>();
        using var http = new HttpClient(new Handler(async (request, token) =>
        {
            var body = await request.Content!.ReadAsStringAsync(token);
            lock (bodies) bodies.Add(body);
            return Json("""{"text":"ok","language":"en"}""");
        }));
        using var recognizer = new MistralSpeechRecognizer("fixture", MistralSpeechRecognizer.DefaultModel, "en", http: http);
        recognizer.Recognize(Clip, default, new SpeechVocabulary(terms, text => (text, [])));
        Assert.Equal(25, MultipartValues(Assert.Single(bodies), "context_bias").Count);
    }

    [Fact]
    public async Task ElevenLabsStopsAtOneHundredAndRefusesWhatItCannotSend()
    {
        var terms = new List<GlossaryTerm> { new() { Text = "bad<term" }, new() { Text = "one two three four five six" } };
        terms.AddRange(Enumerable.Range(0, 120).Select(i => new GlossaryTerm { Text = $"term{i:D3}" }));
        using var listener = TestHttpListener.Start(out var prefix);
        var wire = Capture(listener, """{"language_code":"eng","text":"ok","words":[{"type":"word","text":"ok","start":0.1}]}""");
        using var recognizer = new ElevenLabsRecognizer(new Uri(new Uri(prefix), "v1/speech-to-text"), "fixture", "scribe_v3", "en",
            null, null, null, null);
        recognizer.Recognize(Clip, default, new SpeechVocabulary(terms, text => (text, [])));
        var sent = Keyterms(await wire);
        Assert.Equal(100, sent.Count);
        Assert.Contains("term099", sent);
        Assert.DoesNotContain("term100", sent);
        Assert.DoesNotContain("bad<term", sent);
    }

    [Fact]
    public async Task DashScopeStopsAtTwoThousand()
    {
        var terms = Enumerable.Range(0, 2005).Select(i => new GlossaryTerm { Text = $"t{i:D4}" }).ToList();
        using var listener = TestHttpListener.Start(out var prefix);
        var wire = Capture(listener, """{"output":{"text":"ok"}}""");
        using var recognizer = new DashScopeSpeechRecognizer(new Uri(prefix), "fixture", "en", null, null, null, null);
        recognizer.Recognize(Clip, default, new SpeechVocabulary(terms, text => (text, [])));
        using var body = JsonDocument.Parse(await wire);
        var vocabulary = body.RootElement.GetProperty("parameters").GetProperty("vocabulary");
        Assert.Equal(2000, vocabulary.EnumerateObject().Count());
        Assert.True(vocabulary.TryGetProperty("t1999", out _));
        Assert.False(vocabulary.TryGetProperty("t2000", out _));
    }

    [Fact]
    public async Task VolcStopsAtFiveThousand()
    {
        var terms = Enumerable.Range(0, 5005).Select(i => new GlossaryTerm { Text = $"t{i:D4}" }).ToList();
        using var listener = TestHttpListener.Start(out var prefix);
        var wire = Capture(listener, """{"result":{"text":"ok","utterances":[]}}""");
        using var recognizer = new VolcSpeechRecognizer(new Uri(prefix + "api/v3/auc/bigmodel/recognize/flash"),
            "fixture", "en", null, null, null, null);
        recognizer.Recognize(Clip, default, new SpeechVocabulary(terms, text => (text, [])));
        Assert.Equal(5000, Terms(await wire, "request.corpus.context", "hotwords", "word").Length);
    }

    [Fact]
    public void SonioxSkipsATermTooLargeForItsBudgetWithoutSpendingIt()
    {
        var terms = new List<GlossaryTerm> { new() { Text = new string('中', 3000) }, new() { Text = "short" } };
        var context = SonioxContext.Build(terms, "ja", budget: 40)!;
        Assert.Equal(new[] { "short" }, context.Terms);
        // A budget too small for the only term leaves nothing to send rather than a truncated word.
        Assert.Null(SonioxContext.Build(new List<GlossaryTerm> { new() { Text = new string('中', 30) } }, null, budget: 20));
    }

    [Fact]
    public void SonioxBudgetBiteTakesFromBothLibraries()
    {
        // Read from the frame a request really sends, not a reconstruction of it: Soniox stops when
        // its bytes run out, and the ordered deck means a cut budget takes from both libraries.
        var store = new SessionStore(Path.Combine(root, "soniox-" + Guid.NewGuid().ToString("N")));
        var alpha = store.CreateGroup("Soniox").Id;
        var glossary = new Glossary(Path.Combine(root, "soniox-" + Guid.NewGuid().ToString("N") + ".json"), store.HasGroup);
        for (var i = 0; i < 6; i++) Assert.Equal(GlossaryWriteResult.Saved, glossary.SaveIn(alpha, new() { Text = $"group{i}" }));
        for (var i = 0; i < 6; i++) Assert.Equal(GlossaryWriteResult.Saved, glossary.SaveIn(null, new() { Text = $"global{i}" }));
        var ordered = glossary.HotwordTerms("weekly", alpha);
        // Each term costs its UTF-8 bytes + 4; a budget of six terms' worth keeps exactly the head.
        var budget = ordered.Take(6).Sum(t => Encoding.UTF8.GetByteCount(t.Text) + 4);
        var viewed = SonioxContext.Build(ordered, null, budget)!;
        Assert.Equal(6, viewed.Terms.Count);
        Assert.Equal(3, viewed.Terms.Count(t => t.StartsWith("group")));
        Assert.Equal(3, viewed.Terms.Count(t => t.StartsWith("global")));

        // The same through the recognizer's real first frame — the bytes a request actually sends.
        using var recognizer = new SonioxRecognizer("fixture", SonioxRecognizer.DefaultModel, "zh");
        var vocabulary = Scoped(glossary, "weekly", alpha);
        using var frame = JsonDocument.Parse(recognizer.StartFrame(vocabulary));
        var terms = frame.RootElement.GetProperty("context").GetProperty("terms")
            .EnumerateArray().Select(t => t.GetString()!).ToList();
        Assert.Equal(Sorted(vocabulary.Hotwords), Sorted(terms));
        Assert.Equal(3, terms.Take(6).Count(t => t.StartsWith("group")));
        Assert.Equal(3, terms.Take(6).Count(t => t.StartsWith("global")));
    }

    [Fact]
    public void TheSonioxFrameSendsTheInjectionOrderNotTheCorrectionOrder()
    {
        // The wire follows the alternating list; the correction list keeps its own order. Reading this
        // off the real frame is what shows the recognizer never fell back to `Terms`.
        var libs = TwoLibraries();
        var vocabulary = Scoped(libs.Glossary, "weekly", libs.Alpha);
        Assert.NotEqual(vocabulary.Terms.Select(t => t.Text), vocabulary.Hotwords);
        using var recognizer = new SonioxRecognizer("fixture", SonioxRecognizer.DefaultModel, "zh");
        using var frame = JsonDocument.Parse(recognizer.StartFrame(vocabulary));
        var terms = frame.RootElement.GetProperty("context").GetProperty("terms")
            .EnumerateArray().Select(t => t.GetString()!).ToList();
        Assert.Equal(vocabulary.Hotwords, terms);
        Assert.Equal("支付网关", terms[0]);
    }

    [Fact]
    public void TheLocalQwenPromptStaysInsideItsFortyEightBytes()
    {
        // Prompt, audio and answer share 512 tokens: the hints never crowd out the audio.
        var csv = Qwen3AsrRecognizer.HotwordCsv([new string('中', 20), "云效", "支付网关", "bad,term", "bad<term"]);
        Assert.True(Encoding.UTF8.GetByteCount(csv) <= 48, csv);
        Assert.Contains("云效", csv.Split(','));
        Assert.Contains("支付网关", csv.Split(','));
        Assert.DoesNotContain("bad", csv);
        // One long term before a short one does not keep the short one out.
        Assert.Equal("云效", Qwen3AsrRecognizer.HotwordCsv([new string('中', 40), "云效"]));
    }

    [Fact]
    public void TheOnlyGlobalWordStaysEvenWhenTheGroupTakesItsMisheardSpelling()
    {
        // The group's own entry reserves the alias; the global term is still this meeting's word,
        // just without an alias that now belongs to the group.
        var libs = TwoLibraries();
        libs.Glossary.Save(new() { Text = "Shared", Misheard = ["voice"] });
        libs.Glossary.SaveIn(libs.Alpha, new() { Text = "AlphaShared", Misheard = ["voice"] });
        var terms = libs.Glossary.ActiveTerms("weekly", libs.Alpha);
        Assert.Equal(["AlphaShared", "Shared"], terms.Where(t => t.Text.EndsWith("Shared")).Select(t => t.Text));
        Assert.Empty(Assert.Single(terms, t => t.Text == "Shared").Misheard);
    }

    [Fact]
    public void AGroupWordWithTheGlobalsSpellingIsTheOneUsed()
    {
        // 分组同名优先: the group's entry shadows the global one rather than duplicating it, and its
        // own translation is the one the meeting uses.
        var libs = TwoLibraries();
        var shadowed = new GlossaryTerm { Text = "云效", Translations = new() { ["en"] = "global name" } };
        Assert.Equal(GlossaryWriteResult.Saved, libs.Glossary.SaveIn(libs.Alpha, shadowed));
        var terms = libs.Glossary.ActiveTerms("weekly", libs.Alpha);
        Assert.Equal("payment gateway", Assert.Single(terms, t => t.Text == "支付网关").Translations["en"]);
        var cloud = Assert.Single(terms, t => t.Text == "云效");
        Assert.Equal("global name", cloud.Translations["en"]);
        // The global copy is not offered as a second, conflicting translation.
        Assert.Equal("Yunxiao", libs.Glossary.ActiveTerms("weekly", libs.Beta).Single(t => t.Text == "云效").Translations["en"]);
    }

    [Fact]
    public void APausedTermIsInNeitherListAndANamesakesGroupStaysApart()
    {
        var libs = TwoLibraries();
        var paused = libs.Glossary.Terms.Single(t => t.Text == "帆船");
        paused.Enabled = false;
        Assert.Equal(GlossaryWriteResult.Saved, libs.Glossary.SaveIn(null, paused, libs.Glossary.Terms.Single(t => t.Text == "帆船")));
        var terms = Scoped(libs.Glossary, "weekly", libs.Alpha).Terms;
        Assert.DoesNotContain(terms, t => t.Text == "帆船");
        // Not corrected either: a paused word no longer rewrites the transcript.
        Assert.Equal("犯成", Scoped(libs.Glossary, "weekly", libs.Alpha).Fix("犯成").Text);
        // The other group's shared spelling still belongs to it alone.
        Assert.Equal("支付网关", Scoped(libs.Glossary, "weekly", libs.Alpha).Fix("支付网管").Text);
        Assert.Equal("BetaTerm", Scoped(libs.Glossary, "weekly", libs.Beta).Fix("支付网管").Text);
    }

    // ── paths that cannot take hotwords: the word is replaced after recognition ──

    [Fact]
    public async Task ACompatibleEndpointTakesNoHotwordsAndTheResultIsCorrectedInstead()
    {
        var libs = TwoLibraries();
        using var listener = TestHttpListener.Start(out var prefix);
        var wire = Capture(listener, """{"text":"今天先看支付网管，云云效那边等网管。","language":"zh"}""");
        using var recognizer = new OpenAiSpeechRecognizer(prefix + "v1/", "fixture", "custom-model", "zh");
        var result = recognizer.Recognize(Clip, default, Scoped(libs.Glossary, "weekly", libs.Alpha));
        var body = await wire;
        foreach (var field in new[] { "keyterm", "vocabulary", "context_bias", "hotwords", "corpus" })
            Assert.DoesNotContain(field, body);
        Assert.Equal("今天先看支付网关，云效那边等网关。", result.Text);
        Assert.NotNull(result.Fixes);
        Assert.Contains(result.Fixes!, f => f is { From: "支付网管", To: "支付网关" });
        Assert.Contains(result.Fixes!, f => f is { From: "云云效", To: "云效" });
    }

    [Fact]
    public async Task ATimedDecoderTakesNoHotwordsAndEachOfItsLinesIsCorrectedOnItsOwn()
    {        var libs = TwoLibraries();
        using var listener = TestHttpListener.Start(out var prefix);
        var raw = "先看支付网管配置。再看云云效日志。";
        var wire = Capture(listener, JsonSerializer.Serialize(new
        {
            text = raw,
            segments = new[]
            {
                new { text = "先看支付网管配置。", start_time = 0.2, end_time = 1.4 },
                new { text = "再看云云效日志。", start_time = 1.6, end_time = 2.8 },
            },
        }));
        using var recognizer = new QwenAlignerRecognizer(prefix, "", "Qwen3-ASR-1.7B", "zh", allowsAnonymous: true);
        var vocabulary = Scoped(libs.Glossary, "weekly", libs.Alpha);
        // A clip as long as the answer's own clock: the pieces are timed inside it.
        var clip = Enumerable.Repeat(.4f, 3 * Recognizer.SampleRate).ToArray();
        var result = recognizer.Recognize(clip, default, vocabulary);
        var body = await wire;
        // The address never takes a hotword list, so nothing may be smuggled into the form.
        Assert.DoesNotContain("keyterm", body);
        Assert.DoesNotContain("hotwords", body);
        // The answer itself stays as written — the layout corrects each line inside itself, so a
        // replacement can never move another line's offsets.
        Assert.Equal(raw, result.Text);
        var lines = TimedLines.Split(result, clip.Length, Recognizer.SampleRate, vocabulary)!;
        Assert.Equal(new[] { "先看支付网关配置。", "再看云效日志。" }, lines.Select(l => l.Text));
        Assert.All(lines, line => Assert.NotNull(line.Fixes));
        Assert.Contains(lines[0].Fixes!, f => f is { From: "支付网管", To: "支付网关" });
        Assert.Contains(lines[1].Fixes!, f => f is { From: "云云效", To: "云效" });
    }

    [Theory]
    [InlineData("no segments", """{"text":"先看支付网管配置。"}""")]
    [InlineData("segments that misspell the text", """{"text":"先看支付网管配置。","segments":[{"text":"完全不同。","start_time":0.2,"end_time":1.4}]}""")]
    [InlineData("a clock outside the clip", """{"text":"先看支付网管配置。","segments":[{"text":"先看支付网管配置。","start_time":0.2,"end_time":900.0}]}""")]
    public async Task ATimedDecoderAnswerWithoutAUsableLayoutIsStillCorrected(string why, string reply)
    {
        // The service can answer without segments, with segments that do not spell its text, or with
        // a clock that does not fit the clip. The answer is then kept as one line — and that one line
        // is still the user's glossary's, exactly as on any other decoder.
        var libs = TwoLibraries();
        using var listener = TestHttpListener.Start(out var prefix);
        _ = Capture(listener, reply);
        using var recognizer = new QwenAlignerRecognizer(prefix, "", "Qwen3-ASR-1.7B", "zh", allowsAnonymous: true);
        var vocabulary = Scoped(libs.Glossary, "weekly", libs.Alpha);
        var result = recognizer.Recognize(Clip, default, vocabulary);
        Assert.Equal("先看支付网管配置。", result.Text);
        Assert.True(TimedLines.Split(result, Clip.Length, Recognizer.SampleRate, vocabulary) == null,
            $"{why}: the pieces were never a line layout, so the clip is one line");
        // The one line is corrected: the glossary is not lost just because the layout was.
        Assert.Equal("先看支付网关配置。", vocabulary.Fix(result.Text).Text);
    }

    [Fact]
    public void AnOrdinaryDecoderWithTokenTimesIsCorrectedOnItsWholeText()
    {
        // Soniox reports token times too. Those were never a line layout, so the whole text is one
        // line and the glossary runs over it once — the same as any other whole-clip decoder.
        var libs = TwoLibraries();
        var vocabulary = Scoped(libs.Glossary, "weekly", libs.Alpha);
        var soniox = new Recognized("先看支付网管配置。", "zh-CN", ["先看", "支付网管", "配置。"], [0.1f, 0.5f, 1.2f]);
        Assert.Equal("先看支付网关配置。", vocabulary.Fix(soniox.Text).Text);
    }

    [Fact]
    public async Task ASpellingInBothLibrariesReachesTheWireOnce()
    {
        // The group's copy shadows the global one at selection, and the recognizer's own de-duplication
        // is a second line of defence: the service must never see the same word twice.
        var libs = TwoLibraries();
        libs.Glossary.SaveIn(libs.Alpha, new() { Text = "云效" });
        using var listener = TestHttpListener.Start(out var prefix);
        var wire = Capture(listener, """{"result":{"text":"ok","utterances":[]}}""");
        using var recognizer = new VolcSpeechRecognizer(new Uri(prefix + "api/v3/auc/bigmodel/recognize/flash"),
            "fixture", "en", null, null, null, null);
        recognizer.Recognize(Clip, default, Scoped(libs.Glossary, "weekly", libs.Alpha));
        var sent = Terms(await wire, "request.corpus.context", "hotwords", "word");
        Assert.Single(sent, t => t == "云效");
    }

    // ── translation, notes and the AI check read the same two lists ──
    [Fact]
    public void TranslationHintsAndPretranslationFollowBothLists()
    {
        var libs = TwoLibraries();
        var context = new GlossaryContext("weekly", libs.Alpha);
        var hints = libs.Glossary.Hints("先看支付网关，云效上线，等网关确认", "en-US", context);
        Assert.Contains("支付网关 → payment gateway", hints);
        Assert.Contains("云效 → Yunxiao", hints);
        // A term with no fixed translation is a name to render consistently, not a spelling to keep.
        Assert.Contains(hints, h => h.StartsWith("网关 (") && h.Contains("name or term"));
        Assert.Equal("先看payment gateway，Yunxiao上线", libs.Glossary.Pretranslate("先看支付网关，云效上线", "en", context));
        // Another group's spelling is not a hint, and a switched-off glossary is no hint at all.
        Assert.DoesNotContain(libs.Glossary.Hints("BetaTerm", "en", new("weekly", libs.Alpha)), h => h.StartsWith("BetaTerm"));
        // The template-limited global term is no hint in another template; the group's own term
        // belongs to the group, not to a template, so it stays.
        Assert.DoesNotContain(libs.Glossary.Hints("等网关确认", "en", new("monthly", libs.Alpha)), h => h.StartsWith("网关"));
        Assert.Contains(libs.Glossary.Hints("等网关确认", "en", context), h => h.StartsWith("网关"));
    }

    [Fact]
    public void ExplicitAliasesReachTranslationWithoutReplacingKnownLongerWords()
    {
        var libs = TwoLibraries();
        var observed = libs.Glossary.Terms.Single(t => t.Text == "网关");
        var weekly = observed.Clone();
        weekly.Misheard.Add("航标");
        weekly.Translations["en"] = "gateway";
        Assert.Equal(GlossaryWriteResult.Saved, libs.Glossary.SaveIn(null, weekly, observed));
        Assert.Equal(GlossaryWriteResult.Saved, libs.Glossary.SaveIn(libs.Alpha,
            new() { Text = "航标平台", ExactOnly = true, Translations = new() { ["en"] = "Beacon" } }));
        var context = new GlossaryContext("weekly", libs.Alpha);
        const string raw = "航标平台，支付网管和航标";
        Assert.Equal("航标平台，支付网关和网关", Scoped(libs.Glossary, context.Template, context.Project).Fix(raw).Text);
        Assert.Equal("Beacon，payment gateway和gateway", libs.Glossary.Pretranslate(raw, "en-US", context));
        Assert.Contains("支付网关 (written as 支付网管 in this subtitle) → payment gateway", libs.Glossary.Hints(raw, "en", context));
        Assert.Equal("Beacon，payment gateway和航标", libs.Glossary.Pretranslate(raw, "en", new("monthly", libs.Alpha)));
        Assert.Contains(libs.Glossary.ForNotes(raw, "weekly", libs.Alpha),
            note => note == "网关 (the transcript writes it 航标)");
    }

    [Fact]
    public void NotesUseBothListsAndReportWhatTheTranscriptStillMisspells()
    {
        var libs = TwoLibraries();
        var hints = libs.Glossary.ForNotes("叫陈佩拉那个女孩，先看支付网管，云云效上线。", "weekly", libs.Alpha);
        // A group term, a global term, and each one's still-misspelled spelling named as such.
        Assert.Contains(hints, h => h.StartsWith("支付网关") && h.Contains("the transcript writes it 支付网管"));
        Assert.Contains(hints, h => h.StartsWith("云效") && h.Contains("the transcript writes it 云云效"));
        Assert.Contains(hints, h => h.StartsWith("陈佩娜"));
        Assert.DoesNotContain(hints, h => h.Contains("BetaTerm"));
        // Another template still gets the ungrouped list, without the template-limited term.
        Assert.DoesNotContain(libs.Glossary.ForNotes("云云效上线，等网管确认", "monthly", libs.Alpha), h => h.Contains("网关"));
    }

    [Fact]
    public void TheAiCheckJudgesAgainstBothLists()
    {
        var libs = TwoLibraries();
        var context = new GlossaryContext("weekly", libs.Alpha);
        var suspects = libs.Glossary.Suspects("叫陈佩拉那个女孩，对于犯成一米惜败。", context.Template, context.Project);
        // A group's name and the global list's term are both candidates.
        Assert.Contains(("陈佩拉", "陈佩娜"), suspects);
        Assert.Contains(("犯成", "帆船"), suspects);
        Assert.DoesNotContain(suspects, s => s.Term == "BetaTerm");

        var terms = libs.Glossary.ActiveTerms(context.Template, context.Project);
        var prompt = GlossaryAiCheck.Prompt("叫陈佩拉那个女孩", suspects, terms);
        Assert.Contains("支付网关", prompt);
        Assert.Contains("云效", prompt);
        Assert.DoesNotContain("BetaTerm", prompt);
        var fixes = GlossaryAiCheck.Corrections("""{"words":[{"n":1,"misheard":true}]}""", suspects);
        Assert.Equal([("陈佩拉", "陈佩娜")], fixes!.Select(f => (f.From, f.To)));
    }

    // ── consumers that take one recognition as one text: corrected once, never twice ──

    [Fact]
    public void ATimedDecoderAnswerIsCorrectedForWholeTextConsumers()
    {
        // Speak-back and the after-meeting refinement take the answer's text whole — they never lay a
        // timed answer out line by line. A timed-segment decoder leaves its text uncorrected on
        // purpose, so these two apply the glossary themselves.
        var libs = TwoLibraries();
        var vocabulary = Scoped(libs.Glossary, "weekly", libs.Alpha);
        var answer = new Recognized("先看支付网管配置。", "zh-CN");
        using var timed = new TimedDecoder();
        var corrected = SpeechGlossary.CorrectWholeText(answer, vocabulary, timed);
        Assert.Equal("先看支付网关配置。", corrected.Text);
        Assert.Contains(corrected.Fixes!, f => f is { From: "支付网管", To: "支付网关" });
        // The answer itself is untouched: a record of what the service said.
        Assert.Equal("先看支付网管配置。", answer.Text);
    }

    [Fact]
    public void AnOrdinaryDecoderIsNeverCorrectedASecondTime()
    {
        // Every other decoder was already corrected when it decoded. Correcting again could replace a
        // word the first pass had just written, so the answer must come back untouched — even though
        // the glossary would change this text.
        var libs = TwoLibraries();
        var vocabulary = Scoped(libs.Glossary, "weekly", libs.Alpha);
        var already = new Recognized("先看支付网管配置。", "zh-CN");
        using var ordinary = new OrdinaryDecoder();
        var passed = SpeechGlossary.CorrectWholeText(already, vocabulary, ordinary);
        Assert.Same(already, passed);
        Assert.Equal("先看支付网管配置。", passed.Text);
    }

    [Fact]
    public void ARealTimedRecognizerLeavesWholeTextUncorrectedForItsConsumer()
    {
        // The production path end to end: the recognizer's own `Recognize` skips the correction for a
        // timed decoder, and the consumer's shared entry applies it once.
        var libs = TwoLibraries();
        using var listener = TestHttpListener.Start(out var prefix);
        _ = Capture(listener, """{"text":"先看支付网管配置。"}""");
        using var recognizer = new QwenAlignerRecognizer(prefix, "", "Qwen3-ASR-1.7B", "zh", allowsAnonymous: true);
        var vocabulary = Scoped(libs.Glossary, "weekly", libs.Alpha);
        var raw = recognizer.Recognize(Clip, default, vocabulary);
        Assert.Equal("先看支付网管配置。", raw.Text);          // exactly what the service wrote
        var forTranslation = SpeechGlossary.CorrectWholeText(raw, vocabulary, recognizer);
        Assert.Equal("先看支付网关配置。", forTranslation.Text); // corrected once, for the consumer
        // A second pass changes nothing: there is no second correction to make.
        Assert.Equal(forTranslation.Text, SpeechGlossary.CorrectWholeText(forTranslation, vocabulary, recognizer).Text);
    }

    private sealed class TimedDecoder : ISpeechRecognizer
    {
        public SpeechCapabilities Capabilities =>
            SpeechCapabilities.Metered | SpeechCapabilities.TimedSegments;
        public Recognized Recognize(float[] samples) => new("", "");
        public void Dispose() { }
    }

    private sealed class OrdinaryDecoder : ISpeechRecognizer
    {
        public SpeechCapabilities Capabilities => SpeechCapabilities.Metered;
        public Recognized Recognize(float[] samples) => new("", "");
        public void Dispose() { }
    }

    // ── fixtures ──

    private async Task<List<string>> DeepgramTerms(SpeechVocabulary vocabulary)
    {
        var seen = new List<string>();
        using var http = new HttpClient(new Handler((request, _) =>
        {
            lock (seen) seen.Add(Uri.UnescapeDataString(request.RequestUri!.Query));
            return Task.FromResult(Json("""{"results":{"channels":[{"detected_language":"en","alternatives":[{"transcript":"ok","words":[{"word":"ok","start":0.1}]}]}]}}"""));
        }));
        using var recognizer = new DeepgramSpeechRecognizer("fixture", "nova-3", "en", http: http);
        recognizer.Recognize(Clip, default, vocabulary);
        var query = Assert.Single(seen);
        return [.. Regex.Matches(query, @"(?:^|&)keyterm=([^&]*)").Select(m => m.Groups[1].Value)];
    }

    /// Reads the `name=keyterms` parts of a multipart body.
    private static List<string> Keyterms(string body) => MultipartValues(body, "keyterms");

    private static List<string> MultipartValues(string body, string name) =>
        [.. Regex.Matches(body, "name=\"?" + name + "\"?\\r\\n\\r\\n([^\r]*)").Select(m => m.Groups[1].Value)];

    /// The values of a JSON-encoded property that is itself JSON (Volc sends its corpus that way).
    private static string[] Terms(string body, string objectPath, string listName, string valueName)
    {
        using var outer = JsonDocument.Parse(body);
        var inner = outer.RootElement;
        foreach (var step in objectPath.Split('.')) inner = inner.GetProperty(step);
        using var corpus = JsonDocument.Parse(inner.GetString()!);
        return [.. corpus.RootElement.GetProperty(listName).EnumerateArray().Select(t => t.GetProperty(valueName).GetString()!)];
    }

    /// Answers one request with `json` and hands back what the service received.
    private static Task<string> Capture(HttpListener listener, string json, int status = 200) => Task.Run(async () =>
    {
        var context = await listener.GetContextAsync().WaitAsync(TimeSpan.FromSeconds(10));
        using var buffer = new MemoryStream();
        await context.Request.InputStream.CopyToAsync(buffer);
        var body = Encoding.UTF8.GetString(buffer.ToArray());
        var bytes = Encoding.UTF8.GetBytes(json);
        context.Response.StatusCode = status;
        context.Response.ContentType = "application/json";
        context.Response.Headers["X-Api-Status-Code"] = "20000000";
        await context.Response.OutputStream.WriteAsync(bytes);
        context.Response.Close();
        return body;
    });

    private static HttpResponseMessage Json(string json) =>
        new(HttpStatusCode.OK) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

    private sealed class Handler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> invoke) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            invoke(request, cancellationToken);
    }
}
