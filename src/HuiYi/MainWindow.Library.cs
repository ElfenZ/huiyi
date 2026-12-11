using HuiYi.Localization;
using System.IO;
using System.Windows;
using System.Windows.Controls;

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

    private void SyncRowCheckState(IEnumerable<SessionRow> rows)
    {
        var live = model.Store.LiveId;
        foreach (var row in rows)
        {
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
            MergeModeBtn.Foreground = mergeMode ? Theme.Primary : Theme.Grey;
    }

    private void SetMergeMode(bool enabled, string? precheckId = null)
    {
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

    private void MergeSelected_Click(object sender, RoutedEventArgs e) => ExecuteMergeChecked();

    private bool mergingMeetings;

    private async void ExecuteMergeChecked()
    {
        if (mergingMeetings) return;
        var ids = mergeCheckedIds.Where(id => id != model.Store.LiveId && model.Store.Get(id) != null).ToList();
        if (ids.Count < 2) return;
        try
        {
            var preview = model.Store.ComputeMergePreview(ids);
            var choice = MergeSessionsWindow.Ask(this, preview, hasAiKey: model.Ai.HasKey);
            if (choice == null) return;
            mergingMeetings = true;
            if (selected is { } id && ids.Contains(id)) ApplyAudioPath(null);
            IsEnabled = false;
            var audioMerger = new WindowsAudioArchive.MeetingMerger();
            var (merged, audio) = await Task.Run(() => model.Store.MergeSessions(ids, choice.Title, audioMerger));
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
            model.Say(audio is MergeAudioStatus.Failed or MergeAudioStatus.Missing
                ? L.T("会议已合并，但新记录未能保留录音。")
                : generate
                    ? L.F("已合并 {0} 场会议，正在生成完整 AI 纪要…", ids.Count)
                    : L.F("已合并 {0} 场会议，可点击「生成纪要」整理完整纪要", ids.Count));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or InvalidOperationException)
        {
            UiText.Set(LibraryError, "Text", () => L.T("合并失败，请检查所选会议状态后重试。"));
            LibraryError.Visibility = Visibility.Visible;
        }
        finally
        {
            if (mergingMeetings) IsEnabled = true;
            mergingMeetings = false;
        }
    }

    private void BuildMeetingTree(IReadOnlyList<SessionRow> rows, string query)
    {
        foreach (var group in treeGroups) expandedGroups[group.Id] = group.IsExpanded;
        var byGroup = rows.GroupBy(r => model.Store.GroupOf(r.Id) ?? "").ToDictionary(g => g.Key, g => g.ToList());
        var groups = new List<SessionGroup> { new("", L.T("未分组")) };
        groups.AddRange(model.Store.Groups);
        treeGroups = groups.Select(group =>
        {
            var children = byGroup.GetValueOrDefault(group.Id) ?? [];
            return new SessionGroupNode(group.Id, group.Name, children)
            {
                ExportFolder = model.Store.GroupExportFolder(group.Id),
                IsExpanded = query.Length > 0 && (query != treeQuery || archiveScope != treeScope)
                    ? children.Count > 0 : expandedGroups.GetValueOrDefault(group.Id, true)
            };
        }).ToList();
        treeQuery = query;
        treeScope = archiveScope;
        SessionList.ItemsSource = treeGroups;
        SyncRowCheckState(treeGroups.SelectMany(g => g.Children));
    }

    /// The same groups holding the same meetings in the same order, under the same search: the rows on
    /// show take the new titles and counts, and true. Otherwise false, for a new tree.
    private bool UpdateMeetingTree(IReadOnlyList<SessionRow> rows, string query)
    {
        if (query != treeQuery || archiveScope != treeScope) return false;
        var byGroup = rows.GroupBy(r => model.Store.GroupOf(r.Id) ?? "").ToDictionary(g => g.Key, g => g.ToList());
        var groups = new List<SessionGroup> { new("", L.T("未分组")) };
        groups.AddRange(model.Store.Groups);
        if (groups.Count != treeGroups.Count) return false;
        for (var i = 0; i < groups.Count; i++)
        {
            var node = treeGroups[i];
            var children = byGroup.GetValueOrDefault(groups[i].Id) ?? [];
            if (node.Id != groups[i].Id || node.Title != groups[i].Name || node.Children.Count != children.Count ||
                node.ExportFolder != model.Store.GroupExportFolder(node.Id)) return false;
            for (var j = 0; j < children.Count; j++)
                if (node.Children[j].Id != children[j].Id || node.Children[j].Archived != children[j].Archived) return false;
        }
        for (var i = 0; i < groups.Count; i++)
        {
            var children = byGroup.GetValueOrDefault(groups[i].Id) ?? [];
            for (var j = 0; j < children.Count; j++)
            {
                treeGroups[i].Children[j].Title = children[j].Title;
                treeGroups[i].Children[j].Meta = children[j].Meta;
            }
        }
        SyncRowCheckState(treeGroups.SelectMany(g => g.Children));
        return true;
    }

    private bool MatchesArchiveScope(string id)
    {
        var archived = model.Store.IsArchived(id);
        return archiveScope == 1 || (archiveScope == 2 ? archived : !archived);
    }

    private bool InLibraryScope(Session session) => MatchesArchiveScope(session.Id);

    private string LibraryMeta(string id, bool includeArchive = true)
    {
        var groupId = model.Store.GroupOf(id);
        var group = model.Store.Groups.FirstOrDefault(g => g.Id == groupId);
        return (group == null ? "" : " · " + group.Name) + (includeArchive && model.Store.IsArchived(id) ? " · " + L.T("已归档") : "");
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
        archiveScope = int.Parse(value, System.Globalization.CultureInfo.InvariantCulture);
        searchTimer.Stop();
        RefreshList();
    }

    private void RefreshSelectedDetails()
    {
        if (selected == null) return;
        var session = model.Store.Get(selected);
        var query = SearchBox.Text.Trim();
        if (session != null && InLibraryScope(session) && (SessionSearch.Matches(session, query)
            || DisplayTitle(session).Contains(query, StringComparison.OrdinalIgnoreCase)))
            ShowDetail(session.Id, keepTab: true);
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
            UiText.Set(LibraryError, "Text", () => e is IOException or UnauthorizedAccessException
                ? L.T("保存失败，请检查数据目录的写入权限后重试。") : L.T("会议或分组已变更，请重新选择。"));
            LibraryError.Visibility = Visibility.Visible;
        }
    }

    private void NewGroup_Click(object sender, RoutedEventArgs e) => OpenNewGroup(null);

    private void OpenNewGroup(string? meetingId)
    {
        var dialog = new GroupNameWindow(model.Store, meetingId) { Owner = this };
        if (dialog.ShowDialog() != true || dialog.Created == null) return;
        if (meetingId == null) expandedGroups[dialog.Created.Id] = true;
        RefreshList();
    }

    private void TreeMenu_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { TemplatedParent: TreeViewItem item }) return;
        OpenTreeMenu(item, (FrameworkElement)sender);
        e.Handled = true;
    }

    private void TreeMenu_Opening(object sender, ContextMenuEventArgs e)
    {
        if (sender is not TreeViewItem item) return;
        e.Handled = true;
        OpenTreeMenu(item, item);
    }

    private void OpenTreeMenu(TreeViewItem item, FrameworkElement target)
    {
        if (item.ContextMenu is not { } menu) return;
        menu.Items.Clear();
        if (item.DataContext is SessionRow row)
        {
            if (model.Store.Get(row.Id) is not { } session) return;
            row.IsSelected = true;
            ShowDetail(row.Id, keepTab: false);
            PopulateMeetingMenu(menu, session);
        }
        else if (item.DataContext is SessionGroupNode group) PopulateGroupMenu(menu, group);
        else return;
        menu.PlacementTarget = target;
        menu.IsOpen = true;
    }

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
        if (group != null) AddGroupExportActions(menu, group);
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
        if (!isLive)
        {
            if (mergeMode && mergeCheckedIds.Count >= 2 && mergeCheckedIds.Contains(id))
            {
                var count = mergeCheckedIds.Count;
                var mergeNow = UiText.Bind(new MenuItem { FontWeight = FontWeights.SemiBold, Foreground = Theme.Primary },
                    ("Header", () => L.F("合并已选的 {0} 场会议…", count)));
                mergeNow.Click += (_, _) => { menu.IsOpen = false; ExecuteMergeChecked(); };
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
                var resumeItem = UiText.Bind(new MenuItem(), ("Header", () => L.T("继续此会议")));
                resumeItem.Click += (_, _) => { menu.IsOpen = false; _ = ResumeSessionAsync(id); };
                menu.Items.Add(resumeItem);
            }
            menu.Items.Add(new Separator());
        }
        var currentGroup = model.Store.GroupOf(id);
        var move = UiText.Bind(new MenuItem(), ("Header", () => L.T("移动到分组")));
        void AddGroup(string? groupId, string label)
        {
            var item = new MenuItem { Header = new TextBlock { Text = label, MaxWidth = 230, TextTrimming = TextTrimming.CharacterEllipsis },
                ToolTip = label, IsCheckable = true,
                IsChecked = currentGroup == groupId, MaxWidth = 300 };
            item.Click += (_, _) => LibraryAction(() => model.Store.MoveToGroup(id, groupId));
            move.Items.Add(item);
        }
        var create = UiText.Bind(new MenuItem(), ("Header", () => "＋ " + L.T("新建分组")));
        create.Click += (_, _) => { menu.IsOpen = false; OpenNewGroup(id); };
        move.Items.Add(create);
        move.Items.Add(new Separator());
        AddGroup(null, L.T("未分组"));
        foreach (var group in model.Store.Groups) AddGroup(group.Id, group.Name);
        menu.Items.Add(move);
        menu.Items.Add(new Separator());
        var archived = model.Store.IsArchived(id);
        var archive = UiText.Bind(new MenuItem { IsEnabled = id != model.Store.LiveId },
            ("Header", () => archived ? L.T("恢复") : L.T("归档")));
        archive.Click += (_, _) => LibraryAction(() => model.Store.SetArchived(id, !archived));
        menu.Items.Add(archive);
        menu.Items.Add(new Separator());
        var delete = UiText.Bind(new MenuItem { IsEnabled = id != model.Store.LiveId,
            Foreground = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(0xD5, 0x48, 0x4D)) },
            ("Header", () => L.T("删除")));
        delete.Click += (_, _) => { menu.IsOpen = false; DeleteSession(id); };
        menu.Items.Add(delete);
    }

}
