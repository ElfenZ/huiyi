using Android.App;
using Android.Content;
using Android.Content.PM;
using Android.Graphics;
using Android.OS;
using Android.Runtime;
using Android.Text;
using Android.Views;
using Android.Widget;
using AndroidX.AppCompat.App;
using AndroidX.Core.View;
using Google.Android.Material.Button;
using Google.Android.Material.Card;
using Google.Android.Material.Dialog;
using Google.Android.Material.MaterialSwitch;
using HuiYi.App.Core;
using HuiYi.Localization;
using HuiYi.Sync;
using ColorStateList = Android.Content.Res.ColorStateList;
using Orientation = Android.Widget.Orientation;

namespace HuiYi.App.UI;

/// Configures WebDAV cloud sync (Nutstore / custom NAS), optional E2EE passphrase, connection testing, and manual sync.
[Activity(
    Name = "io.github.lingyichen.huiyi.UI.CloudSyncActivity",
    Exported = false,
    Theme = "@style/Theme.HuiYi",
    ConfigurationChanges = ConfigChanges.Orientation
        | ConfigChanges.ScreenSize
        | ConfigChanges.ScreenLayout
        | ConfigChanges.SmallestScreenSize)]
[Register("io.github.lingyichen.huiyi.UI.CloudSyncActivity")]
public sealed class CloudSyncActivity : AppCompatActivity
{
    private static readonly int ColorInk = Color.Rgb(0x1E, 0x22, 0x35);
    private static readonly int ColorMuted = Color.Rgb(0x64, 0x6B, 0x80);
    private static readonly int ColorLine = Color.Rgb(0xE3, 0xE6, 0xEE);
    private static readonly int ColorGround = Color.Rgb(0xF5, 0xF6, 0xFA);
    private static readonly int ColorPrimary = Color.Rgb(0x4F, 0x5B, 0xD5);
    private static readonly int ColorPrimarySoft = Color.Rgb(0xEC, 0xEE, 0xFC);
    private static readonly int ColorOnAir = Color.Rgb(0x22, 0xB0, 0x7D);
    private static readonly int ColorWarn = Color.Rgb(0xD9, 0x82, 0x2B);
    private static readonly int ColorDanger = Color.Rgb(0xD5, 0x48, 0x4D);

    private AndroidAppModel Model => HuiYiApplication.CurrentModel;

    private MaterialSwitch? enabledSwitch;
    private MaterialSwitch? autoSwitch;
    private TextView? statusText;
    private MaterialButton? syncNowBtn;

    private TextView? presetValue;
    private EditText? urlInput;
    private EditText? folderInput;
    private EditText? userInput;
    private EditText? passInput;
    private TextView? passHint;
    private MaterialSwitch? encryptSwitch;
    private LinearLayout? passphraseBox;
    private EditText? passphraseInput;
    private TextView? passphraseHint;
    private MaterialButton? saveBtn;
    private MaterialButton? clearBtn;
    private TextView? feedbackText;

    private string currentPreset = WebDavPresets.NutstoreId;
    private bool suppress;

    public static Intent CreateIntent(Context context) => new(context, typeof(CloudSyncActivity));

    protected override void OnCreate(Bundle? savedInstanceState)
    {
        base.OnCreate(savedInstanceState);
        BuildUi();
        LoadFromSettings();
    }

    protected override void OnStart()
    {
        base.OnStart();
        Model.StateChanged += OnModelChanged;
        RefreshStatus();
    }

    protected override void OnStop()
    {
        Model.StateChanged -= OnModelChanged;
        base.OnStop();
    }

    private void OnModelChanged() => Model.Ui(() =>
    {
        if (!IsFinishing && !IsDestroyed) RefreshStatus();
    });

    private int Dp(float value) => (int)Math.Round(value * Resources!.DisplayMetrics!.Density);

    private void BuildUi()
    {
        var dp = Resources!.DisplayMetrics!.Density;
        var root = new LinearLayout(this)
        {
            Orientation = Orientation.Vertical,
            LayoutParameters = new ViewGroup.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.MatchParent),
        };
        root.SetBackgroundColor(new Color(ColorGround));

        // Top app bar
        var topBar = new LinearLayout(this)
        {
            Orientation = Orientation.Horizontal,
            LayoutParameters = new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent),
        };
        topBar.SetGravity(GravityFlags.CenterVertical);
        topBar.SetBackgroundColor(Color.White);
        topBar.SetPadding(Dp(8), Dp(10), Dp(16), Dp(10));

        var backBtn = new ImageButton(this)
        {
            LayoutParameters = new LinearLayout.LayoutParams(Dp(40), Dp(40)),
            ContentDescription = L.T("返回"),
        };
        backBtn.SetBackgroundColor(Color.Transparent);
        backBtn.SetImageResource(Resource.Drawable.ic_arrow_back);
        backBtn.Click += (_, _) => Finish();
        topBar.AddView(backBtn);

        var title = new TextView(this)
        {
            Text = L.T("云同步"),
            TextSize = 18f,
            LayoutParameters = new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 1f),
        };
        title.SetTypeface(null, TypefaceStyle.Bold);
        title.SetTextColor(new Color(ColorInk));
        title.SetPadding(Dp(8), 0, 0, 0);
        topBar.AddView(title);

        root.AddView(topBar);
        root.AddView(MakeDivider());

        // Apply system status-bar inset to topBar
        ViewCompat.SetOnApplyWindowInsetsListener(root, new InsetListener(topBar, Dp(10)));

        var scroll = new ScrollView(this)
        {
            LayoutParameters = new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, 0, 1f),
        };
        var body = new LinearLayout(this)
        {
            Orientation = Orientation.Vertical,
            LayoutParameters = new ViewGroup.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent),
        };
        body.SetPadding(Dp(16), Dp(14), Dp(16), Dp(32));

        // Card 1: Status & Switches
        var (card1, c1) = MakeCard(dp, L.T("多端云同步"));
        enabledSwitch = AddSwitchRow(c1, L.T("开启云同步"), L.T("Windows 与 Android 免费共享会议记录、词库与模板"));
        enabledSwitch.CheckedChange += (_, args) => OnEnabledToggled(args.IsChecked);

        c1.AddView(MakeDivider(Dp(4)));
        autoSwitch = AddSwitchRow(c1, L.T("启动与会议结束后自动同步"), L.T("仅在非录制状态静默增量同步"));
        autoSwitch.CheckedChange += (_, args) =>
        {
            if (suppress) return;
            Model.Settings.Sync.AutoSync = args.IsChecked;
            Model.SaveSettings();
        };

        c1.AddView(MakeDivider(Dp(4)));
        statusText = new TextView(this) { TextSize = 13f };
        statusText.SetTextColor(new Color(ColorMuted));
        statusText.SetPadding(0, Dp(8), 0, Dp(8));
        c1.AddView(statusText);

        syncNowBtn = new MaterialButton(this)
        {
            Text = L.T("立即同步"),
            LayoutParameters = new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent),
        };
        syncNowBtn.CornerRadius = Dp(10);
        syncNowBtn.BackgroundTintList = ColorStateList.ValueOf(new Color(ColorPrimarySoft));
        syncNowBtn.SetTextColor(new Color(ColorPrimary));
        syncNowBtn.Click += async (_, _) => await RunSyncAsync();
        c1.AddView(syncNowBtn);
        body.AddView(card1);

        // Card 2: WebDAV Configuration
        var (card2, c2) = MakeCard(dp, L.T("WebDAV 同步配置"));
        ((LinearLayout.LayoutParams)card2.LayoutParameters!).TopMargin = Dp(12);

        // Preset row
        var presetRow = new LinearLayout(this)
        {
            Orientation = Orientation.Horizontal,
            LayoutParameters = new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent),
        };
        presetRow.SetGravity(GravityFlags.CenterVertical);
        presetRow.SetPadding(0, Dp(6), 0, Dp(8));
        var presetLabel = new TextView(this)
        {
            Text = L.T("服务类型"),
            TextSize = 14f,
            LayoutParameters = new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 1f),
        };
        presetLabel.SetTypeface(null, TypefaceStyle.Bold);
        presetLabel.SetTextColor(new Color(ColorInk));
        presetValue = new TextView(this) { TextSize = 13.5f };
        presetValue.SetTextColor(new Color(ColorPrimary));
        presetValue.SetTypeface(null, TypefaceStyle.Bold);
        presetRow.AddView(presetLabel);
        presetRow.AddView(presetValue);
        presetRow.Click += (_, _) => ShowPresetPicker();
        c2.AddView(presetRow);

        urlInput = AddField(c2, L.T("服务器地址"), "https://dav.jianguoyun.com/dav/", InputTypes.ClassText | InputTypes.TextVariationUri);
        folderInput = AddField(c2, L.T("同步目录"), "HuiYiSync", InputTypes.ClassText);
        userInput = AddField(c2, L.T("账号"), "example@qq.com", InputTypes.ClassText | InputTypes.TextVariationEmailAddress);
        passInput = AddField(c2, L.T("应用密码"), L.T("坚果云第三方应用密码"), InputTypes.ClassText | InputTypes.TextVariationPassword);

        passHint = new TextView(this) { TextSize = 12f };
        passHint.SetTextColor(new Color(ColorMuted));
        passHint.SetPadding(0, Dp(2), 0, Dp(8));
        c2.AddView(passHint);

        encryptSwitch = AddSwitchRow(c2, L.T("端到端加密"), L.T("本地加密后再上传，云盘无法读取内容"));
        encryptSwitch.CheckedChange += (_, args) =>
        {
            if (passphraseBox != null)
                passphraseBox.Visibility = args.IsChecked ? ViewStates.Visible : ViewStates.Gone;
            RefreshHints();
        };

        passphraseBox = new LinearLayout(this)
        {
            Orientation = Orientation.Vertical,
            Visibility = ViewStates.Gone,
            LayoutParameters = new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent),
        };
        passphraseInput = AddField(passphraseBox, L.T("加密口令"), L.T("所有设备填写相同口令"), InputTypes.ClassText | InputTypes.TextVariationPassword);
        passphraseHint = new TextView(this) { TextSize = 12f };
        passphraseHint.SetTextColor(new Color(ColorMuted));
        passphraseHint.SetPadding(0, Dp(2), 0, Dp(6));
        passphraseBox.AddView(passphraseHint);
        c2.AddView(passphraseBox);

        var btnRow = new LinearLayout(this)
        {
            Orientation = Orientation.Horizontal,
            LayoutParameters = new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent),
        };
        btnRow.SetPadding(0, Dp(12), 0, 0);

        clearBtn = new MaterialButton(this)
        {
            Text = L.T("清除凭据"),
            LayoutParameters = new LinearLayout.LayoutParams(ViewGroup.LayoutParams.WrapContent, ViewGroup.LayoutParams.WrapContent),
        };
        clearBtn.CornerRadius = Dp(10);
        clearBtn.BackgroundTintList = ColorStateList.ValueOf(new Color(ColorGround));
        clearBtn.SetTextColor(new Color(ColorDanger));
        clearBtn.Click += (_, _) => OnClearClicked();
        btnRow.AddView(clearBtn);

        var spacer = new View(this) { LayoutParameters = new LinearLayout.LayoutParams(Dp(10), 1) };
        btnRow.AddView(spacer);

        saveBtn = new MaterialButton(this)
        {
            Text = L.T("保存并测试连接"),
            LayoutParameters = new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 1f),
        };
        saveBtn.CornerRadius = Dp(10);
        saveBtn.BackgroundTintList = ColorStateList.ValueOf(new Color(ColorPrimary));
        saveBtn.SetTextColor(Color.White);
        saveBtn.Click += async (_, _) => await OnSaveAndTestAsync();
        btnRow.AddView(saveBtn);
        c2.AddView(btnRow);

        feedbackText = new TextView(this)
        {
            TextSize = 12.5f,
            Visibility = ViewStates.Gone,
        };
        feedbackText.SetPadding(0, Dp(10), 0, 0);
        c2.AddView(feedbackText);

        var helper = new TextView(this)
        {
            Text = L.T("开启同步前需先填写完整信息并测试连接。仅同步已结束的会议记录、分组、词库和自定义模板；API key 与临时录音不会上传。密码加密保存在本机，不会出现在日志和导出文件里。"),
            TextSize = 12f,
        };
        helper.SetTextColor(new Color(ColorMuted));
        helper.SetPadding(0, Dp(10), 0, 0);
        c2.AddView(helper);

        body.AddView(card2);
        scroll.AddView(body);
        root.AddView(scroll);
        SetContentView(root);
    }

    private (MaterialCardView Card, LinearLayout Content) MakeCard(float dp, string header)
    {
        var card = new MaterialCardView(this)
        {
            LayoutParameters = new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent),
            Radius = 14 * dp,
            CardElevation = 0,
            StrokeWidth = (int)Math.Max(1, dp),
            StrokeColor = ColorLine,
        };
        card.SetCardBackgroundColor(Color.White);
        var box = new LinearLayout(this)
        {
            Orientation = Orientation.Vertical,
            LayoutParameters = new ViewGroup.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent),
        };
        box.SetPadding(Dp(16), Dp(14), Dp(16), Dp(14));
        var h = new TextView(this) { Text = header, TextSize = 12.5f };
        h.SetTypeface(null, TypefaceStyle.Bold);
        h.SetTextColor(new Color(ColorPrimary));
        h.SetPadding(0, 0, 0, Dp(8));
        box.AddView(h);
        card.AddView(box);
        return (card, box);
    }

    private View MakeDivider(int verticalMargin = 0)
    {
        var v = new View(this);
        var lp = new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, Math.Max(1, Dp(0.8f)));
        lp.TopMargin = verticalMargin;
        lp.BottomMargin = verticalMargin;
        v.LayoutParameters = lp;
        v.SetBackgroundColor(new Color(ColorLine));
        return v;
    }

    private MaterialSwitch AddSwitchRow(LinearLayout parent, string title, string sub)
    {
        var row = new LinearLayout(this)
        {
            Orientation = Orientation.Horizontal,
            LayoutParameters = new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent),
        };
        row.SetGravity(GravityFlags.CenterVertical);
        row.SetPadding(0, Dp(6), 0, Dp(6));

        var left = new LinearLayout(this)
        {
            Orientation = Orientation.Vertical,
            LayoutParameters = new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 1f),
        };
        left.SetPadding(0, 0, Dp(12), 0);
        var t = new TextView(this) { Text = title, TextSize = 14.5f };
        t.SetTypeface(null, TypefaceStyle.Bold);
        t.SetTextColor(new Color(ColorInk));
        var s = new TextView(this) { Text = sub, TextSize = 12f };
        s.SetTextColor(new Color(ColorMuted));
        left.AddView(t);
        left.AddView(s);

        var sw = new MaterialSwitch(this);
        row.AddView(left);
        row.AddView(sw);
        parent.AddView(row);
        return sw;
    }

    private EditText AddField(LinearLayout parent, string label, string hint, InputTypes inputType)
    {
        var lbl = new TextView(this) { Text = label, TextSize = 13f };
        lbl.SetTypeface(null, TypefaceStyle.Bold);
        lbl.SetTextColor(new Color(ColorInk));
        lbl.SetPadding(0, Dp(8), 0, Dp(4));
        parent.AddView(lbl);

        var edit = new EditText(this)
        {
            Hint = hint,
            InputType = inputType,
            TextSize = 14f,
            LayoutParameters = new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent),
        };
        edit.SetSingleLine(true);
        edit.SetTextColor(new Color(ColorInk));
        edit.SetHintTextColor(new Color(ColorMuted));
        edit.SetPadding(Dp(12), Dp(10), Dp(12), Dp(10));
        edit.Background = LiveNotesViewBuilder.MakeRounded(ColorGround, Dp(8));
        parent.AddView(edit);
        return edit;
    }

    private void LoadFromSettings()
    {
        suppress = true;
        var cfg = Model.Settings.Sync;
        currentPreset = string.IsNullOrWhiteSpace(cfg.Preset) ? WebDavPresets.NutstoreId : cfg.Preset;
        if (enabledSwitch != null) enabledSwitch.Checked = cfg.Enabled;
        if (autoSwitch != null) autoSwitch.Checked = cfg.AutoSync;
        if (urlInput != null) urlInput.Text = string.IsNullOrWhiteSpace(cfg.ServerUrl) ? WebDavPresets.NutstoreUrl : cfg.ServerUrl;
        if (folderInput != null) folderInput.Text = cfg.NormalizedFolder();
        if (userInput != null) userInput.Text = cfg.Username;
        if (encryptSwitch != null) encryptSwitch.Checked = cfg.EncryptEnabled;
        if (passphraseBox != null) passphraseBox.Visibility = cfg.EncryptEnabled ? ViewStates.Visible : ViewStates.Gone;
        suppress = false;

        RefreshPresetLabel();
        RefreshHints();
        RefreshStatus();
    }

    private void RefreshPresetLabel()
    {
        if (presetValue == null) return;
        presetValue.Text = currentPreset == WebDavPresets.NutstoreId
            ? L.T("坚果云（免费推荐）") + " ▾"
            : L.T("自定义 WebDAV（NAS / Alist / Nextcloud）") + " ▾";
    }

    private void RefreshHints()
    {
        if (passHint != null)
        {
            var hasPass = !string.IsNullOrEmpty(SyncSecrets.ReadPassword());
            passHint.Text = hasPass
                ? L.T("应用密码已加密保存，留空则保持不变")
                : L.T("坚果云请填写「第三方应用管理」生成的专用应用密码");
        }
        if (passphraseHint != null)
        {
            var hasPhrase = !string.IsNullOrEmpty(SyncSecrets.ReadPassphrase());
            passphraseHint.Text = hasPhrase
                ? L.T("加密口令已加密保存，留空则保持不变。多台设备必须填写完全相同的口令。")
                : L.T("所有设备必须填写完全相同的口令；忘记口令将无法解密云端历史数据。");
        }
    }

    private void RefreshStatus()
    {
        var cfg = Model.Settings.Sync;
        var st = Model.Sync.Status;
        if (statusText != null)
        {
            statusText.Text = SyncText.FormatStatus(cfg, st);
            statusText.SetTextColor(new Color(st.State switch
            {
                SyncState.Succeeded => ColorOnAir,
                SyncState.Failed => ColorWarn,
                _ => ColorMuted,
            }));
        }
        if (syncNowBtn != null)
            syncNowBtn.Enabled = cfg.Enabled && st.State != SyncState.Syncing;
    }

    private void ShowFeedback(string text, int color)
    {
        if (feedbackText == null) return;
        feedbackText.Text = text;
        feedbackText.SetTextColor(new Color(color));
        feedbackText.Visibility = ViewStates.Visible;
    }

    private void ShowPresetPicker()
    {
        var labels = new[]
        {
            L.T("坚果云（免费推荐）"),
            L.T("自定义 WebDAV（NAS / Alist / Nextcloud）"),
        };
        var selected = currentPreset == WebDavPresets.NutstoreId ? 0 : 1;
        new MaterialAlertDialogBuilder(this)
            .SetTitle(L.T("服务类型"))!
            .SetSingleChoiceItems(labels, selected, (sender, args) =>
            {
                currentPreset = args.Which == 0 ? WebDavPresets.NutstoreId : WebDavPresets.CustomId;
                if (currentPreset == WebDavPresets.NutstoreId && urlInput != null)
                    urlInput.Text = WebDavPresets.NutstoreUrl;
                RefreshPresetLabel();
                (sender as AndroidX.AppCompat.App.AlertDialog)?.Dismiss();
            })!
            .SetNegativeButton(L.T("取消"), (_, _) => { })!
            .Show();
    }

    private SyncSettings ReadDraft() => new()
    {
        Enabled = enabledSwitch?.Checked == true,
        Preset = currentPreset,
        ServerUrl = urlInput?.Text?.Trim() ?? "",
        RemoteFolder = folderInput?.Text?.Trim() ?? "HuiYiSync",
        Username = userInput?.Text?.Trim() ?? "",
        AutoSync = autoSwitch?.Checked == true,
        EncryptEnabled = encryptSwitch?.Checked == true,
        DeviceId = Model.Settings.Sync.EnsureDeviceId(),
    };

    private void ApplyDraft(SyncSettings draft, string password, string? passphrase, bool enable)
    {
        var cfg = Model.Settings.Sync;
        cfg.Preset = draft.Preset;
        cfg.ServerUrl = draft.NormalizedServerUrl();
        cfg.RemoteFolder = draft.NormalizedFolder();
        cfg.Username = draft.Username.Trim();
        cfg.AutoSync = draft.AutoSync;
        cfg.EncryptEnabled = draft.EncryptEnabled;
        cfg.Enabled = enable;
        cfg.EnsureDeviceId();
        SyncSecrets.SavePassword(password);
        if (cfg.EncryptEnabled && !string.IsNullOrWhiteSpace(passphrase))
            SyncSecrets.SavePassphrase(passphrase);
        else if (!cfg.EncryptEnabled)
            SyncSecrets.RemovePassphrase();

        if (passInput != null) passInput.Text = "";
        if (passphraseInput != null) passphraseInput.Text = "";
        if (urlInput != null) urlInput.Text = cfg.ServerUrl;
        if (folderInput != null) folderInput.Text = cfg.RemoteFolder;
        Model.SaveSettings();
        RefreshHints();
        RefreshStatus();
    }

    private void OnEnabledToggled(bool wantOn)
    {
        if (suppress) return;
        if (!wantOn)
        {
            Model.Settings.Sync.Enabled = false;
            Model.SaveSettings();
            RefreshStatus();
            return;
        }

        var draft = ReadDraft();
        var pwd = string.IsNullOrWhiteSpace(passInput?.Text) ? SyncSecrets.ReadPassword() : passInput!.Text!.Trim();
        var phrase = string.IsNullOrWhiteSpace(passphraseInput?.Text) ? SyncSecrets.ReadPassphrase() : passphraseInput!.Text!.Trim();
        var check = draft.Validate(pwd, phrase);
        if (!check.Ok)
        {
            suppress = true;
            if (enabledSwitch != null) enabledSwitch.Checked = false;
            suppress = false;
            ShowFeedback(SyncText.ValidationMessage(check.Error), ColorWarn);
            return;
        }

        ApplyDraft(draft, pwd!, phrase, enable: true);
        ShowFeedback(L.T("已开启云同步，正在同步…"), ColorOnAir);
        _ = RunSyncAsync();
    }

    private async Task OnSaveAndTestAsync()
    {
        var draft = ReadDraft();
        var pwd = string.IsNullOrWhiteSpace(passInput?.Text) ? SyncSecrets.ReadPassword() : passInput!.Text!.Trim();
        var phrase = string.IsNullOrWhiteSpace(passphraseInput?.Text) ? SyncSecrets.ReadPassphrase() : passphraseInput!.Text!.Trim();
        var check = draft.Validate(pwd, phrase);
        if (!check.Ok)
        {
            ShowFeedback(SyncText.ValidationMessage(check.Error), ColorWarn);
            return;
        }

        if (saveBtn != null) saveBtn.Enabled = false;
        if (syncNowBtn != null) syncNowBtn.Enabled = false;
        ShowFeedback(L.T("正在测试连接…"), ColorMuted);
        try
        {
            var test = await Model.Sync.TestConnectionAsync(draft, pwd, phrase);
            if (!test.Ok)
            {
                ShowFeedback(SyncText.FailureMessage(test.Failure), ColorWarn);
                return;
            }

            ApplyDraft(draft, pwd!, phrase, enable: true);
            suppress = true;
            if (enabledSwitch != null) enabledSwitch.Checked = true;
            suppress = false;
            ShowFeedback(L.T("连接成功，已开启云同步，正在首次同步…"), ColorOnAir);
            await RunSyncAsync();
        }
        finally
        {
            if (saveBtn != null) saveBtn.Enabled = true;
            RefreshStatus();
        }
    }

    private async Task RunSyncAsync()
    {
        if (syncNowBtn != null) syncNowBtn.Enabled = false;
        RefreshStatus();
        var res = await Model.Sync.SyncNowAsync();
        RefreshStatus();
        if (res.Ok)
            ShowFeedback(SyncText.FormatStatus(Model.Settings.Sync, Model.Sync.Status), ColorOnAir);
        else
            ShowFeedback(SyncText.FailureMessage(res.Failure), ColorWarn);
    }

    private void OnClearClicked()
    {
        new MaterialAlertDialogBuilder(this)
            .SetTitle(L.T("清除云同步配置？"))!
            .SetMessage(L.T("仅清除本机保存的同步账号与密码，不会删除本地或云端已有的会议记录。"))!
            .SetNegativeButton(L.T("取消"), (_, _) => { })!
            .SetPositiveButton(L.T("清除"), (_, _) =>
            {
                SyncSecrets.RemovePassword();
                SyncSecrets.RemovePassphrase();
                var cfg = Model.Settings.Sync;
                cfg.Enabled = false;
                cfg.Username = "";
                cfg.EncryptEnabled = false;
                Model.SaveSettings();
                if (feedbackText != null) feedbackText.Visibility = ViewStates.Gone;
                LoadFromSettings();
            })!
            .Show();
    }

    private sealed class InsetListener(View topBar, int baseTopPad) : Java.Lang.Object, IOnApplyWindowInsetsListener
    {
        public WindowInsetsCompat? OnApplyWindowInsets(View? v, WindowInsetsCompat? insets)
        {
            if (insets != null)
            {
                var bars = insets.GetInsets(WindowInsetsCompat.Type.SystemBars());
                if (bars != null)
                    topBar.SetPadding(topBar.PaddingLeft, baseTopPad + bars.Top, topBar.PaddingRight, topBar.PaddingBottom);
            }
            return insets;
        }
    }
}
