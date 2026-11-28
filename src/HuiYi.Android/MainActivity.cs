using Android.App;
using Android.Content.PM;
using Android.Graphics;
using Android.OS;
using Android.Util;
using Android.Views;
using Android.Widget;
using AndroidX.AppCompat.App;
using AndroidX.Core.View;
using Google.Android.Material.BottomNavigation;
using Google.Android.Material.Card;
using HuiYi.App.Core;
using HuiYi.App.Platform;
using HuiYi.Localization;
using Fragment = AndroidX.Fragment.App.Fragment;

namespace HuiYi.App;

[Activity(
    Name = "io.github.lingyichen.huiyi.MainActivity",
    MainLauncher = true,
    Exported = true,
    Theme = "@style/Theme.HuiYi",
    ConfigurationChanges = ConfigChanges.Orientation
        | ConfigChanges.ScreenSize
        | ConfigChanges.ScreenLayout
        | ConfigChanges.SmallestScreenSize)]
public sealed class MainActivity : AppCompatActivity
{
    private const string StateSelectedTab = "selected_tab";

    private TextView? toolbarTitle;
    private BottomNavigationView? bottomNav;
    private int currentTabId = Resource.Id.nav_meeting;
    private static bool keyStoreSelfTested;

    private AndroidAppModel Model => HuiYiApplication.CurrentModel;

    protected override void OnCreate(Bundle? savedInstanceState)
    {
        base.OnCreate(savedInstanceState);
        SetContentView(Resource.Layout.activity_main);

        var topBar = FindViewById<View>(Resource.Id.topBar);
        toolbarTitle = FindViewById<TextView>(Resource.Id.toolbarTitle);
        bottomNav = FindViewById<BottomNavigationView>(Resource.Id.bottomNav);
        var root = FindViewById<View>(Resource.Id.rootLayout);

        if (root != null)
        {
            ViewCompat.SetOnApplyWindowInsetsListener(root, new EdgeToEdgeInsetsListener(topBar, bottomNav));
            ViewCompat.RequestApplyInsets(root);
        }

        if (savedInstanceState != null)
        {
            currentTabId = savedInstanceState.GetInt(StateSelectedTab, Resource.Id.nav_meeting);
        }

        if (bottomNav != null)
        {
            bottomNav.SelectedItemId = currentTabId;
            bottomNav.ItemSelected += OnNavItemSelected;
        }

        L.Changed += OnLanguageChanged;
        ApplyLanguage();
        if (SupportFragmentManager.FindFragmentById(Resource.Id.tabContainer) == null)
        {
            ShowTab(currentTabId);
        }
        RunKeyStoreSelfTestOnce();
        Log.Debug($"main: ready models={(Model.Models.Ready ? "ready" : "missing")} ai={Model.Ai.State}");
    }

    protected override void OnSaveInstanceState(Bundle outState)
    {
        base.OnSaveInstanceState(outState);
        outState.PutInt(StateSelectedTab, currentTabId);
    }

    protected override void OnDestroy()
    {
        L.Changed -= OnLanguageChanged;
        if (bottomNav != null) bottomNav.ItemSelected -= OnNavItemSelected;
        base.OnDestroy();
    }

    private void OnNavItemSelected(object? sender, BottomNavigationView.ItemSelectedEventArgs e)
    {
        e.Handled = true;
        if (currentTabId == e.Item.ItemId && SupportFragmentManager.FindFragmentById(Resource.Id.tabContainer) != null)
            return;

        currentTabId = e.Item.ItemId;
        ShowTab(currentTabId);
    }

    private void OnLanguageChanged() => Model.Ui(ApplyLanguage);

    private void ApplyLanguage()
    {
        if (toolbarTitle != null) toolbarTitle.Text = Brand.Name;
        if (bottomNav?.Menu is { } menu)
        {
            menu.FindItem(Resource.Id.nav_meeting)?.SetTitle(L.T("会议"));
            menu.FindItem(Resource.Id.nav_records)?.SetTitle(L.T("记录"));
            menu.FindItem(Resource.Id.nav_settings)?.SetTitle(L.T("设置"));
        }

        if (SupportFragmentManager.FindFragmentById(Resource.Id.tabContainer) is TabShellFragment shell)
            shell.RefreshText();
    }

    private void ShowTab(int itemId)
    {
        var tag = itemId.ToString();
        var fragment = SupportFragmentManager.FindFragmentByTag(tag) as TabShellFragment
            ?? TabShellFragment.Create(itemId);

        SupportFragmentManager
            .BeginTransaction()
            .Replace(Resource.Id.tabContainer, fragment, tag)
            .Commit();
    }

    private void RunKeyStoreSelfTestOnce()
    {
        if (keyStoreSelfTested) return;
        keyStoreSelfTested = true;
        if (AIKey.Backend is AndroidKeyStore ks)
        {
            Task.Run(() => ks.RunSelfTest());
        }
    }

    private sealed class EdgeToEdgeInsetsListener(View? topBar, View? bottomNav)
        : Java.Lang.Object, IOnApplyWindowInsetsListener
    {
        private readonly int topBasePadTop = topBar?.PaddingTop ?? 0;
        private readonly int topBasePadLeft = topBar?.PaddingLeft ?? 0;
        private readonly int topBasePadRight = topBar?.PaddingRight ?? 0;
        private readonly int topBasePadBottom = topBar?.PaddingBottom ?? 0;
        private readonly int navBasePadBottom = bottomNav?.PaddingBottom ?? 0;
        private readonly int navBasePadLeft = bottomNav?.PaddingLeft ?? 0;
        private readonly int navBasePadRight = bottomNav?.PaddingRight ?? 0;
        private readonly int navBasePadTop = bottomNav?.PaddingTop ?? 0;

        public WindowInsetsCompat? OnApplyWindowInsets(View? v, WindowInsetsCompat? insets)
        {
            if (insets == null) return insets;
            var bars = insets.GetInsets(WindowInsetsCompat.Type.SystemBars());
            if (bars == null) return insets;

            topBar?.SetPadding(
                topBasePadLeft + bars.Left,
                topBasePadTop + bars.Top,
                topBasePadRight + bars.Right,
                topBasePadBottom);

            bottomNav?.SetPadding(
                navBasePadLeft + bars.Left,
                navBasePadTop,
                navBasePadRight + bars.Right,
                navBasePadBottom + bars.Bottom);

            return insets;
        }
    }

    public sealed class TabShellFragment : Fragment
    {
        private const string ArgTabId = "tab_id";
        private TextView? titleView;
        private TextView? subtitleView;
        private TextView? statusView;

        public static TabShellFragment Create(int tabId)
        {
            var args = new Bundle();
            args.PutInt(ArgTabId, tabId);
            return new TabShellFragment { Arguments = args };
        }

        public override View OnCreateView(LayoutInflater inflater, ViewGroup? container, Bundle? savedInstanceState)
        {
            var ctx = RequireContext();
            var dp = (int)TypedValue.ApplyDimension(ComplexUnitType.Dip, 1, ctx.Resources!.DisplayMetrics!);

            var scroll = new ScrollView(ctx);
            var wrapper = new LinearLayout(ctx) { Orientation = Orientation.Vertical };
            wrapper.SetPadding(16 * dp, 20 * dp, 16 * dp, 20 * dp);

            var card = new MaterialCardView(ctx)
            {
                Radius = 14f * dp,
                CardElevation = 0f,
                StrokeWidth = dp,
                StrokeColor = Color.ParseColor("#E3E6EE"),
            };
            card.SetCardBackgroundColor(Color.White);

            var body = new LinearLayout(ctx) { Orientation = Orientation.Vertical };
            body.SetPadding(20 * dp, 20 * dp, 20 * dp, 20 * dp);

            titleView = new TextView(ctx)
            {
                TextSize = 20f,
            };
            titleView.SetTextColor(Color.ParseColor("#1E2235"));
            titleView.SetTypeface(Typeface.DefaultBold, TypefaceStyle.Bold);

            subtitleView = new TextView(ctx)
            {
                TextSize = 14f,
            };
            subtitleView.SetTextColor(Color.ParseColor("#646B80"));
            subtitleView.SetPadding(0, 8 * dp, 0, 0);

            statusView = new TextView(ctx)
            {
                TextSize = 13f,
            };
            statusView.SetTextColor(Color.ParseColor("#4F5BD5"));
            statusView.SetPadding(0, 14 * dp, 0, 0);

            body.AddView(titleView);
            body.AddView(subtitleView);
            body.AddView(statusView);
            card.AddView(body);
            wrapper.AddView(card);
            scroll.AddView(wrapper);

            RefreshText();
            return scroll;
        }

        public void RefreshText()
        {
            if (titleView == null || subtitleView == null || statusView == null) return;
            var model = HuiYiApplication.CurrentModel;
            var tabId = Arguments?.GetInt(ArgTabId, Resource.Id.nav_meeting) ?? Resource.Id.nav_meeting;

            if (tabId == Resource.Id.nav_records)
            {
                titleView.Text = L.T("会议记录");
                subtitleView.Text = model.Store.All.Count == 0
                    ? L.T("还没有会议记录")
                    : L.F("会议 {0}", model.Store.All.Count);
                statusView.Text = L.T("全部");
            }
            else if (tabId == Resource.Id.nav_settings)
            {
                titleView.Text = L.T("设置");
                subtitleView.Text = model.Ai.Describe;
                statusView.Text = model.Ai.HasKey
                    ? L.T("已保存")
                    : L.T("尚未下载");
            }
            else
            {
                titleView.Text = L.T("会议");
                subtitleView.Text = Brand.Tagline;
                statusView.Text = model.Models.Ready
                    ? L.T("✓ 模型已就绪")
                    : L.T("尚未下载");
                statusView.SetTextColor(Color.ParseColor(model.Models.Ready ? "#22B07D" : "#4F5BD5"));
            }
        }
    }
}
