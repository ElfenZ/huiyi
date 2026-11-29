using System.Globalization;
using Android.Content;
using Android.Graphics;
using Android.Graphics.Drawables;
using Android.OS;
using Android.Provider;
using Android.Runtime;
using Android.Text;
using Android.Views;
using Android.Views.InputMethods;
using Android.Widget;
using AndroidX.Activity.Result;
using AndroidX.Activity.Result.Contract;
using AndroidX.RecyclerView.Widget;
using Google.Android.Material.Button;
using Google.Android.Material.Card;
using Google.Android.Material.Dialog;
using Google.Android.Material.ProgressIndicator;
using Google.Android.Material.TextField;
using HuiYi.App.Core;
using HuiYi.App.Platform;
using HuiYi.Localization;
using HuiYi.Speech;
using Fragment = AndroidX.Fragment.App.Fragment;
using Orientation = Android.Widget.Orientation;
using Path = System.IO.Path;
using PopupMenu = AndroidX.AppCompat.Widget.PopupMenu;
using Uri = Android.Net.Uri;

namespace HuiYi.App.UI;

/// Meeting library tab: full-text search, archive scope filtering, custom groups,
/// SAF session package import (.zip/.json), and reserved audio/video import entry point.
[Register("io.github.lingyichen.huiyi.UI.RecordsFragment")]
public sealed class RecordsFragment : Fragment
{
    private const string StateScope = "records_scope";
    private const string StateGroup = "records_group";
    private const string StateQuery = "records_query";

    private const int ScopeActive = 0;
    private const int ScopeAll = 1;
    private const int ScopeArchived = 2;

    private const string GroupFilterAll = "";
    private const string GroupFilterUngrouped = "__ungrouped__";
    private const int SearchDebounceMs = 120;
    private const int LiveStoreThrottleMs = 450;
    private const int MaxImportPackageBytes = 32 * 1024 * 1024;

    private static readonly int ColorInk = Color.Rgb(0x1E, 0x22, 0x35);
    private static readonly int ColorMuted = Color.Rgb(0x64, 0x6B, 0x80);
    private static readonly int ColorFaint = Color.Rgb(0x9A, 0xA1, 0xB2);
    private static readonly int ColorLine = Color.Rgb(0xE3, 0xE6, 0xEE);
    private static readonly int ColorGround = Color.Rgb(0xF5, 0xF6, 0xFA);
    private static readonly int ColorTabTrack = Color.Rgb(0xE8, 0xEB, 0xF2);
    private static readonly int ColorPrimary = Color.Rgb(0x4F, 0x5B, 0xD5);
    private static readonly int ColorPrimarySoft = Color.Rgb(0xEC, 0xEE, 0xFC);
    private static readonly int ColorPrimaryStroke = Color.Rgb(0xD5, 0xDA, 0xFA);
    private static readonly int ColorOnAir = Color.Rgb(0x22, 0xB0, 0x7D);
    private static readonly int ColorOnAirSoft = Color.Rgb(0xED, 0xF9, 0xF3);
    private static readonly int ColorWarn = Color.Rgb(0xD9, 0x82, 0x2B);
    private static readonly int ColorDanger = Color.Rgb(0xD5, 0x48, 0x4D);

    private AndroidAppModel Model => HuiYiApplication.CurrentModel;

    /// Reserved hook for Plan 04 Task 2 (`AndroidMediaDecoder` offline audio/video import).
    public Action? OnImportMediaClicked { get; set; }

    private readonly Handler uiHandler = new(Looper.MainLooper!);
    private Java.Lang.Runnable? searchDebounceRunnable;
    private Java.Lang.Runnable? storeRefreshRunnable;
    private long lastListRefreshMs;

    private ActivityResultLauncher? importPackageLauncher;
    private ActivityResultLauncher? importMediaLauncher;
    private AndroidX.AppCompat.App.AlertDialog? activeDialog;
    private AndroidX.AppCompat.App.AlertDialog? mediaImportDialog;
    private TextView? mediaImportFileText;
    private TextView? mediaImportStatusText;
    private TextView? mediaImportPercentText;
    private LinearProgressIndicator? mediaImportProgressBar;
    private Button? mediaImportCancelBtn;
    private PopupMenu? activePopup;

    // Views
    private TextView? headerTitleText;
    private TextView? headerCountText;
    private MaterialButton? importMediaBtn;
    private MaterialButton? importSessionBtn;
    private LinearLayout? searchBox;
    private TextInputEditText? searchInput;
    private ImageButton? searchClearBtn;
    private LinearLayout? scopeTrack;
    private TextView? scopeActiveBtn;
    private TextView? scopeAllBtn;
    private TextView? scopeArchivedBtn;
    private HorizontalScrollView? groupScroll;
    private LinearLayout? groupRow;
    private RecyclerView? recycler;
    private LinearLayoutManager? layoutManager;
    private SessionCardAdapter? adapter;
    private View? emptyView;
    private TextView? emptyTitleText;
    private TextView? emptyHintText;

    private int archiveScope = ScopeActive;
    private string selectedGroupId = GroupFilterAll;
    private string searchQuery = "";
    private string? groupsRenderKey;
    private bool isStarted;
    private bool isImportingPackage;
    private bool suppressSearchChange;
    private List<SessionCardItem> currentItems = [];

    public override void OnCreate(Bundle? savedInstanceState)
    {
        base.OnCreate(savedInstanceState);
        if (savedInstanceState != null)
        {
            archiveScope = Math.Clamp(savedInstanceState.GetInt(StateScope, ScopeActive), ScopeActive, ScopeArchived);
            selectedGroupId = savedInstanceState.GetString(StateGroup, GroupFilterAll) ?? GroupFilterAll;
            searchQuery = (savedInstanceState.GetString(StateQuery, "") ?? "").Trim();
        }

        importPackageLauncher = RegisterForActivityResult(
            new ActivityResultContracts.StartActivityForResult(),
            new OpenDocumentResultCallback(this));
        importMediaLauncher = RegisterForActivityResult(
            new ActivityResultContracts.StartActivityForResult(),
            new OpenMediaResultCallback(this));
    }

    public override View? OnCreateView(LayoutInflater inflater, ViewGroup? container, Bundle? savedInstanceState) =>
        inflater.Inflate(Resource.Layout.fragment_records, container, false);

    public override void OnViewCreated(View view, Bundle? savedInstanceState)
    {
        base.OnViewCreated(view, savedInstanceState);
        BindViews(view);
        StyleControls();
        SetupRecycler();
        WireEvents();

        if (!string.IsNullOrEmpty(searchQuery) && searchInput != null)
        {
            suppressSearchChange = true;
            searchInput.Text = searchQuery;
            suppressSearchChange = false;
        }
        UpdateSearchClearVisibility();
    }

    public override void OnStart()
    {
        base.OnStart();
        isStarted = true;
        SubscribeEvents(true);
        RefreshAll();
        SyncMediaImportDialog();
    }

    public override void OnResume()
    {
        base.OnResume();
        if (isStarted)
        {
            RefreshAll();
            SyncMediaImportDialog();
        }
    }

    public override void OnStop()
    {
        isStarted = false;
        SubscribeEvents(false);
        CancelPendingRunnables();
        base.OnStop();
    }

    public override void OnSaveInstanceState(Bundle outState)
    {
        base.OnSaveInstanceState(outState);
        outState.PutInt(StateScope, archiveScope);
        outState.PutString(StateGroup, selectedGroupId);
        outState.PutString(StateQuery, searchQuery);
    }

    public override void OnDestroyView()
    {
        SubscribeEvents(false);
        CancelPendingRunnables();

        activePopup?.Dismiss();
        activePopup = null;
        activeDialog?.Dismiss();
        activeDialog = null;
        DismissMediaImportDialog();

        headerTitleText = null;
        headerCountText = null;
        importMediaBtn = null;
        importSessionBtn = null;
        searchBox = null;
        searchInput = null;
        searchClearBtn = null;
        scopeTrack = null;
        scopeActiveBtn = null;
        scopeAllBtn = null;
        scopeArchivedBtn = null;
        groupScroll = null;
        groupRow = null;
        recycler = null;
        layoutManager = null;
        adapter = null;
        emptyView = null;
        emptyTitleText = null;
        emptyHintText = null;
        groupsRenderKey = null;

        base.OnDestroyView();
    }

    public void RefreshLocalization()
    {
        if (!IsAlive()) return;
        groupsRenderKey = null;
        RefreshAll();
    }

    private void BindViews(View root)
    {
        headerTitleText = root.FindViewById<TextView>(Resource.Id.recordsHeaderTitle);
        headerCountText = root.FindViewById<TextView>(Resource.Id.recordsHeaderCount);
        importMediaBtn = root.FindViewById<MaterialButton>(Resource.Id.recordsImportMediaBtn);
        importSessionBtn = root.FindViewById<MaterialButton>(Resource.Id.recordsImportSessionBtn);
        searchBox = root.FindViewById<LinearLayout>(Resource.Id.recordsSearchBox);
        searchInput = root.FindViewById<TextInputEditText>(Resource.Id.recordsSearchInput);
        searchClearBtn = root.FindViewById<ImageButton>(Resource.Id.recordsSearchClearBtn);
        scopeTrack = root.FindViewById<LinearLayout>(Resource.Id.recordsScopeTrack);
        scopeActiveBtn = root.FindViewById<TextView>(Resource.Id.recordsScopeActive);
        scopeAllBtn = root.FindViewById<TextView>(Resource.Id.recordsScopeAll);
        scopeArchivedBtn = root.FindViewById<TextView>(Resource.Id.recordsScopeArchived);
        groupScroll = root.FindViewById<HorizontalScrollView>(Resource.Id.recordsGroupScroll);
        groupRow = root.FindViewById<LinearLayout>(Resource.Id.recordsGroupRow);
        recycler = root.FindViewById<RecyclerView>(Resource.Id.recordsRecycler);
        emptyView = root.FindViewById<View>(Resource.Id.recordsEmptyView);
        emptyTitleText = root.FindViewById<TextView>(Resource.Id.recordsEmptyTitle);
        emptyHintText = root.FindViewById<TextView>(Resource.Id.recordsEmptyHint);
    }

    private void StyleControls()
    {
        var dp = Resources.DisplayMetrics!.Density;
        if (searchBox != null)
        {
            var bg = LiveNotesViewBuilder.MakeRounded(ColorGround, 10 * dp);
            bg.SetStroke((int)Math.Max(1, dp), new Color(ColorLine));
            searchBox.Background = bg;
        }
        if (scopeTrack != null)
        {
            scopeTrack.Background = LiveNotesViewBuilder.MakeRounded(ColorTabTrack, 10 * dp);
        }
    }

    private void SetupRecycler()
    {
        if (recycler == null) return;
        layoutManager = new LinearLayoutManager(RequireContext());
        adapter = new SessionCardAdapter(OnSessionCardClicked, OnSessionMoreClicked);
        recycler.SetLayoutManager(layoutManager);
        recycler.SetAdapter(adapter);
        if (recycler.GetItemAnimator() is SimpleItemAnimator animator)
        {
            animator.SupportsChangeAnimations = false;
        }
    }

    private void WireEvents()
    {
        if (importMediaBtn != null) importMediaBtn.Click += (_, _) => OnImportMediaButtonClicked();
        if (importSessionBtn != null) importSessionBtn.Click += (_, _) => LaunchImportPackagePicker();
        if (searchClearBtn != null) searchClearBtn.Click += (_, _) => ClearSearch();

        if (searchInput != null)
        {
            searchInput.TextChanged += (_, _) => OnSearchTextChanged();
            searchInput.EditorAction += (_, args) =>
            {
                if (args.ActionId == ImeAction.Search || args.ActionId == ImeAction.Done)
                {
                    HideKeyboard(searchInput);
                    CancelSearchDebounce();
                    RefreshSessionList();
                    args.Handled = true;
                }
            };
        }

        if (scopeActiveBtn != null) scopeActiveBtn.Click += (_, _) => SelectScope(ScopeActive);
        if (scopeAllBtn != null) scopeAllBtn.Click += (_, _) => SelectScope(ScopeAll);
        if (scopeArchivedBtn != null) scopeArchivedBtn.Click += (_, _) => SelectScope(ScopeArchived);
    }

    private void SubscribeEvents(bool subscribe)
    {
        if (subscribe)
        {
            L.Changed += OnLanguageChanged;
            Model.Store.Changed += OnStoreChanged;
            Model.StateChanged += OnModelStateChanged;
            MediaImportUpdated += OnMediaImportUpdated;
            MediaImportCompleted += OnMediaImportCompleted;
        }
        else
        {
            L.Changed -= OnLanguageChanged;
            Model.Store.Changed -= OnStoreChanged;
            Model.StateChanged -= OnModelStateChanged;
            MediaImportUpdated -= OnMediaImportUpdated;
            MediaImportCompleted -= OnMediaImportCompleted;
        }
    }

    private void OnLanguageChanged() => Model.Ui(() =>
    {
        if (IsAlive()) RefreshLocalization();
    });

    private void OnModelStateChanged() => Model.Ui(() =>
    {
        if (IsAlive()) RefreshAll();
    });

    private void OnStoreChanged() => Model.Ui(() =>
    {
        if (!IsAlive()) return;

        // Live meetings emit frequent store ticks; coalesce rapid ticks without delaying user edits.
        var now = SystemClock.UptimeMillis();
        var elapsed = now - lastListRefreshMs;
        if (!Model.IsListening || elapsed >= LiveStoreThrottleMs)
        {
            CancelStoreRefresh();
            RefreshAll();
            return;
        }

        if (storeRefreshRunnable != null) return;
        storeRefreshRunnable = new Java.Lang.Runnable(() =>
        {
            storeRefreshRunnable = null;
            if (IsAlive()) RefreshAll();
        });
        uiHandler.PostDelayed(storeRefreshRunnable, Math.Max(50, LiveStoreThrottleMs - elapsed));
    });

    private bool IsAlive() =>
        isStarted
        && IsAdded
        && View != null
        && Activity is { IsDestroyed: false, IsFinishing: false };

    private void RefreshAll()
    {
        if (!IsAlive()) return;
        lastListRefreshMs = SystemClock.UptimeMillis();
        RenderLocalizedLabels();
        RenderScopeVisuals();
        RenderGroupChips();
        RefreshSessionList();
    }

    private void RenderLocalizedLabels()
    {
        if (headerTitleText != null) headerTitleText.Text = L.T("会议记录");
        if (importMediaBtn != null) importMediaBtn.Text = L.T("导入音视频");
        if (importSessionBtn != null)
        {
            importSessionBtn.Text = isImportingPackage ? L.T("导入中…") : L.T("导入会话");
            importSessionBtn.Enabled = !isImportingPackage;
        }
        if (searchInput != null) searchInput.Hint = L.T("搜索标题或内容");
        if (searchClearBtn != null) searchClearBtn.ContentDescription = L.T("清除搜索");
        if (scopeActiveBtn != null) scopeActiveBtn.Text = L.T("未归档");
        if (scopeAllBtn != null) scopeAllBtn.Text = L.T("全部");
        if (scopeArchivedBtn != null) scopeArchivedBtn.Text = L.T("已归档");
    }

    private void SelectScope(int nextScope)
    {
        if (archiveScope == nextScope) return;
        archiveScope = nextScope;
        RenderScopeVisuals();
        RefreshSessionList();
    }

    private void RenderScopeVisuals()
    {
        var dp = Resources.DisplayMetrics!.Density;
        ApplySegmentStyle(scopeActiveBtn, archiveScope == ScopeActive, dp);
        ApplySegmentStyle(scopeAllBtn, archiveScope == ScopeAll, dp);
        ApplySegmentStyle(scopeArchivedBtn, archiveScope == ScopeArchived, dp);
    }

    private static void ApplySegmentStyle(TextView? view, bool selected, float dp)
    {
        if (view == null) return;
        view.Background = selected ? LiveNotesViewBuilder.MakeRounded(Color.White, 8 * dp) : null;
        view.SetTextColor(new Color(selected ? ColorPrimary : ColorMuted));
    }

    private void RenderGroupChips()
    {
        if (groupRow == null) return;

        var groups = Model.Store.Groups;
        if (selectedGroupId != GroupFilterAll
            && selectedGroupId != GroupFilterUngrouped
            && !groups.Any(g => g.Id == selectedGroupId))
        {
            selectedGroupId = GroupFilterAll;
        }

        var key = string.Join("|",
            L.Language,
            selectedGroupId,
            string.Join("|", groups.Select(g => $"{g.Id}:{g.Name}")));
        if (key == groupsRenderKey) return;
        groupsRenderKey = key;

        groupRow.RemoveAllViews();
        var ctx = RequireContext();
        var dp = Resources.DisplayMetrics!.Density;

        AddGroupChip(ctx, dp, L.T("全部"), selectedGroupId == GroupFilterAll, isCreate: false,
            onClick: () => SelectGroupFilter(GroupFilterAll));

        AddGroupChip(ctx, dp, L.T("未分组"), selectedGroupId == GroupFilterUngrouped, isCreate: false,
            onClick: () => SelectGroupFilter(GroupFilterUngrouped));

        foreach (var group in groups)
        {
            var captured = group;
            var chip = AddGroupChip(ctx, dp, captured.Name, selectedGroupId == captured.Id, isCreate: false,
                onClick: () => SelectGroupFilter(captured.Id));
            chip.LongClick += (_, e) =>
            {
                e.Handled = true;
                ShowGroupActionsMenu(chip, captured);
            };
        }

        AddGroupChip(ctx, dp, "＋ " + L.T("新建分组"), selected: false, isCreate: true,
            onClick: () => ShowGroupNameDialog(editGroup: null, moveSessionId: null),
            isLast: true);
    }

    private TextView AddGroupChip(
        Context ctx,
        float dp,
        string label,
        bool selected,
        bool isCreate,
        Action onClick,
        bool isLast = false)
    {
        var pill = new TextView(ctx)
        {
            Text = label,
            TextSize = 12.5f,
            Clickable = true,
            Focusable = true,
        };
        pill.SetSingleLine(true);
        pill.Ellipsize = TextUtils.TruncateAt.End;
        pill.SetMaxWidth((int)(180 * dp));
        pill.Gravity = GravityFlags.Center;
        pill.SetMinHeight((int)(34 * dp));
        pill.SetPadding((int)(12 * dp), (int)(6 * dp), (int)(12 * dp), (int)(6 * dp));

        var bgColor = isCreate
            ? ColorPrimarySoft
            : selected
                ? ColorPrimarySoft
                : Color.White;
        var strokeColor = isCreate
            ? ColorPrimaryStroke
            : selected
                ? ColorPrimary
                : ColorLine;
        var textColor = isCreate || selected ? ColorPrimary : ColorMuted;

        var bg = LiveNotesViewBuilder.MakeRounded(bgColor, 17 * dp);
        bg.SetStroke((int)Math.Max(1, dp), new Color(strokeColor));
        pill.Background = bg;
        pill.SetTextColor(new Color(textColor));
        if (selected || isCreate) pill.SetTypeface(Typeface.DefaultBold, TypefaceStyle.Bold);

        pill.LayoutParameters = new LinearLayout.LayoutParams(
            ViewGroup.LayoutParams.WrapContent,
            ViewGroup.LayoutParams.WrapContent)
        {
            RightMargin = isLast ? 0 : (int)(8 * dp),
        };

        pill.Click += (_, _) => onClick();
        groupRow!.AddView(pill);
        return pill;
    }

    private void SelectGroupFilter(string groupId)
    {
        if (selectedGroupId == groupId) return;
        selectedGroupId = groupId;
        groupsRenderKey = null;
        RenderGroupChips();
        RefreshSessionList();
    }

    private void OnSearchTextChanged()
    {
        if (suppressSearchChange) return;
        searchQuery = searchInput?.Text?.Trim() ?? "";
        UpdateSearchClearVisibility();

        CancelSearchDebounce();
        if (searchQuery.Length == 0)
        {
            RefreshSessionList();
            return;
        }

        searchDebounceRunnable = new Java.Lang.Runnable(() =>
        {
            searchDebounceRunnable = null;
            if (IsAlive()) RefreshSessionList();
        });
        uiHandler.PostDelayed(searchDebounceRunnable, SearchDebounceMs);
    }

    private void ClearSearch()
    {
        CancelSearchDebounce();
        searchQuery = "";
        if (searchInput != null)
        {
            suppressSearchChange = true;
            searchInput.Text = "";
            suppressSearchChange = false;
        }
        UpdateSearchClearVisibility();
        RefreshSessionList();
    }

    private void UpdateSearchClearVisibility()
    {
        if (searchClearBtn == null) return;
        var hasText = !string.IsNullOrEmpty(searchInput?.Text);
        searchClearBtn.Visibility = hasText ? ViewStates.Visible : ViewStates.Gone;
    }

    private void RefreshSessionList()
    {
        if (!IsAlive() || adapter == null) return;

        var allSessions = Model.Store.All;
        var groupNames = Model.Store.Groups.ToDictionary(g => g.Id, g => g.Name, StringComparer.Ordinal);
        var liveId = Model.Store.LiveId ?? Model.LiveSessionId;
        var query = searchQuery;

        var filtered = new List<SessionCardItem>();
        foreach (var raw in allSessions)
        {
            var session = Model.Store.Snapshot(raw.Id) ?? raw;
            var archived = Model.Store.IsArchived(session.Id);
            if (!MatchesScope(archived)) continue;

            var groupId = Model.Store.GroupOf(session.Id);
            if (!MatchesGroup(groupId)) continue;

            var localizedTitle = LocalizedDisplayTitle(session);
            if (query.Length > 0
                && !SessionSearch.Matches(session, query)
                && !localizedTitle.Contains(query, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var isLive = session.Id == liveId;
            var groupName = groupId != null && groupNames.TryGetValue(groupId, out var name) ? name : null;
            var localStart = session.StartedAt.ToLocalTime();
            var when = LocalizedWhen(localStart);
            var clock = TranscriptExport.Clock(session.Duration.TotalSeconds);
            var speakerCount = SpeakerLabels.ShownCount(session.Lines);
            var countPart = speakerCount > 0
                ? L.F("发言人 · {0} 人", speakerCount)
                : L.F("{0} 句", session.Lines.Count);
            var meta = $"{when} · {clock} · {countPart}";
            var preview = BuildPreviewText(session);

            filtered.Add(new SessionCardItem(
                session.Id,
                localizedTitle,
                meta,
                preview,
                groupName,
                isLive,
                archived,
                L.Language));
        }

        currentItems = filtered;
        adapter.Submit(filtered);

        if (headerCountText != null)
        {
            var countText = L.F("{0} 场会议", filtered.Count);
            headerCountText.Text = countText;
        }

        UpdateEmptyState(filtered.Count == 0, query);
    }

    private bool MatchesScope(bool archived) => archiveScope switch
    {
        ScopeAll => true,
        ScopeArchived => archived,
        _ => !archived,
    };

    private bool MatchesGroup(string? groupId) => selectedGroupId switch
    {
        GroupFilterAll => true,
        GroupFilterUngrouped => string.IsNullOrEmpty(groupId),
        _ => groupId == selectedGroupId,
    };

    private static string BuildPreviewText(Session session)
    {
        if (session.Notes is { IsEmpty: false } written)
        {
            var names = SpeakerLabels.Names(session);
            if (!string.IsNullOrWhiteSpace(written.Summary))
                return SpeakerLabels.WithNames(written.Summary.Trim(), names);

            var firstTopic = written.Topics.FirstOrDefault(t =>
                !string.IsNullOrWhiteSpace(t.Summary) || !string.IsNullOrWhiteSpace(t.Title));
            if (firstTopic != null)
            {
                var topicText = !string.IsNullOrWhiteSpace(firstTopic.Summary) ? firstTopic.Summary : firstTopic.Title;
                return SpeakerLabels.WithNames(topicText.Trim(), names);
            }
        }

        var firstLine = session.Lines.FirstOrDefault(l => !string.IsNullOrWhiteSpace(l.Src));
        if (firstLine != null)
            return firstLine.Src.Trim();

        return "";
    }

    private void UpdateEmptyState(bool isEmpty, string query)
    {
        if (emptyView == null || recycler == null) return;
        emptyView.Visibility = isEmpty ? ViewStates.Visible : ViewStates.Gone;
        recycler.Visibility = isEmpty ? ViewStates.Gone : ViewStates.Visible;
        if (!isEmpty) return;

        if (emptyTitleText != null)
        {
            emptyTitleText.Text = query.Length > 0
                ? L.T("没有匹配的会议")
                : selectedGroupId != GroupFilterAll && selectedGroupId != GroupFilterUngrouped
                    ? L.T("这个分组还没有会议")
                    : archiveScope == ScopeArchived
                        ? L.T("暂无已归档会议")
                        : L.T("还没有会议记录");
        }

        if (emptyHintText != null)
        {
            emptyHintText.Text = query.Length > 0
                || archiveScope != ScopeActive
                || selectedGroupId != GroupFilterAll
                ? L.T("试试其他关键词，或调整分组与归档范围。")
                : L.T("在「会议」页签开始录音，或从上方导入会话。");
        }
    }

    // MARK: Navigation & Card Actions

    private void OnSessionCardClicked(SessionCardItem item)
    {
        if (!IsAlive()) return;
        StartActivity(SessionDetailActivity.CreateIntent(RequireContext(), item.Id, searchQuery));
    }

    private void OnSessionMoreClicked(View anchor, SessionCardItem item)
    {
        if (!IsAlive()) return;
        var session = Model.Store.Snapshot(item.Id);
        if (session == null)
        {
            RefreshAll();
            return;
        }

        activePopup?.Dismiss();
        var menu = new PopupMenu(RequireContext(), anchor);
        var isLive = session.Id == (Model.Store.LiveId ?? Model.LiveSessionId);
        var isArchived = Model.Store.IsArchived(session.Id);

        menu.Menu.Add(0, 1, 0, L.T("移动到分组"));
        var archiveItem = menu.Menu.Add(0, 2, 1, isArchived ? L.T("恢复") : L.T("归档"))!;
        archiveItem.SetEnabled(!isLive);
        var deleteItem = menu.Menu.Add(0, 3, 2, L.T("删除"))!;
        deleteItem.SetEnabled(!isLive);

        menu.MenuItemClick += (_, args) =>
        {
            switch (args.Item?.ItemId)
            {
                case 1:
                    ShowMoveToGroupDialog(session);
                    break;
                case 2:
                    if (isLive)
                    {
                        ShowToast(L.T("会议结束后可归档"));
                        return;
                    }
                    TryStoreAction(
                        () => Model.Store.SetArchived(session.Id, !isArchived),
                        invalidOpFallback: L.T("会议结束后可归档"));
                    break;
                case 3:
                    if (isLive)
                    {
                        ShowToast(L.T("录制中的会议无法删除"));
                        return;
                    }
                    ShowDeleteSessionDialog(session);
                    break;
            }
        };

        activePopup = menu;
        menu.Show();
    }

    private void ShowMoveToGroupDialog(Session session)
    {
        if (!IsAlive()) return;

        var groups = Model.Store.Groups;
        var currentGroupId = Model.Store.GroupOf(session.Id);

        var labels = new List<string>(groups.Count + 2)
        {
            "＋ " + L.T("新建分组"),
            (currentGroupId == null ? "✓ " : "") + L.T("未分组"),
        };
        foreach (var group in groups)
        {
            labels.Add((currentGroupId == group.Id ? "✓ " : "") + group.Name);
        }

        activeDialog?.Dismiss();
        activeDialog = new MaterialAlertDialogBuilder(RequireContext())
            .SetTitle(L.T("移动到分组"))!
            .SetItems(labels.ToArray(), (_, args) =>
            {
                var idx = args.Which;
                if (idx == 0)
                {
                    ShowGroupNameDialog(editGroup: null, moveSessionId: session.Id);
                }
                else if (idx == 1)
                {
                    TryStoreAction(() => Model.Store.MoveToGroup(session.Id, null));
                }
                else if (idx >= 2 && idx - 2 < groups.Count)
                {
                    TryStoreAction(() => Model.Store.MoveToGroup(session.Id, groups[idx - 2].Id));
                }
            })!
            .SetNegativeButton(L.T("取消"), (_, _) => { })!
            .Show();
    }

    private void ShowDeleteSessionDialog(Session session)
    {
        if (!IsAlive()) return;
        if (session.Id == (Model.Store.LiveId ?? Model.LiveSessionId))
        {
            ShowToast(L.T("录制中的会议无法删除"));
            return;
        }

        activeDialog?.Dismiss();
        var dialog = new MaterialAlertDialogBuilder(RequireContext())
            .SetTitle(L.F("删除「{0}」？", LocalizedDisplayTitle(session)))!
            .SetMessage(L.T("逐字稿和纪要会一起删掉，删除后无法恢复。"))!
            .SetPositiveButton(L.T("删除"), (_, _) =>
                TryStoreAction(
                    () => Model.Store.Delete(session.Id),
                    invalidOpFallback: L.T("录制中的会议无法删除")))!
            .SetNegativeButton(L.T("取消"), (_, _) => { })!
            .Show();

        activeDialog = dialog;
        dialog?.GetButton((int)DialogButtonType.Positive)?.SetTextColor(new Color(ColorDanger));
    }

    // MARK: Group Management

    private void ShowGroupActionsMenu(View anchor, SessionGroup group)
    {
        if (!IsAlive()) return;

        activePopup?.Dismiss();
        var menu = new PopupMenu(RequireContext(), anchor);
        menu.Menu.Add(0, 1, 0, L.T("重命名分组"));
        menu.Menu.Add(0, 2, 1, L.T("删除分组"));

        menu.MenuItemClick += (_, args) =>
        {
            var latestGroup = Model.Store.Groups.FirstOrDefault(g => g.Id == group.Id);
            if (latestGroup == null)
            {
                ShowToast(L.T("会议或分组已变更，请重新选择。"));
                RefreshAll();
                return;
            }

            if (args.Item?.ItemId == 1)
                ShowGroupNameDialog(editGroup: latestGroup, moveSessionId: null);
            else if (args.Item?.ItemId == 2)
                OnDeleteGroupClicked(latestGroup);
        };

        activePopup = menu;
        menu.Show();
    }

    private void OnDeleteGroupClicked(SessionGroup group)
    {
        if (!IsAlive()) return;

        // If the group still holds meetings (including archived ones), DeleteGroup throws InvalidOperationException.
        if (Model.Store.GroupHasMeetings(group.Id))
        {
            try
            {
                Model.Store.DeleteGroup(group.Id);
                if (selectedGroupId == group.Id) selectedGroupId = GroupFilterAll;
                RefreshAll();
            }
            catch (InvalidOperationException)
            {
                ShowGroupNotEmptyDialog();
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
            {
                ShowStoreActionError(ex);
            }
            return;
        }

        activeDialog?.Dismiss();
        var dialog = new MaterialAlertDialogBuilder(RequireContext())
            .SetTitle(L.T("删除分组"))!
            .SetMessage(L.F("删除分组「{0}」？", group.Name))!
            .SetPositiveButton(L.T("删除"), (_, _) =>
            {
                try
                {
                    Model.Store.DeleteGroup(group.Id);
                    if (selectedGroupId == group.Id) selectedGroupId = GroupFilterAll;
                    RefreshAll();
                }
                catch (InvalidOperationException)
                {
                    ShowGroupNotEmptyDialog();
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
                {
                    ShowStoreActionError(ex);
                }
            })!
            .SetNegativeButton(L.T("取消"), (_, _) => { })!
            .Show();

        activeDialog = dialog;
        dialog?.GetButton((int)DialogButtonType.Positive)?.SetTextColor(new Color(ColorDanger));
    }

    private void ShowGroupNotEmptyDialog()
    {
        if (!IsAlive()) return;
        activeDialog?.Dismiss();
        activeDialog = new MaterialAlertDialogBuilder(RequireContext())
            .SetTitle(L.T("删除分组"))!
            .SetMessage(L.T("请先移出或删除分组内的会议（含归档）。"))!
            .SetPositiveButton(L.T("知道了"), (_, _) => { })!
            .Show();
    }

    private void ShowGroupNameDialog(SessionGroup? editGroup, string? moveSessionId)
    {
        if (!IsAlive()) return;

        var ctx = RequireContext();
        var dp = Resources.DisplayMetrics!.Density;
        var body = new LinearLayout(ctx) { Orientation = Orientation.Vertical };
        body.SetPadding((int)(20 * dp), (int)(10 * dp), (int)(20 * dp), (int)(4 * dp));

        var inputLayout = new TextInputLayout(ctx)
        {
            Hint = L.T("分组名称"),
            PlaceholderText = L.T("例如：项目周会、客户沟通"),
            BoxBackgroundMode = TextInputLayout.BoxBackgroundOutline,
        };
        inputLayout.SetBoxCornerRadii(10 * dp, 10 * dp, 10 * dp, 10 * dp);

        var input = new TextInputEditText(inputLayout.Context!)
        {
            Text = editGroup?.Name ?? "",
            InputType = InputTypes.ClassText,
        };
        input.SetFilters([new InputFilterLengthFilter(80)]);
        input.SetSingleLine(true);
        input.SetSelectAllOnFocus(true);
        inputLayout.AddView(input);
        body.AddView(inputLayout);

        var errorText = new TextView(ctx)
        {
            TextSize = 12.5f,
            Visibility = ViewStates.Gone,
        };
        errorText.SetTextColor(new Color(ColorWarn));
        errorText.LayoutParameters = new LinearLayout.LayoutParams(
            ViewGroup.LayoutParams.MatchParent,
            ViewGroup.LayoutParams.WrapContent)
        {
            TopMargin = (int)(8 * dp),
        };
        body.AddView(errorText);

        if (moveSessionId != null)
        {
            var helper = new TextView(ctx)
            {
                Text = L.T("新建后将会议移入此分组。"),
                TextSize = 12.5f,
            };
            helper.SetTextColor(new Color(ColorMuted));
            helper.LayoutParameters = new LinearLayout.LayoutParams(
                ViewGroup.LayoutParams.MatchParent,
                ViewGroup.LayoutParams.WrapContent)
            {
                TopMargin = (int)(8 * dp),
            };
            body.AddView(helper);
        }

        activeDialog?.Dismiss();
        var dialog = new MaterialAlertDialogBuilder(ctx)
            .SetTitle(editGroup == null ? L.T("新建分组") : L.T("重命名分组"))!
            .SetView(body)!
            .SetPositiveButton(editGroup == null ? L.T("创建分组") : L.T("保存"), (_, _) => { })!
            .SetNegativeButton(L.T("取消"), (_, _) => { })!
            .Show()!;

        activeDialog = dialog;

        // Override positive click after Show() so validation failures keep the dialog open inline.
        var saveBtn = dialog.GetButton((int)DialogButtonType.Positive);
        if (saveBtn != null)
        {
            saveBtn.Click += (_, _) =>
            {
                var value = input.Text?.Trim() ?? "";
                string? failure = value.Length == 0
                    ? L.T("请输入分组名称")
                    : Model.Store.Groups.Any(g =>
                        g.Id != editGroup?.Id && string.Equals(g.Name, value, StringComparison.OrdinalIgnoreCase))
                        ? L.T("分组名称已存在")
                        : null;

                if (failure == null)
                {
                    try
                    {
                        if (editGroup == null)
                        {
                            var created = Model.Store.CreateGroup(value, moveSessionId);
                            if (moveSessionId == null)
                                ShowToast(L.F("已创建分组「{0}」", created.Name));
                        }
                        else
                        {
                            Model.Store.RenameGroup(editGroup.Id, value);
                        }
                        dialog.Dismiss();
                        RefreshAll();
                        return;
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or InvalidOperationException)
                    {
                        failure = ex is IOException or UnauthorizedAccessException
                            ? L.T("保存失败，请检查数据目录的写入权限后重试。")
                            : L.T("会议或分组已变更，请重新选择。");
                    }
                }

                errorText.Text = failure;
                errorText.Visibility = ViewStates.Visible;
            };
        }
    }

    // MARK: Import Session Package (.zip / session.json) & Offline Media Import

    private static readonly object mediaImportGate = new();
    private static MediaImportState? activeMediaImport;
    private static event Action? MediaImportUpdated;
    private static event Action<string>? MediaImportCompleted;

    private static bool HasActiveMediaImport()
    {
        lock (mediaImportGate) return activeMediaImport != null;
    }

    private void OnImportMediaButtonClicked()
    {
        if (OnImportMediaClicked != null)
        {
            OnImportMediaClicked.Invoke();
            return;
        }
        LaunchImportMediaFlow();
    }

    private void LaunchImportMediaFlow()
    {
        if (!CheckCanImportMedia() || importMediaLauncher == null) return;

        var intent = new Intent(Intent.ActionOpenDocument);
        intent.AddCategory(Intent.CategoryOpenable);
        intent.SetType("*/*");
        intent.PutExtra(Intent.ExtraMimeTypes, new[] { "audio/*", "video/*" });

        try
        {
            importMediaLauncher.Launch(intent);
        }
        catch (ActivityNotFoundException)
        {
            ShowToast(L.T("无法打开文件选择器"));
        }
    }

    private void HandleOpenMediaResult(ActivityResult result)
    {
        if (result.ResultCode != (int)Android.App.Result.Ok) return;
        var uri = result.Data?.Data;
        if (uri == null || !CheckCanImportMedia()) return;
        BeginMediaImport(uri);
    }

    private bool CheckCanImportMedia()
    {
        if (!IsAlive()) return false;
        if (Model.IsListening)
        {
            ShowToast(L.T("请先结束当前会议再导入音视频"));
            return false;
        }
        if (MeetingForegroundService.IsBusy || HasActiveMediaImport())
        {
            ShowToast(L.T("当前有后台任务正在处理，请稍后再试"));
            return false;
        }
        if (!Model.Models.Ready)
        {
            ShowToast(L.T("请先完成识别模型下载"));
            if (Activity is MainActivity main) main.OpenSetup();
            else StartActivity(new Intent(RequireContext(), typeof(SetupActivity)));
            return false;
        }
        return true;
    }

    private void BeginMediaImport(Uri uri)
    {
        var appCtx = RequireContext().ApplicationContext!;
        var previewTitle = AndroidMediaDecoder.ResolveTitle(appCtx, uri);
        var state = new MediaImportState(previewTitle);

        lock (mediaImportGate)
        {
            if (activeMediaImport != null)
            {
                state.DisposeCts();
                ShowToast(L.T("当前有后台任务正在处理，请稍后再试"));
                return;
            }
            activeMediaImport = state;
        }

        SyncMediaImportDialog();

        var model = Model;
        MeetingForegroundService.RunBackgroundTask(
            appCtx,
            L.T("导入音视频"),
            async (fgsProgress, fgsToken) =>
            {
                using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(fgsToken, state.Token);
                var ct = linkedCts.Token;
                try
                {
                    ct.ThrowIfCancellationRequested();

                    var (title, duration, source) = AndroidMediaDecoder.Open(appCtx, uri);
                    state.SetTitle(title, model);

                    Session recognized;
                    using (source)
                    {
                        state.Update(L.T("正在准备识别模型…"), indeterminate: true, progress: 0, model);
                        fgsProgress.Report(-1);

                        if (!await model.EnsureEnginesAsync() || model.Recognizer == null)
                            throw new InvalidOperationException(L.T("识别模型加载失败"));
                        ct.ThrowIfCancellationRequested();

                        state.Update(L.T("正在识别音轨…"), indeterminate: false, progress: 0, model);
                        fgsProgress.Report(0);

                        var combinedProgress = new InlineProgress<double>(value =>
                        {
                            var clamped = Math.Clamp(value, 0.0, 1.0);
                            state.Update(L.T("正在识别音轨…"), indeterminate: false, progress: clamped, model);
                            fgsProgress.Report(clamped);
                        });

                        recognized = await MediaImport.Recognize(
                            title,
                            duration,
                            source,
                            model.Recognizer,
                            model.Models,
                            model.Settings.SpeakerVoices,
                            combinedProgress,
                            ct);
                    }

                    recognized.TemplateId = model.Settings.DefaultTemplateId;
                    ct.ThrowIfCancellationRequested();

                    var importedId = model.Store.Import(recognized);
                    Log.Debug($"import: media completed ({duration:F1}s, {recognized.Lines.Count} lines)");
                    CompleteMediaImportSuccess(model, state, importedId, LocalizedDisplayTitle(recognized));
                }
                catch (System.OperationCanceledException)
                {
                    Log.Debug("import: media canceled");
                    CompleteMediaImportOutcome(model, state, L.T("已取消导入"));
                }
                catch (Exception ex) when (state.IsCanceled || fgsToken.IsCancellationRequested)
                {
                    Log.Debug($"import: media canceled ({ex.GetType().Name})");
                    CompleteMediaImportOutcome(model, state, L.T("已取消导入"));
                }
                catch (Exception ex)
                {
                    Log.Debug($"import: media failed ({ex.GetType().Name})");
                    CompleteMediaImportOutcome(model, state, ResolveSafeImportErrorMessage(ex));
                }
                finally
                {
                    state.DisposeCts();
                }
            },
            onCancel: () =>
            {
                state.RequestCancel();
                CompleteMediaImportOutcome(model, state, L.T("已取消导入"));
            });
    }

    private static string ResolveSafeImportErrorMessage(Exception ex)
    {
        if (ex is InvalidOperationException)
        {
            var msg = ex.Message;
            if (msg == L.T("文件没有可识别的音轨")
                || msg == L.T("文件中未识别到语音")
                || msg == L.T("无法解码该音视频文件")
                || msg == L.T("识别模型加载失败")
                || msg == L.T("语音检测模型加载失败")
                || msg.StartsWith(L.T("识别出错："), StringComparison.Ordinal))
            {
                return msg;
            }
        }

        if (ex is Java.IO.FileNotFoundException
            or FileNotFoundException
            or Java.Lang.SecurityException
            or UnauthorizedAccessException)
        {
            return L.T("无法读取所选文件，请重新选择");
        }

        return L.T("导入失败");
    }

    private static void CompleteMediaImportSuccess(
        AndroidAppModel model,
        MediaImportState state,
        string importedId,
        string displayTitle)
    {
        if (!state.TryMarkCompleted()) return;
        ClearActiveMediaImport(state);
        model.Ui(() =>
        {
            model.Say(L.F("已导入「{0}」", displayTitle));
            MediaImportUpdated?.Invoke();
            MediaImportCompleted?.Invoke(importedId);
        });
    }

    private static void CompleteMediaImportOutcome(
        AndroidAppModel model,
        MediaImportState state,
        string toastMessage)
    {
        if (!state.TryMarkCompleted()) return;
        ClearActiveMediaImport(state);
        model.Ui(() =>
        {
            model.Say(toastMessage);
            MediaImportUpdated?.Invoke();
        });
    }

    private static void ClearActiveMediaImport(MediaImportState state)
    {
        lock (mediaImportGate)
        {
            if (ReferenceEquals(activeMediaImport, state))
                activeMediaImport = null;
        }
    }

    private void OnMediaImportUpdated() => Model.Ui(() =>
    {
        if (IsAlive()) SyncMediaImportDialog();
    });

    private void OnMediaImportCompleted(string importedId) => Model.Ui(() =>
    {
        if (!IsAlive()) return;
        DismissMediaImportDialog();
        RevealImportedSession(importedId);
        StartActivity(SessionDetailActivity.CreateIntent(RequireContext(), importedId));
    });

    private void SyncMediaImportDialog()
    {
        if (!IsAlive()) return;

        MediaImportSnapshot? snapshot;
        lock (mediaImportGate)
        {
            snapshot = activeMediaImport?.Snapshot();
        }

        if (snapshot == null)
        {
            DismissMediaImportDialog();
            return;
        }

        EnsureMediaImportDialogCreated();
        if (mediaImportFileText != null) mediaImportFileText.Text = snapshot.FileTitle;
        if (mediaImportStatusText != null)
        {
            mediaImportStatusText.Text = snapshot.IsCanceling ? L.T("正在取消…") : snapshot.StatusText;
        }

        var permille = (int)Math.Round(Math.Clamp(snapshot.Progress, 0.0, 1.0) * 1000.0);
        if (mediaImportPercentText != null)
        {
            if (snapshot.IsIndeterminate)
            {
                mediaImportPercentText.Text = "";
                mediaImportPercentText.Visibility = ViewStates.Gone;
            }
            else
            {
                mediaImportPercentText.Text = $"{(int)Math.Round(Math.Clamp(snapshot.Progress, 0.0, 1.0) * 100.0)}%";
                mediaImportPercentText.Visibility = ViewStates.Visible;
            }
        }

        if (mediaImportProgressBar != null)
        {
            if (mediaImportProgressBar.Indeterminate != snapshot.IsIndeterminate)
            {
                // Material BaseProgressIndicator throws if Indeterminate changes while visible.
                mediaImportProgressBar.Visibility = ViewStates.Invisible;
                mediaImportProgressBar.Indeterminate = snapshot.IsIndeterminate;
                mediaImportProgressBar.Visibility = ViewStates.Visible;
            }
            if (!snapshot.IsIndeterminate)
            {
                mediaImportProgressBar.SetProgressCompat(permille, animated: permille > 0);
            }
        }

        if (mediaImportCancelBtn != null)
        {
            mediaImportCancelBtn.Enabled = !snapshot.IsCanceling;
            mediaImportCancelBtn.Text = L.T("取消");
        }
    }

    private void EnsureMediaImportDialogCreated()
    {
        if (mediaImportDialog is { IsShowing: true }) return;

        var ctx = RequireContext();
        var dp = Resources.DisplayMetrics!.Density;

        var body = new LinearLayout(ctx) { Orientation = Orientation.Vertical };
        body.SetPadding((int)(22 * dp), (int)(12 * dp), (int)(22 * dp), (int)(6 * dp));

        var fileText = new TextView(ctx)
        {
            TextSize = 14.5f,
        };
        fileText.SetSingleLine(true);
        fileText.Ellipsize = TextUtils.TruncateAt.Middle;
        fileText.SetTypeface(Typeface.DefaultBold, TypefaceStyle.Bold);
        fileText.SetTextColor(new Color(ColorInk));
        body.AddView(fileText);

        var statusRow = new LinearLayout(ctx) { Orientation = Orientation.Horizontal };
        statusRow.SetGravity(GravityFlags.CenterVertical);
        statusRow.LayoutParameters = new LinearLayout.LayoutParams(
            ViewGroup.LayoutParams.MatchParent,
            ViewGroup.LayoutParams.WrapContent)
        {
            TopMargin = (int)(12 * dp),
        };

        var statusText = new TextView(ctx)
        {
            TextSize = 13f,
            LayoutParameters = new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 1f),
        };
        statusText.SetTextColor(new Color(ColorMuted));
        statusRow.AddView(statusText);

        var percentText = new TextView(ctx)
        {
            TextSize = 13f,
            LayoutParameters = new LinearLayout.LayoutParams(
                ViewGroup.LayoutParams.WrapContent,
                ViewGroup.LayoutParams.WrapContent)
            {
                LeftMargin = (int)(12 * dp),
            },
        };
        percentText.SetTypeface(Typeface.DefaultBold, TypefaceStyle.Bold);
        percentText.SetTextColor(new Color(ColorPrimary));
        statusRow.AddView(percentText);
        body.AddView(statusRow);

        var progressBar = new LinearProgressIndicator(ctx)
        {
            Max = 1000,
            Indeterminate = true,
            TrackThickness = (int)(8 * dp),
            TrackCornerRadius = (int)(4 * dp),
            TrackColor = ColorPrimarySoft,
        };
        progressBar.SetIndicatorColor(ColorPrimary);
        progressBar.LayoutParameters = new LinearLayout.LayoutParams(
            ViewGroup.LayoutParams.MatchParent,
            ViewGroup.LayoutParams.WrapContent)
        {
            TopMargin = (int)(10 * dp),
        };
        body.AddView(progressBar);

        var dialog = new MaterialAlertDialogBuilder(ctx)
            .SetTitle(L.T("导入音视频"))!
            .SetView(body)!
            .SetNegativeButton(L.T("取消"), (_, _) => { })!
            .SetCancelable(false)!
            .Show()!;
        dialog.SetCanceledOnTouchOutside(false);

        var cancelBtn = dialog.GetButton((int)DialogButtonType.Negative);
        if (cancelBtn != null)
        {
            cancelBtn.Click += (_, _) =>
            {
                MediaImportState? current;
                lock (mediaImportGate) current = activeMediaImport;
                if (current == null)
                {
                    DismissMediaImportDialog();
                    return;
                }
                current.RequestCancel();
                SyncMediaImportDialog();
            };
        }

        mediaImportDialog = dialog;
        mediaImportFileText = fileText;
        mediaImportStatusText = statusText;
        mediaImportPercentText = percentText;
        mediaImportProgressBar = progressBar;
        mediaImportCancelBtn = cancelBtn;
    }

    private void DismissMediaImportDialog()
    {
        try { mediaImportDialog?.Dismiss(); } catch { }
        mediaImportDialog = null;
        mediaImportFileText = null;
        mediaImportStatusText = null;
        mediaImportPercentText = null;
        mediaImportProgressBar = null;
        mediaImportCancelBtn = null;
    }

    private void RevealImportedSession(string importedId)
    {
        if (archiveScope == ScopeArchived)
            archiveScope = ScopeActive;
        if (selectedGroupId != GroupFilterAll && selectedGroupId != GroupFilterUngrouped)
            selectedGroupId = GroupFilterAll;
        if (!string.IsNullOrEmpty(searchQuery))
        {
            searchQuery = "";
            if (searchInput != null)
            {
                suppressSearchChange = true;
                searchInput.Text = "";
                suppressSearchChange = false;
            }
            UpdateSearchClearVisibility();
        }

        groupsRenderKey = null;
        RefreshAll();

        var index = currentItems.FindIndex(item => item.Id == importedId);
        if (index >= 0)
            layoutManager?.ScrollToPositionWithOffset(index, 0);
    }

    private void LaunchImportPackagePicker()
    {
        if (!IsAlive() || isImportingPackage || importPackageLauncher == null) return;

        var intent = new Intent(Intent.ActionOpenDocument);
        intent.AddCategory(Intent.CategoryOpenable);
        intent.SetType("*/*");
        intent.PutExtra(Intent.ExtraMimeTypes, new[] { "application/zip", "application/json", "*/*" });

        try
        {
            importPackageLauncher.Launch(intent);
        }
        catch (ActivityNotFoundException)
        {
            ShowToast(L.T("无法打开文件选择器"));
        }
    }

    private void HandleOpenDocumentResult(ActivityResult result)
    {
        if (result.ResultCode != (int)Android.App.Result.Ok) return;
        var uri = result.Data?.Data;
        if (uri == null) return;
        _ = ImportPackageFromUriAsync(uri);
    }

    private async Task ImportPackageFromUriAsync(Uri uri)
    {
        if (!IsAlive() || isImportingPackage) return;

        var appCtx = RequireContext().ApplicationContext!;
        var fileName = ResolveDocumentFileName(appCtx, uri);

        isImportingPackage = true;
        RenderLocalizedLabels();

        try
        {
            var ext = Path.GetExtension(fileName);
            if (!string.Equals(ext, ".zip", StringComparison.OrdinalIgnoreCase)
                && !string.Equals(ext, ".json", StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidDataException($"Unsupported session package format: {ext}");
            }

            var importedId = await Task.Run(() =>
            {
                using var input = appCtx.ContentResolver?.OpenInputStream(uri)
                    ?? throw new IOException("Unable to open selected document stream.");
                using var buffered = ReadBoundedPackageStream(input, MaxImportPackageBytes);
                return SessionPackage.ImportFromStream(Model.Store, buffered, fileName);
            });

            if (!IsAlive()) return;

            var imported = Model.Store.Snapshot(importedId);
            RevealImportedSession(importedId);

            ShowToast(L.F("已导入「{0}」", imported != null ? LocalizedDisplayTitle(imported) : fileName));
        }
        catch (InvalidDataException)
        {
            Log.Debug("import: invalid session package");
            if (IsAlive()) ShowToast(L.T("导入失败：请选择有效的 .zip 会话包或 session.json 文件"));
        }
        catch (Exception ex)
        {
            Log.Debug($"import: failed {ex.GetType().Name}");
            if (IsAlive()) ShowToast(L.T("导入失败"));
        }
        finally
        {
            isImportingPackage = false;
            if (IsAlive()) RenderLocalizedLabels();
        }
    }

    private static string ResolveDocumentFileName(Context ctx, Uri uri)
    {
        string? name = null;
        try
        {
            using var cursor = ctx.ContentResolver?.Query(uri, [IOpenableColumns.DisplayName], null, null, null);
            if (cursor != null && cursor.MoveToFirst())
            {
                var col = cursor.GetColumnIndex(IOpenableColumns.DisplayName);
                if (col >= 0 && !cursor.IsNull(col))
                    name = cursor.GetString(col);
            }
        }
        catch
        {
            // Fall back to URI segment inspection.
        }

        if (string.IsNullOrWhiteSpace(name))
        {
            var segment = uri.LastPathSegment;
            if (!string.IsNullOrWhiteSpace(segment))
            {
                var slash = segment.LastIndexOf('/');
                name = slash >= 0 && slash + 1 < segment.Length ? segment[(slash + 1)..] : segment;
            }
        }

        name = string.IsNullOrWhiteSpace(name) ? "session" : name.Trim();

        if (string.IsNullOrEmpty(Path.GetExtension(name)))
        {
            var mime = ctx.ContentResolver?.GetType(uri)?.ToLowerInvariant() ?? "";
            if (mime.Contains("zip")) name += ".zip";
            else if (mime.Contains("json")) name += ".json";
        }

        return name;
    }

    private static MemoryStream ReadBoundedPackageStream(Stream input, int maxBytes)
    {
        var buffered = new MemoryStream();
        try
        {
            var buffer = new byte[81920];
            long total = 0;
            int read;
            while ((read = input.Read(buffer, 0, buffer.Length)) > 0)
            {
                total += read;
                if (total > maxBytes)
                    throw new InvalidDataException("Session package exceeds maximum supported size.");
                buffered.Write(buffer, 0, read);
            }
            buffered.Position = 0;
            return buffered;
        }
        catch
        {
            buffered.Dispose();
            throw;
        }
    }

    // MARK: Helpers

    private void TryStoreAction(Action action, string? invalidOpFallback = null)
    {
        try
        {
            action();
        }
        catch (InvalidOperationException) when (!string.IsNullOrEmpty(invalidOpFallback))
        {
            ShowToast(invalidOpFallback!);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or InvalidOperationException)
        {
            ShowStoreActionError(ex);
        }
    }

    private void ShowStoreActionError(Exception ex)
    {
        var msg = ex is IOException or UnauthorizedAccessException
            ? L.T("保存失败，请检查数据目录的写入权限后重试。")
            : L.T("会议或分组已变更，请重新选择。");
        ShowToast(msg);
    }

    private void CancelPendingRunnables()
    {
        CancelSearchDebounce();
        CancelStoreRefresh();
    }

    private void CancelSearchDebounce()
    {
        if (searchDebounceRunnable == null) return;
        uiHandler.RemoveCallbacks(searchDebounceRunnable);
        searchDebounceRunnable = null;
    }

    private void CancelStoreRefresh()
    {
        if (storeRefreshRunnable == null) return;
        uiHandler.RemoveCallbacks(storeRefreshRunnable);
        storeRefreshRunnable = null;
    }

    private void HideKeyboard(View target)
    {
        var imm = Context?.GetSystemService(Context.InputMethodService) as InputMethodManager;
        imm?.HideSoftInputFromWindow(target.WindowToken, HideSoftInputFlags.None);
    }

    private void ShowToast(string message)
    {
        if (!IsAlive() || string.IsNullOrWhiteSpace(message)) return;
        Toast.MakeText(RequireContext(), message, ToastLength.Long)?.Show();
    }

    private static string LocalizedWhen(DateTime localStart)
    {
        var culture = CultureInfo.GetCultureInfo(L.Language);
        if (L.Language is "zh-CN" or "zh-TW")
        {
            var pattern = localStart.Year == DateTime.Now.Year ? "M月d日 HH:mm" : "yyyy年M月d日 HH:mm";
            return localStart.ToString(pattern, culture);
        }
        return localStart.ToString("g", culture);
    }

    private static string LocalizedDisplayTitle(Session session)
    {
        if ((session.Renamed ?? !session.Title.StartsWith("会议 ")) || L.Language == "zh-CN")
            return session.DisplayTitle;
        var date = session.StartedAt.ToLocalTime();
        var culture = CultureInfo.GetCultureInfo(L.Language);
        return !string.IsNullOrEmpty(session.Notes?.Title)
            ? date.ToString("m", culture) + " " + session.Notes.Title
            : L.F("会议 {0}", date.ToString("g", culture));
    }

    // MARK: Inner Types

    private sealed record SessionCardItem(
        string Id,
        string Title,
        string Meta,
        string Preview,
        string? GroupName,
        bool IsLive,
        bool IsArchived,
        string Language)
    {
        public bool Equals(SessionCardItem? other)
        {
            if (other is null) return false;
            return Id == other.Id
                && Title == other.Title
                && Meta == other.Meta
                && Preview == other.Preview
                && GroupName == other.GroupName
                && IsLive == other.IsLive
                && IsArchived == other.IsArchived
                && Language == other.Language;
        }

        public override int GetHashCode() =>
            HashCode.Combine(Id, Title, Meta, Preview, GroupName, IsLive, IsArchived, Language);
    }

    private sealed class SessionCardAdapter(
        Action<SessionCardItem> onCardClick,
        Action<View, SessionCardItem> onMoreClick) : RecyclerView.Adapter
    {
        private List<SessionCardItem> items = [];

        public override int ItemCount => items.Count;

        public void Submit(List<SessionCardItem> next)
        {
            var diff = DiffUtil.CalculateDiff(new CardDiffCallback(items, next));
            items = next;
            diff.DispatchUpdatesTo(this);
        }

        public override RecyclerView.ViewHolder OnCreateViewHolder(ViewGroup parent, int viewType)
        {
            var view = LayoutInflater.From(parent.Context)!.Inflate(Resource.Layout.item_session_card, parent, false)!;
            return new CardViewHolder(
                view,
                pos => { if (pos >= 0 && pos < items.Count) onCardClick(items[pos]); },
                (anchor, pos) => { if (pos >= 0 && pos < items.Count) onMoreClick(anchor, items[pos]); });
        }

        public override void OnBindViewHolder(RecyclerView.ViewHolder holder, int position)
        {
            if (holder is CardViewHolder vh && position >= 0 && position < items.Count)
            {
                vh.Bind(items[position]);
            }
        }

        private sealed class CardViewHolder : RecyclerView.ViewHolder
        {
            private readonly MaterialCardView card;
            private readonly TextView titleText;
            private readonly TextView metaText;
            private readonly ImageButton moreBtn;
            private readonly TextView previewText;
            private readonly LinearLayout badgesRow;
            private readonly LinearLayout liveBadge;
            private readonly View liveDot;
            private readonly TextView liveText;
            private readonly TextView groupBadge;
            private readonly TextView archivedBadge;

            public CardViewHolder(
                View itemView,
                Action<int> onPosClick,
                Action<View, int> onMorePosClick)
                : base(itemView)
            {
                card = itemView.FindViewById<MaterialCardView>(Resource.Id.sessionCard)!;
                titleText = itemView.FindViewById<TextView>(Resource.Id.sessionCardTitle)!;
                metaText = itemView.FindViewById<TextView>(Resource.Id.sessionCardMeta)!;
                moreBtn = itemView.FindViewById<ImageButton>(Resource.Id.sessionCardMoreBtn)!;
                previewText = itemView.FindViewById<TextView>(Resource.Id.sessionCardPreview)!;
                badgesRow = itemView.FindViewById<LinearLayout>(Resource.Id.sessionCardBadgesRow)!;
                liveBadge = itemView.FindViewById<LinearLayout>(Resource.Id.sessionCardLiveBadge)!;
                liveDot = itemView.FindViewById<View>(Resource.Id.sessionCardLiveDot)!;
                liveText = itemView.FindViewById<TextView>(Resource.Id.sessionCardLiveText)!;
                groupBadge = itemView.FindViewById<TextView>(Resource.Id.sessionCardGroupBadge)!;
                archivedBadge = itemView.FindViewById<TextView>(Resource.Id.sessionCardArchivedBadge)!;

                var dp = itemView.Resources!.DisplayMetrics!.Density;
                liveBadge.Background = LiveNotesViewBuilder.MakeRounded(ColorOnAirSoft, 10 * dp);
                liveDot.Background = LiveNotesViewBuilder.MakeCircle(ColorOnAir);
                groupBadge.Background = LiveNotesViewBuilder.MakeRounded(ColorPrimarySoft, 10 * dp);
                archivedBadge.Background = LiveNotesViewBuilder.MakeRounded(ColorTabTrack, 10 * dp);

                card.Click += (_, _) =>
                {
                    var pos = BindingAdapterPosition;
                    if (pos != RecyclerView.NoPosition) onPosClick(pos);
                };

                moreBtn.Click += (_, _) =>
                {
                    var pos = BindingAdapterPosition;
                    if (pos != RecyclerView.NoPosition) onMorePosClick(moreBtn, pos);
                };
            }

            public void Bind(SessionCardItem item)
            {
                titleText.Text = item.Title;
                metaText.Text = item.Meta;
                moreBtn.ContentDescription = L.T("更多操作");

                if (!string.IsNullOrWhiteSpace(item.Preview))
                {
                    previewText.Text = item.Preview;
                    previewText.Visibility = ViewStates.Visible;
                }
                else
                {
                    previewText.Text = "";
                    previewText.Visibility = ViewStates.Gone;
                }

                liveText.Text = L.T("收听中");
                liveBadge.Visibility = item.IsLive ? ViewStates.Visible : ViewStates.Gone;

                if (!string.IsNullOrEmpty(item.GroupName))
                {
                    groupBadge.Text = item.GroupName;
                    groupBadge.Visibility = ViewStates.Visible;
                }
                else
                {
                    groupBadge.Text = "";
                    groupBadge.Visibility = ViewStates.Gone;
                }

                archivedBadge.Text = L.T("已归档");
                archivedBadge.Visibility = item.IsArchived ? ViewStates.Visible : ViewStates.Gone;

                var anyBadge = item.IsLive || !string.IsNullOrEmpty(item.GroupName) || item.IsArchived;
                badgesRow.Visibility = anyBadge ? ViewStates.Visible : ViewStates.Gone;

                var dp = ItemView.Resources!.DisplayMetrics!.Density;
                card.StrokeColor = item.IsLive ? ColorOnAir : ColorLine;
                card.StrokeWidth = (int)Math.Max(1, (item.IsLive ? 1.5f : 1f) * dp);
            }
        }

        private sealed class CardDiffCallback(List<SessionCardItem> oldList, List<SessionCardItem> newList)
            : DiffUtil.Callback
        {
            public override int OldListSize => oldList.Count;
            public override int NewListSize => newList.Count;

            public override bool AreItemsTheSame(int oldItemPosition, int newItemPosition) =>
                oldList[oldItemPosition].Id == newList[newItemPosition].Id;

            public override bool AreContentsTheSame(int oldItemPosition, int newItemPosition) =>
                oldList[oldItemPosition].Equals(newList[newItemPosition]);
        }
    }

    private sealed class OpenDocumentResultCallback(RecordsFragment owner)
        : Java.Lang.Object, IActivityResultCallback
    {
        public void OnActivityResult(Java.Lang.Object? result)
        {
            if (result is ActivityResult activityResult)
                owner.HandleOpenDocumentResult(activityResult);
        }
    }

    private sealed class OpenMediaResultCallback(RecordsFragment owner)
        : Java.Lang.Object, IActivityResultCallback
    {
        public void OnActivityResult(Java.Lang.Object? result)
        {
            if (result is ActivityResult activityResult)
                owner.HandleOpenMediaResult(activityResult);
        }
    }

    private sealed class InlineProgress<T>(Action<T> onReport) : IProgress<T>
    {
        public void Report(T value) => onReport(value);
    }

    private sealed record MediaImportSnapshot(
        string FileTitle,
        string StatusText,
        bool IsIndeterminate,
        double Progress,
        bool IsCanceling);

    private sealed class MediaImportState(string fileTitle)
    {
        private readonly object gate = new();
        private readonly object ctsGate = new();
        private readonly CancellationTokenSource cts = new();
        private string fileTitle = fileTitle;
        private string statusText = L.T("正在准备识别模型…");
        private bool isIndeterminate = true;
        private double progress;
        private bool isCanceling;
        private bool ctsDisposed;
        private int completedFlag;
        private long lastUiNotifyMs;
        private int lastNotifiedPercent = -1;

        public CancellationToken Token => cts.Token;
        public bool IsCanceled { get { lock (gate) return isCanceling; } }

        public void SetTitle(string nextTitle, AndroidAppModel model)
        {
            if (string.IsNullOrWhiteSpace(nextTitle)) return;
            lock (gate)
            {
                if (fileTitle == nextTitle) return;
                fileTitle = nextTitle;
            }
            model.Ui(() => MediaImportUpdated?.Invoke());
        }

        public void Update(string nextStatus, bool indeterminate, double progress, AndroidAppModel model)
        {
            bool shouldNotify;
            lock (gate)
            {
                var modeChanged = isIndeterminate != indeterminate || statusText != nextStatus;
                statusText = nextStatus;
                isIndeterminate = indeterminate;
                this.progress = progress;

                var pct = indeterminate ? -1 : (int)Math.Round(Math.Clamp(progress, 0.0, 1.0) * 100.0);
                var now = SystemClock.ElapsedRealtime();
                shouldNotify = modeChanged
                    || pct != lastNotifiedPercent
                    || now - lastUiNotifyMs >= 150;
                if (shouldNotify)
                {
                    lastUiNotifyMs = now;
                    lastNotifiedPercent = pct;
                }
            }
            if (shouldNotify)
            {
                model.Ui(() => MediaImportUpdated?.Invoke());
            }
        }

        public void RequestCancel()
        {
            lock (gate)
            {
                isCanceling = true;
            }
            lock (ctsGate)
            {
                if (!ctsDisposed)
                {
                    try { cts.Cancel(); } catch { }
                }
            }
        }

        public bool TryMarkCompleted() => Interlocked.Exchange(ref completedFlag, 1) == 0;

        public void DisposeCts()
        {
            lock (ctsGate)
            {
                if (ctsDisposed) return;
                ctsDisposed = true;
                cts.Dispose();
            }
        }

        public MediaImportSnapshot Snapshot()
        {
            lock (gate)
            {
                return new MediaImportSnapshot(fileTitle, statusText, isIndeterminate, progress, isCanceling);
            }
        }
    }
}
