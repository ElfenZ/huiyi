using DocumentFormat.OpenXml.Packaging;
using HuiYi.Localization;
using System.Xml;

namespace HuiYi;

/// The Windows meeting-detail export flow. Automatic and legacy exports have separate contracts.
public static class ManualDraftExport
{
    public enum Format { Word, Markdown, Text }
    public enum Status { Cancelled, InvalidSelection, Unavailable, Completed, Failed }
    public sealed record Result(Status Status, IReadOnlyList<string> Saved, IReadOnlyList<string> NotSaved);
    internal sealed record Output(string Path, MeetingDraft Drafts);

    private static readonly MeetingDraft[] DraftOrder = [MeetingDraft.Notes, MeetingDraft.Cleaned, MeetingDraft.Transcript];
    private const MeetingDraft AllDrafts = MeetingDraft.Notes | MeetingDraft.Cleaned | MeetingDraft.Transcript;

    public static string Extension(Format format) => format switch
    {
        Format.Word => ".docx",
        Format.Markdown => ".md",
        Format.Text => ".txt",
        _ => throw new ArgumentOutOfRangeException(nameof(format)),
    };

    public static bool UsesFolder(MeetingDraft drafts, bool merge) => !merge && DraftOrder.Count(draft => drafts.HasFlag(draft)) > 1;

    // The picker can stay open while the meeting changes. Do not render or write from the dialog's snapshot.
    public static Result Save(SessionStore store, string meetingId, Format format, MeetingDraft drafts, bool merge,
        string? destination, SpeakerDisplayMode speakerDisplay)
    {
        if (destination == null) return new(Status.Cancelled, [], []);
        if (drafts == MeetingDraft.None || (drafts & ~AllDrafts) != 0 || !Enum.IsDefined(format))
            return new(Status.InvalidSelection, [], []);
        if (store.Snapshot(meetingId) is not { } session
            || DraftOrder.Any(draft => drafts.HasFlag(draft) && !TranscriptExport.IsAvailable(session, draft)))
            return new(Status.Unavailable, [], []);

        return WriteFiles(session, format, speakerDisplay, PlanFiles(session, format, drafts, merge, destination));
    }

    internal static IReadOnlyList<Output> PlanFiles(Session session, Format format, MeetingDraft drafts, bool merge, string destination)
    {
        if (!UsesFolder(drafts, merge)) return [new(destination, drafts)];

        var outputs = new List<Output>();
        foreach (var draft in DraftOrder.Where(draft => drafts.HasFlag(draft)))
        {
            var label = draft switch
            {
                MeetingDraft.Notes => L.T("纪要"),
                MeetingDraft.Cleaned => L.T("整理稿"),
                _ => L.T("逐字稿"),
            };
            var fileName = MeetingFileName.ForDraft(session.DisplayTitle, label, Extension(format));
            var path = Path.Combine(destination, fileName);
            for (var number = 2; File.Exists(path) || Directory.Exists(path); number++)
                path = Path.Combine(destination, MeetingFileName.Numbered(fileName, number));
            outputs.Add(new(path, draft));
        }
        return outputs;
    }

    internal static Result WriteFiles(Session session, Format format, SpeakerDisplayMode speakerDisplay, IReadOnlyList<Output> outputs)
    {
        var staged = new List<(string Temporary, string Target)>();
        var saved = new List<string>();
        try
        {
            foreach (var output in outputs)
            {
                var temporary = Path.Combine(Path.GetDirectoryName(output.Path)!, $".huiyi-{Guid.NewGuid():N}.tmp");
                using var file = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None);
                staged.Add((temporary, output.Path));
                if (format == Format.Word)
                    file.Write(WordExport.CreateDrafts(session, output.Drafts, speakerDisplay));
                else
                {
                    using var writer = new StreamWriter(file);
                    writer.Write(TranscriptExport.DraftDocument(session, output.Drafts, speakerDisplay, markdown: format == Format.Markdown));
                }
            }
            // Publish only after all content was staged. A name taken since the picker/planning is never overwritten.
            foreach (var (temporary, target) in staged)
            {
                File.Move(temporary, target, overwrite: false);
                saved.Add(target);
            }
            return new(Status.Completed, saved, []);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or XmlException or OpenXmlPackageException)
        {
            Log.Debug($"draft export: failed {error.GetType().Name}");
            return new(Status.Failed, saved, outputs.Skip(saved.Count).Select(output => output.Path).ToArray());
        }
        finally
        {
            foreach (var (temporary, _) in staged.Skip(saved.Count))
            {
                try { File.Delete(temporary); }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException)
                {
                    Log.Debug($"draft export: could not remove temporary file ({error.GetType().Name})");
                }
            }
        }
    }
}
