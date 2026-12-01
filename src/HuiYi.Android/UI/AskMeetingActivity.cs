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
using HuiYi.App.Core;
using HuiYi.Localization;
using ColorStateList = Android.Content.Res.ColorStateList;
using Orientation = Android.Widget.Orientation;

namespace HuiYi.App.UI;

/// Interactive AI Q&amp;A screen over a single meeting or across all meetings in the same group.
[Activity(
    Name = "io.github.lingyichen.huiyi.UI.AskMeetingActivity",
    Exported = false,
    Theme = "@style/Theme.HuiYi",
    WindowSoftInputMode = SoftInput.AdjustResize,
    ConfigurationChanges = ConfigChanges.Orientation
        | ConfigChanges.ScreenSize
        | ConfigChanges.ScreenLayout
        | ConfigChanges.SmallestScreenSize)]
[Register("io.github.lingyichen.huiyi.UI.AskMeetingActivity")]
public sealed class AskMeetingActivity : AppCompatActivity
{
    private const string ExtraSessionId = "session_id";

    private static readonly int ColorInk = Color.Rgb(0x1E, 0x22, 0x35);
    private static readonly int ColorMuted = Color.Rgb(0x64, 0x6B, 0x80);
    private static readonly int ColorLine = Color.Rgb(0xE3, 0xE6, 0xEE);
    private static readonly int ColorGround = Color.Rgb(0xF5, 0xF6, 0xFA);
    private static readonly int ColorPrimary = Color.Rgb(0x4F, 0x5B, 0xD5);
    private static readonly int ColorPrimarySoft = Color.Rgb(0xEC, 0xEE, 0xFC);

    private AndroidAppModel Model => HuiYiApplication.CurrentModel;

    private string sessionId = "";
    private string? groupId;
    private string? groupName;
    private bool groupScope;
    private bool busy;
    private readonly List<QaTurn> history = [];

    private ScrollView? chatScroll;
    private LinearLayout? chatList;
    private TextView? statusText;
    private EditText? inputBox;
    private MaterialButton? sendBtn;
    private TextView? scopeToggle;

    public static Intent CreateIntent(Context context, string sessionId)
    {
        var intent = new Intent(context, typeof(AskMeetingActivity));
        intent.PutExtra(ExtraSessionId, sessionId);
        return intent;
    }

    protected override void OnCreate(Bundle? savedInstanceState)
    {
        base.OnCreate(savedInstanceState);
        sessionId = Intent?.GetStringExtra(ExtraSessionId) ?? "";
        var snap = Model.Store.Snapshot(sessionId);
        if (snap == null) { Finish(); return; }

        groupId = Model.Store.GroupOf(sessionId);
        groupName = groupId != null ? Model.Store.Groups.FirstOrDefault(g => g.Id == groupId)?.Name : null;

        BuildUi(snap);
    }

    private int Dp(float value) => (int)Math.Round(value * Resources!.DisplayMetrics!.Density);

    private void BuildUi(Session session)
    {
        var dp = Resources!.DisplayMetrics!.Density;
        var root = new LinearLayout(this)
        {
            Orientation = Orientation.Vertical,
            LayoutParameters = new ViewGroup.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.MatchParent),
        };
        root.SetBackgroundColor(new Color(ColorGround));

        // Top Bar
        var topBar = new LinearLayout(this)
        {
            Orientation = Orientation.Horizontal,
            LayoutParameters = new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent),
        };
        topBar.SetGravity(GravityFlags.CenterVertical);
        topBar.SetBackgroundColor(Color.White);
        topBar.SetPadding(Dp(8), Dp(10), Dp(14), Dp(10));

        var backBtn = new ImageButton(this)
        {
            LayoutParameters = new LinearLayout.LayoutParams(Dp(40), Dp(40)),
            ContentDescription = L.T("返回"),
        };
        backBtn.SetBackgroundColor(Color.Transparent);
        backBtn.SetImageResource(Resource.Drawable.ic_arrow_back);
        backBtn.Click += (_, _) => Finish();
        topBar.AddView(backBtn);

        var titleCol = new LinearLayout(this)
        {
            Orientation = Orientation.Vertical,
            LayoutParameters = new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 1f),
        };
        titleCol.SetPadding(Dp(6), 0, Dp(8), 0);
        var title = new TextView(this) { Text = L.T("AI 追问"), TextSize = 17f };
        title.SetTypeface(null, TypefaceStyle.Bold);
        title.SetTextColor(new Color(ColorInk));
        var sub = new TextView(this) { Text = session.DisplayTitle, TextSize = 12f };
        sub.SetSingleLine(true);
        sub.Ellipsize = TextUtils.TruncateAt.End;
        sub.SetTextColor(new Color(ColorMuted));
        titleCol.AddView(title);
        titleCol.AddView(sub);
        topBar.AddView(titleCol);

        if (!string.IsNullOrEmpty(groupId) && !string.IsNullOrEmpty(groupName))
        {
            scopeToggle = new TextView(this)
            {
                TextSize = 12f,
                Clickable = true,
                Focusable = true,
            };
            scopeToggle.SetTypeface(null, TypefaceStyle.Bold);
            scopeToggle.SetPadding(Dp(10), Dp(5), Dp(10), Dp(5));
            scopeToggle.Click += (_, _) =>
            {
                groupScope = !groupScope;
                RenderScopeToggle(dp);
            };
            RenderScopeToggle(dp);
            topBar.AddView(scopeToggle);
        }

        root.AddView(topBar);
        root.AddView(MakeDivider());

        // Quick prompt chips strip
        var chipsScroll = new HorizontalScrollView(this)
        {
            HorizontalScrollBarEnabled = false,
            LayoutParameters = new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent),
        };
        chipsScroll.SetBackgroundColor(Color.White);
        chipsScroll.SetClipToPadding(false);
        chipsScroll.SetPadding(Dp(14), Dp(8), Dp(14), Dp(8));

        var chipsRow = new LinearLayout(this) { Orientation = Orientation.Horizontal };
        foreach (var qp in MeetingQa.QuickPrompts)
        {
            var captured = qp;
            var chip = new TextView(this)
            {
                Text = L.T(captured.LabelKey),
                TextSize = 12.5f,
                Clickable = true,
                Focusable = true,
                LayoutParameters = new LinearLayout.LayoutParams(ViewGroup.LayoutParams.WrapContent, ViewGroup.LayoutParams.WrapContent)
                {
                    RightMargin = Dp(8),
                },
            };
            chip.SetTypeface(null, TypefaceStyle.Bold);
            chip.SetTextColor(new Color(ColorPrimary));
            chip.SetPadding(Dp(12), Dp(6), Dp(12), Dp(6));
            chip.Background = LiveNotesViewBuilder.MakeRounded(ColorPrimarySoft, 16 * dp);
            chip.Click += (_, _) => _ = SendAsync(L.T(captured.PromptKey));
            chipsRow.AddView(chip);
        }
        chipsScroll.AddView(chipsRow);
        root.AddView(chipsScroll);
        root.AddView(MakeDivider());

        // Chat ScrollView
        chatScroll = new ScrollView(this)
        {
            LayoutParameters = new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, 0, 1f),
        };
        chatList = new LinearLayout(this)
        {
            Orientation = Orientation.Vertical,
            LayoutParameters = new ViewGroup.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent),
        };
        chatList.SetPadding(Dp(14), Dp(12), Dp(14), Dp(12));
        AddWelcomeCard(dp);
        chatScroll.AddView(chatList);
        root.AddView(chatScroll);

        // Status + Input Dock
        var dock = new LinearLayout(this)
        {
            Orientation = Orientation.Vertical,
            LayoutParameters = new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent),
        };
        dock.SetBackgroundColor(Color.White);
        dock.AddView(MakeDivider());

        statusText = new TextView(this) { TextSize = 12f, Visibility = ViewStates.Gone };
        statusText.SetTextColor(new Color(ColorMuted));
        statusText.SetPadding(Dp(14), Dp(6), Dp(14), 0);
        dock.AddView(statusText);

        var bar = new LinearLayout(this)
        {
            Orientation = Orientation.Horizontal,
            LayoutParameters = new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent),
        };
        bar.SetGravity(GravityFlags.CenterVertical);
        bar.SetPadding(Dp(12), Dp(8), Dp(12), Dp(10));

        inputBox = new EditText(this)
        {
            Hint = L.T("输入想追问的问题…"),
            TextSize = 14f,
            LayoutParameters = new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 1f),
        };
        inputBox.SetMaxLines(4);
        inputBox.SetTextColor(new Color(ColorInk));
        inputBox.SetHintTextColor(new Color(ColorMuted));
        inputBox.SetPadding(Dp(12), Dp(9), Dp(12), Dp(9));
        inputBox.Background = LiveNotesViewBuilder.MakeRounded(ColorGround, 12 * dp);
        bar.AddView(inputBox);

        sendBtn = new MaterialButton(this)
        {
            Text = L.T("发送"),
            LayoutParameters = new LinearLayout.LayoutParams(ViewGroup.LayoutParams.WrapContent, ViewGroup.LayoutParams.WrapContent)
            {
                LeftMargin = Dp(8),
            },
        };
        sendBtn.CornerRadius = Dp(12);
        sendBtn.BackgroundTintList = ColorStateList.ValueOf(new Color(ColorPrimary));
        sendBtn.SetTextColor(Color.White);
        sendBtn.Click += (_, _) => _ = SendAsync(inputBox?.Text ?? "");
        bar.AddView(sendBtn);

        dock.AddView(bar);
        root.AddView(dock);

        ViewCompat.SetOnApplyWindowInsetsListener(root, new InsetListener(topBar, Dp(10), dock, Dp(10)));
        SetContentView(root);
    }

    private void RenderScopeToggle(float dp)
    {
        if (scopeToggle == null) return;
        var count = GroupSessions().Count;
        scopeToggle.Text = groupScope ? L.F("同分组 ({0})", count) : L.T("仅本场");
        scopeToggle.SetTextColor(new Color(groupScope ? ColorPrimary : ColorMuted));
        scopeToggle.Background = LiveNotesViewBuilder.MakeRounded(groupScope ? ColorPrimarySoft : ColorGround, 12 * dp);
    }

    private List<Session> GroupSessions()
    {
        if (string.IsNullOrEmpty(groupId)) return [];
        return Model.Store.All
            .Where(s => !Model.Store.IsArchived(s.Id) && Model.Store.GroupOf(s.Id) == groupId)
            .Select(s => Model.Store.Snapshot(s.Id) ?? s)
            .ToList();
    }

    private View MakeDivider()
    {
        var v = new View(this) { LayoutParameters = new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, Math.Max(1, Dp(1))) };
        v.SetBackgroundColor(new Color(ColorLine));
        return v;
    }

    private void AddWelcomeCard(float dp)
    {
        if (chatList == null) return;
        var card = new MaterialCardView(this)
        {
            LayoutParameters = new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent) { BottomMargin = Dp(10) },
            Radius = 12 * dp,
            CardElevation = 0,
            StrokeWidth = Math.Max(1, Dp(1)),
            StrokeColor = ColorLine,
        };
        card.SetCardBackgroundColor(Color.White);
        var tv = new TextView(this)
        {
            Text = Model.Ai.HasKey
                ? L.T("可以针对本场会议逐字稿和个人笔记追问细节、生成跟进邮件，或点右上角切换到「同分组」跨多场会议对比进展。")
                : L.T("请先在「设置 › AI 服务」里配置一个大模型后，即可使用 AI 追问功能。"),
            TextSize = 13f,
        };
        tv.SetTextColor(new Color(ColorMuted));
        tv.SetPadding(Dp(14), Dp(12), Dp(14), Dp(12));
        card.AddView(tv);
        chatList.AddView(card);
    }

    private async Task SendAsync(string raw)
    {
        var q = (raw ?? "").Trim();
        if (busy || q.Length == 0 || IsFinishing || IsDestroyed) return;
        if (!Model.Ai.HasKey)
        {
            ShowStatus(L.T("请先在「设置 › AI 服务」配置大模型。"));
            return;
        }

        busy = true;
        if (sendBtn != null) sendBtn.Enabled = false;
        if (inputBox != null) inputBox.Text = "";
        ShowStatus(L.T("AI 正在阅读会议内容并回答…"));
        AppendUserBubble(q);

        try
        {
            string answer;
            if (groupScope && !string.IsNullOrEmpty(groupId))
            {
                var sessions = GroupSessions();
                if (sessions.Count == 0 && Model.Store.Snapshot(sessionId) is { } single) sessions = [single];
                answer = await MeetingQa.AskGroupAsync(Model.Ai, sessions, groupName ?? "", q, history, Model.Settings.SpeakerDisplay);
            }
            else
            {
                var snap = Model.Store.Snapshot(sessionId);
                if (snap == null) { ShowStatus(L.T("会议不存在或已被删除")); return; }
                answer = await MeetingQa.AskSessionAsync(Model.Ai, snap, q, history, Model.Settings.SpeakerDisplay);
            }

            if (IsFinishing || IsDestroyed) return;
            history.Add(new QaTurn(q, answer, DateTime.UtcNow));
            AppendAssistantCard(answer);
            if (statusText != null) statusText.Visibility = ViewStates.Gone;
        }
        catch (AiException ex)
        {
            ShowStatus(ex.Failure switch
            {
                AiFailure.InvalidKey => L.T("AI 服务的 key 不可用，请到设置里检查。"),
                AiFailure.RateLimited => L.T("请求有点频繁，稍等几秒再试。"),
                _ => L.T("这次没连上 AI 服务，请稍后再试。"),
            });
        }
        catch (Exception ex)
        {
            Log.Debug($"qa: failed ({ex.GetType().Name})");
            ShowStatus(L.T("回答失败，请稍后再试。"));
        }
        finally
        {
            busy = false;
            if (!IsFinishing && !IsDestroyed && sendBtn != null) sendBtn.Enabled = true;
        }
    }

    private void ShowStatus(string text)
    {
        if (statusText == null || IsFinishing || IsDestroyed) return;
        statusText.Text = text;
        statusText.Visibility = ViewStates.Visible;
    }

    private void AppendUserBubble(string text)
    {
        if (chatList == null) return;
        var dp = Resources!.DisplayMetrics!.Density;
        var tv = new TextView(this)
        {
            Text = text,
            TextSize = 14f,
            LayoutParameters = new LinearLayout.LayoutParams(ViewGroup.LayoutParams.WrapContent, ViewGroup.LayoutParams.WrapContent)
            {
                Gravity = GravityFlags.End,
                LeftMargin = Dp(48),
                BottomMargin = Dp(10),
            },
        };
        tv.SetTextColor(Color.White);
        tv.SetPadding(Dp(13), Dp(9), Dp(13), Dp(9));
        tv.Background = LiveNotesViewBuilder.MakeRounded(ColorPrimary, 14 * dp);
        chatList.AddView(tv);
        chatScroll?.Post(() => chatScroll?.FullScroll(FocusSearchDirection.Down));
    }

    private void AppendAssistantCard(string answer)
    {
        if (chatList == null) return;
        var dp = Resources!.DisplayMetrics!.Density;
        var card = new MaterialCardView(this)
        {
            LayoutParameters = new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent)
            {
                RightMargin = Dp(24),
                BottomMargin = Dp(12),
            },
            Radius = 14 * dp,
            CardElevation = 0,
            StrokeWidth = Math.Max(1, Dp(1)),
            StrokeColor = ColorLine,
            Clickable = true,
            Focusable = true,
        };
        card.SetCardBackgroundColor(Color.White);
        var tv = new TextView(this) { Text = answer, TextSize = 14f };
        tv.SetTextColor(new Color(ColorInk));
        tv.SetLineSpacing(0f, 1.35f);
        tv.SetPadding(Dp(14), Dp(12), Dp(14), Dp(12));
        card.AddView(tv);
        card.Click += (_, _) =>
        {
            var cm = GetSystemService(ClipboardService) as Android.Content.ClipboardManager;
            if (cm != null)
            {
                cm.PrimaryClip = ClipData.NewPlainText("HuiYi QA", answer);
                Toast.MakeText(this, L.T("已复制"), ToastLength.Short)?.Show();
            }
        };
        chatList.AddView(card);
        chatScroll?.Post(() => chatScroll?.FullScroll(FocusSearchDirection.Down));
    }

    private sealed class InsetListener(View topBar, int baseTopPad, View dock, int baseBottomPad)
        : Java.Lang.Object, IOnApplyWindowInsetsListener
    {
        public WindowInsetsCompat? OnApplyWindowInsets(View? v, WindowInsetsCompat? insets)
        {
            if (insets != null)
            {
                var bars = insets.GetInsets(WindowInsetsCompat.Type.SystemBars() | WindowInsetsCompat.Type.Ime());
                if (bars != null)
                {
                    topBar.SetPadding(topBar.PaddingLeft, baseTopPad + bars.Top, topBar.PaddingRight, topBar.PaddingBottom);
                    dock.SetPadding(dock.PaddingLeft, dock.PaddingTop, dock.PaddingRight, baseBottomPad + bars.Bottom);
                }
            }
            return insets;
        }
    }
}
