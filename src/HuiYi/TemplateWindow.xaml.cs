using HuiYi.Localization;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

namespace HuiYi.App;

/// 模板中心: the notes templates. Built-in ones can be read, set as default or copied; the user's own
/// can be changed in every part (name, focus, options, sections).
public partial class TemplateWindow : Window
{
    private static readonly (string Style, string Name)[] Styles =
        [("dot", "普通列表"), ("check", "已确定（对勾）"), ("todo", "待办（方框）"), ("warn", "风险 / 问题（提醒）")];

    private readonly AppModel model;
    private NoteTemplate current;
    /// The user's template being edited (a working copy until 保存).
    private NoteTemplate? draft;
    private readonly Dictionary<TemplateSection, TextBox> sectionTitles = [];
    private readonly Dictionary<NoteSectionPlacement, Button> addButtons = [];
    private CheckBox? timelineSwitch;

    public TemplateWindow(AppModel model, string? select = null)
    {
        this.model = model;
        InitializeComponent();
        UiText.Set(this, "Title", () => L.F("{0} · 模板中心", L.T("会译")));
        Icon = Icons.Mark(64, false);
        current = NoteTemplates.Find(select ?? model.Settings.DefaultTemplateId, model.MyTemplates);
        PropertyChangedEventManager.AddHandler(L.Instance, LanguageChanged, "Item[]");
        RenderList();
        Show(current);
    }

    private void LanguageChanged(object? sender, PropertyChangedEventArgs e)
    {
        RenderList();
        NameText.Text = current.BuiltIn ? L.T(current.Name) : current.Name;
        RenderDetail();
    }

    // MARK: List

    private void RenderList()
    {
        ListHost.Children.Clear();
        foreach (var group in model.Templates.GroupBy(t => t.Category))
        {
            ListHost.Children.Add(new TextBlock
            {
                Text = group.All(t => t.BuiltIn) || group.Key == "我的模板" ? L.T(group.Key) : group.Key, FontSize = DesktopType.Label, FontWeight = FontWeights.SemiBold, Foreground = Theme.Grey2, Margin = new Thickness(6, 12, 0, 4),
            });
            foreach (var t in group) ListHost.Children.Add(Row(t));
        }
    }

    private UIElement Row(NoteTemplate t)
    {
        var selected = t.Id == current.Id;
        var name = new DockPanel();
        if (t.Id == model.Settings.DefaultTemplateId)
        {
            var badge = new Border
            {
                Background = Theme.PrimarySoft, CornerRadius = new CornerRadius(8), Padding = new Thickness(6, 0, 6, 1),
                Child = UiText.Bind(new TextBlock { Text = L.T("默认"), FontSize = DesktopType.Caption, Foreground = Theme.Primary, FontWeight = FontWeights.SemiBold }, ("Text", () => L.T("默认"))),
            };
            DockPanel.SetDock(badge, Dock.Right);
            name.Children.Add(badge);
        }
        name.Children.Add(new TextBlock { Text = t.BuiltIn ? L.T(t.Name) : t.Name, FontSize = DesktopType.Label, FontWeight = selected ? FontWeights.SemiBold : FontWeights.Normal, TextTrimming = TextTrimming.CharacterEllipsis });
        var body = new StackPanel();
        body.Children.Add(name);
        body.Children.Add(UiText.Bind(new TextBlock
        {
            Text = t.Description.Length > 0 ? (t.BuiltIn ? L.T(t.Description) : t.Description) : L.F("{0} 个部分", t.Sections.Count), FontSize = DesktopType.Detail, Foreground = Theme.Grey2,
            TextTrimming = TextTrimming.CharacterEllipsis, Margin = new Thickness(0, 2, 0, 0),
        }, ("Text", () => t.Description.Length > 0 ? (t.BuiltIn ? L.T(t.Description) : t.Description) : L.F("{0} 个部分", t.Sections.Count))));
        var row = new Button
        {
            Style = (Style)FindResource("GhostBtn"), Background = selected ? Theme.PrimarySoft : Brushes.Transparent,
            Padding = new Thickness(10, 7, 10, 7), Margin = new Thickness(0, 1, 6, 1),
            HorizontalContentAlignment = HorizontalAlignment.Stretch, Content = body, Tag = t.Id,
        };
        AutomationProperties.SetName(row, t.BuiltIn ? L.T(t.Name) : t.Name);
        row.Click += (_, _) =>
        {
            if (t.Id == current.Id) return;
            Show(t);
            ListHost.Children.OfType<Button>().First(b => (string)b.Tag == t.Id).Focus();
        };
        return row;
    }

    // MARK: Detail

    private void Show(NoteTemplate t)
    {
        current = t;
        draft = t.BuiltIn ? null : t.EditableCopy();
        var mine = draft != null;
        NameText.Text = t.BuiltIn ? L.T(t.Name) : t.Name;
        NameText.Visibility = mine ? Visibility.Collapsed : Visibility.Visible;
        NameBox.Text = t.Name;
        NameBox.Visibility = mine ? Visibility.Visible : Visibility.Collapsed;
        UiText.Set(CategoryText, "Text", () => t.BuiltIn ? L.F("内置 · {0}", L.T(t.Category)) : L.T("我的模板"));
        SavedText.Text = "";
        var isDefault = t.Id == model.Settings.DefaultTemplateId;
        UiText.Set(DefaultBtn, "Content", () => isDefault ? L.T("✓ 当前默认") : L.T("设为默认"));
        DefaultBtn.IsEnabled = !isDefault;
        // Only one filled button at a time: 保存 when editing your own, 设为默认 on a built-in one.
        DefaultBtn.Style = (Style)FindResource(mine ? "Btn" : "PrimaryBtn");
        SaveBtn.Visibility = mine ? Visibility.Visible : Visibility.Collapsed;
        DeleteBtn.Visibility = mine ? Visibility.Visible : Visibility.Collapsed;
        UiText.Set(CopyBtn, "Content", () => mine ? L.T("复制一份") : L.T("复制为我的模板"));
        RenderList();
        RenderDetail();
    }

    private void RenderDetail()
    {
        DetailHost.Children.Clear();
        sectionTitles.Clear();
        addButtons.Clear();
        var t = draft ?? current;
        var mine = draft != null;
        if (t.BuiltIn)
        {
            var display = t.Clone();
            display.Name = L.T(t.Name);
            display.Description = L.T(t.Description);
            display.Focus = L.T(t.Focus);
            foreach (var section in display.Sections)
            {
                section.Title = L.T(section.Title);
                section.Instruction = L.T(section.Instruction);
            }
            t = display;
        }

        // About
        var about = Card(L.T("说明"));
        if (mine) about.Children.Add(Label(L.T("适用场景"), 2));
        about.Children.Add(mine ? Field(t.Description, v => t.Description = v, L.T("一句话说明这个模板适合什么会议"))
                                : Body(t.Description));
        about.Children.Add(mine ? Label(L.T("关注重点"), 14, L.T("告诉 AI 这类会议最该抓住什么")) : Small(L.T("关注重点（告诉 AI 这类会议最该抓住什么）"), 12));
        about.Children.Add(mine ? Field(t.Focus, v => t.Focus = v, L.T("例如：每条风险都要写清影响和负责人"), multi: true)
                                : Body(t.Focus.Length > 0 ? t.Focus : "—", Theme.Grey));

        var topic = t.Sections.Where(s => t.PlacementOf(s) == NoteSectionPlacement.Topic).ToList();
        var meeting = t.Sections.Where(s => t.PlacementOf(s) == NoteSectionPlacement.Meeting).ToList();
        var opts = Card(L.T("纪要结构"));
        opts.Children.Add(Toggle(L.T("概要"), L.T("整场会议只写一次"), t.Summary, v => t.Summary = v, mine));
        var timeline = Toggle(L.T("议题时间线"), L.T("每个议题先写一句概述，再列带时间的讨论要点"), t.Topics, v =>
        {
            t.SetTimeline(v);
            RenderDetail();
            timelineSwitch?.Focus();
        }, mine);
        timelineSwitch = timeline.Children.OfType<CheckBox>().Single();
        opts.Children.Add(timeline);
        if (t.Topics)
        {
            var nested = new StackPanel();
            opts.Children.Add(new Border
            {
                BorderBrush = DesktopTheme.Brush("Line"), BorderThickness = new Thickness(2, 0, 0, 0),
                Padding = new Thickness(12, 0, 0, 0), Margin = new Thickness(12, 14, 0, 0), Child = nested,
            });
            nested.Children.Add(Small(L.T("每个议题下"), 0));
            if (topic.Count == 0) nested.Children.Add(Body(L.T("未配置议题栏目。"), Theme.Grey2, DesktopType.Detail));
            AddSectionRows(nested, t, topic, NoteSectionPlacement.Topic, mine);
        }
        else if (topic.Count > 0)
            opts.Children.Add(Body(L.T("时间线关闭后，议题栏目按原顺序在整场栏目之前汇总；重新开启后回到每个议题下。"), Theme.Grey2, DesktopType.Detail, top: 8));

        var tail = Card(L.T("整场会议末尾"));
        if (!t.Topics && topic.Count > 0)
        {
            tail.Children.Add(Small(L.T("随整场会议汇总的议题栏目"), 2));
            AddSectionRows(tail, t, topic, NoteSectionPlacement.Topic, mine);
            tail.Children.Add(Small(L.T("整场栏目"), 12));
        }
        if (meeting.Count == 0) tail.Children.Add(Body(L.T("未配置整场栏目。"), Theme.Grey2, DesktopType.Detail));
        AddSectionRows(tail, t, meeting, NoteSectionPlacement.Meeting, mine);

        var terms = Card();
        terms.Children.Add(Toggle(L.T("人名与术语"), L.T("纠正识别错的人名，解释陌生术语"), t.Terms, v => t.Terms = v, mine));
        if (t.Configurable) return;
        DetailHost.Children.Add(UiText.Bind(new TextBlock
        {
            Text = L.T("纪要里所有时间都写真实时间：议题和要点标会上的钟点（如 14:05），截止日期、里程碑、下次会议换算成具体日期（如 11月6日（周三））。"),
            Style = (Style)FindResource("Helper"), Margin = new Thickness(2, 0, 0, 12),
        }, ("Text", () => L.T("纪要里所有时间都写真实时间：议题和要点标会上的钟点（如 14:05），截止日期、里程碑、下次会议换算成具体日期（如 11月6日（周三））。"))));
    }

    private void AddSectionRows(StackPanel host, NoteTemplate t, List<TemplateSection> group, NoteSectionPlacement placement, bool mine)
    {
        for (var i = 0; i < group.Count; i++) host.Children.Add(SectionRow(t, group, i, placement, mine));
        if (!mine || placement == NoteSectionPlacement.Topic && !t.Topics) return;
        var add = new Button
        {
            Content = L.T(placement == NoteSectionPlacement.Topic ? "＋ 添加议题栏目" : "＋ 添加整场栏目"),
            Style = (Style)FindResource("Btn"), HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(0, 10, 0, 0),
        };
        add.Click += (_, _) =>
        {
            var section = new TemplateSection { Key = "part" + Guid.NewGuid().ToString("N"), Title = L.T("新的部分"), Placement = placement };
            t.Sections.Add(section);
            FocusSection(section, placement, selectTitle: true);
        };
        addButtons[placement] = add;
        host.Children.Add(add);
    }

    private UIElement SectionRow(NoteTemplate t, List<TemplateSection> group, int index, NoteSectionPlacement placement, bool mine)
    {
        var s = group[index];
        var box = new StackPanel();
        if (!mine)
        {
            var head = new WrapPanel();
            var title = Body(s.Title, size: DesktopType.Label);
            title.FontWeight = FontWeights.SemiBold;
            head.Children.Add(title);
            foreach (var tag in Tags(s)) head.Children.Add(TagChip(tag));
            box.Children.Add(head);
            box.Children.Add(Body(s.Instruction, Theme.Grey, DesktopType.Detail, top: 3));
        }
        else
        {
            var head = new DockPanel();
            var del = UiText.Bind(new Button { Content = L.T("删除"), Style = (Style)FindResource("DeleteBtn"), Padding = new Thickness(8, 3, 10, 3), Margin = new Thickness(6, 0, 0, 0) }, ("Content", () => L.T("删除")));
            del.Click += (_, _) =>
            {
                t.Sections.Remove(s);
                FocusSection(group.Count > 1 ? group[index + (index + 1 < group.Count ? 1 : -1)] : null, placement);
            };
            DockPanel.SetDock(del, Dock.Right);
            head.Children.Add(del);
            Move("↓", L.T("下移"), index + 1);
            Move("↑", L.T("上移"), index - 1);
            void Move(string arrow, string label, int to)
            {
                var button = new Button { Content = arrow, Style = (Style)FindResource("GhostBtn"), Foreground = Theme.Grey2,
                    ToolTip = label, IsEnabled = to >= 0 && to < group.Count };
                AutomationProperties.SetName(button, label);
                button.Click += (_, _) =>
                {
                    var fromIndex = t.Sections.IndexOf(s);
                    var toIndex = t.Sections.IndexOf(group[to]);
                    (t.Sections[fromIndex], t.Sections[toIndex]) = (t.Sections[toIndex], t.Sections[fromIndex]);
                    FocusSection(s, placement);
                };
                DockPanel.SetDock(button, Dock.Right);
                head.Children.Add(button);
            }
            var title = Field(s.Title, v => s.Title = v, L.T("这一部分的标题"), strong: true);
            sectionTitles.Add(s, title);
            title.Background = Theme.Surface;
            head.Children.Add(title);
            box.Children.Add(head);
            var what = Field(s.Instruction, v => s.Instruction = v, L.T("AI 在这里写什么（一句话）"), top: 8);
            what.Background = Theme.Surface;
            box.Children.Add(what);
            var opts = new WrapPanel { Margin = new Thickness(0, 6, 0, 0) };
            var style = new ComboBox { MinWidth = 170, Margin = new Thickness(0, 0, 16, 0) };
            AutomationProperties.SetName(style, L.T("栏目类型"));
            foreach (var (key, name) in Styles)
            {
                var item = new ComboBoxItem { Content = L.T(name), Tag = key };
                style.Items.Add(item);
                if (key == s.Style) style.SelectedItem = item;
            }
            style.SelectionChanged += (_, _) => s.Style = (style.SelectedItem as ComboBoxItem)?.Tag as string ?? "dot";
            opts.Children.Add(style);
            opts.Children.Add(Switch(L.T("带负责人"), s.Owner, v => s.Owner = v));
            opts.Children.Add(Switch(L.T("带截止日期"), s.Due, v => s.Due = v));
            box.Children.Add(opts);
            if (t.Topics || placement == NoteSectionPlacement.Topic)
            {
                var destination = placement == NoteSectionPlacement.Topic ? NoteSectionPlacement.Meeting : NoteSectionPlacement.Topic;
                var move = new Button
                {
                    Content = L.T(destination == NoteSectionPlacement.Topic ? "移到每个议题下" : "移到整场会议末尾"),
                    Style = (Style)FindResource("GhostBtn"), HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(0, 6, 0, 0),
                };
                move.Click += (_, _) =>
                {
                    s.Placement = destination;
                    t.Sections.Remove(s);
                    t.Sections.Add(s);
                    FocusSection(s, destination);
                };
                box.Children.Add(move);
            }
        }
        return new Border
        {
            Tag = s.Key, Background = DesktopTheme.Brush("InputBack"), CornerRadius = new CornerRadius(6),
            Padding = new Thickness(14, 10, 12, 12), Margin = new Thickness(0, 8, 0, 0), Child = box,
        };
    }

    private void FocusSection(TemplateSection? section, NoteSectionPlacement placement, bool selectTitle = false)
    {
        RenderDetail();
        if (section == null)
        {
            (addButtons.GetValueOrDefault(placement) ?? addButtons[NoteSectionPlacement.Meeting]).Focus();
            return;
        }
        var title = sectionTitles[section];
        title.BringIntoView();
        title.Focus();
        if (selectTitle) title.SelectAll();
    }

    private static IEnumerable<string> Tags(TemplateSection s)
    {
        if (s.Style == "todo") yield return L.T("待办");
        if (s.Style == "check") yield return L.T("已确定");
        if (s.Style == "warn") yield return L.T("需关注");
        if (s.Owner) yield return L.T("负责人");
        if (s.Due) yield return L.T("截止日期");
    }

    // MARK: Pieces

    private StackPanel Card(string? title = null)
    {
        var inner = new StackPanel();
        if (title != null) inner.Children.Add(new TextBlock { Text = title, Style = (Style)FindResource("Overline"), TextWrapping = TextWrapping.Wrap });
        DetailHost.Children.Add(new Border { Style = (Style)FindResource("Panel"), Child = inner });
        return inner;
    }

    private static TextBlock Body(string text, Brush? brush = null, double size = DesktopType.Body, double top = 0) => new()
    {
        Text = text, FontSize = size, Foreground = brush ?? Theme.Ink, TextWrapping = TextWrapping.Wrap,
        LineHeight = Math.Round(size * 1.6), LineStackingStrategy = LineStackingStrategy.BlockLineHeight, Margin = new Thickness(0, top, 0, 0),
    };

    private static TextBlock Small(string text, double top) => new()
    {
        Text = text, FontSize = DesktopType.Label, Foreground = Theme.Grey2, Margin = new Thickness(0, top, 0, 4),
    };

    private static UIElement TagChip(string text) => new Border
    {
        Background = Theme.PrimarySoft, CornerRadius = new CornerRadius(8), Padding = new Thickness(7, 0, 7, 1), Margin = new Thickness(8, 0, 0, 0),
        VerticalAlignment = VerticalAlignment.Center,
        Child = new TextBlock { Text = text, FontSize = DesktopType.Caption, Foreground = Theme.Primary },
    };

    private static UIElement Label(string text, double top, string? help = null)
    {
        var row = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, top, 0, 6) };
        row.Children.Add(new TextBlock { Text = text, FontSize = DesktopType.Label, FontWeight = FontWeights.SemiBold, Foreground = Theme.Ink });
        if (help != null)
            row.Children.Add(new TextBlock { Text = help, FontSize = DesktopType.Detail, Foreground = Theme.Grey2, Margin = new Thickness(8, 1, 0, 0) });
        return row;
    }

    private TextBox Field(string value, Action<string> set, string hint, bool multi = false, double width = double.NaN, double top = 0, bool strong = false)
    {
        var box = new TextBox
        {
            Style = (Style)FindResource("Field"), Tag = hint,
            Text = value, Width = width, Margin = new Thickness(0, top, 0, 0), HorizontalAlignment = HorizontalAlignment.Stretch,
            TextWrapping = multi ? TextWrapping.Wrap : TextWrapping.NoWrap, AcceptsReturn = multi, MinHeight = multi ? 64 : 0,
            VerticalContentAlignment = multi ? VerticalAlignment.Top : VerticalAlignment.Center,
            FontWeight = strong ? FontWeights.SemiBold : FontWeights.Normal,
        };
        if (!double.IsNaN(width)) box.HorizontalAlignment = HorizontalAlignment.Left;
        AutomationProperties.SetName(box, hint);
        box.TextChanged += (_, _) => set(box.Text);
        return box;
    }

    private CheckBox Switch(string label, bool value, Action<bool> set)
    {
        var c = new CheckBox { Content = label, IsChecked = value, Style = (Style)FindResource("Switch"), Margin = new Thickness(0, 4, 18, 0), FontSize = DesktopType.Label };
        c.Checked += (_, _) => set(true);
        c.Unchecked += (_, _) => set(false);
        return c;
    }

    private DockPanel Toggle(string title, string help, bool value, Action<bool> set, bool editable)
    {
        var row = new DockPanel { Margin = new Thickness(0, 10, 0, 0) };
        var sw = new CheckBox { IsChecked = value, Style = (Style)FindResource("Switch"), IsEnabled = editable, Margin = new Thickness(0) };
        AutomationProperties.SetName(sw, title);
        AutomationProperties.SetHelpText(sw, help);
        sw.Checked += (_, _) => set(true);
        sw.Unchecked += (_, _) => set(false);
        DockPanel.SetDock(sw, Dock.Right);
        row.Children.Add(sw);
        var text = new StackPanel();
        text.Children.Add(new TextBlock { Text = title, FontSize = DesktopType.Label });
        text.Children.Add(new TextBlock { Text = help, FontSize = DesktopType.Detail, Foreground = Theme.Grey2, Margin = new Thickness(0, 2, 0, 0), TextWrapping = TextWrapping.Wrap });
        row.Children.Add(text);
        return row;
    }

    /// Developer snapshot: show the current template as an editable copy (in the snapshot's own data).
    public void CopyForSnapshot() => Copy_Click(this, new RoutedEventArgs());

    // MARK: Actions

    private void Default_Click(object sender, RoutedEventArgs e)
    {
        model.Settings.DefaultTemplateId = current.Id;
        model.SaveSettings();
        UiText.Set(DefaultBtn, "Content", () => L.T("✓ 当前默认"));
        DefaultBtn.IsEnabled = false;
        RenderList();
    }

    private void Copy_Click(object sender, RoutedEventArgs e)
    {
        var source = draft ?? current;
        if (!Validate(source)) return;
        var copy = source.CopyAsMine(source.BuiltIn ? L.T(source.Name) + L.T("（我的）") : NameBox.Text.Trim() + L.T(" 副本"));
        if (source.BuiltIn)
        {
            copy.Description = L.T(source.Description);
            copy.Focus = L.T(source.Focus);
            foreach (var section in copy.Sections)
            {
                section.Title = L.T(section.Title);
                section.Instruction = L.T(section.Instruction);
            }
        }
        if (!Persist([.. model.MyTemplates, copy])) return;
        Show(copy);
        UiText.Set(SavedText, "Text", () => L.T("已复制，可以修改了"));
    }

    private void New_Click(object sender, RoutedEventArgs e)
    {
        var blank = new NoteTemplate
        {
            Id = "my-" + Guid.NewGuid().ToString("N")[..8], Name = L.T("新模板"), Configurable = true,
        };
        if (!Persist([.. model.MyTemplates, blank])) return;
        Show(blank);
        NameBox.Focus();
        NameBox.SelectAll();
    }

    private void Save_Click(object sender, RoutedEventArgs e)
    {
        if (draft == null || !Validate(draft)) return;
        var saved = draft.Clone();
        saved.Name = NameBox.Text.Trim() is { Length: > 0 } n ? n : L.T("未命名模板");
        var next = model.MyTemplates.Select(t => t.Id == saved.Id ? saved : t).ToList();
        if (!Persist(next)) return;
        Show(saved);
        UiText.Set(SavedText, "Text", () => L.T("✓ 已保存，之后整理纪要就按它来"));
    }

    private bool Persist(List<NoteTemplate> next)
    {
        if (model.TrySaveTemplates(next)) return true;
        UiText.Set(SavedText, "Text", () => L.T("保存失败，请检查数据目录的写入权限后重试。"));
        return false;
    }

    private bool Validate(NoteTemplate t)
    {
        if (!t.Configurable) return true;
        var emptyTitle = t.Sections.FirstOrDefault(s => string.IsNullOrWhiteSpace(s.Title));
        if (emptyTitle != null)
        {
            sectionTitles[emptyTitle].BringIntoView();
            sectionTitles[emptyTitle].Focus();
            UiText.Set(SavedText, "Text", () => L.T("请填写栏目标题。"));
            return false;
        }
        if (t.Summary || t.Topics || t.Terms || t.Sections.Count > 0) return true;
        UiText.Set(SavedText, "Text", () => L.T("请至少开启一项或添加一个栏目。"));
        return false;
    }

    private void Delete_Click(object sender, RoutedEventArgs e)
    {
        if (draft == null) return;
        if (!Dialog.Confirm(this, L.F("删除模板「{0}」？", current.Name), L.T("正在用这个模板的会议会改用默认模板，已经写好的纪要不受影响。"), L.T("删除"), danger: true)) return;
        if (!Persist(model.MyTemplates.Where(t => t.Id != current.Id).ToList())) return;
        Show(NoteTemplates.Find(model.Settings.DefaultTemplateId, model.MyTemplates));
    }
}
