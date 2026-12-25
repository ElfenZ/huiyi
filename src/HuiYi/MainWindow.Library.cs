using HuiYi.Localization;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;

namespace HuiYi.App;

public partial class MainWindow
{
    private int archiveScope;
    private readonly Dictionary<string, bool> expandedGroups = [];
    private List<SessionGroupNode> treeGroups = [];
    private string treeQuery = "";
    private int treeScope;
    private bool mergeMode;
    private readonly HashSet<string> mergeCheckedIds = new(StringComparer.Ordinal);
    private readonly HashSet<string> multiIds = new(StringComparer.Ordinal);
    private string? anchorId;

    private void ClearMultiSelection()
    {
        if (multiIds.Count == 0 && anchorId == null) return;
        multiIds.Clear();
        anchorId = null;
        foreach (var row in treeGroups.SelectMany(g => g.Children))
        {
            row.IsMultiSelected = false;
            row.IsBatchSelecting = false;
        }
    }

    private void SessionList_PreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        for (var node = e.OriginalSource as DependencyObject; node != null && node != SessionList;
            node = node is Visual or System.Windows.Media.Media3D.Visual3D ? VisualTreeHelper.GetParent(node) : LogicalTreeHelper.GetParent(node))
        {
            if (node is ButtonBase) return;
            if (node is not TreeViewItem item) continue;
            if (item.DataContext is SessionRow row)
                e.Handled = ApplyMeetingSelection(row, Keyboard.Modifiers);
            return;
        }
    }

    private void MeetingSelection_PreviewKeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (e.Key != Key.Escape || anchorId == null) return;
        ClearMultiSelection();
        e.Handled = true;
    }

    internal bool ApplyMeetingSelection(SessionRow row, ModifierKeys modifiers)
    {
        if (mergeMode) return false;
        if ((modifiers & (ModifierKeys.Control | ModifierKeys.Shift)) == 0)
        {
            ClearMultiSelection();
            return false;
        }
        var live = model.Store.LiveId;
        if (row.Id == live) return true;
        if (modifiers.HasFlag(ModifierKeys.Shift))
        {
            var visible = treeGroups.Where(group => group.IsExpanded).SelectMany(group => group.Children).ToList();
            var end = visible.FindIndex(r => r.Id == row.Id);
            if (end < 0) return true;
            var start = visible.FindIndex(r => r.Id == anchorId);
            if (start < 0) start = visible.FindIndex(r => r.Id == selected);
            if (start < 0) start = end;
            anchorId = visible[start].Id;
            multiIds.Clear();
            for (var i = Math.Min(start, end); i <= Math.Max(start, end); i++)
                if (visible[i].Id != live) multiIds.Add(visible[i].Id);
        }
        else
        {
            // The meeting open in the details joins the selection, but only when it is on screen: a
            // row in a folded group is never picked up without being seen (as Shift leaves them out).
            if (anchorId == null && selected is { } current && current != live
                && treeGroups.Any(group => group.IsExpanded && group.Children.Any(r => r.Id == current)))
                multiIds.Add(current);
            if (!multiIds.Add(row.Id)) multiIds.Remove(row.Id);
            anchorId = row.Id;
        }
        SyncRowCheckState(treeGroups.SelectMany(g => g.Children));
        return true;
    }

    private void SyncRowCheckState(IEnumerable<SessionRow> rows)
    {
        var live = model.Store.LiveId;
        if (multiIds.Count > 0 || anchorId != null)
        {
            var eligible = rows.Where(row => row.Id != live).Select(row => row.Id).ToHashSet(StringComparer.Ordinal);
            multiIds.IntersectWith(eligible);
            if (anchorId != null && !eligible.Contains(anchorId)) anchorId = null;
        }
        foreach (var row in rows)
        {
            row.IsBatchSelecting = !mergeMode && anchorId != null;
            row.IsMultiSelected = !mergeMode && multiIds.Contains(row.Id);
            var canCheck = mergeMode && row.Id != live;
            row.CheckVisibility = canCheck ? Visibility.Visible : Visibility.Collapsed;
            row.IsChecked = canCheck && mergeCheckedIds.Contains(row.Id);
        }
        UpdateMergeBar();
    }

    private void UpdateMergeBar()
    {
        if (MergeBar == null) return;
        // Drop any checked ids that were deleted or became live.
        mergeCheckedIds.RemoveWhere(id => id == model.Store.LiveId || model.Store.Get(id) == null);
        MergeBar.Visibility = mergeMode ? Visibility.Visible : Visibility.Collapsed;
        UiText.Set(MergeCountText, "Text", () => L.F("已选 {0} 场", mergeCheckedIds.Count));
        MergeConfirmBtn.IsEnabled = mergeCheckedIds.Count >= 2;
        if (MergeModeBtn != null)
            MergeModeBtn.SetResourceReference(ForegroundProperty, mergeMode ? "Primary" : "Muted");
    }

    private void SetMergeMode(bool enabled, string? precheckId = null)
    {
        ClearMultiSelection();
        mergeMode = enabled;
        mergeCheckedIds.Clear();
        if (enabled && !string.IsNullOrEmpty(precheckId) && precheckId != model.Store.LiveId)
            mergeCheckedIds.Add(precheckId);
        SyncRowCheckState(treeGroups.SelectMany(g => g.Children));
    }

    private void MergeMode_Click(object sender, RoutedEventArgs e) => SetMergeMode(!mergeMode);

    private void CancelMergeMode_Click(object sender, RoutedEventArgs e) => SetMergeMode(false);

    private void RowCheck_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not CheckBox cb || cb.DataContext is not SessionRow row) return;
        if (cb.IsChecked == true && row.Id != model.Store.LiveId)
            mergeCheckedIds.Add(row.Id);
        else
            mergeCheckedIds.Remove(row.Id);
        UpdateMergeBar();
        e.Handled = true;
    }

    private void MergeSelected_Click(object sender, RoutedEventArgs e) => ExecuteMergeChecked(mergeCheckedIds);

    private bool mergingMeetings;

    private async void ExecuteMergeChecked(IEnumerable<string> selection)
    {
        if (mergingMeetings) return;
        var ids = selection.Where(id => id != model.Store.LiveId && model.Store.Get(id) != null).ToList();
        if (ids.Count < 2) return;
        try
        {
            mergingMeetings = true;
            if (model.Meeting is { } meeting) await meeting.WaitPostProcessAsync();
            // The current controller might have been replaced while an earlier archive was still writing.
            await model.Store.WaitRecordingSavesAsync();
            var preview = model.Store.ComputeMergePreview(ids);
            var choice = MergeSessionsWindow.Ask(this, preview, hasAiKey: model.Ai.HasKey);
            if (choice == null) return;
            if (!choice.KeepSources && selected is { } id && ids.Contains(id)) ApplyAudioPath(null);
            var audioMerger = new WindowsAudioArchive.MeetingMerger();
            var (merged, audio) = await Task.Run(() => choice.KeepSources
                ? model.Store.MergeSessionsKeepingSources(ids, choice.Title, audioMerger)
                : model.Store.MergeSessions(ids, choice.Title, audioMerger));
            SetMergeMode(false);
            selected = merged.Id;
            RefreshList();
            var generate = choice.GenerateNotes && model.Ai.HasKey && merged.Lines.Count > 0;
            if (generate) StartGenerateNotes(merged.Id);
            else
            {
                ShowDetail(merged.Id, keepTab: false);
                TabNotes.IsChecked = true;
            }
            model.Say(audio is MergeAudioStatus.Failed or MergeAudioStatus.Missing or MergeAudioStatus.GapLimitExceeded
                ? L.T(choice.KeepSources ? "会议已合并，但录音未能拼接。原会议和录音仍保留。"
                    : "会议已合并，但新记录没有录音。")
                : generate
                    ? L.F("已合并 {0} 场会议，正在生成完整 AI 纪要…", ids.Count)
                    : L.F("已合并 {0} 场会议，可点击「生成纪要」整理完整纪要", ids.Count));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or InvalidOperationException)
        {
            UiText.Set(LibraryError, "Text", () => L.T("合并失败，请检查所选会议状态后重试。"));
            LibraryError.Visibility = Visibility.Visible;
        }
        finally { mergingMeetings = false; }
    }

    private void BuildMeetingTree(IReadOnlyList<(SessionGroup Group, IReadOnlyList<SessionRow> Rows, string? ExportFolder)> groups, string query)
    {
        // Every group starts folded, so the list opens as a table of contents and the rows inside
        // groups are not picked out until asked for. A group the user opens stays open between
        // rebuilds; a search opens the groups it matched and puts the folds back when cleared.
        var searching = query.Length > 0;
        var openedBySearch = searching && (query != treeQuery || archiveScope != treeScope);
        // The tree on show was not a search result, so its folds are the user's own: keep them. This
        // is also what a search started straight after a manual expand relies on.
        if (treeQuery.Length == 0)
            foreach (var group in treeGroups) expandedGroups[group.Id] = group.IsExpanded;
        var previous = treeGroups.ToDictionary(group => group.Id, group => group.IsExpanded);
        bool Expanded(string id, int rows) => searching
            // A new search opens what it matched; the same search keeps the folds it was left with.
            ? openedBySearch ? rows > 0 : previous.GetValueOrDefault(id, rows > 0)
            : expandedGroups.GetValueOrDefault(id, false);
        treeGroups = groups.Select(entry => new SessionGroupNode(entry.Group.Id, GroupLabel(entry.Group), entry.Rows)
        {
            ExportFolder = entry.ExportFolder,
            IsExpanded = Expanded(entry.Group.Id, entry.Rows.Count)
        }).ToList();
        treeQuery = query;
        treeScope = archiveScope;
        SessionList.ItemsSource = treeGroups;
        SyncRowCheckState(treeGroups.SelectMany(g => g.Children));
    }

    /// The same groups under the same search: the rows already on show are kept and only the ones
    /// that came, went or changed place are added, removed or moved (archiving or moving a meeting is
    /// one row), and true. A changed group list or search returns false, for a new tree. Building every
    /// row again costs seconds of layout and drops the scroll position.
    private bool UpdateMeetingTree(IReadOnlyList<(SessionGroup Group, IReadOnlyList<SessionRow> Rows, string? ExportFolder)> groups, string query)
    {
        if (query != treeQuery || archiveScope != treeScope || groups.Count != treeGroups.Count) return false;
        for (var i = 0; i < groups.Count; i++)
        {
            var group = groups[i].Group;
            if (treeGroups[i].Id != group.Id || treeGroups[i].Title != GroupLabel(group) ||
                treeGroups[i].ExportFolder != groups[i].ExportFolder) return false;
        }
        for (var i = 0; i < groups.Count; i++)
        {
            var target = groups[i].Rows;
            var current = treeGroups[i].Children;
            var wanted = target.Select(r => r.Id).ToHashSet(StringComparer.Ordinal);
            for (var j = current.Count - 1; j >= 0; j--)
                if (!wanted.Contains(current[j].Id)) current.RemoveAt(j);
            for (var j = 0; j < target.Count; j++)
            {
                if (j >= current.Count || current[j].Id != target[j].Id)
                {
                    var at = -1;
                    for (var k = j + 1; k < current.Count && at < 0; k++)
                        if (current[k].Id == target[j].Id) at = k;
                    if (at >= 0) current.Move(at, j);
                    else current.Insert(j, target[j]);
                }
                var row = current[j];
                row.Title = target[j].Title;
                row.Meta = target[j].Meta;
                row.Archived = target[j].Archived;
            }
        }
        SyncRowCheckState(treeGroups.SelectMany(g => g.Children));
        return true;
    }

    private void RevealMeetingRow(string id)
    {
        var group = treeGroups.FirstOrDefault(g => g.Children.Any(row => row.Id == id));
        if (group == null) return;
        group.IsExpanded = true;
        Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Loaded, () =>
        {
            if (selected != id || !treeGroups.Contains(group)) return;
            var row = group.Children.FirstOrDefault(row => row.Id == id);
            if (row == null) return;
            var groupIndex = treeGroups.IndexOf(group);
            var rowIndex = group.Children.IndexOf(row);
            if (groupIndex == 0 && rowIndex == 0)
            {
                FindChild<ScrollViewer>(SessionList)?.ScrollToTop();
                return;
            }
            FindChild<VirtualizingStackPanel>(SessionList)?.BringIndexIntoViewPublic(groupIndex);
            SessionList.UpdateLayout();
            if (SessionList.ItemContainerGenerator.ContainerFromItem(group) is not TreeViewItem container) return;
            FindChild<VirtualizingStackPanel>(container)?.BringIndexIntoViewPublic(rowIndex);
            container.UpdateLayout();
            (container.ItemContainerGenerator.ContainerFromItem(row) as TreeViewItem)?.BringIntoView();
        });
    }

    private bool MatchesLibrary(SessionStore.LibraryMeeting meeting, string query, string? liveId) =>
        (archiveScope == 1 || (archiveScope == 2) == IsArchivedInList(meeting, liveId)) &&
        (query.Length == 0 || SessionSearch.Matches(meeting.Session, query)
            || DisplayTitle(meeting.Session).Contains(query, StringComparison.OrdinalIgnoreCase));

    private static string GroupLabel(SessionGroup group) => group.Archived ? L.T("已归档") + " · " + group.Name : group.Name;

    private void RenderMeetingOrganization(string id)
    {
        var groupId = model.Store.GroupOf(id);
        var group = model.Store.Groups.FirstOrDefault(g => g.Id == groupId);
        var archived = model.Store.IsArchived(id);
        MeetingGroup.Text = group == null ? "" : GroupLabel(group);
        MeetingGroup.Visibility = group == null ? Visibility.Collapsed : Visibility.Visible;
        MeetingArchive.Visibility = archived ? Visibility.Visible : Visibility.Collapsed;
        MeetingOrganization.Visibility = group != null || archived ? Visibility.Visible : Visibility.Collapsed;
    }

    private void RenderLibraryEmpty(string query)
    {
        UiText.Set(EmptyTitle, "Text", () => query.Length > 0 ? L.T("没有匹配的会议")
            : archiveScope == 2 ? L.T("暂无已归档会议")
            : L.T("还没有会议记录"));
        UiText.Set(EmptyHint, "Text", () => query.Length > 0 || archiveScope != 0
            ? L.T("试试其他关键词，或调整分组与归档范围。")
            : L.T("点左上角「开始收听」，或单击任务栏通知区域的图标。会议里听到的内容会整理在这里。"));
    }

    private void LibraryScope_Checked(object sender, RoutedEventArgs e)
    {
        if (SessionList == null || sender is not RadioButton { Tag: string value }) return;
        ClearMultiSelection();
        archiveScope = int.Parse(value, System.Globalization.CultureInfo.InvariantCulture);
        searchTimer.Stop();
        RefreshList();
    }

    private void RefreshSelectedDetails()
    {
        if (selected is not { } id) return;
        var query = SearchBox.Text.Trim();
        var library = model.Store.CaptureLibrary(includeSearchText: query.Length > 0, onlyMeetingId: id);
        var meeting = library.Meetings.FirstOrDefault();
        if (meeting != null && MatchesLibrary(meeting, query, library.LiveId)) ShowDetail(id, keepTab: true);
        else RefreshList();
    }

    private void LibraryAction(Action action)
    {
        try
        {
            action();
            LibraryError.Visibility = Visibility.Collapsed;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or InvalidOperationException)
        {
            UiText.Set(LibraryError, "Text", () => L.T(e switch
            {
                IOException or UnauthorizedAccessException => "保存失败，请检查数据目录的写入权限后重试。",
                GroupArchivedException => "请先恢复分组。",
                LiveGroupArchiveException => "录音结束后才能归档本场分组。",
                _ => "会议或分组已变更，请重新选择。",
            }));
            LibraryError.Visibility = Visibility.Visible;
        }
    }

    private void NewGroup_Click(object sender, RoutedEventArgs e) => OpenNewGroup(null);

    private void OpenNewGroup(string? meetingId, Action<string>? onCreated = null)
    {
        var dialog = new GroupNameWindow(model.Store, meetingId) { Owner = this };
        if (dialog.ShowDialog() != true || dialog.Created == null) return;
        // A new group arrives folded like every other one; 新建 only adds it.
        RefreshList();
        onCreated?.Invoke(dialog.Created.Id);
    }

    private void TreeMenu_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { TemplatedParent: TreeViewItem item }) return;
        OpenTreeMenu(item, (FrameworkElement)sender);
        e.Handled = true;
    }

    private void TreeMenu_Opening(object sender, ContextMenuEventArgs e)
    {
        if (e.Handled || sender is not TreeViewItem item) return;
        e.Handled = true;
        OpenTreeMenu(item, item);
    }

    private void OpenTreeMenu(TreeViewItem item, FrameworkElement target)
    {
        if (item.ContextMenu is not { } menu) return;
        DesktopTheme.Attach(menu);
        menu.Resources[typeof(MenuItem)] = FindResource("DesktopRecordMenuItem");
        menu.Items.Clear();
        if (!PopulateTreeMenu(menu, item.DataContext)) return;
        menu.PlacementTarget = target;
        menu.IsOpen = true;
    }

    internal bool PopulateTreeMenu(ContextMenu menu, object node)
    {
        if (multiIds.Count > 0) SyncRowCheckState(treeGroups.SelectMany(g => g.Children));
        if (node is SessionRow row && multiIds.Count >= 2 && multiIds.Contains(row.Id))
        {
            PopulateBatchMenu(menu, multiIds.ToArray());
        }
        else
        {
            ClearMultiSelection();
            if (node is SessionRow single && model.Store.Get(single.Id) is { } session)
            {
                single.IsSelected = true;
                ShowDetail(single.Id, keepTab: false);
                PopulateMeetingMenu(menu, session);
            }
            else if (node is SessionGroupNode group) PopulateGroupMenu(menu, group);
            else return false;
        }
        return true;
    }

    private void PopulateBatchMenu(ContextMenu menu, string[] ids)
    {
        menu.Items.Add(UiText.Bind(new MenuItem { IsEnabled = false }, ("Header", () => L.F("已选 {0} 场", ids.Length))));
        var move = UiText.Bind(new MenuItem(), ("Header", () => L.T("移动到分组")));
        var create = UiText.Bind(new MenuItem(), ("Header", () => "＋ " + L.T("新建分组")));
        create.Click += (_, _) => { menu.IsOpen = false; OpenNewGroup(null, group => BatchMove(ids, group)); };
        move.Items.Add(create);
        move.Items.Add(new Separator());
        void AddGroup(string? id, MenuItem item)
        {
            item.Click += (_, _) => BatchMove(ids, id);
            move.Items.Add(item);
        }
        AddGroup(null, UiText.Bind(new MenuItem(), ("Header", () => L.T("未分组"))));
        var allArchived = ids.All(model.Store.IsArchived);
        foreach (var group in MoveTargets(allArchived))
        {
            var label = GroupLabel(group);
            AddGroup(group.Id, new MenuItem { Header = new TextBlock { Text = label, FontSize = DesktopType.Label,
                MaxWidth = 245, TextTrimming = TextTrimming.CharacterEllipsis }, ToolTip = label, MaxWidth = 300 });
        }
        menu.Items.Add(move);
        var archive = !allArchived;
        var restoreBlocked = !archive && ids.Any(model.Store.IsMeetingGroupArchived);
        var archiveItem = UiText.Bind(new MenuItem { IsEnabled = !restoreBlocked },
            ("Header", () => archive ? L.T("归档") : L.T("恢复")),
            ("ToolTip", () => restoreBlocked ? L.T("请先恢复分组。") : ""));
        ToolTipService.SetShowOnDisabled(archiveItem, true);
        archiveItem.Click += (_, _) => RunBatch(ids, eligible => model.Store.SetArchived(eligible, archive),
            archive ? "已归档 {0} 场会议" : "已恢复 {0} 场会议");
        menu.Items.Add(archiveItem);
        var merge = UiText.Bind(new MenuItem(), ("Header", () => L.F("合并已选的 {0} 场会议…", ids.Length)));
        merge.Click += (_, _) => { menu.IsOpen = false; ExecuteMergeChecked(ids); };
        menu.Items.Add(merge);

        var meetings = ids.Select(id => (Id: id, Title: model.Store.Get(id) is { } session ? DisplayTitle(session) : id)).ToArray();
        void AddTodoAction(bool include, string label)
        {
            var item = UiText.Bind(new MenuItem(), ("Header", () => L.T(label)));
            item.Click += (_, _) => SetBatchTodoInclusion(meetings, include);
            menu.Items.Add(item);
        }
        menu.Items.Add(new Separator());
        AddTodoAction(true, "加入待办中心");
        AddTodoAction(false, "移出待办中心");
    }

    private void SetBatchTodoInclusion((string Id, string Title)[] meetings, bool include)
    {
        var saved = 0;
        var unchanged = 0;
        var failed = new List<string>();
        foreach (var (id, title) in meetings)
        {
            var session = model.Store.Get(id);
            if (session == null || id == model.Store.LiveId) failed.Add(title);
            // A legacy null looks unchecked, but an explicit removal still needs to write false.
            else if (session.IncludeInTodoCenter == include) unchanged++;
            else if (model.Store.TrySetTodoCenterInclusion(id, include)) saved++;
            else failed.Add(title);
        }

        if (saved > 0) RefreshList();
        string Summary()
        {
            var lines = new List<string>();
            if (saved > 0) lines.Add(L.F(include ? "已加入待办中心：{0} 场会议。" : "已移出待办中心：{0} 场会议。", saved));
            if (unchanged > 0) lines.Add(L.F("{0} 场会议无需更改。", unchanged));
            if (failed.Count > 0)
            {
                lines.Add(L.F("{0} 场会议未保存。请确认会议仍可操作、文件可写后重试。", failed.Count));
                lines.AddRange(failed.Select(title => "• " + title));
            }
            return string.Join("\n", lines);
        }
        if (failed.Count == 0)
        {
            LibraryError.Visibility = Visibility.Collapsed;
            model.Say(Summary());
            return;
        }

        UiText.Set(LibraryError, "Text", Summary);
        LibraryError.Visibility = Visibility.Visible;
    }

    private IReadOnlyList<SessionGroup> MoveTargets(bool allArchived) =>
        SessionGroupOrder.ByName(model.Store.Groups.Where(g => allArchived || !g.Archived));

    private void BatchMove(string[] ids, string? group) =>
        RunBatch(ids, eligible => model.Store.MoveToGroup(eligible, group), "已移动 {0} 场会议");

    private void RunBatch(string[] ids, Action<string[]> action, string feedback) => LibraryAction(() =>
    {
        var eligible = ids.Where(id => id != model.Store.LiveId).ToArray();
        if (eligible.Length == 0) return;
        action(eligible);
        RefreshList();
        model.Say(L.F(feedback, eligible.Length));
    });

    private void PopulateGroupMenu(ContextMenu menu, SessionGroupNode node)
    {
        var group = model.Store.Groups.FirstOrDefault(g => g.Id == node.Id);
        var rename = UiText.Bind(new MenuItem { IsEnabled = group != null }, ("Header", () => L.T("重命名分组")));
        rename.Click += (_, _) =>
        {
            menu.IsOpen = false;
            if (group != null) new GroupNameWindow(model.Store, editGroup: group) { Owner = this }.ShowDialog();
        };
        menu.Items.Add(rename);
        if (group != null)
        {
            AddGroupExportActions(menu, group);
            var live = model.Store.LiveId;
            var archiveBlocked = !group.Archived && live != null && model.Store.GroupOf(live) == group.Id;
            var archive = UiText.Bind(new MenuItem { IsEnabled = !archiveBlocked },
                ("Header", () => L.T(group.Archived ? "恢复分组" : "归档分组")),
                ("ToolTip", () => archiveBlocked ? L.T("录音结束后才能归档本场分组。") : ""));
            ToolTipService.SetShowOnDisabled(archive, true);
            archive.Click += (_, _) =>
            {
                menu.IsOpen = false;
                LibraryAction(() =>
                {
                    if (group.Archived) model.Store.SetGroupArchived(group.Id, false);
                    else
                    {
                        var count = model.Store.GroupArchiveMeetingCount(group.Id);
                        if (!Dialog.Confirm(this, L.T("归档分组"), L.F("归档分组「{0}」及其中 {1} 场会议？恢复分组后，已有记录仍会留在已归档。",
                            group.Name, count), L.T("归档"))) return;
                        model.Store.SetGroupArchived(group.Id, true, expectedMeetingCount: count);
                    }
                    RefreshList();
                });
            };
            menu.Items.Add(archive);
        }
        var occupied = group != null && model.Store.GroupHasMeetings(group.Id);
        var delete = UiText.Bind(new MenuItem { IsEnabled = group != null && !occupied },
            ("Header", () => L.T("删除分组")), ("ToolTip", () => occupied ? L.T("请先移出或删除分组内的会议（含归档）。") : L.T("删除分组")));
        System.Windows.Controls.ToolTipService.SetShowOnDisabled(delete, true);
        delete.Click += (_, _) =>
        {
            menu.IsOpen = false;
            if (group == null) return;
            if (Dialog.Confirm(this, L.T("删除分组"), L.F("删除分组「{0}」？", group.Name), L.T("删除"), danger: true))
                LibraryAction(() => model.Store.DeleteGroup(group.Id));
        };
        menu.Items.Add(delete);
    }

    private void PopulateMeetingMenu(ContextMenu menu, Session session)
    {
        var id = session.Id;
        var isLive = id == model.Store.LiveId;
        var groupArchived = model.Store.IsMeetingGroupArchived(id);
        var archived = model.Store.IsArchived(id);
        if (!isLive)
        {
            if (mergeMode && mergeCheckedIds.Count >= 2 && mergeCheckedIds.Contains(id))
            {
                var count = mergeCheckedIds.Count;
                var mergeNow = UiText.Bind(new MenuItem { FontWeight = FontWeights.SemiBold, Foreground = Theme.Primary },
                    ("Header", () => L.F("合并已选的 {0} 场会议…", count)));
                mergeNow.Click += (_, _) => { menu.IsOpen = false; ExecuteMergeChecked(mergeCheckedIds); };
                menu.Items.Add(mergeNow);
            }
            else
            {
                var startMerge = UiText.Bind(new MenuItem(), ("Header", () => L.T("选择并合并会议…")));
                startMerge.Click += (_, _) =>
                {
                    menu.IsOpen = false;
                    if (!mergeMode) SetMergeMode(true, precheckId: id);
                    else
                    {
                        mergeCheckedIds.Add(id);
                        SyncRowCheckState(treeGroups.SelectMany(g => g.Children));
                    }
                };
                menu.Items.Add(startMerge);
            }
            if (!model.IsListening)
            {
                var resumeItem = UiText.Bind(new MenuItem { IsEnabled = !groupArchived },
                    ("Header", () => L.T("继续此会议")), ("ToolTip", () => groupArchived ? L.T("请先恢复分组。") : ""));
                ToolTipService.SetShowOnDisabled(resumeItem, true);
                resumeItem.Click += (_, _) => { menu.IsOpen = false; _ = ResumeSessionAsync(id); };
                menu.Items.Add(resumeItem);
            }
            menu.Items.Add(new Separator());
        }
        var currentGroup = model.Store.GroupOf(id);
        var canMove = id != model.Store.LiveId;
        var move = UiText.Bind(new MenuItem { IsEnabled = canMove }, ("Header", () => L.T("移动到分组")),
            ("ToolTip", () => canMove ? "" : L.T("收听结束后才能移动会议。")));
        ToolTipService.SetShowOnDisabled(move, true);
        void AddGroup(string? groupId, string label)
        {
            var item = new MenuItem { Header = new TextBlock { Text = label, FontSize = DesktopType.Label, MaxWidth = 245, TextTrimming = TextTrimming.CharacterEllipsis },
                ToolTip = label, IsCheckable = true,
                IsChecked = currentGroup == groupId, MaxWidth = 300 };
            item.Click += (_, _) => LibraryAction(() => model.Store.MoveToGroup(id, groupId));
            move.Items.Add(item);
        }
        var create = UiText.Bind(new MenuItem { IsEnabled = canMove }, ("Header", () => "＋ " + L.T("新建分组")));
        create.Click += (_, _) => { menu.IsOpen = false; OpenNewGroup(id); };
        move.Items.Add(create);
        move.Items.Add(new Separator());
        AddGroup(null, L.T("未分组"));
        foreach (var group in MoveTargets(archived)) AddGroup(group.Id, GroupLabel(group));
        menu.Items.Add(move);
        menu.Items.Add(new Separator());
        var restoreBlocked = archived && groupArchived;
        var archive = UiText.Bind(new MenuItem { IsEnabled = !isLive && !restoreBlocked },
            ("Header", () => archived ? L.T("恢复") : L.T("归档")),
            ("ToolTip", () => restoreBlocked ? L.T("请先恢复分组。") : ""));
        ToolTipService.SetShowOnDisabled(archive, true);
        archive.Click += (_, _) => LibraryAction(() => model.Store.SetArchived(id, !archived));
        menu.Items.Add(archive);
        menu.Items.Add(new Separator());
        var delete = UiText.Bind(new MenuItem { IsEnabled = id != model.Store.LiveId,
            Foreground = DesktopTheme.Brush("DangerText") },
            ("Header", () => L.T("删除")));
        delete.Click += (_, _) => { menu.IsOpen = false; DeleteSession(id); };
        menu.Items.Add(delete);
    }

}
