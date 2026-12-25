using HuiYi.Localization;
using HuiYi.Speech;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;

namespace HuiYi.App;

public static partial class Snapshot
{
    // --snapshot <folder> --records-groups-acceptance: check the library, move menus and archive actions
    // on real WPF controls in this off-screen copy, then render to PNG.
    internal static async Task VerifyRecordsGroups(AppModel model, string folder)
    {
        Directory.CreateDirectory(folder);
        L.SetLanguage("zh-CN");
        var store = model.Store;
        var steps = new List<string>();
        // `verified` says what a passing check proves; it is only recorded once it passes.
        void Check(bool ok, string verified)
        {
            if (!ok) throw new InvalidOperationException("Not verified: " + verified);
            steps.Add(verified);
        }
        string HeaderOf(MenuItem item) => item.Header switch
        {
            TextBlock text => text.Text,
            string text => text,
            _ => item.Header?.ToString() ?? "",
        };
        // ＋ 新建分组, a separator, then 未分组 and the groups. OfType<MenuItem> drops the separator.
        List<string> MoveOrder(ContextMenu menu)
        {
            var move = (MenuItem)menu.Items.OfType<MenuItem>().Single(item => HeaderOf(item) == L.T("移动到分组"));
            return move.Items.OfType<MenuItem>().SkipWhile(item => HeaderOf(item).StartsWith('＋')).Select(HeaderOf).ToList();
        }

        // Created in an order that is neither alphabetical nor by pinyin, so a menu that merely kept
        // the store's order would fail.
        var zulu = store.CreateGroup("Zulu team");
        var weekly = store.CreateGroup("周会");
        var install = store.CreateGroup("安装包");
        var review = store.CreateGroup("复盘");
        var alpha = store.CreateGroup("alpha team");
        var start = DateTime.UtcNow.AddHours(-1);
        string Add(string groupId, string title, int minute)
        {
            var at = start.AddMinutes(minute);
            var id = store.Import(new Session { Id = "groups-" + Guid.NewGuid().ToString("N"), Title = title,
                StartedAt = at, EndedAt = at.AddMinutes(5), Lines = [new() { Src = title }] });
            store.MoveToGroup(id, groupId);
            return id;
        }
        var inWeekly = Add(weekly.Id, "周会：支付项目复盘", 0);
        var inInstall = Add(install.Id, "安装包构建检查", 20);
        var inReview = Add(review.Id, "复盘：上线风险", 30);
        var inAlpha = Add(alpha.Id, "alpha team sync", 10);
        var inWeeklyLatest = Add(weekly.Id, "周会：支付项目进展", 40);
        var main = new MainWindow(model) { Width = 1320 };
        string? createdGroupId = null;
        try
        {
            Prepare(main);
            IEnumerable<SessionGroupNode> Groups() => main.SessionList.Items.OfType<SessionGroupNode>();
            IEnumerable<SessionRow> Rows() => Groups().SelectMany(group => group.Children);
            SessionRow Row(string id) => Rows().Single(row => row.Id == id);
            SessionGroupNode GroupOf(string id) => Groups().Single(group => group.Children.Any(row => row.Id == id));
            string Folds() => string.Join(" | ", Groups().Select(group => $"{group.Title}={group.Count}/{(group.IsExpanded ? "open" : "folded")}"));
            void Layout()
            {
                main.UpdateLayout();
                main.Dispatcher.Invoke(() => { }, System.Windows.Threading.DispatcherPriority.ApplicationIdle);
            }
            // The list follows the store at most once a second: wait for the tree, not a fixed delay.
            async Task WaitFor(Func<bool> ready, string what)
            {
                for (var i = 0; i < 80 && !ready(); i++) await Task.Delay(50);
                Layout();
                if (!ready()) throw new InvalidOperationException($"The list never showed {what}: {Folds()}");
            }

            Layout();
            var ordered = new[] { L.T("未分组"), "周会", "复盘", "安装包", "alpha team", "Zulu team" };
            Check(Groups().Select(group => group.Title).SequenceEqual(ordered),
                "the list starts with 未分组, then occupied groups by latest start time (reverse name order), then the empty group: "
                + string.Join(" | ", Groups().Select(group => group.Title)));
            Check(Groups().Single(group => group.Id == weekly.Id).Children.Select(row => row.Id)
                .SequenceEqual([inWeeklyLatest, inWeekly]), "meetings in 周会 are newest first");
            Check(Groups().All(group => !group.IsExpanded), "every group is folded in a fresh list");
            var containers = Groups().Select(group => main.SessionList.ItemContainerGenerator.ContainerFromItem(group) as TreeViewItem).ToList();
            Check(containers.Count == 6 && containers.All(item => item is { IsExpanded: false }),
                "every group's own TreeViewItem is folded, not only its data");
            var selectedRow = Rows().FirstOrDefault(row => row.IsSelected);
            Check(selectedRow != null && main.TitleBox.Text.Length > 0 && !GroupOf(selectedRow.Id).IsExpanded,
                "the opening meeting is in the details though its group stays folded");
            Save(main, folder, "records-groups-folded", keepOpen: true);

            // Opened by hand through the arrow's ToggleButton, a group stays open through a rebuild.
            var weeklyContainer = containers.Single(item => ReferenceEquals(item!.DataContext, Groups().Single(g => g.Id == weekly.Id)))!;
            var expander = Descendants(weeklyContainer).OfType<ToggleButton>().First(toggle => toggle.Name == "expander");
            Check(expander.Visibility == Visibility.Visible, "a group shows its expander arrow");
            expander.IsChecked = true;
            Layout();
            Check(Groups().Single(group => group.Id == weekly.Id).IsExpanded && weeklyContainer.IsExpanded,
                "the expander toggle opens the group's items");
            Check(Descendants(weeklyContainer).OfType<TreeViewItem>().Any(item => ReferenceEquals(item.DataContext, Row(inWeekly))),
                "the opened group shows its meeting");
            Save(main, folder, "records-groups-expanded", keepOpen: true);

            // Straight from that manual expand into a search, with no rebuild in between: the search
            // opens what it matched, and clearing it must bring back the fold made a moment ago.
            // 构建 matches only 安装包构建检查, so 周会 going empty is what proves the tree was rebuilt:
            // waiting on 安装包 alone would be satisfied before the search even ran.
            // Typing alone searches nothing; Enter or the button asks.
            main.SearchBox.Text = "构建";
            Layout();
            Check(Groups().Single(group => group.Id == weekly.Id).Count == 2, "typing without submitting left the list as it was");
            _ = main.SubmitLibrarySearch();
            await WaitFor(() => Groups().Single(group => group.Id == weekly.Id).Count == 0,
                "the search to reach the tree");
            Check(Groups().Single(group => group.Id == install.Id) is { IsExpanded: true, Count: 1 }
                && Groups().Single(group => group.Id == install.Id).Children[0].Id == inInstall
                && Groups().Single(group => group.Id == weekly.Id).Count == 0,
                "search opens the group of the matching meeting: "
                + string.Join(" | ", Groups().Select(group => $"{group.Title}={group.Count}/{(group.IsExpanded ? "open" : "folded")}")));
            Check(Groups().All(group => group.IsExpanded == group.Count > 0),
                "search opens every group with matches and no group without them");
            Save(main, folder, "records-groups-search", keepOpen: true);
            main.SearchBox.Text = "";
            await WaitFor(() => Groups().Single(group => group.Id == weekly.Id).Count == 2, "clearing the search to reach the tree");
            Check(Groups().Single(group => group.Id == weekly.Id).IsExpanded
                && Groups().Where(group => group.Id != weekly.Id).All(group => !group.IsExpanded),
                "clearing a search started right after a manual expand restores that fold");

            // A search matching two groups opens both, and clearing it still brings back one fold.
            // 复盘 leaves the older 周会 meeting, so 复盘 must move ahead of 周会.
            main.SearchBox.Text = "复盘";
            _ = main.SubmitLibrarySearch();
            await WaitFor(() => Groups().Single(group => group.Id == weekly.Id).Count == 1,
                "a search that filters out the latest 周会 meeting to reach the tree");
            Check(Groups().Take(3).Select(group => group.Id).SequenceEqual(["", review.Id, weekly.Id])
                && Groups().Skip(3).All(group => group.Count == 0)
                && Groups().Single(group => group.Id == review.Id).Children.Single().Id == inReview
                && Groups().Single(group => group.Id == weekly.Id).Children.Single().Id == inWeekly,
                "filtering out the latest 周会 meeting moves 复盘 ahead of 周会 and empty groups behind both: " + Folds());
            Check(Groups().Single(group => group.Id == weekly.Id).IsExpanded
                && Groups().Single(group => group.Id == review.Id).IsExpanded
                && Groups().Where(group => group.Id != weekly.Id && group.Id != review.Id).All(group => !group.IsExpanded),
                "a search opens every group it matched and no other: "
                + string.Join(" | ", Groups().Select(group => $"{group.Title}={group.Count}/{(group.IsExpanded ? "open" : "folded")}")));
            Save(main, folder, "records-groups-search-reordered", keepOpen: true);
            main.SearchBox.Text = "";
            await WaitFor(() => Groups().Single(group => group.Id == weekly.Id).Count == 2, "clearing the two-group search to reach the tree");
            Check(Groups().Select(group => group.Title).SequenceEqual(ordered), "clearing the search restores the original activity order");
            Check(Groups().Single(group => group.Id == weekly.Id).IsExpanded
                && Groups().Where(group => group.Id != weekly.Id).All(group => !group.IsExpanded),
                "clearing a two-group search restores only the fold the user had made");

            // A rebuild (another group appearing and going) keeps the user's own fold too.
            var temporary = store.CreateGroup("临时验证组");
            try
            {
                await WaitFor(() => Groups().Any(group => group.Id == temporary.Id), "the new group in the tree");
                Check(Groups().Single(group => group.Id == weekly.Id).IsExpanded
                    && !Groups().Single(group => group.Id == temporary.Id).IsExpanded,
                    "a rebuild for a new group keeps the opened group open and leaves the new one folded");
            }
            finally
            {
                store.DeleteGroup(temporary.Id);
                await WaitFor(() => Groups().All(group => group.Id != temporary.Id), "the removed group to leave the tree");
            }
            Check(Groups().Single(group => group.Id == weekly.Id).IsExpanded, "removing another group keeps the user's group open");

            // 新建分组 ⓐ the real dialog ⓑ a group that arrives folded, like every other one.
            var addGroup = Descendants(main).OfType<Button>().Single(button => Equals(button.Content, "＋"));
            DriveModal<GroupNameWindow>(addGroup, dialog =>
            {
                Descendants(dialog).OfType<TextBox>().Single().Text = "新建验证组";
                Click(Descendants(dialog).OfType<Button>().Single(button => Equals(button.Content, L.T("创建分组"))));
            });
            await WaitFor(() => Groups().Any(group => group.Title == "新建验证组"), "the group made in the dialog");
            createdGroupId = store.Groups.Single(group => group.Name == "新建验证组").Id;
            Check(!Groups().Single(group => group.Id == createdGroupId).IsExpanded
                && Groups().Single(group => group.Id == weekly.Id).IsExpanded,
                "a group made in the 新建分组 dialog arrives folded and leaves the open group alone");

            // The move menus: 未分组 on top, then one alphabetical order.
            // alpha team (al…), 安装包 (an…), 复盘 (fu…), 新建验证组 (xin…), 周会 (zhou…), Zulu team (zul…).
            var expectedMenu = new[] { L.T("未分组"), "alpha team", "安装包", "复盘", "新建验证组", "周会", "Zulu team" };
            Check(main.ListenProjectBox.Items.OfType<ComboBoxItem>().Select(item => (string)item.Content).SequenceEqual(expectedMenu),
                "the records window's group picker still uses name order");
            var single = new ContextMenu();
            Check(main.PopulateTreeMenu(single, Row(inWeekly)), "a meeting opens its context menu");
            Check(MoveOrder(single).SequenceEqual(expectedMenu),
                "the meeting's move-to-group menu is 未分组, then " + string.Join(", ", expectedMenu.Skip(1))
                + "; got " + string.Join(", ", MoveOrder(single)));
            var moveMenu = (MenuItem)single.Items.OfType<MenuItem>().Single(item => HeaderOf(item) == L.T("移动到分组"));
            DesktopTheme.Attach(single);
            single.Resources[typeof(MenuItem)] = main.FindResource("DesktopRecordMenuItem");
            single.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
            single.Arrange(new Rect(single.DesiredSize));
            SaveElement(moveMenu, folder, "records-groups-move-menu", main.Background,
                ((ScaleTransform)main.ZoomContent.LayoutTransform).ScaleX);
            // A submenu lives in its own popup, which a visual capture does not include: build the
            // same list as standalone menu items (not re-parented, which WPF refuses) so the order
            // can be read in the image.
            var submenu = new StackPanel { Margin = new Thickness(6), Background = main.Background };
            submenu.Children.Add(new MenuItem { Header = L.T("移动到分组"), Style = (Style)main.FindResource("DesktopRecordMenuItem"), IsEnabled = false });
            foreach (var item in moveMenu.Items)
            {
                if (item is Separator)
                {
                    submenu.Children.Add(new Separator());
                    continue;
                }
                if (item is not MenuItem entry) continue;
                var copy = new MenuItem { Header = HeaderOf(entry), IsCheckable = entry.IsCheckable, IsChecked = entry.IsChecked,
                    Style = (Style)main.FindResource("DesktopRecordMenuItem") };
                submenu.Children.Add(copy);
            }
            submenu.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
            submenu.Arrange(new Rect(submenu.DesiredSize));
            SaveElement(submenu, folder, "records-groups-move-menu-opened", main.Background,
                ((ScaleTransform)main.ZoomContent.LayoutTransform).ScaleX);

            // The batch menu only appears for two picked meetings: prove both are picked and that the
            // heading counts two, or the single-meeting menu would pass the order check unnoticed.
            // Every group is folded first, because Ctrl-clicking the meeting open in the details
            // takes it out of the selection (its row is on screen) and would leave just one.
            foreach (var group in Groups()) group.IsExpanded = false;
            Layout();
            Check(main.ApplyMeetingSelection(Row(inInstall), System.Windows.Input.ModifierKeys.Control)
                && main.ApplyMeetingSelection(Row(inAlpha), System.Windows.Input.ModifierKeys.Control),
                "two Ctrl-clicks are claimed by the list");
            var picked = Rows().Where(row => row.IsMultiSelected).Select(row => row.Id).ToHashSet();
            Check(picked.SetEquals([inInstall, inAlpha]),
                "exactly the two Ctrl-clicked meetings are picked: " + string.Join(" | ", picked));
            var batch = new ContextMenu();
            Check(main.PopulateTreeMenu(batch, Row(inInstall)), "two picked meetings open the batch menu");
            Check(batch.Items[0] is MenuItem { IsEnabled: false } heading && Equals(heading.Header, L.F("已选 {0} 场", 2)),
                "the batch menu is headed 已选 2 场, not a single meeting's actions: "
                + HeaderOf(batch.Items[0] as MenuItem ?? new MenuItem()));
            Check(MoveOrder(batch).SequenceEqual(expectedMenu),
                "the batch move-to-group menu is 未分组, then " + string.Join(", ", expectedMenu.Skip(1))
                + "; got " + string.Join(", ", MoveOrder(batch)));
            // Drop the multi-selection so the checks after this see the plain single-meeting list.
            main.ApplyMeetingSelection(Row(inInstall), System.Windows.Input.ModifierKeys.Control);
            main.ApplyMeetingSelection(Row(inAlpha), System.Windows.Input.ModifierKeys.Control);
            Check(Rows().All(row => !row.IsMultiSelected), "the batch selection was cleared again");

            MenuItem ActionFor(object node, string resourceKey)
            {
                var menu = new ContextMenu();
                if (!main.PopulateTreeMenu(menu, node)) throw new InvalidOperationException("The node has no menu.");
                return menu.Items.OfType<MenuItem>().Single(item => HeaderOf(item) == L.T(resourceKey));
            }
            void Scope(string value)
            {
                Descendants(main).OfType<RadioButton>().Single(button => Equals(button.Tag, value) && button.GroupName == "archiveScope").IsChecked = true;
                Layout();
            }
            void ArchiveGroup(SessionGroup group, int count)
            {
                var menu = ActionFor(Groups().Single(g => g.Id == group.Id), "归档分组");
                Check(menu.IsEnabled, "archive is available for " + group.Name);
                var entry = new Button();
                entry.Click += (_, _) => menu.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
                DriveModal<Dialog>(entry, dialog =>
                {
                    Check(Elements<TextBlock>(dialog).Any(text => text.Text == L.F(
                        "归档分组「{0}」及其中 {1} 场会议？恢复分组后，已有记录仍会留在已归档。", group.Name, count)),
                        "confirmation shows the exact count and explains what restoring the group does: " + count);
                    Click(Elements<Button>(dialog).Single(button => Equals(button.Content, L.T("归档"))));
                });
            }

            store.Begin(weekly.Id);
            Check(!ActionFor(Groups().Single(g => g.Id == weekly.Id), "归档分组").IsEnabled,
                "a group containing the live meeting cannot be archived");
            store.End();
            var import = new MediaImportWindow(model);
            import.GroupPicker.SelectedValue = weekly.Id;
            ArchiveGroup(weekly, 2);
            ArchiveGroup(zulu, 0);
            Check(Groups().All(g => g.Id != weekly.Id && g.Id != zulu.Id), "active scope hides archived groups");
            await import.Run("not-opened.wav", remote: false);
            Check(import.GroupPicker.SelectedIndex == -1 && import.ImportedId == null,
                "an archived selection is rejected before transcribing and requires choosing a group again");
            Check(import.GroupPicker.Items.OfType<ComboBoxItem>().Select(item => (string)item.Content)
                .SequenceEqual(expectedMenu.Where(name => name != weekly.Name && name != zulu.Name)),
                "the import picker lists only active groups in the same order");
            import.Close();

            Scope("1");
            Check(Groups().Any(g => g.Id == weekly.Id) && Groups().Any(g => g.Id == zulu.Id),
                "all scope can find both occupied and empty archived groups");
            Scope("2");
            Check(Row(inWeekly).Archived && Groups().Single(g => g.Id == zulu.Id).Count == 0 &&
                Groups().Take(2).Select(g => g.Id).SequenceEqual(["", weekly.Id]) &&
                Groups().Where(g => g.Id == weekly.Id || g.Id == zulu.Id).All(g => g.Title.StartsWith(L.T("已归档"), StringComparison.Ordinal)),
                "archive scope marks the occupied and empty archived groups");
            Check(!ActionFor(Row(inWeekly), "恢复").IsEnabled && !ActionFor(Row(inWeekly), "继续此会议").IsEnabled
                && !main.ResumeBtn.IsEnabled && Equals(main.ResumeBtn.ToolTip, L.T("请先恢复分组。")),
                "restore and continue are unavailable while the meeting's group is archived, including the details button");
            Save(main, folder, "records-groups-archived", keepOpen: true);
            foreach (var group in new[] { weekly, zulu })
                ActionFor(Groups().Single(g => g.Id == group.Id), "恢复分组").RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
            Check(store.IsArchived(inWeekly) && store.HasActiveGroup(weekly.Id) && store.HasActiveGroup(zulu.Id),
                "restoring both groups reopens their entries and keeps the existing meeting archived");
            Check(ActionFor(Row(inWeeklyLatest), "继续此会议").IsEnabled && main.ResumeBtn.IsEnabled,
                "after restoring the group, the archived record can be resumed from the menu or details");
            Scope("0");
            Check(Groups().Any(g => g.Id == weekly.Id) && Groups().Any(g => g.Id == zulu.Id) && Rows().All(r => r.Id != inWeeklyLatest),
                "the restored groups rejoin active scope without reviving the archived record");
            store.Resume(inWeeklyLatest);
            await WaitFor(() => Rows().Any(r => r.Id == inWeeklyLatest), "the resumed meeting in active scope");
            Check(Row(inWeeklyLatest) is { IsSelected: true, Archived: false } && store.IsArchived(inWeeklyLatest),
                "the resumed meeting is selected in active scope without changing its saved archive state");
            store.End();
            await WaitFor(() => Rows().All(r => r.Id != inWeeklyLatest), "the ended meeting to return to the archive");

            var previousRemoteAsr = model.Settings.RemoteAsr;
            string? lateImportId = null;
            var lateImport = new MediaImportWindow(model);
            try
            {
                // No network: exercise the save and notice using a completed transcript at the decoder boundary.
                model.Settings.RemoteAsr = new RemoteAsrSettings
                {
                    Provider = RemoteAsrPresets.Custom, Protocol = RemoteAsrProtocols.OpenAi,
                    BaseUrl = "http://127.0.0.1:19571/v1", Model = "Snapshot fixture",
                };
                lateImport.ModelPicker.Refresh(model, AppModel.LegacyImportAsrChoice, AsrScene.Transcribe, explicitChoice: true, includeLegacy: true);
                lateImport.GroupPicker.SelectedValue = weekly.Id;
                lateImport.KeepAudioSwitch.IsChecked = false;
                var recognitions = 0;
                await lateImport.Run("completed-fixture.wav", remote: false, confirmation: _ => true, recognize: (_, _, _, _, _) =>
                {
                    recognitions++;
                    store.SetGroupArchived(weekly.Id, true);
                    var now = DateTime.UtcNow;
                    return Task.FromResult(new Session { Title = "在途导入验证", StartedAt = now, EndedAt = now.AddSeconds(1),
                        Lines = [new() { Src = "已完成的转录" }] });
                });
                lateImportId = lateImport.ImportedId;
                Check(recognitions == 1 && lateImportId is { } importedId && store.GroupOf(importedId) == weekly.Id
                    && store.IsArchived(importedId) && store.LinesOf(importedId).Single().Src == "已完成的转录",
                    "an in-flight import finishes once and is saved archived in the original group");
                Check(Elements<TextBlock>(lateImport).Any(text => text.Text == L.T("转录期间分组已归档，本条会议已保存到原分组的「已归档」。")),
                    "the import window tells the user where to find the saved result");
                Save(lateImport, folder, "records-groups-inflight-import", keepOpen: true);
            }
            finally
            {
                lateImport.Close();
                model.Settings.RemoteAsr = previousRemoteAsr;
                if (lateImportId != null) store.Delete(lateImportId);
            }

            File.WriteAllText(Path.Combine(folder, "records-groups-verification.txt"),
                "PASS on real WPF TreeViewItem/ToggleButton/MenuItem controls, off screen, in the snapshot's own copy:\n  "
                + string.Join("\n  ", steps) + "\n"
                + "Move menu: " + string.Join(" → ", expectedMenu) + "\n");
        }
        finally
        {
            main.Close();
            if (store.LiveId == inWeeklyLatest) store.End();
            foreach (var id in new[] { inWeekly, inInstall, inReview, inAlpha, inWeeklyLatest }) store.Delete(id);
            if (createdGroupId != null && store.HasGroup(createdGroupId)) store.DeleteGroup(createdGroupId);
            foreach (var group in new[] { zulu, weekly, install, review, alpha }) store.DeleteGroup(group.Id);
        }
    }
}
