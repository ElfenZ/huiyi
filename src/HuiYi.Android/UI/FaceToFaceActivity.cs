using Android;
using Android.App;
using Android.Content;
using Android.Content.PM;
using Android.Graphics;
using Android.Graphics.Drawables;
using Android.OS;
using Android.Runtime;
using Android.Views;
using Android.Widget;
using AndroidX.AppCompat.App;
using AndroidX.Core.Content;
using HuiYi.App.Core;
using HuiYi.Localization;
using HuiYi.Speak;
using HuiYi.Speech;
using Orientation = Android.Widget.Orientation;

namespace HuiYi.App.UI;

/// 面对面翻译: the desktop's 同声传译 for two people at one phone. Hold my button and speak: the
/// translation is said out loud for the other person; they hold theirs and the phone answers in my
/// language. Android lets no app speak into another app's microphone, so this is the phone's way
/// (README › 安卓端).
[Activity(
    Name = "io.github.lingyichen.huiyi.UI.FaceToFaceActivity",
    Exported = false,
    Theme = "@style/Theme.HuiYi",
    ConfigurationChanges = ConfigChanges.Orientation
        | ConfigChanges.ScreenSize
        | ConfigChanges.ScreenLayout
        | ConfigChanges.SmallestScreenSize)]
[Register("io.github.lingyichen.huiyi.UI.FaceToFaceActivity")]
public sealed class FaceToFaceActivity : AppCompatActivity
{
    private static readonly int ColorInk = Color.Rgb(0x1E, 0x22, 0x35);
    private static readonly int ColorMuted = Color.Rgb(0x64, 0x6B, 0x80);
    private static readonly int ColorFaint = Color.Rgb(0x9A, 0xA1, 0xB2);
    private static readonly int ColorLine = Color.Rgb(0xE3, 0xE6, 0xEE);
    private static readonly int ColorGround = Color.Rgb(0xF5, 0xF6, 0xFA);
    private static readonly int ColorPrimary = Color.Rgb(0x4F, 0x5B, 0xD5);
    private static readonly int ColorPrimaryDark = Color.Rgb(0x3E, 0x49, 0xB8);
    private static readonly int ColorPrimarySoft = Color.Rgb(0xEC, 0xEE, 0xFC);
    private static readonly int ColorTeal = Color.Rgb(0x17, 0x9C, 0x86);
    private static readonly int ColorTealDark = Color.Rgb(0x10, 0x7E, 0x6C);
    private static readonly int ColorWarnInk = Color.Rgb(0xA4, 0x62, 0x10);
    private const int MicRequest = 41;

    /// "Hold to talk" in the other person's language: their button speaks to them, not to me.
    private static readonly Dictionary<string, string> HoldToTalk = new()
    {
        ["zh-CN"] = "按住说话",
        ["zh-TW"] = "按住說話",
        ["en"] = "Hold to talk",
        ["ja"] = "押したまま話す",
        ["ko"] = "누른 채로 말하기",
        ["ru"] = "Удерживайте и говорите",
        ["es"] = "Mantén pulsado para hablar",
        ["fr"] = "Maintenez pour parler",
        ["de"] = "Gedrückt halten und sprechen",
        ["pt"] = "Segure para falar",
    };

    private AndroidAppModel Model => HuiYiApplication.CurrentModel;

    private LinearLayout? conversation;
    private ScrollView? scroll;
    private TextView? emptyHint, statusText, theirChip, modelHint, mineTitle, mineSub, theirTitle, theirSub;
    private LinearLayout? mineBtn, theirBtn;
    private bool held;
    /// The turn being recorded or translated: mine (true) or theirs (false).
    private bool turnIsMine;

    public static Intent CreateIntent(Context context) => new(context, typeof(FaceToFaceActivity));

    private string Mine => Languages.MyLanguage(AndroidAppModel.SystemLanguages());

    /// The other person's language: the 同声传译 target when one is chosen, else the usual opposite of mine.
    private string Theirs
    {
        get
        {
            var t = SpeakEngine.ResolveTarget(Model.Settings.SpeakTarget, null, AndroidAppModel.SystemLanguages());
            return Languages.SameLanguage(t, Mine) ? (Mine.StartsWith("zh") ? "en" : "zh-CN") : t;
        }
    }

    protected override void OnCreate(Bundle? savedInstanceState)
    {
        base.OnCreate(savedInstanceState);
        Window?.AddFlags(WindowManagerFlags.KeepScreenOn);
        BuildUi();
        RenderLanguages();
        RenderStatus();
    }

    protected override void OnStart()
    {
        base.OnStart();
        Model.SpeakChanged += RenderStatus;
        Model.Spoke += OnSpoke;
        RenderStatus();
    }

    protected override void OnStop()
    {
        Model.SpeakChanged -= RenderStatus;
        Model.Spoke -= OnSpoke;
        base.OnStop();
    }

    protected override void OnPause()
    {
        // Leaving mid-turn: what was said so far is still translated.
        EndHold();
        base.OnPause();
    }

    private int Dp(float value) => (int)Math.Round(value * Resources!.DisplayMetrics!.Density);

    private static GradientDrawable Round(int color, float radius, int stroke = 0, int strokeColor = 0)
    {
        var d = new GradientDrawable();
        d.SetColor(color);
        d.SetCornerRadius(radius);
        if (stroke > 0) d.SetStroke(stroke, new Color(strokeColor));
        return d;
    }

    private TextView Text(string text, float sp, int color, bool bold = false)
    {
        var t = new TextView(this) { Text = text };
        t.SetTextSize(Android.Util.ComplexUnitType.Sp, sp);
        t.SetTextColor(new Color(color));
        if (bold) t.SetTypeface(Typeface.DefaultBold, TypefaceStyle.Bold);
        return t;
    }

    private void BuildUi()
    {
        var root = new LinearLayout(this) { Orientation = Orientation.Vertical };
        root.SetBackgroundColor(new Color(ColorGround));
        root.SetFitsSystemWindows(true);

        // Top bar
        var top = new LinearLayout(this) { Orientation = Orientation.Horizontal };
        top.SetGravity(GravityFlags.CenterVertical);
        top.SetBackgroundColor(Color.White);
        top.SetPadding(Dp(8), Dp(10), Dp(14), Dp(10));
        var back = new ImageButton(this) { ContentDescription = L.T("返回") };
        back.SetBackgroundColor(Color.Transparent);
        back.SetImageResource(Resource.Drawable.ic_arrow_back);
        back.Click += (_, _) => Finish();
        top.AddView(back, new LinearLayout.LayoutParams(Dp(40), Dp(40)));
        var titles = new LinearLayout(this) { Orientation = Orientation.Vertical };
        titles.SetPadding(Dp(6), 0, 0, 0);
        titles.AddView(Text(L.T("面对面翻译"), 18, ColorInk, bold: true));
        titles.AddView(Text(L.T("按住说话，松开后手机把译文说出来"), 12, ColorMuted));
        top.AddView(titles, new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 1f));
        root.AddView(top, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent));
        var rule = new View(this);
        rule.SetBackgroundColor(new Color(ColorLine));
        root.AddView(rule, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, Dp(1)));

        // Languages: mine, and theirs (tap to change)
        var langs = new LinearLayout(this) { Orientation = Orientation.Horizontal };
        langs.SetGravity(GravityFlags.CenterVertical);
        langs.SetPadding(Dp(16), Dp(12), Dp(16), Dp(4));
        var mineChip = Text(L.F("我：{0}", Languages.ChineseName(Mine)), 14, ColorPrimary, bold: true);
        mineChip.Background = Round(ColorPrimarySoft, Dp(16));
        mineChip.SetPadding(Dp(14), Dp(7), Dp(14), Dp(7));
        langs.AddView(mineChip);
        var arrow = Text("⇄", 16, ColorFaint);
        arrow.SetPadding(Dp(10), 0, Dp(10), 0);
        langs.AddView(arrow);
        theirChip = Text("", 14, ColorTeal, bold: true);
        theirChip.Background = Round(Color.White, Dp(16), Dp(1), ColorLine);
        theirChip.SetPadding(Dp(14), Dp(7), Dp(14), Dp(7));
        theirChip.Click += (_, _) => PickTheirLanguage();
        langs.AddView(theirChip);
        root.AddView(langs);
        modelHint = Text("", 12, ColorWarnInk);
        modelHint.SetPadding(Dp(18), Dp(4), Dp(18), 0);
        root.AddView(modelHint);

        // The conversation
        scroll = new ScrollView(this) { FillViewport = true };
        var column = new LinearLayout(this) { Orientation = Orientation.Vertical };
        column.SetPadding(Dp(14), Dp(8), Dp(14), Dp(12));
        emptyHint = Text(L.T("按住下面的按钮说话，松开后会译把译文用手机外放说出来。轮到对方时，把手机递过去，让对方按住右边的按钮说。\n\n点一下对话气泡可以再播一遍。"), 14, ColorMuted);
        emptyHint.SetPadding(Dp(8), Dp(28), Dp(8), 0);
        emptyHint.SetLineSpacing(Dp(3), 1f);
        column.AddView(emptyHint);
        conversation = new LinearLayout(this) { Orientation = Orientation.Vertical };
        column.AddView(conversation);
        scroll.AddView(column);
        root.AddView(scroll, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, 0, 1f));

        // What is happening, and the two hold buttons
        statusText = Text("", 13, ColorMuted);
        statusText.Gravity = GravityFlags.Center;
        statusText.SetPadding(Dp(16), Dp(6), Dp(16), Dp(6));
        root.AddView(statusText, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent));
        var buttons = new LinearLayout(this) { Orientation = Orientation.Horizontal };
        buttons.SetPadding(Dp(14), Dp(4), Dp(14), Dp(16));
        (mineBtn, mineTitle, mineSub) = HoldButton(true);
        (theirBtn, theirTitle, theirSub) = HoldButton(false);
        var left = new LinearLayout.LayoutParams(0, Dp(104), 1f) { RightMargin = Dp(6) };
        var right = new LinearLayout.LayoutParams(0, Dp(104), 1f) { LeftMargin = Dp(6) };
        buttons.AddView(mineBtn, left);
        buttons.AddView(theirBtn, right);
        root.AddView(buttons);

        SetContentView(root);
    }

    private (LinearLayout, TextView, TextView) HoldButton(bool mine)
    {
        var b = new LinearLayout(this) { Orientation = Orientation.Vertical, Clickable = true, Focusable = true };
        b.SetGravity(GravityFlags.Center);
        b.Background = Round(mine ? ColorPrimary : ColorTeal, Dp(20));
        var title = Text("", 18, Color.White, bold: true);
        title.Gravity = GravityFlags.Center;
        var sub = Text("", 12, Color.Argb(0xDD, 0xFF, 0xFF, 0xFF));
        sub.Gravity = GravityFlags.Center;
        sub.SetPadding(0, Dp(4), 0, 0);
        b.AddView(title);
        b.AddView(sub);
        b.Touch += (_, e) =>
        {
            switch (e.Event?.ActionMasked)
            {
                case MotionEventActions.Down:
                    BeginHold(mine);
                    break;
                case MotionEventActions.Up:
                case MotionEventActions.Cancel:
                    EndHold();
                    break;
            }
            e.Handled = true;
        };
        return (b, title, sub);
    }

    private void RenderLanguages()
    {
        var theirs = Theirs;
        theirChip!.Text = L.F("对方：{0}", Languages.TargetName(theirs)) + "  ▾";
        mineTitle!.Text = L.T("我说");
        mineSub!.Text = L.F("按住说{0}", Languages.ChineseName(Mine));
        theirTitle!.Text = Languages.TargetName(theirs);
        theirSub!.Text = HoldToTalk.GetValueOrDefault(theirs, "Hold to talk");
        // SenseVoice hears five languages; the other person's may need Whisper.
        var hears = Model.Settings.UseRemoteAsr || AsrModels.IsWhisper(Model.ActiveAsrModel)
            || Languages.Source.Any(l => Languages.SameLanguage(l.Code, theirs));
        modelHint!.Text = hears ? "" : L.F("当前识别模型听不懂{0}：对方说话前，在「设置 › 语音识别模型」里换成 Whisper", Languages.ChineseName(theirs));
        modelHint.Visibility = hears ? ViewStates.Gone : ViewStates.Visible;
    }

    private void PickTheirLanguage()
    {
        var mine = Mine;
        var choices = Languages.Target.Where(l => !Languages.SameLanguage(l.Code, mine)).ToList();
        var menu = new PopupMenu(this, theirChip);
        for (var i = 0; i < choices.Count; i++) menu.Menu!.Add(0, i, i, choices[i].Name);
        menu.MenuItemClick += (_, e) =>
        {
            var pick = choices[e.Item!.ItemId];
            Model.Settings.SpeakTarget = pick.Code;
            Model.Settings.Save();
            RenderLanguages();
        };
        menu.Show();
    }

    private void BeginHold(bool mine)
    {
        if (held) return;
        if (Model.IsListening)
        {
            Toast.MakeText(this, L.T("会议正在记录：结束会议后再用面对面翻译"), ToastLength.Short)?.Show();
            return;
        }
        if (ContextCompat.CheckSelfPermission(this, Manifest.Permission.RecordAudio) != Permission.Granted)
        {
            RequestPermissions([Manifest.Permission.RecordAudio], MicRequest);
            return;
        }
        if (Model.Speak is { Status: not SpeakEngine.State.Idle }) return;
        held = true;
        turnIsMine = mine;
        (mine ? mineBtn : theirBtn)!.Background = Round(mine ? ColorPrimaryDark : ColorTealDark, Dp(20));
        (mine ? mineBtn : theirBtn)!.PerformHapticFeedback(FeedbackConstants.VirtualKey);
        _ = PressWhenReady(mine);
        RenderStatus();
    }

    private async Task PressWhenReady(bool mine)
    {
        if (Model.Speak == null)
        {
            if (!Model.ModelsReady)
            {
                Toast.MakeText(this, L.T("请先完成识别模型下载"), ToastLength.Short)?.Show();
                EndHold();
                return;
            }
            statusText!.Text = L.T("正在加载识别模型…");
            if (!await Model.EnsureEnginesAsync())
            {
                EndHold();
                return;
            }
        }
        if (!held || Model.Speak == null) return;
        Model.Speak.Press(mine ? Theirs : Mine);
        RenderStatus();
    }

    private void EndHold()
    {
        if (!held) return;
        held = false;
        mineBtn!.Background = Round(ColorPrimary, Dp(20));
        theirBtn!.Background = Round(ColorTeal, Dp(20));
        Model.Speak?.Release();
        RenderStatus();
    }

    private void RenderStatus()
    {
        if (statusText == null || IsFinishing || IsDestroyed) return;
        var state = Model.Speak?.Status ?? SpeakEngine.State.Idle;
        statusText.Text = state switch
        {
            SpeakEngine.State.Recording => turnIsMine ? L.T("正在听你说…松开就翻译") : L.T("正在听对方说…松开就翻译"),
            SpeakEngine.State.Working => L.T("正在翻译…"),
            SpeakEngine.State.Speaking => L.T("正在播报译文…"),
            _ => held ? L.T("正在准备…") : "",
        };
        var busy = state is SpeakEngine.State.Working or SpeakEngine.State.Speaking;
        mineBtn!.Alpha = theirBtn!.Alpha = busy ? 0.55f : 1f;
    }

    private void OnSpoke(string src, string srcLang, string dst, string dstLang)
    {
        if (conversation == null || IsFinishing || IsDestroyed) return;
        emptyHint!.Visibility = ViewStates.Gone;
        var mine = turnIsMine;
        var bubble = new LinearLayout(this) { Orientation = Orientation.Vertical };
        bubble.Background = Round(mine ? ColorPrimarySoft : Color.White, Dp(14), mine ? 0 : Dp(1), ColorLine);
        bubble.SetPadding(Dp(14), Dp(10), Dp(14), Dp(10));
        var said = Text(dst, 17, ColorInk);
        said.SetLineSpacing(Dp(2), 1f);
        bubble.AddView(said);
        var heard = Text(src, 13, ColorMuted);
        heard.SetPadding(0, Dp(4), 0, 0);
        bubble.AddView(heard);
        // Again, for whoever missed it.
        bubble.Click += (_, _) =>
        {
            if (Model.Speak is { Status: SpeakEngine.State.Idle } speak) _ = speak.SayIntoRoom(dst, dstLang);
        };
        var lp = new LinearLayout.LayoutParams(ViewGroup.LayoutParams.WrapContent, ViewGroup.LayoutParams.WrapContent)
        {
            TopMargin = Dp(10),
            Gravity = mine ? GravityFlags.End : GravityFlags.Start,
            LeftMargin = mine ? Dp(48) : 0,
            RightMargin = mine ? 0 : Dp(48),
        };
        conversation.AddView(bubble, lp);
        scroll!.Post(() => scroll.FullScroll(FocusSearchDirection.Down));
    }

    public override void OnRequestPermissionsResult(int requestCode, string[] permissions, [GeneratedEnum] Permission[] grantResults)
    {
        base.OnRequestPermissionsResult(requestCode, permissions, grantResults);
        if (requestCode == MicRequest && grantResults.Length > 0 && grantResults[0] != Permission.Granted)
            Toast.MakeText(this, L.T("会译没有使用麦克风的权限：请在系统设置里允许会译使用麦克风"), ToastLength.Long)?.Show();
    }
}
