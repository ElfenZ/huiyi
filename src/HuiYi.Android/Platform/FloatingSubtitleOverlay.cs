using Android.Content;
using Android.Graphics;
using Android.Graphics.Drawables;
using Android.OS;
using Android.Runtime;
using Android.Text;
using Android.Views;
using Android.Widget;
using HuiYi.App.Core;
using HuiYi.Localization;
using Orientation = Android.Widget.Orientation;
using SettingsProvider = Android.Provider.Settings;

namespace HuiYi.App.Platform;

/// Draggable, non-focus-stealing dark translucent bilingual subtitle overlay shown over other apps
/// (YouTube, Zoom, Tencent Meeting, Feishu) when enabled by the user and SYSTEM_ALERT_WINDOW is granted.
public sealed class FloatingSubtitleOverlay
{
    private static FloatingSubtitleOverlay? instance;

    private readonly Context appContext;
    private readonly AndroidAppModel model;
    private readonly IWindowManager? windowManager;

    private View? overlayView;
    private WindowManagerLayoutParams? layoutParams;
    private TextView? primaryText;
    private TextView? secondaryText;
    private float fontSp = 15f;
    private bool dismissedForSession;

    private FloatingSubtitleOverlay(Context context, AndroidAppModel model)
    {
        appContext = context.ApplicationContext ?? context;
        this.model = model;
        windowManager = appContext.GetSystemService(Context.WindowService).JavaCast<IWindowManager>();
        this.model.StateChanged += OnStateChanged;
        this.model.Subtitle += OnSubtitle;
    }

    public static void Attach(Context context, AndroidAppModel model)
    {
        instance ??= new FloatingSubtitleOverlay(context, model);
        instance.SyncVisibility();
    }

    public static void Refresh() => instance?.SyncVisibility();

    public static bool HasOverlayPermission(Context context) =>
        Build.VERSION.SdkInt < BuildVersionCodes.M || SettingsProvider.CanDrawOverlays(context);

    private void OnStateChanged()
    {
        if (!model.IsListening) dismissedForSession = false;
        SyncVisibility();
    }

    private void OnSubtitle(MeetingController.Subtitle sub)
    {
        if (overlayView == null || primaryText == null || secondaryText == null) return;
        var hasTrans = model.Settings.TranslationOn && !string.IsNullOrWhiteSpace(sub.Translation);
        var main = hasTrans ? sub.Translation : sub.Source;
        var aux = hasTrans ? sub.Source : "";

        primaryText.Text = string.IsNullOrWhiteSpace(main) ? L.T("正在收听…") : Tail(main, 120);
        if (string.IsNullOrWhiteSpace(aux))
        {
            secondaryText.Visibility = ViewStates.Gone;
        }
        else
        {
            secondaryText.Text = Tail(aux, 120);
            secondaryText.Visibility = ViewStates.Visible;
        }
    }

    private void SyncVisibility()
    {
        var shouldShow = model.IsListening
            && model.Settings.AndroidFloatingSubtitles
            && !dismissedForSession
            && HasOverlayPermission(appContext);

        if (shouldShow && overlayView == null) ShowOverlay();
        else if (!shouldShow && overlayView != null) HideOverlay();
        else if (overlayView != null) ApplyOpacity();
    }

    private void ApplyOpacity()
    {
        if (overlayView != null)
            overlayView.Alpha = (float)AppSettings.ClampOpacity(model.Settings.OverlayOpacity);
    }

    private void CycleOpacity()
    {
        double[] steps = [1.0, 0.8, 0.6, 0.45];
        var cur = AppSettings.ClampOpacity(model.Settings.OverlayOpacity);
        var next = steps.FirstOrDefault(s => s < cur - 0.04);
        if (next <= 0) next = steps[0];
        model.Settings.OverlayOpacity = next;
        model.SaveSettings();
        ApplyOpacity();
    }

    private void ShowOverlay()
    {
        if (windowManager == null || overlayView != null) return;
        try
        {
            var dp = appContext.Resources!.DisplayMetrics!.Density;
            int Dp(float v) => (int)Math.Round(v * dp);

            var card = new LinearLayout(appContext)
            {
                Orientation = Orientation.Vertical,
            };
            var bg = new GradientDrawable();
            bg.SetShape(ShapeType.Rectangle);
            bg.SetCornerRadius(14 * dp);
            bg.SetColor(Color.Argb(0xE6, 0x1B, 0x1E, 0x2B));
            bg.SetStroke(Math.Max(1, Dp(1)), Color.Rgb(0x38, 0x3F, 0x58));
            card.Background = bg;
            card.SetPadding(Dp(14), Dp(8), Dp(12), Dp(10));

            // Compact top handle bar: live dot + title + A-/A+ + close
            var bar = new LinearLayout(appContext)
            {
                Orientation = Orientation.Horizontal,
                LayoutParameters = new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent),
            };
            bar.SetGravity(GravityFlags.CenterVertical);

            var dot = new TextView(appContext) { Text = "● ", TextSize = 10f };
            dot.SetTextColor(Color.Rgb(0x22, 0xB0, 0x7D));
            bar.AddView(dot);

            var title = new TextView(appContext)
            {
                Text = L.T("悬浮字幕"),
                TextSize = 11f,
                LayoutParameters = new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 1f),
            };
            title.SetTextColor(Color.Rgb(0x8E, 0x94, 0xA8));
            bar.AddView(title);

            TextView MakeMiniBtn(string text, Action onClick)
            {
                var tv = new TextView(appContext)
                {
                    Text = text,
                    TextSize = 11.5f,
                    Clickable = true,
                    Focusable = false,
                };
                tv.SetTextColor(Color.Rgb(0xC8, 0xCD, 0xDE));
                tv.SetPadding(Dp(7), Dp(2), Dp(7), Dp(2));
                tv.Click += (_, _) => onClick();
                return tv;
            }

            bar.AddView(MakeMiniBtn("◐", CycleOpacity));
            bar.AddView(MakeMiniBtn("A-", () => AdjustFont(-1.5f)));
            bar.AddView(MakeMiniBtn("A+", () => AdjustFont(+1.5f)));
            bar.AddView(MakeMiniBtn("×", () => { dismissedForSession = true; HideOverlay(); }));
            card.AddView(bar);

            primaryText = new TextView(appContext)
            {
                Text = L.T("正在收听…"),
                TextSize = fontSp,
                Ellipsize = TextUtils.TruncateAt.Start,
            };
            primaryText.SetMaxLines(3);
            primaryText.SetTextColor(Color.Rgb(0xF2, 0xF3, 0xF8));
            primaryText.SetLineSpacing(0f, 1.25f);
            primaryText.SetPadding(0, Dp(4), 0, 0);
            card.AddView(primaryText);

            secondaryText = new TextView(appContext)
            {
                TextSize = Math.Max(11.5f, fontSp - 2.5f),
                Ellipsize = TextUtils.TruncateAt.Start,
                Visibility = ViewStates.Gone,
            };
            secondaryText.SetMaxLines(2);
            secondaryText.SetTextColor(Color.Rgb(0x9A, 0xA1, 0xB2));
            secondaryText.SetPadding(0, Dp(3), 0, 0);
            card.AddView(secondaryText);

            var widthPx = Math.Min(
                appContext.Resources.DisplayMetrics.WidthPixels - Dp(24),
                Dp(420));

            var overlayType = Build.VERSION.SdkInt >= BuildVersionCodes.O
                ? WindowManagerTypes.ApplicationOverlay
                : WindowManagerTypes.Phone;

            layoutParams = new WindowManagerLayoutParams(
                widthPx,
                ViewGroup.LayoutParams.WrapContent,
                overlayType,
                WindowManagerFlags.NotFocusable | WindowManagerFlags.LayoutInScreen,
                Format.Translucent)
            {
                Gravity = GravityFlags.Top | GravityFlags.CenterHorizontal,
                X = 0,
                Y = Dp(76),
            };

            card.Alpha = (float)AppSettings.ClampOpacity(model.Settings.OverlayOpacity);
            card.SetOnTouchListener(new DragListener(windowManager, card, layoutParams));
            windowManager.AddView(card, layoutParams);
            overlayView = card;

            if (model.CurrentSubtitle is { } current) OnSubtitle(current);
        }
        catch (Exception ex)
        {
            Log.Debug($"overlay: show failed ({ex.GetType().Name})");
            overlayView = null;
        }
    }

    private void AdjustFont(float delta)
    {
        fontSp = Math.Clamp(fontSp + delta, 12f, 24f);
        if (primaryText != null) primaryText.TextSize = fontSp;
        if (secondaryText != null) secondaryText.TextSize = Math.Max(11f, fontSp - 2.5f);
    }

    private void HideOverlay()
    {
        if (overlayView == null) return;
        try { windowManager?.RemoveView(overlayView); } catch { }
        overlayView = null;
        primaryText = null;
        secondaryText = null;
    }

    private static string Tail(string text, int maxChars)
    {
        var clean = text.Trim();
        return clean.Length <= maxChars ? clean : "…" + clean[^maxChars..];
    }

    private sealed class DragListener(IWindowManager wm, View view, WindowManagerLayoutParams lp)
        : Java.Lang.Object, View.IOnTouchListener
    {
        private int startX, startY;
        private float touchX, touchY;

        public bool OnTouch(View? v, MotionEvent? e)
        {
            if (e == null) return false;
            switch (e.Action)
            {
                case MotionEventActions.Down:
                    startX = lp.X;
                    startY = lp.Y;
                    touchX = e.RawX;
                    touchY = e.RawY;
                    return false;
                case MotionEventActions.Move:
                    lp.X = startX + (int)(e.RawX - touchX);
                    lp.Y = startY + (int)(e.RawY - touchY);
                    try { wm.UpdateViewLayout(view, lp); } catch { }
                    return true;
                default:
                    return false;
            }
        }
    }
}
