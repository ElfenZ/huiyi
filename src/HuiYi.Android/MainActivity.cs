using Android.App;
using Android.Content;
using Android.Content.PM;
using Android.Graphics;
using Android.OS;
using Android.Util;
using Android.Views;
using Android.Widget;
using AndroidX.Activity.Result;
using AndroidX.Activity.Result.Contract;
using AndroidX.AppCompat.App;
using AndroidX.Core.View;
using Google.Android.Material.BottomNavigation;
using Google.Android.Material.Card;
using HuiYi.App.Core;
using HuiYi.App.Platform;
using HuiYi.App.UI;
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
    private const string StateSetupLaunched = "setup_launched";

    private View? rootLayout;
    private View? topBar;
    private View? topBarDivider;
    private View? tabContainer;
    private View? bottomNavDivider;
    private TextView? toolbarTitle;
    private BottomNavigationView? bottomNav;
    private ActivityResultLauncher? setupLauncher;
    private EdgeToEdgeInsetsListener? insetsListener;
    private int currentTabId = Resource.Id.nav_meeting;
    private bool setupLaunched;
    private static bool keyStoreSelfTested;

    private AndroidAppModel Model => HuiYiApplication.CurrentModel;

    protected override void OnCreate(Bundle? savedInstanceState)
    {
        base.OnCreate(savedInstanceState);
        SetContentView(Resource.Layout.activity_main);

        setupLauncher = RegisterForActivityResult(
            new ActivityResultContracts.StartActivityForResult(),
            new SetupResultCallback(this));

        rootLayout = FindViewById<View>(Resource.Id.rootLayout);
        topBar = FindViewById<View>(Resource.Id.topBar);
        topBarDivider = FindViewById<View>(Resource.Id.topBarDivider);
        toolbarTitle = FindViewById<TextView>(Resource.Id.toolbarTitle);
        tabContainer = FindViewById<View>(Resource.Id.tabContainer);
        bottomNavDivider = FindViewById<View>(Resource.Id.bottomNavDivider);
        bottomNav = FindViewById<BottomNavigationView>(Resource.Id.bottomNav);

        if (rootLayout != null)
        {
            insetsListener = new EdgeToEdgeInsetsListener(this, topBar, tabContainer, bottomNav);
            ViewCompat.SetOnApplyWindowInsetsListener(rootLayout, insetsListener);
            ViewCompat.RequestApplyInsets(rootLayout);
        }

        if (savedInstanceState != null)
        {
            currentTabId = savedInstanceState.GetInt(StateSelectedTab, Resource.Id.nav_meeting);
            setupLaunched = savedInstanceState.GetBoolean(StateSetupLaunched, false);
        }

        if (bottomNav != null)
        {
            bottomNav.SelectedItemId = currentTabId;
            bottomNav.ItemSelected += OnNavItemSelected;
        }

        L.Changed += OnLanguageChanged;
        Model.StateChanged += OnModelStateChanged;
        Model.Toast += OnModelToast;
        ApplyLanguage();
        if (SupportFragmentManager.FindFragmentById(Resource.Id.tabContainer) == null)
        {
            ShowTab(currentTabId);
        }
        CoordinateChrome();
        RunKeyStoreSelfTestOnce();
        Log.Debug($"main: ready models={(Model.Models.Ready ? "ready" : "missing")} ai={Model.Ai.State}");

        if (!setupLaunched && (!Model.Settings.OnboardingDone || !Model.Models.Ready))
        {
            setupLaunched = true;
            OpenSetup();
        }
    }

    public void OpenSetup()
    {
        var intent = new Intent(this, typeof(SetupActivity));
        if (setupLauncher != null) setupLauncher.Launch(intent);
        else StartActivity(intent);
    }

    protected override void OnResume()
    {
        base.OnResume();
        ApplyLanguage();
    }

    protected override void OnSaveInstanceState(Bundle outState)
    {
        base.OnSaveInstanceState(outState);
        outState.PutInt(StateSelectedTab, currentTabId);
        outState.PutBoolean(StateSetupLaunched, setupLaunched);
    }

    protected override void OnDestroy()
    {
        L.Changed -= OnLanguageChanged;
        Model.StateChanged -= OnModelStateChanged;
        Model.Toast -= OnModelToast;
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
        CoordinateChrome();
    }

    private void OnLanguageChanged() => Model.Ui(ApplyLanguage);

    private void OnModelStateChanged() => Model.Ui(ApplyLanguage);

    private void OnModelToast(string message) => Model.Ui(() =>
    {
        if (IsDestroyed || IsFinishing || string.IsNullOrWhiteSpace(message)) return;
        Android.Widget.Toast.MakeText(this, message, ToastLength.Long)?.Show();
    });

    private void ApplyLanguage()
    {
        if (IsDestroyed || IsFinishing) return;

        if (toolbarTitle != null) toolbarTitle.Text = Brand.Name;
        if (bottomNav?.Menu is { } menu)
        {
            menu.FindItem(Resource.Id.nav_meeting)?.SetTitle(L.T("会议"));
            menu.FindItem(Resource.Id.nav_records)?.SetTitle(L.T("记录"));
            menu.FindItem(Resource.Id.nav_settings)?.SetTitle(L.T("设置"));
        }

        CoordinateChrome();

        if (!SupportFragmentManager.IsDestroyed)
        {
            var active = SupportFragmentManager.FindFragmentById(Resource.Id.tabContainer);
            if (active is LiveFragment live)
                live.RefreshLocalization();
            else if (active is RecordsFragment records)
                records.RefreshLocalization();
            else if (active is TabShellFragment shell)
                shell.RefreshText();
        }
    }

    private sealed class SetupResultCallback(MainActivity owner)
        : Java.Lang.Object, IActivityResultCallback
    {
        public void OnActivityResult(Java.Lang.Object? result)
        {
            owner.ApplyLanguage();
        }
    }

    private void ShowTab(int itemId)
    {
        var tag = itemId.ToString();
        Fragment fragment = itemId switch
        {
            var id when id == Resource.Id.nav_meeting =>
                SupportFragmentManager.FindFragmentByTag(tag) as LiveFragment ?? new LiveFragment(),
            var id when id == Resource.Id.nav_records =>
                SupportFragmentManager.FindFragmentByTag(tag) as RecordsFragment ?? new RecordsFragment(),
            _ =>
                SupportFragmentManager.FindFragmentByTag(tag) as TabShellFragment ?? TabShellFragment.Create(itemId),
        };

        SupportFragmentManager
            .BeginTransaction()
            .Replace(Resource.Id.tabContainer, fragment, tag)
            .Commit();
    }

    private void CoordinateChrome()
    {
        if (IsDestroyed || IsFinishing) return;

        var darkLiveChrome = currentTabId == Resource.Id.nav_meeting && Model.IsListening;
        if (topBar != null) topBar.Visibility = darkLiveChrome ? ViewStates.Gone : ViewStates.Visible;
        if (topBarDivider != null) topBarDivider.Visibility = darkLiveChrome ? ViewStates.Gone : ViewStates.Visible;

        var topBg = Color.ParseColor(darkLiveChrome ? "#1B1E2B" : "#F5F6FA");
        rootLayout?.SetBackgroundColor(topBg);
        tabContainer?.SetBackgroundColor(topBg);
        bottomNavDivider?.SetBackgroundColor(Color.ParseColor(darkLiveChrome ? "#2E3346" : "#E3E6EE"));

        insetsListener?.ApplyCurrentPadding(darkLiveChrome);

        if (Window != null)
        {
            if (!OperatingSystem.IsAndroidVersionAtLeast(35))
            {
#pragma warning disable CA1422
                Window.SetStatusBarColor(Color.ParseColor(darkLiveChrome ? "#1B1E2B" : "#FFFFFF"));
#pragma warning restore CA1422
            }
            var controller = WindowCompat.GetInsetsController(Window, Window.DecorView);
            if (controller != null)
            {
                controller.AppearanceLightStatusBars = !darkLiveChrome;
            }
        }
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

    private sealed class EdgeToEdgeInsetsListener(
        MainActivity owner,
        View? topBar,
        View? tabContainer,
        View? bottomNav)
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

        private int barLeft;
        private int barTop;
        private int barRight;
        private int barBottom;

        public WindowInsetsCompat? OnApplyWindowInsets(View? v, WindowInsetsCompat? insets)
        {
            if (insets == null) return insets;
            var bars = insets.GetInsets(WindowInsetsCompat.Type.SystemBars());
            if (bars == null) return insets;

            barLeft = bars.Left;
            barTop = bars.Top;
            barRight = bars.Right;
            barBottom = bars.Bottom;

            ApplyCurrentPadding(owner.currentTabId == Resource.Id.nav_meeting && owner.Model.IsListening);
            return insets;
        }

        public void ApplyCurrentPadding(bool darkLiveChrome)
        {
            topBar?.SetPadding(
                topBasePadLeft + barLeft,
                topBasePadTop + barTop,
                topBasePadRight + barRight,
                topBasePadBottom);

            tabContainer?.SetPadding(
                darkLiveChrome ? barLeft : 0,
                darkLiveChrome ? barTop : 0,
                darkLiveChrome ? barRight : 0,
                0);

            bottomNav?.SetPadding(
                navBasePadLeft + barLeft,
                navBasePadTop,
                navBasePadRight + barRight,
                navBasePadBottom + barBottom);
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
