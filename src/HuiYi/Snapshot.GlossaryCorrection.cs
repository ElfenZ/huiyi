using HuiYi.Localization;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using System.Windows;
using System.Windows.Automation.Peers;
using System.Windows.Automation.Provider;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;

namespace HuiYi.App;

public static partial class Snapshot
{
    private static async Task VerifyGlossaryCorrection(AppModel model, string folder)
    {
        L.SetLanguage("zh-CN");
        model.Settings.GlossaryOn = true;
        model.Settings.CleanupWithNotes = false;
        model.Settings.NotesLanguage = "zh-CN";
        model.Settings.Sync.AutoSync = false;
        model.Settings.Sync.Enabled = false;
        var start = DateTime.Today.AddHours(10).ToUniversalTime();
        var store = model.Store;
        var group = store.CreateGroup("合成验收项目");
        var id = store.Import(new Session
        {
            Title = "发布复核 · 合成样例", Renamed = true, StartedAt = start, EndedAt = start.AddMinutes(4),
            Lines = [new() { Id = "a", T = 13, Src = "蓝糊先确认，这次发布只改登录页面。", Dst = "Confirm first: this release only changes the sign-in page." },
                new() { Id = "b", T = 44, Src = "蓝糊会在周五前发新版链接。" },
                new() { Id = "c", T = 78, Src = "这里说的蓝糊是一张临时草图，先保留备注。" },
                new() { Id = "d", T = 112, Src = "我把复核结果发给蓝糊。" },
                new() { Id = "e", T = 156, Src = "鸭测先选一个小场景，下周再扩大。" }],
            Notes = new() { Summary = "上次保存：发布只改登录页，等待复核链接。", UpdatedAt = start.AddMinutes(5), Covered = 5, Final = true },
            Cleaned = new() { Covered = 5, Paragraphs = [new() { Lines = ["a"], Text = "上次整理：蓝糊先确认，发布只改登录页。" }] },
        }, group.Id);
        SyncCheck(model.Glossary.SaveIn(group.Id, new() { Text = "蓝湖", Misheard = ["蓝糊"] }) == GlossaryWriteResult.Saved
            && model.Glossary.SaveIn(null, new() { Text = "压测", Misheard = ["鸭测"] }) == GlossaryWriteResult.Saved,
            "Could not create synthetic glossary.");
        var sessionPath = Path.Combine(store.SessionFolder(id), "session.json");
        var before = File.ReadAllBytes(sessionPath);
        using var reserve = new TcpListener(IPAddress.Loopback, 0);
        reserve.Start();
        var endpoint = $"http://127.0.0.1:{((IPEndPoint)reserve.LocalEndpoint).Port}/";
        using var listener = new HttpListener();
        listener.Prefixes.Add(endpoint);
        reserve.Stop();
        listener.Start();
        using var stop = new CancellationTokenSource();
        var requests = 0;
        var respondWithNotes = false;
        var correctInputSeen = false;
        var stub = ReplyToNotes();
        var service = new AiProvider { Name = "Isolated fixture", Preset = "ollama", BaseUrl = endpoint + "v1", Model = "synthetic" };
        model.Settings.Providers = [service];
        model.Settings.ActiveProviderId = service.Id;
        model.Ai.Refresh();
        var main = new MainWindow(model) { Width = 1020, Height = 740 };
        Prepare(main);
        var node = main.SessionList.Items.OfType<SessionGroupNode>().Single(n => n.Id == group.Id);
        main.PopulateTreeMenu(new ContextMenu(), node.Children.Single(r => r.Id == id));
        main.ShowTab(notes: false);
        main.UpdateLayout();
        main.PrepareCorrectionPreview = w =>
        {
            w.ShowActivated = false;
            w.WindowStartupLocation = WindowStartupLocation.Manual;
            w.Left = -30000;
            w.Top = -30000;
        };
        try
        {
            SyncCheck(main.GlossaryCorrectionButton.IsVisible && main.GlossaryCorrectionButton.FocusVisualStyle != null
                && !main.AudioReplayBar.IsVisible && !main.UndoGlossaryCorrectionButton.IsVisible, "Correction cannot be opened from a meeting without audio.");
            DriveModal<GlossaryCorrectionWindow>(main.GlossaryCorrectionButton, dialog =>
            {
                SyncCheck(!dialog.ApplyButton.IsEnabled && dialog.CancelButton.IsCancel
                    && dialog.CancelButton.FocusVisualStyle != null, "Preview is not opt-in or keyboard cancellation is missing.");
                SelectThree(dialog);
                SaveBoth(dialog, "correction-preview");
                var escape = new KeyEventArgs(Keyboard.PrimaryDevice, PresentationSource.FromVisual(dialog), 0, Key.Escape)
                    { RoutedEvent = Keyboard.KeyDownEvent };
                dialog.CancelButton.RaiseEvent(escape);
                SyncCheck(escape.Handled && !dialog.IsVisible, "Escape did not close the actual modal preview.");
            });
            SyncCheck(File.ReadAllBytes(sessionPath).SequenceEqual(before) && requests == 0,
                "Preview or cancellation wrote the meeting or issued an AI request.");

            model.Settings.Sync.Enabled = true;
            DriveModal<GlossaryCorrectionWindow>(main.GlossaryCorrectionButton, dialog =>
            {
                SelectThree(dialog);
                SyncCheck(!dialog.ApplyButton.IsEnabled && Elements<TextBlock>(dialog).Any(t => t.Text == L.T(MainWindow.GlossaryCorrectionSyncMessage)),
                    "Sync-enabled meeting was not preview-only.");
                Click(dialog.CancelButton);
            });
            model.Settings.Sync.Enabled = false;
            SyncCheck(File.ReadAllBytes(sessionPath).SequenceEqual(before), "Sync-only preview wrote the session.");

            ApplyThree();
            var partial = store.Get(id)!;
            SyncCheck(partial.Lines.Where(l => l.Src.Contains("蓝湖")).Count() == 3 && partial.Lines[2].Src.Contains("蓝糊")
                && partial.Lines[4].Src.Contains("鸭测") && partial.Lines[0].TranslationStale == true
                && partial.Lines[0].Dst != null && partial.Notes!.Summary.StartsWith("上次保存") && store.NotesUseOldTranscript(id)
                && !TranscriptExport.IsAvailable(partial, MeetingDraft.Cleaned) && !TranscriptExport.IsAvailable(partial, MeetingDraft.Notes)
                && main.UndoGlossaryCorrectionButton.IsVisible && main.RegenerateAfterCorrectionButton.IsVisible
                && main.GlossaryCorrectionFeedback.Text == L.F("已校正 {0} 处。", 3) && requests == 0,
                "Applying three of four did not preserve the other selections, old drafts and zero-AI behavior.");
            SaveBoth(main, "correction-applied");
            Click(main.UndoGlossaryCorrectionButton);
            SyncCheck(store.Get(id)!.Lines.Take(4).All(l => l.Src.Contains("蓝糊")) && !store.NotesUseOldTranscript(id)
                && TranscriptExport.IsAvailable(store.Get(id)!, MeetingDraft.Cleaned) && !main.UndoGlossaryCorrectionButton.IsVisible
                && main.GlossaryCorrectionFeedback.Text == L.T("已撤销本次校正。") && requests == 0,
                "Undo did not restore the pre-correction draft state.");
            SaveBoth(main, "correction-undone");

            ApplyThree();
            var corrected = store.Get(id)!.Lines.Select(l => l.Src).ToArray();
            Click(main.RegenerateAfterCorrectionButton);
            await Until(() => model.Notes.LastFailedId == id && !model.Notes.IsBusy);
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            SyncCheck(store.Get(id)!.Lines.Select(l => l.Src).SequenceEqual(corrected) && store.NotesUseOldTranscript(id)
                && store.Get(id)!.Notes!.Summary.StartsWith("上次保存") && requests > 0
                && main.TabNotes.IsChecked == true && Elements<TextBlock>(main.NotesHost).Any(t => t.Text == L.T("本次纪要未更新"))
                && Elements<TextBlock>(main.NotesHost).Any(t => t.Text == L.F("当前显示 {0:g} 版纪要。", start.AddMinutes(5).ToLocalTime())),
                "Failure did not explicitly retain and timestamp the old version.");
            SaveBoth(main, "notes-regeneration-failed");
            Volatile.Write(ref respondWithNotes, true);
            Click(Elements<Button>(main.NotesHost).Single(b => Equals(b.Content, L.T("重试生成"))));
            await Until(() => store.Get(id)?.Notes?.Summary == "新版：发布范围只包括登录页面。" && !model.Notes.IsBusy);
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            var current = store.Get(id)!;
            SyncCheck(correctInputSeen && current.Notes!.Todos.Any(t => t.Owner == "蓝湖" && t.Due == "周五")
                && current.Notes.Conclusions.Any(c => c.Text == "仅发布登录页面") && !store.NotesUseOldTranscript(id)
                && TranscriptExport.IsAvailable(current, MeetingDraft.Notes) && !TranscriptExport.IsAvailable(current, MeetingDraft.Cleaned)
                && TranscriptExport.Markdown(current, MeetingDraft.Notes)!.Contains("仅发布登录页面"),
                "Explicit retry did not regenerate a grounded current notes draft from the corrected transcript.");
            SaveBoth(main, "notes-regeneration-succeeded");
            File.WriteAllText(Path.Combine(folder, "verification.txt"),
                $"PASS: isolated WPF preview; no recording; focusable controls, routed Escape and modal Cancel; group + individual selection; cancellation kept session bytes; " +
                "sync-enabled preview only; 3/4 applied without AI; stale translation and drafts retained; undo restored source and draft state; " +
                $"explicit Regenerate and Retry used the loopback-only fixture ({requests} requests total), kept old notes on failure, and saved a new draft on success.");
        }
        finally
        {
            main.Close();
            stop.Cancel();
            listener.Stop();
            await stub;
        }

        void ApplyThree() => DriveModal<GlossaryCorrectionWindow>(main.GlossaryCorrectionButton, dialog =>
        {
            SelectThree(dialog);
            Click(dialog.ApplyButton);
        });

        static void SelectThree(GlossaryCorrectionWindow dialog)
        {
            var sourceGroup = Elements<CheckBox>(dialog).First();
            SyncCheck(sourceGroup.IsChecked == false && sourceGroup.Focusable && sourceGroup.FocusVisualStyle != null,
                "The group is not unselected or keyboard-focusable.");
            var groupToggle = (IToggleProvider)new CheckBoxAutomationPeer(sourceGroup).GetPattern(PatternInterface.Toggle)!;
            groupToggle.Toggle();
            SyncCheck(sourceGroup.IsChecked == true, "Group selection did not select the full group.");
            Click(Elements<Button>(dialog).First(b => Equals(b.Content, L.T("查看位置"))));
            var occurrence = Elements<CheckBox>(dialog).Single(c => Equals(c.Tag, 2));
            SyncCheck(occurrence.IsChecked == true && occurrence.IsVisible && occurrence.FocusVisualStyle != null, "The group did not select the expandable occurrence.");
            ((IToggleProvider)new CheckBoxAutomationPeer(occurrence).GetPattern(PatternInterface.Toggle)!).Toggle();
            SyncCheck(occurrence.IsChecked == false && sourceGroup.IsChecked == null
                && Elements<TextBlock>(dialog).Any(t => t.Text == L.F("已选 {0} / {1} 处", 3, 4)),
                "Excluding one occurrence did not update the group count and indeterminate state.");
        }

        static async Task Until(Func<bool> ready)
        {
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            while (!ready()) await Task.Delay(25, deadline.Token);
        }

        void SaveBoth(Window window, string name)
        {
            var initial = DesktopTheme.IsDark;
            foreach (var dark in new[] { false, true })
            {
                DesktopTheme.Apply(dark ? DesktopThemeMode.Dark : DesktopThemeMode.Light, windowsDark: false);
                Save(window, folder, $"{name}-{(dark ? "dark" : "light")}", keepOpen: true);
            }
            DesktopTheme.Apply(initial ? DesktopThemeMode.Dark : DesktopThemeMode.Light, windowsDark: false);
        }

        async Task ReplyToNotes()
        {
            const string good = """
            {"summary":"新版：发布范围只包括登录页面。","topics":[{"id":"L1","title":"发布复核","summary":"确认本次发布范围。","evidence":["L1"],"points":[{"text":"发布只改登录页","evidence":["L1"]}]}],"conclusions":[{"text":"仅发布登录页面","evidence":["L1"]}],"todos":[{"text":"发送新版链接","owner":"蓝湖","due":"周五","evidence":["L2"]}]}
            """;
            while (!stop.IsCancellationRequested)
            {
                HttpListenerContext ctx;
                try { ctx = await listener.GetContextAsync().WaitAsync(stop.Token).ConfigureAwait(false); }
                catch (Exception e) when (stop.IsCancellationRequested && e is OperationCanceledException or HttpListenerException or ObjectDisposedException) { break; }
                using var response = ctx.Response;
                using var reader = new StreamReader(ctx.Request.InputStream);
                var body = await reader.ReadToEndAsync(stop.Token).ConfigureAwait(false);
                Interlocked.Increment(ref requests);
                if (ctx.Request.Url?.AbsolutePath != "/v1/chat/completions") { response.StatusCode = 404; continue; }
                using var request = JsonDocument.Parse(body);
                var system = request.RootElement.GetProperty("messages")[0].GetProperty("content").GetString() ?? "";
                if (system.Contains("蓝湖会在周五前发新版链接。") && system.Contains("这里说的蓝糊")) correctInputSeen = true;
                var reply = Volatile.Read(ref respondWithNotes) ? good : "{\"summary\":\"缺少议题和原文依据。\"}";
                var bytes = JsonSerializer.SerializeToUtf8Bytes(new { choices = new[] { new { message = new { content = reply } } } });
                response.ContentType = "application/json";
                response.ContentLength64 = bytes.Length;
                await response.OutputStream.WriteAsync(bytes, stop.Token).ConfigureAwait(false);
            }
        }
    }
}
