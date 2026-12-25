using System.ComponentModel;
using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
using HuiYi.Localization;
using Microsoft.Win32;

namespace HuiYi.App;

public sealed partial class TodoCenterWindow : Window
{
    public static readonly DependencyProperty IsBatchProperty = DependencyProperty.Register(
        nameof(IsBatch), typeof(bool), typeof(TodoCenterWindow));
    public bool IsBatch => (bool)GetValue(IsBatchProperty);

    private readonly AppModel model;
    private readonly Action<string> onJumpSession;
    private List<TodoEntry> snapshot = [];
    private List<Row> filtered = [];
    private readonly HashSet<TodoIdentity> selection = [];
    private bool suppressFilter;
    private bool busy;
    private bool closed;
    private int refreshQueued;

    public TodoCenterWindow(AppModel model, Action<string> onJumpSession)
    {
        this.model = model;
        this.onJumpSession = onJumpSession;
        InitializeComponent();
        PendingFilter.IsChecked = true;
        foreach (var radio in new[] { PendingFilter, AllFilter, DoneFilter }) radio.Checked += FilterChanged;
        OwnerFilter.SelectionChanged += FilterChanged;
        GroupFilter.SelectionChanged += FilterChanged;
        Query.TextChanged += FilterChanged;
        KeyDown += (_, e) =>
        {
            if (e.Key != Key.Escape || busy) return;
            if (IsBatch) ExitBatch();
            else Close();
            e.Handled = true;
        };
        Closing += (_, e) => e.Cancel = busy;
        model.Store.TodoCenterChanged += OnStoreChanged;
        Closed += (_, _) => { closed = true; model.Store.TodoCenterChanged -= OnStoreChanged; };
        RefreshSnapshot(force: true);
    }

    private void OnStoreChanged()
    {
        if (Interlocked.Exchange(ref refreshQueued, 1) != 0) return;
        Dispatcher.BeginInvoke(DispatcherPriority.DataBind, () =>
        {
            if (Interlocked.Exchange(ref refreshQueued, 0) == 0 || closed || busy) return;
            RefreshSnapshot();
        });
    }

    private void RefreshSnapshot(bool force = false)
    {
        var next = TodoCenter.Collect(model.Store, includeArchived: false, includedOnly: true);
        var owner = OwnerFilter.SelectedValue as string ?? "";
        var group = GroupFilter.SelectedValue as string ?? "";
        var groups = SessionGroupOrder.ByName(model.Store.Groups.Where(g => !g.Archived));
        if (!force && snapshot.SequenceEqual(next) && GroupFilter.Items.Count == groups.Count + 1
            && groups.Select((g, i) => GroupFilter.Items[i + 1] is ComboBoxItem item && Equals(item.Tag, g.Id) && Equals(item.Content, g.Name)).All(x => x)) return;
        snapshot = next;
        suppressFilter = true;
        SetOptions(OwnerFilter, "全部负责人", snapshot.Select(t => t.Owner).OfType<string>()
            .Distinct(StringComparer.CurrentCultureIgnoreCase).Order().Select(o => (o, o)), owner);
        SetOptions(GroupFilter, "全部分组", groups.Select(g => (g.Id, g.Name)), group);
        suppressFilter = false;
        if (!Equals(OwnerFilter.SelectedValue, owner) || !Equals(GroupFilter.SelectedValue, group)) selection.Clear();
        var total = snapshot.Count;
        var pending = snapshot.Count(t => !t.Done);
        UiText.Set(Stats, nameof(TextBlock.Text), () => L.F("共 {0} 项待办 · {1} 项待完成 · {2} 项已完成", total, pending, total - pending));
        ApplyFilters(resetScroll: false);
    }

    private static void SetOptions(ComboBox box, string allKey, IEnumerable<(string Id, string Name)> options, string selected)
    {
        box.Items.Clear();
        box.Items.Add(UiText.Bind(new ComboBoxItem { Tag = "" }, (nameof(ComboBoxItem.Content), () => L.T(allKey))));
        foreach (var (id, name) in options) box.Items.Add(new ComboBoxItem { Tag = id, Content = name });
        box.SelectedValue = selected;
        if (box.SelectedIndex < 0) box.SelectedIndex = 0;
    }

    private void FilterChanged(object sender, RoutedEventArgs e)
    {
        if (suppressFilter) return;
        selection.Clear();
        Feedback.Visibility = Visibility.Collapsed;
        ApplyFilters(resetScroll: true);
    }

    private void ApplyFilters(bool resetScroll)
    {
        var owner = OwnerFilter.SelectedValue as string ?? "";
        var group = GroupFilter.SelectedValue as string ?? "";
        var query = Query.Text.Trim();
        QueryHint.Visibility = Query.Text.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        filtered = snapshot.Where(t => (AllFilter.IsChecked == true || t.Done == (DoneFilter.IsChecked == true))
            && (owner.Length == 0 || string.Equals(t.Owner, owner, StringComparison.CurrentCultureIgnoreCase))
            && (group.Length == 0 || string.Equals(t.GroupId, group, StringComparison.Ordinal))
            && (query.Length == 0 || t.Text.Contains(query, StringComparison.CurrentCultureIgnoreCase)
                || t.SessionTitle.Contains(query, StringComparison.CurrentCultureIgnoreCase)
                || t.Owner?.Contains(query, StringComparison.CurrentCultureIgnoreCase) == true))
            .Select(t => new Row(t, selection.Contains(TodoIdentity.Of(t)) && !t.Done)).ToList();
        if (selection.Count > 0) selection.IntersectWith(filtered.Where(r => r.Selected).Select(r => r.Identity));
        Rows.ItemsSource = filtered;
        if (resetScroll && filtered.Count > 0) Rows.ScrollIntoView(filtered[0]);
        EmptyCard.Visibility = filtered.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        if (filtered.Count == 0)
        {
            var empty = snapshot.Count == 0;
            UiText.Set(EmptyTitle, nameof(TextBlock.Text), () => L.T(empty ? "暂无会议待办事项" : "当前筛选条件下没有待办"));
            UiText.Set(EmptyHint, nameof(TextBlock.Text), () => L.T(empty ? "在会议详情开启待办汇总，已生成的待办就会显示在这里。" : "试试切换上方筛选条件或清空搜索关键词。"));
        }
        UpdateActions();
    }

    private void BeginBatch_Click(object sender, RoutedEventArgs e)
    {
        Feedback.Visibility = Visibility.Collapsed;
        SetValue(IsBatchProperty, true);
        UpdateActions();
        SelectAll.Focus();
    }

    private void ExitBatch()
    {
        selection.Clear();
        foreach (var row in filtered) row.Selected = false;
        SetValue(IsBatchProperty, false);
        UpdateActions();
        if (!BeginBatch.Focus()) Query.Focus();
    }

    private void CancelBatch_Click(object sender, RoutedEventArgs e)
    {
        Feedback.Visibility = Visibility.Collapsed;
        ExitBatch();
    }

    private void SelectAll_Click(object sender, RoutedEventArgs e)
    {
        foreach (var row in filtered.Where(r => !r.Entry.Done))
        {
            selection.Add(row.Identity);
            row.Selected = true;
        }
        UpdateActions();
    }

    private void SelectTodo_Click(object sender, RoutedEventArgs e)
    {
        if (!IsBatch || busy || sender is not CheckBox { DataContext: Row row } check || row.Entry.Done) return;
        row.Selected = check.IsChecked == true;
        if (row.Selected) selection.Add(row.Identity);
        else selection.Remove(row.Identity);
        UpdateActions();
    }

    private void UpdateActions()
    {
        BatchEntry.Visibility = IsBatch ? Visibility.Collapsed : Visibility.Visible;
        BatchBar.Visibility = IsBatch ? Visibility.Visible : Visibility.Collapsed;
        var pending = filtered.Count(r => !r.Entry.Done);
        BeginBatch.IsEnabled = !busy && pending > 0;
        SelectAll.IsEnabled = !busy && pending > selection.Count;
        CompleteBatch.IsEnabled = !busy && selection.Count > 0;
        CancelBatch.IsEnabled = !busy;
        ExportButton.IsEnabled = !busy && filtered.Count > 0;
        Filters.IsEnabled = Rows.IsEnabled = !busy;
        var count = selection.Count;
        UiText.Set(SelectedCount, nameof(TextBlock.Text), () => L.F("已选 {0} 项", count));
    }

    private async void CompleteBatch_Click(object sender, RoutedEventArgs e)
    {
        if (busy || selection.Count == 0) return;
        var requested = selection.ToArray();
        busy = true;
        UpdateActions();
        if (!Dialog.Confirm(this, L.T("批量完成"), L.F("将选中的 {0} 项待办标为完成？", requested.Length), L.T("标为完成")))
        {
            busy = false;
            RefreshSnapshot();
            UpdateActions();
            return;
        }
        ShowFeedback(() => L.T("正在保存待办更改…"));
        var result = await Task.Run(() => model.Store.UpdateIncludedTodos(requested, done: true));
        selection.Clear();
        selection.UnionWith(result.Failed);
        busy = false;
        RefreshSnapshot(force: true);
        if (result.Failed.Count == 0) ExitBatch();
        ShowFeedback(result.Failed.Count == 0
            ? () => L.F("已完成 {0} 项，跳过 {1} 项。", result.Updated, result.Skipped)
            : () => L.F("已完成 {0} 项，跳过 {1} 项，{2} 项未保存。请检查会议文件后重试。", result.Updated, result.Skipped, result.Failed.Count));
    }

    private void ToggleTodo_Click(object sender, RoutedEventArgs e)
    {
        if (busy || IsBatch || sender is not CheckBox { DataContext: Row row } check) return;
        var result = model.Store.UpdateIncludedTodos([row.Identity], done: !row.Entry.Done);
        if (result.Updated != 0) { Feedback.Visibility = Visibility.Collapsed; return; }
        check.SetCurrentValue(System.Windows.Controls.Primitives.ToggleButton.IsCheckedProperty, row.Entry.Done);
        if (result.Failed.Count > 0) ShowFeedback(() => L.T("请检查会议文件是否可写，然后重试。"));
    }

    private void ShowFeedback(Func<string> message)
    {
        UiText.Set(Feedback, nameof(TextBlock.Text), message);
        Feedback.Visibility = Visibility.Visible;
    }

    private void Jump_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { DataContext: Row row }) return;
        onJumpSession(row.Entry.SessionId);
        Owner?.Activate();
    }

    private void ExportAll_Click(object sender, RoutedEventArgs e) =>
        ExportEntries(filtered.Select(r => r.Entry).ToList(), "HuiYi-Todos.ics");

    private void ExportOne_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: Row row })
            ExportEntries([row.Entry], $"HuiYi-Todo-{DateTime.Now:yyyyMMdd}.ics");
    }

    private void ExportEntries(IReadOnlyList<TodoEntry> entries, string defaultName)
    {
        if (entries.Count == 0) return;
        var dlg = new SaveFileDialog
        {
            FileName = defaultName,
            Filter = L.T("日历文件") + " (*.ics)|*.ics",
            DefaultExt = ".ics",
        };
        if (dlg.ShowDialog(this) != true) return;
        try
        {
            File.WriteAllText(dlg.FileName, TodoCenter.ExportIcs(entries, L.T("会译会议待办")), new UTF8Encoding(false));
            model.Say(L.F("已导出 {0} 项待办到日历文件", entries.Count));
            Native.Open(Path.GetDirectoryName(dlg.FileName)!);
        }
        catch (Exception ex)
        {
            Log.Debug($"todo-ics: export failed ({ex.GetType().Name})");
            Dialog.Confirm(this, L.T("导出失败"), L.T("请检查文件是否正被占用，以及保存位置是否可写。"), L.T("确定"));
        }
    }

    private sealed class Row(TodoEntry entry, bool selected) : INotifyPropertyChanged
    {
        public TodoEntry Entry { get; } = entry;
        public TodoIdentity Identity { get; } = TodoIdentity.Of(entry);
        public bool Urgent { get; } = !entry.Done && entry.DueDate?.Date <= DateTime.Today.AddDays(1);
        public event PropertyChangedEventHandler? PropertyChanged;
        public bool Selected
        {
            get => selected;
            set
            {
                if (selected == value) return;
                selected = value;
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Selected)));
            }
        }
    }
}
