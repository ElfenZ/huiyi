using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using HuiYi.Localization;

namespace HuiYi.App;

/// The glossary: names, products and terms the user wants heard, written and translated their way.
/// Left the list (searchable), right one term with a box to try the corrections on.
public partial class GlossaryWindow : Window
{
    private readonly AppModel model;
    private CandidateTermLink? reviewTarget;
    private readonly IReadOnlyList<CandidateSource> reviewSources;
    private TermReviewItem? reviewItem;
    private bool associationPending;
    private GlossaryTerm current = new();
    private bool loading;
    private string? project, editProject;
    private bool exists;
    private IReadOnlyList<GlossaryTerm> ScopeTerms => model.Glossary.TermsIn(project);
    private bool dirty, editing, writeFailed, keepDraft;
    private (string, string, string, string, bool?, bool?, string?) savedFields;
    private TextBox? composing;
    private int editVersion, scopeVersion, compositionVersion;
    private bool scopeCommitQueued;
    private MoveRequest? moveRequest;
    private Glossary.PendingMove? pendingMove;
    private string? pendingTargetId;
    private sealed record MoveRequest(string? Destination, GlossaryTerm Draft, GlossaryTerm? ConfirmedTarget);

    public GlossaryWindow(AppModel model, string? addText = null, string? initialProject = null, string? termId = null, IReadOnlyList<CandidateSource>? sources = null, TermReviewItem? reviewItem = null)
    {
        this.model = model;
        this.reviewItem = reviewItem;
        reviewSources = sources ?? [];
        if ((sources != null || reviewItem != null) && termId != null) reviewTarget = new(initialProject, termId);
        InitializeComponent();
        foreach (var field in new[] { TextBox, MisheardBox, TranslationBox, NoteBox })
        {
            field.AddHandler(Keyboard.LostKeyboardFocusEvent, new KeyboardFocusChangedEventHandler(Field_Left), handledEventsToo: true);
            TextCompositionManager.AddPreviewTextInputStartHandler(field, CompositionStarted);
            TextCompositionManager.AddPreviewTextInputUpdateHandler(field, CompositionStarted);
            TextCompositionManager.AddPreviewTextInputHandler(field, CompositionEnded);
        }
        ReadingScale.ApplyTo(this, ZoomViewport, ZoomContent, minWidth: 764, minHeight: 480);
        project = initialProject != null && model.Store.HasGroup(initialProject) ? initialProject : null;
        RefreshScopes();
        model.Glossary.Changed += OnGlossaryChanged;
        model.Store.Changed += OnOrganizationChanged;
        Closing += (_, args) => args.Cancel = !ConfirmLeave();
        L.Changed += Refresh;
        Closed += (_, _) =>
        {
            model.Glossary.Changed -= OnGlossaryChanged;
            model.Store.Changed -= OnOrganizationChanged;
            L.Changed -= Refresh;
        };
        var first = ScopeTerms.FirstOrDefault(t => t.Id == termId) ?? (reviewTarget == null ? ScopeTerms.FirstOrDefault() : null);
        if (addText != null) { Show(new GlossaryTerm { Text = addText }, isDraft: true); dirty = true; }
        else Show(first);
        if (reviewTarget != null)
        {
            ScopeBox.IsEnabled = TermScopeBox.IsEnabled = ListHost.IsEnabled = NewBtn.IsEnabled = CandidatesBtn.IsEnabled = false;
            if (!exists) SavedText.Text = GlossaryScopeUi.Error(GlossaryWriteResult.Conflict);
        }
    }

    private void OnGlossaryChanged() => Dispatcher.BeginInvoke(() => { RenderList(); RenderTry(); });

    private void OnOrganizationChanged() => Dispatcher.BeginInvoke(() =>
    {
        RefreshScopes();
        RenderList();
    });

    private void RefreshScopes()
    {
        var was = loading;
        loading = true;
        GlossaryScopeUi.Fill(ScopeBox, model.Store, project);
        GlossaryScopeUi.Fill(TermScopeBox, model.Store, editProject);
        loading = was;
    }

    private void Refresh()
    {
        RefreshScopes();
        RenderList();
        RenderTitle();
        RenderTry();
    }

    private bool IsNew => !exists;

    private void Show(GlossaryTerm? term, bool isDraft = false)
    {
        editVersion++;
        scopeVersion++;
        scopeCommitQueued = false;
        composing = null;
        pendingMove = null;
        pendingTargetId = null;
        moveRequest = null;
        writeFailed = keepDraft = false;
        current = term?.Clone() ?? new();
        editing = term != null;
        editProject = project;
        RefreshScopes();
        exists = editing && !isDraft;
        loading = true;
        TextBox.Text = current.Text;
        MisheardBox.Text = string.Join("，", current.Misheard);
        TranslationBox.Text = GlossaryTerm.FormatTranslations(current.Translations);
        NoteBox.Text = current.Note;
        EnabledBox.IsChecked = current.Enabled;
        ExactBox.IsChecked = current.ExactOnly;
        loading = false;
        savedFields = Fields();
        dirty = false;
        SavedText.Text = "";
        RenderTitle();
        RenderList();
        RenderTry();
        if (isDraft)
        {
            var version = editVersion;
            Dispatcher.BeginInvoke(() => { if (version == editVersion && IsVisible) TextBox.Focus(); });
        }
    }

    private void RenderTitle()
    {
        TitleText.Text = !editing ? L.T("词库") : current.Text.Length > 0 ? current.Text : L.T("新词条");
        var canCancelMove = moveRequest != null && pendingMove == null;
        EditorPanel.IsEnabled = editing && moveRequest == null;
        CancelEditBtn.Content = L.T(canCancelMove ? "取消移动" : "取消");
        CancelEditBtn.Visibility = canCancelMove || reviewTarget != null ? Visibility.Visible : Visibility.Collapsed;
        DeleteBtn.Visibility = IsNew || reviewTarget != null ? Visibility.Collapsed : Visibility.Visible;
        PromoteBtn.Visibility = project != null && exists && moveRequest == null ? Visibility.Visible : Visibility.Collapsed;
        DeleteBtn.IsEnabled = moveRequest == null;
        SaveBtn.Content = L.T(writeFailed && exists ? "重试" : "保存");
        SaveBtn.Visibility = editing && (IsNew || reviewTarget != null || writeFailed || (keepDraft && dirty)) ? Visibility.Visible : Visibility.Collapsed;
        ExchangeButtons.Visibility = project == null && reviewTarget == null ? Visibility.Visible : Visibility.Collapsed;
        ProjectHint.Visibility = project != null ? Visibility.Visible : Visibility.Collapsed;
        SaveBtn.IsEnabled = moveRequest != null || (reviewTarget == null || exists) && TextBox.Text.Trim().Length > 0;
    }

    private List<GlossaryTerm> VisibleTerms()
    {
        var q = SearchBox.Text.Trim();
        return ScopeTerms.Where(t => q.Length == 0 || t.Text.Contains(q, StringComparison.OrdinalIgnoreCase)
                                   || t.Misheard.Any(m => m.Contains(q, StringComparison.OrdinalIgnoreCase))
                                   || t.Note.Contains(q, StringComparison.OrdinalIgnoreCase))
            .OrderBy(t => project == null ? t.Group : "", StringComparer.CurrentCulture)
            .ThenBy(t => t.Text, StringComparer.CurrentCulture).ToList();
    }

    private void RenderList()
    {
        if (ListHost == null) return;
        var shown = VisibleTerms();
        ListHost.Children.Clear();
        if (shown.Count == 0)
            ListHost.Children.Add(new TextBlock
            {
                Text = SearchBox.Text.Trim().Length > 0 ? L.T("没有匹配的词条。")
                    : L.T("还没有词条。把常被认错的人名、产品名、术语加进来，以后的会议都会自动纠正。"),
                TextWrapping = TextWrapping.Wrap, FontSize = DesktopType.Detail, Foreground = Theme.Grey2, Margin = new Thickness(6, 12, 8, 0),
            });
        if (project != null)
        {
            foreach (var t in shown) ListHost.Children.Add(Row(t));
            return;
        }
        var groups = shown.GroupBy(t => t.Group).OrderBy(g => g.Key.Length == 0 ? 0 : 1).ThenBy(g => g.Key, StringComparer.CurrentCulture).ToList();
        foreach (var group in groups)
        {
            // Only 通用 terms: no headers needed.
            if (groups.Count > 1 || group.Key.Length > 0) ListHost.Children.Add(Header(group.Key));
            foreach (var t in group) ListHost.Children.Add(Row(t));
        }
    }

    /// A group's header: its name and where it counts; a click on a named group sets that.
    private UIElement Header(string group)
    {
        var where = group.Length == 0 ? L.T("所有会议") : ScopeText(group);
        var panel = new DockPanel { Margin = new Thickness(6, 12, 6, 4) };
        if (group.Length > 0)
        {
            var set = new TextBlock { Text = L.T("设置"), FontSize = DesktopType.Label, Foreground = Theme.Primary, Cursor = Cursors.Hand, VerticalAlignment = VerticalAlignment.Center };
            set.MouseLeftButtonUp += (_, _) => EditScope(group);
            DockPanel.SetDock(set, Dock.Right);
            panel.Children.Add(set);
        }
        panel.Children.Add(new TextBlock
        {
            Text = (group.Length == 0 ? L.T("通用") : group) + " · " + where, FontSize = DesktopType.Caption, FontWeight = FontWeights.SemiBold,
            Foreground = Theme.Grey2, TextTrimming = TextTrimming.CharacterEllipsis, ToolTip = where,
        });
        return panel;
    }

    private string ScopeText(string group)
    {
        var ids = model.Glossary.TemplatesOf(group);
        if (ids.Count == 0) return L.T("所有会议");
        var names = ids.Select(id => model.Templates.FirstOrDefault(t => t.Id == id) is { } t ? (t.BuiltIn ? L.T(t.Name) : t.Name) : null)
            .Where(n => n != null).ToList();
        return names.Count == 0 ? L.T("限定的纪要模板已不存在") : L.F("只在：{0}", string.Join("、", names));
    }

    private void EditScope(string group)
    {
        if (GroupScopeWindow.Ask(this, group, model.Templates, model.Glossary.TemplatesOf(group)) is { } chosen &&
            !model.Glossary.SetTemplates(group, chosen))
            SavedText.Text = GlossaryScopeUi.Error(GlossaryWriteResult.Failed);
    }

    private UIElement Row(GlossaryTerm t)
    {
        var selected = t.Id == current.Id;
        var body = new StackPanel();
        body.Children.Add(new TextBlock
        {
            Text = t.Text, FontSize = DesktopType.Label, FontWeight = selected ? FontWeights.SemiBold : FontWeights.Normal,
            TextTrimming = TextTrimming.CharacterEllipsis, Foreground = t.Enabled ? Theme.Ink : Theme.Grey2,
        });
        var detail = new List<string>();
        if (!t.Enabled) detail.Add(L.T("已停用"));
        if (t.Misheard.Count > 0) detail.Add(L.F("常被听成 {0}", string.Join("、", t.Misheard)));
        if (t.TranslationFor("en") is { } en) detail.Add(en);
        if (detail.Count > 0)
            body.Children.Add(new TextBlock
            {
                Text = string.Join(" · ", detail), FontSize = DesktopType.Detail, Foreground = Theme.Grey2,
                TextTrimming = TextTrimming.CharacterEllipsis, Margin = new Thickness(0, 2, 0, 0),
            });
        var row = new Border
        {
            Background = selected ? Theme.PrimarySoft : Brushes.Transparent, CornerRadius = new CornerRadius(5),
            Padding = new Thickness(10, 7, 10, 7), Margin = new Thickness(0, 1, 6, 1), Cursor = Cursors.Hand, Child = body,
        };
        row.MouseEnter += (_, _) => { if (t.Id != current.Id) row.Background = DesktopTheme.Brush("Hover"); };
        row.MouseLeave += (_, _) => { if (t.Id != current.Id) row.Background = Brushes.Transparent; };
        row.MouseLeftButtonUp += (_, _) =>
        {
            if ((editing && t.Id == current.Id && !writeFailed) || !ConfirmLeave()) return;
            Show(model.Glossary.Original(project, t.Id));
        };
        return row;
    }

    private bool ConfirmLeave()
    {
        if (composing != null) return false;
        if (pendingMove != null)
        {
            if (!Dialog.Confirm(this, L.T("保留两处词条并离开？"), SavedText.Text, L.T("离开"))) return false;
            Show(model.Glossary.Original(project, current.Id));
            return true;
        }
        if (reviewTarget != null || (!dirty && moveRequest == null)) return true;
        if (IsNew)
        {
            var choice = PromptNewTerm();
            if (choice != false) return choice == true && Save();
            Show(null);
            return true;
        }
        if (!writeFailed && !keepDraft && Save()) return true;
        if (!Dialog.Confirm(this, L.T("放弃未保存的修改？"), SavedText.Text, L.T("放弃修改"))) return false;
        Show(model.Glossary.Original(project, current.Id));
        return true;
    }

    private bool? PromptNewTerm()
    {
        var prompt = new Window
        {
            Title = L.T("保存新词条？"), SizeToContent = SizeToContent.WidthAndHeight,
            WindowStartupLocation = IsVisible ? WindowStartupLocation.CenterOwner : WindowStartupLocation.CenterScreen,
            Owner = IsVisible ? this : null, ResizeMode = ResizeMode.NoResize, ShowInTaskbar = false,
            Background = Theme.Surface, Foreground = Theme.Ink, FontFamily = FontFamily,
        };
        bool? choice = null;
        var actions = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
        void Add(string label, bool? value, string style)
        {
            var button = new Button { Content = L.T(label), Style = (Style)FindResource(style), Margin = new Thickness(8, 0, 0, 0), IsCancel = value == null };
            button.Click += (_, _) => { choice = value; prompt.Close(); };
            actions.Children.Add(button);
            if (value == null) prompt.Loaded += (_, _) => button.Focus();
        }
        Add("取消", null, "Btn");
        Add("放弃修改", false, "Btn");
        Add("保存", true, "PrimaryBtn");
        prompt.Content = new StackPanel { Margin = new Thickness(20), Children = { actions } };
        prompt.ShowDialog();
        return choice;
    }

    private (string, string, string, string, bool?, bool?, string?) Fields() =>
        (TextBox.Text, MisheardBox.Text, TranslationBox.Text, NoteBox.Text, EnabledBox.IsChecked, ExactBox.IsChecked, editProject);

    private GlossaryTerm FromFields() => new()
    {
        Id = current.Id,
        Text = TextBox.Text.Trim(),
        Misheard = GlossaryTerm.ParseList(MisheardBox.Text),
        Translations = GlossaryTerm.ParseTranslations(TranslationBox.Text),
        Note = NoteBox.Text.Trim(),
        Enabled = EnabledBox.IsChecked == true,
        ExactOnly = ExactBox.IsChecked == true,
        Group = current.Group,
    };

    private void Scope_Selected(object sender, SelectionChangedEventArgs e)
    {
        if (loading || ScopeBox.SelectedItem == null) return;
        var next = GlossaryScopeUi.Project(ScopeBox);
        if (next == project) return;
        if (!ConfirmLeave()) { RefreshScopes(); return; }
        project = next;
        Show(VisibleTerms().FirstOrDefault());
        ListScroll.ScrollToTop();
    }

    private void TermScope_Selected(object sender, SelectionChangedEventArgs e)
    {
        if (!TermScopeBox.IsDropDownOpen) QueueTermScope();
    }

    private void TermScope_Closed(object? sender, EventArgs e) => QueueTermScope();

    private void TermScope_KeyDown(object sender, KeyEventArgs e)
    {
        // Arrows browse the popup. Enter or a mouse selection commits, Escape restores.
        if (!TermScopeBox.IsDropDownOpen && (e.Key is Key.Up or Key.Down or Key.Left or Key.Right or Key.Home or Key.End))
        {
            TermScopeBox.IsDropDownOpen = true;
            e.Handled = true;
        }
        else if (TermScopeBox.IsDropDownOpen && e.Key == Key.Escape)
        {
            RestoreTermScope(editProject);
            TermScopeBox.IsDropDownOpen = false;
            e.Handled = true;
        }
    }

    private void QueueTermScope()
    {
        if (loading || !editing || reviewTarget != null || moveRequest != null || scopeCommitQueued || TermScopeBox.SelectedItem == null) return;
        var version = scopeVersion;
        scopeCommitQueued = true;
        // Let the popup release capture and restore focus before opening a modal.
        Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Input, () =>
        {
            if (version != scopeVersion) return;
            scopeCommitQueued = false;
            if (TermScopeBox.IsDropDownOpen || TermScopeBox.SelectedItem == null) return;
            var next = GlossaryScopeUi.Project(TermScopeBox);
            if (next == editProject) return;
            if (composing != null) { RestoreTermScope(editProject); return; }
            if (IsNew)
            {
                editProject = next;
                DraftChanged();
            }
            else RequestMove(next);
        });
    }

    private void RestoreTermScope(string? scope)
    {
        scopeVersion++;
        scopeCommitQueued = false;
        editProject = scope;
        var was = loading;
        loading = true;
        TermScopeBox.SelectedValue = scope ?? "";
        loading = was;
        RenderTry();
    }

    private void CompositionStarted(object sender, TextCompositionEventArgs e)
    {
        compositionVersion++;
        composing = (TextBox)sender;
    }

    private void CompositionEnded(object sender, TextCompositionEventArgs e)
    {
        if (sender is not TextBox field || composing != field) return;
        var version = editVersion;
        var composition = compositionVersion;
        // The final TextChanged follows PreviewTextInput; never save the pre-edit value.
        Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Input, () =>
        {
            if (version != editVersion || composition != compositionVersion || composing != field) return;
            composing = null;
            if (!field.IsKeyboardFocusWithin) AutoSave();
        });
    }

    private void Field_Left(object sender, KeyboardFocusChangedEventArgs e) => AutoSave();

    private void Field_Changed(object sender, RoutedEventArgs e)
    {
        if (loading || !editing || moveRequest != null) return;
        DraftChanged();
        if (sender is CheckBox) AutoSave();
    }

    private void DraftChanged()
    {
        dirty = Fields() != savedFields;
        writeFailed = false;
        SavedText.Text = "";
        RenderTitle();
        RenderTry();
    }

    private void AutoSave()
    {
        if (!loading && !IsNew && reviewTarget == null && composing == null && dirty && !writeFailed && !keepDraft && moveRequest == null) Save();
    }

    private void WriteError(string error)
    {
        writeFailed = true;
        SavedText.Text = error;
        RenderTitle();
    }

    private bool Save()
    {
        if (!editing || composing != null) return false;
        if (moveRequest != null) return ApplyMove();
        if (reviewTarget != null && (!exists || current.Id != reviewTarget.TermId || project != reviewTarget.Project)) return false;
        if (!ReviewUnchanged()) return false;
        if (associationPending && !dirty) return FinishAssociation();
        var term = FromFields();
        var result = model.Glossary.SaveIn(editProject, term, IsNew ? null : current);
        if (result != GlossaryWriteResult.Saved)
        {
            WriteError(GlossaryScopeUi.Error(result));
            return false;
        }
        var destination = editProject;
        if (destination != project)
        {
            Show(VisibleTerms().FirstOrDefault());
            SavedText.Text = L.F("「{0}」已保存到{1}", term.Text, GlossaryScopeUi.ScopeName(model.Store, destination));
            return true;
        }
        current = model.Glossary.Original(project, term.Id)!;
        exists = true;
        savedFields = Fields();
        dirty = writeFailed = keepDraft = false;
        FinishAssociation();
        RenderTitle();
        RenderList();
        return true;
    }

    private bool ReviewUnchanged()
    {
        if (reviewItem is not { } item || GlossaryReviewSave.ChangedSinceShown(model.Glossary, model.GlossaryReview, item,
            source => GlossaryCandidatesWindow.LoadSource(model, item, source), retryLink: associationPending || !dirty) == null) return true;
        WriteError(L.T("会议或词库有变化，请确认更新后的候选。"));
        return false;
    }

    private bool FinishAssociation()
    {
        var link = new CandidateTermLink(project, current.Id);
        var linked = reviewItem != null ? model.GlossaryReview.Record(reviewItem, link)
            : reviewSources.Count == 0 || model.GlossaryReview.Record(reviewSources, link);
        associationPending = !linked;
        var scope = GlossaryScopeUi.ScopeName(model.Store, project);
        SavedText.Text = linked ? L.F("已保存到{0}", scope) : L.F("已写入{0}，候选状态未保存；可重试。", scope);
        return linked;
    }

    private void CancelEdit_Click(object sender, RoutedEventArgs e)
    {
        if (moveRequest == null || pendingMove != null) { Close(); return; }
        moveRequest = null;
        RestoreTermScope(project);
        DraftChanged();
        keepDraft = dirty;
        if (keepDraft) SavedText.Text = L.T("已取消移动，修改未保存。");
        RenderTitle();
    }

    private void Save_Click(object sender, RoutedEventArgs e) => Save();

    private void Promote_Click(object sender, RoutedEventArgs e)
    {
        if (project != null && exists && moveRequest == null && composing == null) RequestMove(null);
    }

    private void RequestMove(string? destination)
    {
        var draft = FromFields();
        if (!ReviewUnchanged()) return;
        if (draft.Text.Length == 0)
        {
            RestoreTermScope(editProject);
            WriteError(GlossaryScopeUi.Error(GlossaryWriteResult.Empty));
            return;
        }
        var existing = model.Glossary.TermsIn(destination).FirstOrDefault(t => Glossary.SameText(t.Text, draft.Text));
        string effect;
        if (destination == null)
        {
            var eligibility = model.Glossary.PromotionEligibility(draft, existing);
            if (eligibility != GlossaryWriteResult.Saved)
            {
                RestoreTermScope(editProject);
                SavedText.Text = GlossaryScopeUi.Error(eligibility);
                return;
            }
            effect = L.T("提升后适用于所有会议；启用全局词库同步时，此词条也会同步。其他项目的同名词仍优先。");
        }
        else
        {
            effect = L.F("目标：{0}", GlossaryScopeUi.ScopeName(model.Store, destination));
            if (project == null) effect += "\n" + L.T("移动后只在目标项目生效，不再随全局词库同步，也不再限定纪要模板。");
        }
        bool confirmed;
        // The modal can change keyboard focus; the confirmed draft belongs to this move.
        loading = true;
        try
        {
            if (existing != null)
            {
                var message = L.F("目标词条：\n{0}\n\n要移动的词条：\n{1}\n\n合并误听写法，冲突时保留目标词条的译法和说明。",
                    GlossaryScopeUi.Describe(existing), GlossaryScopeUi.Describe(draft));
                confirmed = Dialog.Confirm(this, L.T("目标词库已有同名词条"), message + "\n\n" + effect, L.T("确认合并"));
            }
            else if (destination == null)
                confirmed = Dialog.Confirm(this, L.T("提升为全局词条？"), effect, L.T("确认提升"));
            else
                confirmed = Dialog.Confirm(this, L.T("移到项目词库？"), effect, L.T("移动"));
        }
        finally { loading = false; }
        if (!confirmed) { RestoreTermScope(editProject); return; }
        RestoreTermScope(destination);
        moveRequest = new(destination, draft, existing);
        ApplyMove();
    }

    private bool ApplyMove()
    {
        var move = moveRequest!;
        var visible = VisibleTerms();
        var index = visible.FindIndex(t => t.Id == current.Id);
        var offset = ListScroll.VerticalOffset;
        GlossaryWriteResult result;
        if (pendingMove == null)
        {
            (result, pendingTargetId) = model.Glossary.MoveTerm(current.Id, project, move.Destination,
                out pendingMove, current, move.Draft, move.ConfirmedTarget);
        }
        else result = model.Glossary.FinishMove(pendingMove);
        if (result != GlossaryWriteResult.Saved)
        {
            var error = GlossaryScopeUi.Error(result == GlossaryWriteResult.ConfirmationRequired ? GlossaryWriteResult.Conflict : result);
            if (pendingMove != null)
            {
                var scope = GlossaryScopeUi.ScopeName(model.Store, move.Destination);
                error = result == GlossaryWriteResult.SourceRemovalFailed
                    ? L.F("已写入{0}，原词条未能移除。请重试。", scope)
                    : L.F("无法核对已写入{0}的词条或原词条，未移除原词条。", scope);
            }
            WriteError(error);
            return false;
        }
        var link = new CandidateTermLink(move.Destination, pendingTargetId!);
        var reviewUpdated = model.GlossaryReview.Retarget(new(project, current.Id), link);
        if (reviewItem != null) reviewUpdated = model.GlossaryReview.Record(reviewItem, link) && reviewUpdated;
        if (reviewTarget != null)
        {
            reviewTarget = link;
            reviewItem = null;
            project = move.Destination;
            Show(model.Glossary.Original(project, link.TermId));
        }
        else
        {
            var remaining = VisibleTerms();
            Show(remaining.Count == 0 ? null : remaining[Math.Clamp(index, 0, remaining.Count - 1)]);
            ListScroll.ScrollToVerticalOffset(offset);
        }
        SavedText.Text = L.F("「{0}」已移至{1}", move.Draft.Text, GlossaryScopeUi.ScopeName(model.Store, move.Destination));
        if (!reviewUpdated) SavedText.Text += "\n" + L.T("词条已移动，但未能更新候选记录。");
        return true;
    }

    private void New_Click(object sender, RoutedEventArgs e)
    {
        if (ConfirmLeave()) Show(new GlossaryTerm(), isDraft: true);
    }

    private void Delete_Click(object sender, RoutedEventArgs e)
    {
        if (IsNew || moveRequest != null || composing != null) return;
        if (!Dialog.Confirm(this, L.F("删除词条「{0}」？", current.Text), L.T("之后的会议不再按它纠正和翻译，已经记下的内容不受影响。"), L.T("删除"), danger: true)) return;
        var result = model.Glossary.DeleteIn(project, current);
        if (result != GlossaryWriteResult.Saved) { SavedText.Text = GlossaryScopeUi.Error(result); return; }
        Show(VisibleTerms().FirstOrDefault());
    }

    private void Search_Changed(object sender, TextChangedEventArgs e) => RenderList();

    private void Candidates_Click(object sender, RoutedEventArgs e)
    {
        if (ConfirmLeave() && project == null) new GlossaryCandidatesWindow(model) { Owner = this }.ShowDialog();
    }

    // ── try it: the glossary as it would be after saving this term ──

    private void Try_Changed(object sender, TextChangedEventArgs e) => RenderTry();

    private void RenderTry()
    {
        if (loading || TryResult == null) return;
        var text = TryBox.Text;
        if (text.Trim().Length == 0)
        {
            TryResult.Text = "";
            TryFixes.Text = L.T("比如输入「我和毕丽静都没想到」，看它会不会被改对。");
            return;
        }
        var template = model.TemplateFor(null).Id;
        var global = model.Glossary.ActiveTerms(template).Where(t => project != null || t.Id != current.Id).ToList();
        var scoped = editProject == null ? new List<GlossaryTerm>()
            : model.Glossary.TermsIn(editProject).Where(t => editProject != project || t.Id != current.Id).ToList();
        var edited = FromFields();
        if (editing && edited.Text.Length > 0 && (editProject != null || model.Glossary.LegacyTermApplies(edited, template)))
            (editProject == null ? global : scoped).Add(edited);
        var (fixedText, fixes) = new TermFixer(Glossary.MergeScopes(global, scoped)).Fix(text);
        TryResult.Text = fixedText;
        TryFixes.Text = fixes.Count == 0 ? L.T("没有需要改的。")
            : string.Join("；", fixes.Select(f => L.F("{0} → {1}", f.From, f.To)));
    }

    // ── import / export ──

    private void Import_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new Microsoft.Win32.OpenFileDialog
        {
            Title = L.T("导入词库"), Filter = L.T("文本文件") + " (*.txt;*.tsv;*.csv)|*.txt;*.tsv;*.csv|" + L.T("所有文件") + " (*.*)|*.*",
        };
        if (dialog.ShowDialog(this) != true) return;
        SavedText.Text = "";
        try
        {
            var text = System.IO.File.ReadAllText(dialog.FileName);
            (int added, int updated) imported;
            try { imported = model.Glossary.Import(text); }
            catch (System.IO.IOException)
            {
                SavedText.Text = GlossaryScopeUi.Error(GlossaryWriteResult.Failed);
                return;
            }
            var (added, updated) = imported;
            if (IsNew && model.Glossary.Terms.FirstOrDefault() is { } first && TextBox.Text.Trim().Length == 0) Show(first);
            SavedText.Text = L.F("导入完成：新增 {0} 个，更新 {1} 个", added, updated);
        }
        catch (Exception ex)
        {
            Dialog.Confirm(this, L.T("导入失败"), ex.Message, L.T("知道了"));
        }
    }

    private void Export_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new Microsoft.Win32.SaveFileDialog
        {
            Title = L.T("导出词库"), FileName = L.T("会译词库") + ".txt", Filter = L.T("文本文件") + " (*.txt)|*.txt",
        };
        if (dialog.ShowDialog(this) != true) return;
        try
        {
            System.IO.File.WriteAllText(dialog.FileName, model.Glossary.Export(), new System.Text.UTF8Encoding(true));
            SavedText.Text = L.F("已导出到 {0}", dialog.FileName);
        }
        catch (Exception ex)
        {
            Dialog.Confirm(this, L.T("导出失败"), ex.Message, L.T("知道了"));
        }
    }
}
