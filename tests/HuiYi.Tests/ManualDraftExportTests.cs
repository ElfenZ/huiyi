using DocumentFormat.OpenXml.Packaging;
using DocumentFormat.OpenXml.Validation;
using DocumentFormat.OpenXml.Wordprocessing;
using HuiYi.Localization;
using Format = HuiYi.ManualDraftExport.Format;
using static HuiYi.ManualDraftExport;

namespace HuiYi.Tests;

[Collection("Interface language")]
public sealed class ManualDraftExportTests : IDisposable
{
    private static readonly DateTime Start = new(2026, 8, 1, 23, 59, 0, DateTimeKind.Local);
    private const string Title = "项目:甲/乙?";
    private const string SafeTitle = "项目甲乙";
    private const MeetingDraft All = MeetingDraft.Notes | MeetingDraft.Cleaned | MeetingDraft.Transcript;
    private static readonly (MeetingDraft Draft, string Label, string Marker)[] Sections =
    [
        (MeetingDraft.Notes, "纪要", "NOTE-MARKER"),
        (MeetingDraft.Cleaned, "整理稿", "CLEAN-MARKER"),
        (MeetingDraft.Transcript, "逐字稿", "RAW-MARKER"),
    ];
    private readonly DirectoryInfo root = Directory.CreateTempSubdirectory("huiyi-manual-exports-");
    private readonly string previousLanguage = L.Language;
    private readonly SessionStore store;
    private readonly string id;
    private readonly string folder;

    public ManualDraftExportTests()
    {
        L.SetLanguage("zh-CN");
        folder = root.CreateSubdirectory("exports").FullName;
        store = new SessionStore(root.CreateSubdirectory("sessions").FullName);
        id = store.Begin().Id;
        store.Rename(id, Title);
        store.Mutate(id, session =>
        {
            session.StartedAt = Start.ToUniversalTime();
            session.Lines = [new() { Id = "raw", T = 65, Src = "RAW-MARKER", Dst = "TRANSLATED-MARKER", Voice = 7 }];
            session.VoiceNames = new() { ["7"] = "小周" };
            session.UserNotes = "PRIVATE-NOTES";
            session.Snapshots = [new() { T = 63, FileName = "capture.png", Caption = "PRIVATE-SNAPSHOT" }];
        });
        store.End(Start.AddMinutes(3));
        store.SetNotes(id, new()
        {
            Summary = "NOTE-MARKER：小周参加复核", Covered = 1, Final = true,
            Topics = [new() { Title = "发布安排", Start = 65, Points = ["复核安排"] }],
            Sections = [new() { Key = "todos", Title = "待办事项", Style = "todo", Owner = true, Due = true,
                Items = [new() { Text = "提交复核", Owner = "小周", Due = "8月3日", T = 65, Done = true }] },
                new() { Key = "custom", Title = "人名与术语", Items = [new() { Text = "CUSTOM-SECTION-MARKER" }] }],
            Terms = [new() { Name = "小周", Note = "PROOFREADING-NOTE", Heard = ["PROOFREADING-HEARD"] }],
        });
        store.SetCleaned(id, new()
        {
            Covered = 1,
            Paragraphs = [new() { Lines = ["raw"], T = 65, Text = "CLEAN-MARKER", Flags = [new() { Text = "待核实词", Note = "核对发言" }] }],
        });
        store.SaveNow(id);
    }

    public static IEnumerable<object[]> Combinations()
    {
        foreach (var format in Enum.GetValues<Format>())
        {
            for (var mask = 1; mask <= (int)All; mask++)
            {
                var drafts = (MeetingDraft)mask;
                yield return [format, drafts, false];
                if (Sections.Count(section => drafts.HasFlag(section.Draft)) > 1) yield return [format, drafts, true];
            }
        }
    }

    [Theory]
    [MemberData(nameof(Combinations))]
    public void SelectedSectionsAreWrittenInOrderInAllThreeFormats(Format format, MeetingDraft drafts, bool merge)
    {
        var selected = Sections.Where(section => drafts.HasFlag(section.Draft)).ToArray();
        bool split = !merge && selected.Length > 1;
        Assert.Equal(split, UsesFolder(drafts, merge));
        var extension = Extension(format);
        var destination = split ? folder : Path.Combine(folder, "指定文件" + extension);
        var result = Save(store, id, format, drafts, merge, destination, SpeakerDisplayMode.Name);
        Assert.Equal(Status.Completed, result.Status);
        Assert.Empty(result.NotSaved);
        string[] names = split ? selected.Select(section => $"{SafeTitle}-{section.Label}{extension}").ToArray() : ["指定文件" + extension];
        Assert.Equal(names, result.Saved.Select(Path.GetFileName));
        Assert.Equal(names.Order(), Directory.GetFileSystemEntries(folder).Select(Path.GetFileName).Order());

        for (var index = 0; index < result.Saved.Count; index++)
        {
            var path = result.Saved[index];
            var expected = split ? [selected[index]] : selected;
            string text;
            string[] headings;
            if (format == Format.Word)
            {
                using var document = WordprocessingDocument.Open(path, false);
                Assert.Empty(new OpenXmlValidator().Validate(document));
                var body = document.MainDocumentPart!.Document!.Body!;
                var paragraphs = body.Elements<Paragraph>().ToArray();
                var title = Assert.Single(paragraphs.Where(p => p.ParagraphProperties?.ParagraphStyleId?.Val == "Title"));
                Assert.Equal(Title, title.InnerText);
                Assert.Equal(expected.Any(section => section.Draft == MeetingDraft.Notes) ? 1 : 0, body.Elements<Table>().Count());
                headings = paragraphs.Where(p => p.ParagraphProperties?.ParagraphStyleId?.Val == "Heading1").Select(p => p.InnerText).ToArray();
                text = body.InnerText;
            }
            else
            {
                var lines = File.ReadAllLines(path);
                Assert.Equal(format == Format.Markdown ? $"# {Title}" : Title, lines[0]);
                headings = format == Format.Markdown ? lines.Where(line => line.StartsWith("## ")).Select(line => line[3..]).ToArray()
                    : lines.Where(line => Sections.Any(section => section.Label == line)).ToArray();
                text = File.ReadAllText(path);
                if (format == Format.Text)
                {
                    Assert.DoesNotContain("##", text);
                    Assert.DoesNotContain("**", text);
                    Assert.DoesNotContain("|---|", text);
                    Assert.DoesNotContain("> ", text);
                    if (expected.Any(section => section.Draft == MeetingDraft.Notes)) Assert.Contains("负责人：小周", text);
                }
                else if (expected.Any(section => section.Draft == MeetingDraft.Notes)) Assert.Contains("| 事项 | 负责人 | 截止时间 |", text);
            }
            Assert.Equal(expected.Select(section => section.Label), headings);
            Assert.Equal(2, text.Split(Title, StringSplitOptions.None).Length);
            var facts = format == Format.Word ? $"{Start:yyyy-MM-dd HH:mm}" : NotesPrompt.When(Start);
            Assert.Equal(2, text.Split(facts, StringSplitOptions.None).Length);
            Assert.DoesNotContain("PRIVATE-", text);
            Assert.DoesNotContain("capture.png", text);
            Assert.DoesNotContain("PROOFREADING-", text);
            var includesNotes = expected.Any(section => section.Draft == MeetingDraft.Notes);
            Assert.Equal(includesNotes ? 2 : 1, text.Split("人名与术语", StringSplitOptions.None).Length);
            Assert.Equal(includesNotes, text.Contains("CUSTOM-SECTION-MARKER"));
            if (includesNotes) Assert.Contains("NOTE-MARKER：小周参加复核", text);
            var markers = Sections.Where(section => text.Contains(section.Marker, StringComparison.Ordinal)).Select(section => section.Marker);
            Assert.Equal(expected.Select(section => section.Marker), markers);
            var positions = expected.Select(section => text.IndexOf(section.Marker, StringComparison.Ordinal)).ToArray();
            Assert.Equal(positions.Order(), positions);
            Assert.Equal(expected.Any(section => section.Draft == MeetingDraft.Transcript), text.Contains("TRANSLATED-MARKER"));
            Assert.Equal(expected.Any(section => section.Draft == MeetingDraft.Cleaned), text.Contains("待核实词"));
            if (expected.Any(section => section.Draft != MeetingDraft.Notes))
                Assert.Contains(format == Format.Text ? "[00:00] 小周" : "00:00 小周", text);
        }
    }

    [Theory]
    [InlineData("\n")]
    [InlineData("\r\n")]
    [InlineData("\r")]
    public void ManualMarkdownKeepsTheWholeSummaryAndTranslationInsideTheirQuotes(string lineEnding)
    {
        store.SetNotes(id, new() { Covered = 1, Summary = string.Join(lineEnding, "```text", "summary code", "", "second line", "```") });
        store.Mutate(id, session => session.Lines[0].Dst = string.Join(lineEnding, "first translation line", "", "last translation line"));
        var target = Path.Combine(folder, "fences.md");
        var result = Save(store, id, Format.Markdown, MeetingDraft.Notes | MeetingDraft.Transcript, true, target, SpeakerDisplayMode.Name);
        Assert.Equal(Status.Completed, result.Status);
        var text = File.ReadAllText(target).ReplaceLineEndings("\n");
        Assert.Contains("## 纪要\n\n> ```text\n> summary code\n> \n> second line\n> ```\n\n## 逐字稿\n\n", text);
        Assert.Contains("RAW-MARKER  \n> first translation line\n> \n> last translation line\n", text);
    }

    [Theory]
    [InlineData(Format.Word)]
    [InlineData(Format.Markdown)]
    [InlineData(Format.Text)]
    public void ManualCleanCopyLabelsOnlyTheParagraphThatKeptTheOriginalWords(Format format)
    {
        L.SetLanguage("en");
        store.Mutate(id, session =>
        {
            session.Lines.AddRange([new() { Id = "false", Src = "Second source" }, new() { Id = "unset", Src = "Third source" }]);
            session.Cleaned = new()
            {
                Covered = 3,
                Paragraphs = [new() { Lines = ["raw"], T = 65, Text = "KEPT-PARAGRAPH", Kept = true },
                    new() { Lines = ["false"], T = 66, Text = "CLEANED-PARAGRAPH", Kept = false },
                    new() { Lines = ["unset"], T = 67, Text = "OLDER-PARAGRAPH" }],
            };
        });
        var target = Path.Combine(folder, "cleaned" + Extension(format));
        var result = Save(store, id, format, MeetingDraft.Cleaned, false, target, SpeakerDisplayMode.Name);
        Assert.Equal(Status.Completed, result.Status);
        const string kept = "As said";
        string text;
        if (format == Format.Word)
        {
            using var document = WordprocessingDocument.Open(target, false);
            text = document.MainDocumentPart!.Document!.Body!.InnerText;
            Assert.Contains(kept + "  KEPT-PARAGRAPH", text);
        }
        else
        {
            text = File.ReadAllText(target).ReplaceLineEndings("\n");
            Assert.Contains(kept + (format == Format.Markdown ? "**  \n" : "\n") + "KEPT-PARAGRAPH", text);
        }
        Assert.Contains("CLEANED-PARAGRAPH", text);
        Assert.Contains("OLDER-PARAGRAPH", text);
        Assert.Equal(2, text.Split(kept, StringSplitOptions.None).Length);
        Assert.DoesNotContain("保留原话", text);

        var snapshot = store.Snapshot(id)!;
        Assert.DoesNotContain(kept, TranscriptExport.Markdown(snapshot, MeetingDraft.Cleaned)!);
        Assert.DoesNotContain(kept, TranscriptExport.Cleaned(snapshot, markdown: false));
    }

    [Theory]
    [InlineData(Format.Word)]
    [InlineData(Format.Markdown)]
    [InlineData(Format.Text)]
    public void ProofreadingOnlyNotesCannotBeSavedButOtherDraftsAndCustomSectionsCan(Format format)
    {
        var notes = new MeetingNotes { Covered = 1, Terms = [new() { Name = "校对词", Note = "仅供校对" }] };
        store.SetNotes(id, notes);
        var meeting = store.Snapshot(id)!;
        Assert.False(meeting.Notes!.IsEmpty);
        Assert.False(TranscriptExport.IsAvailable(meeting, MeetingDraft.Notes));
        Assert.Null(TranscriptExport.Markdown(meeting, MeetingDraft.Notes));
        var target = Path.Combine(folder, "export" + Extension(format));
        Assert.Equal(Status.Unavailable, Save(store, id, format, MeetingDraft.Notes, false, target, SpeakerDisplayMode.Name).Status);
        Assert.Equal(Status.Unavailable, Save(store, id, format, All, true, target, SpeakerDisplayMode.Name).Status);
        Assert.Equal(Status.Unavailable, Save(store, id, format, All, false, folder, SpeakerDisplayMode.Name).Status);
        Assert.Empty(Directory.GetFileSystemEntries(folder));

        var result = Save(store, id, format, MeetingDraft.Cleaned | MeetingDraft.Transcript, true, target, SpeakerDisplayMode.Name);
        Assert.Equal(Status.Completed, result.Status);
        string ReadOutput(string path)
        {
            if (format != Format.Word) return File.ReadAllText(path);
            using var doc = WordprocessingDocument.Open(path, false);
            return doc.MainDocumentPart!.Document!.Body!.InnerText;
        }
        var text = ReadOutput(target);
        Assert.DoesNotContain("纪要", text);
        Assert.DoesNotContain("校对词", text);
        Assert.Contains("CLEAN-MARKER", text);
        Assert.Contains("RAW-MARKER", text);
        var separate = Save(store, id, format, MeetingDraft.Cleaned | MeetingDraft.Transcript, false, folder, SpeakerDisplayMode.Name);
        Assert.Equal(Status.Completed, separate.Status);
        Assert.Equal(2, separate.Saved.Count);
        Assert.Contains("CLEAN-MARKER", ReadOutput(separate.Saved[0]));
        Assert.Contains("RAW-MARKER", ReadOutput(separate.Saved[1]));
        Assert.All(separate.Saved, path => Assert.DoesNotContain("纪要", ReadOutput(path)));
        Assert.Equal("校对词", Assert.Single(store.Snapshot(id)!.Notes!.Terms).Name);

        notes.Sections = [new() { Title = "人名与术语", Items = [new() { Text = "CUSTOM-ONLY-BODY" }] }];
        store.SetNotes(id, notes);
        var customTarget = Path.Combine(folder, "custom" + Extension(format));
        Assert.True(TranscriptExport.IsAvailable(store.Snapshot(id)!, MeetingDraft.Notes));
        Assert.Equal(Status.Completed, Save(store, id, format, MeetingDraft.Notes, false, customTarget, SpeakerDisplayMode.Name).Status);
        text = ReadOutput(customTarget);
        Assert.Contains("人名与术语", text);
        Assert.Contains("CUSTOM-ONLY-BODY", text);
        Assert.DoesNotContain("校对词", text);
    }

    [Fact]
    public void CancellationAndInvalidSelectionsCreateNoFiles()
    {
        Assert.Equal(Status.Cancelled, Save(store, id, Format.Markdown, All, false, null, SpeakerDisplayMode.Name).Status);
        foreach (var drafts in new[] { MeetingDraft.None, MeetingDraft.Notes | (MeetingDraft)8 })
            Assert.Equal(Status.InvalidSelection, Save(store, id, Format.Markdown, drafts, false, folder, SpeakerDisplayMode.Name).Status);
        Assert.Empty(Directory.GetFileSystemEntries(folder));
    }

    [Fact]
    public void SavingChecksTheLatestSnapshotAndRejectsStaleOrDeletedMeetingsBeforeWriting()
    {
        var initial = store.Snapshot(id)!;
        Assert.True(TranscriptExport.IsAvailable(initial, MeetingDraft.Cleaned));
        store.Mutate(id, meeting => meeting.LocalTranscript = new(Guid.NewGuid(), null, NotesStale: false, CleanedStale: true));
        Assert.Equal(Status.Unavailable, Save(store, id, Format.Text, All, false, folder, SpeakerDisplayMode.Name).Status);
        Assert.Empty(Directory.GetFileSystemEntries(folder));

        store.Rename(id, "新标题");
        store.SetNotes(id, new() { Summary = "最新纪要" });
        var result = Save(store, id, Format.Text, MeetingDraft.Notes | MeetingDraft.Transcript, false, folder, SpeakerDisplayMode.Name);
        Assert.Equal(Status.Completed, result.Status);
        Assert.Equal(new[] { "新标题-纪要.txt", "新标题-逐字稿.txt" }, result.Saved.Select(Path.GetFileName));
        Assert.Contains("最新纪要", File.ReadAllText(result.Saved[0]));
        store.Delete(id);
        Assert.Equal(Status.Unavailable, Save(store, id, Format.Text, MeetingDraft.Notes, false, Path.Combine(folder, "单稿.txt"), SpeakerDisplayMode.Name).Status);
        Assert.Equal(2, Directory.GetFileSystemEntries(folder).Length);
    }

    [Fact]
    public void SplitNamesPreserveLocalizedSuffixAndAvoidExistingPaths()
    {
        var first = Directory.CreateDirectory(Path.Combine(folder, $"{SafeTitle}-纪要.md"));
        var other = Path.Combine(folder, $"{SafeTitle}-纪要 (2).md");
        File.WriteAllText(other, "earlier export");
        var result = Save(store, id, Format.Markdown, MeetingDraft.Notes | MeetingDraft.Cleaned, false, folder, SpeakerDisplayMode.Name);
        Assert.Equal(Status.Completed, result.Status);
        Assert.Equal(new[] { $"{SafeTitle}-纪要 (3).md", $"{SafeTitle}-整理稿.md" }, result.Saved.Select(Path.GetFileName));
        Assert.True(first.Exists);
        Assert.Equal("earlier export", File.ReadAllText(other));
        Assert.Equal("_CON.notes-纪要.docx", MeetingFileName.ForDraft("CON.notes?. ", "纪要", ".docx"));
        var longTitle = new string('字', 74);
        var safeName = MeetingFileName.ForDraft(longTitle + "👩‍💻补充", "逐字稿", ".txt");
        Assert.Equal(longTitle + "-逐字稿.txt", safeName);
        Assert.True(System.Text.Encoding.UTF8.GetByteCount(MeetingFileName.Numbered(safeName, 2)) <= 255);
        Assert.Equal("未命名会议-整理稿.txt", MeetingFileName.ForDraft("<>?", "整理稿", ".txt"));
    }

    [Fact]
    public void AConcurrentNameClashDoesNotReplaceTheIntruderOrContinuePublishing()
    {
        var meeting = store.Snapshot(id)!;
        var outputs = PlanFiles(meeting, Format.Markdown, All, false, folder);
        File.WriteAllText(outputs[1].Path, "another writer won the name");
        var result = WriteFiles(meeting, Format.Markdown, SpeakerDisplayMode.Name, outputs);
        Assert.Equal(Status.Failed, result.Status);
        Assert.Equal(outputs[0].Path, Assert.Single(result.Saved));
        Assert.Equal(outputs.Skip(1).Select(file => file.Path), result.NotSaved);
        Assert.Contains("NOTE-MARKER", File.ReadAllText(outputs[0].Path));
        Assert.Equal("another writer won the name", File.ReadAllText(outputs[1].Path));
        Assert.False(File.Exists(outputs[2].Path));
        Assert.Empty(Directory.GetFiles(folder, "*.tmp"));
    }

    [Fact]
    public void StagingFailureLeavesNoFinalFilesAndExistingSingleDestinationIsNeverOverwritten()
    {
        var meeting = store.Snapshot(id)!;
        var outputs = PlanFiles(meeting, Format.Word, All, false, folder).ToArray();
        outputs[1] = outputs[1] with { Path = Path.Combine(folder, "missing", "整理稿.docx") };
        var result = WriteFiles(meeting, Format.Word, SpeakerDisplayMode.Name, outputs);
        Assert.Equal(Status.Failed, result.Status);
        Assert.Empty(result.Saved);
        Assert.Equal(outputs.Select(file => file.Path), result.NotSaved);
        Assert.Empty(Directory.GetFileSystemEntries(folder));

        var existing = Path.Combine(folder, "已存在.docx");
        File.WriteAllText(existing, "original");
        result = Save(store, id, Format.Word, All, true, existing, SpeakerDisplayMode.Name);
        Assert.Equal(Status.Failed, result.Status);
        Assert.Empty(result.Saved);
        Assert.Equal(existing, Assert.Single(result.NotSaved));
        Assert.Equal("original", File.ReadAllText(existing));
        Assert.Equal(existing, Assert.Single(Directory.GetFileSystemEntries(folder)));
    }

    public void Dispose()
    {
        store.Flush();
        root.Delete(recursive: true);
        L.SetLanguage(previousLanguage);
    }
}
