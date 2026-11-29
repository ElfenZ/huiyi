using Android.App;
using Android.Content;
using Android.Graphics;
using Android.Views;
using Android.Widget;
using Google.Android.Material.Dialog;
using Google.Android.Material.ProgressIndicator;
using HuiYi.App.Platform;
using HuiYi.Localization;
using Orientation = Android.Widget.Orientation;

namespace HuiYi.App.UI;

/// Shows the "发现新版本" dialog with version jump, release notes bullets, inline APK download progress,
/// and direct handoff to Android's package installer (or the release page when no matching ABI APK exists).
public static class AndroidUpdateDialog
{
    private static readonly int ColorInk = Color.Rgb(0x1E, 0x22, 0x35);
    private static readonly int ColorMuted = Color.Rgb(0x64, 0x6B, 0x80);
    private static readonly int ColorPrimary = Color.Rgb(0x4F, 0x5B, 0xD5);
    private static readonly int ColorPrimarySoft = Color.Rgb(0xEC, 0xEE, 0xFC);
    private static readonly int ColorWarn = Color.Rgb(0xD9, 0x82, 0x2B);

    public static AndroidX.AppCompat.App.AlertDialog Show(
        Activity activity,
        AndroidUpdater updater,
        ReleaseInfo release,
        Action<Action> ui)
    {
        var dp = activity.Resources!.DisplayMetrics!.Density;
        var hasApk = release.ApkAsset != null;

        var root = new LinearLayout(activity)
        {
            Orientation = Orientation.Vertical,
        };
        root.SetPadding((int)(22 * dp), (int)(12 * dp), (int)(22 * dp), (int)(4 * dp));

        // Version jump pill: v0.4.0 → v0.5.0
        var versionRow = new LinearLayout(activity)
        {
            Orientation = Orientation.Horizontal,
        };
        versionRow.SetGravity(GravityFlags.CenterVertical);
        versionRow.SetPadding((int)(10 * dp), (int)(6 * dp), (int)(10 * dp), (int)(6 * dp));
        versionRow.Background = LiveNotesViewBuilder.MakeRounded(ColorPrimarySoft, 10 * dp);

        var versionText = new TextView(activity)
        {
            Text = $"v{updater.CurrentVersion}  →  v{release.Version}",
            TextSize = 13.5f,
        };
        versionText.SetTypeface(Typeface.DefaultBold, TypefaceStyle.Bold);
        versionText.SetTextColor(new Color(ColorPrimary));
        versionRow.AddView(versionText);
        root.AddView(versionRow, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.WrapContent, ViewGroup.LayoutParams.WrapContent));

        // Scrollable release notes list
        var notesScroll = new ScrollView(activity);
        var notesBox = new LinearLayout(activity)
        {
            Orientation = Orientation.Vertical,
        };
        var bullets = release.Notes.Count > 0
            ? release.Notes
            : new List<string> { L.T("改进了使用体验，修复了一些问题。") };

        foreach (var line in bullets)
        {
            var item = new TextView(activity)
            {
                Text = $"• {line}",
                TextSize = 13.5f,
            };
            item.SetTextColor(new Color(ColorInk));
            item.SetLineSpacing(0f, 1.25f);
            item.LayoutParameters = new LinearLayout.LayoutParams(
                ViewGroup.LayoutParams.MatchParent,
                ViewGroup.LayoutParams.WrapContent)
            {
                TopMargin = (int)(6 * dp),
            };
            notesBox.AddView(item);
        }
        notesScroll.AddView(notesBox);
        root.AddView(notesScroll, new LinearLayout.LayoutParams(
            ViewGroup.LayoutParams.MatchParent,
            ViewGroup.LayoutParams.WrapContent)
        {
            TopMargin = (int)(10 * dp),
        });

        // Inline download progress indicator + status text (hidden until download starts)
        var progressBar = new LinearProgressIndicator(activity)
        {
            Max = 100,
            Progress = 0,
            Visibility = ViewStates.Gone,
        };
        progressBar.SetIndicatorColor(ColorPrimary);
        root.AddView(progressBar, new LinearLayout.LayoutParams(
            ViewGroup.LayoutParams.MatchParent,
            ViewGroup.LayoutParams.WrapContent)
        {
            TopMargin = (int)(14 * dp),
        });

        var statusText = new TextView(activity)
        {
            TextSize = 12.5f,
            Visibility = ViewStates.Gone,
        };
        statusText.SetTextColor(new Color(ColorMuted));
        statusText.LayoutParameters = new LinearLayout.LayoutParams(
            ViewGroup.LayoutParams.MatchParent,
            ViewGroup.LayoutParams.WrapContent)
        {
            TopMargin = (int)(6 * dp),
        };
        root.AddView(statusText);

        var positiveLabel = hasApk ? L.T("立即更新") : L.T("前往发布页下载");
        CancellationTokenSource? downloadCts = null;
        var dismissed = false;

        var dialog = new MaterialAlertDialogBuilder(activity)
            .SetTitle(L.T("发现新版本"))!
            .SetView(root)!
            .SetNegativeButton(L.T("下次提醒"), (_, _) => { })!
            .SetPositiveButton(positiveLabel, (_, _) => { })!
            .Create()!;

        dialog.DismissEvent += (_, _) =>
        {
            dismissed = true;
            try { downloadCts?.Cancel(); } catch { }
            downloadCts?.Dispose();
            downloadCts = null;
        };

        dialog.Show();

        var positiveBtn = dialog.GetButton((int)DialogButtonType.Positive);
        if (positiveBtn != null)
        {
            positiveBtn.Click += async (_, _) =>
            {
                if (dismissed || activity.IsDestroyed || activity.IsFinishing) return;

                if (!hasApk)
                {
                    AndroidUpdater.OpenReleasePage(activity, release.HtmlUrl);
                    dialog.Dismiss();
                    return;
                }

                if (downloadCts != null) return;
                downloadCts = new CancellationTokenSource();
                var token = downloadCts.Token;

                positiveBtn.Enabled = false;
                progressBar.Visibility = ViewStates.Visible;
                progressBar.Progress = 0;
                statusText.Visibility = ViewStates.Visible;
                statusText.SetTextColor(new Color(ColorMuted));
                statusText.Text = L.T("正在下载新版本… 0%");

                try
                {
                    var apkPath = await updater.DownloadApkAsync(
                        release,
                        pct => ui(() =>
                        {
                            if (dismissed || activity.IsDestroyed || activity.IsFinishing) return;
                            progressBar.Progress = pct;
                            statusText.Text = L.F("正在下载新版本… {0}%", pct);
                        }),
                        token);

                    if (dismissed || activity.IsDestroyed || activity.IsFinishing) return;

                    if (string.IsNullOrEmpty(apkPath))
                    {
                        statusText.SetTextColor(new Color(ColorWarn));
                        statusText.Text = L.T("下载失败，请检查网络后再试");
                        positiveBtn.Enabled = true;
                        return;
                    }

                    var result = updater.InstallApk(activity, apkPath);
                    if (result == ApkInstallResult.Launched)
                    {
                        dialog.Dismiss();
                    }
                    else if (result == ApkInstallResult.NeedsPermission)
                    {
                        statusText.SetTextColor(new Color(ColorWarn));
                        statusText.Text = L.T("请先允许安装未知应用，授权后再次点击「立即更新」");
                        positiveBtn.Enabled = true;
                    }
                    else
                    {
                        statusText.SetTextColor(new Color(ColorWarn));
                        statusText.Text = L.T("下载失败，请检查网络后再试");
                        positiveBtn.Enabled = true;
                    }
                }
                catch (System.OperationCanceledException)
                {
                    // Dialog was dismissed; no UI update needed.
                }
                finally
                {
                    if (downloadCts != null)
                    {
                        downloadCts.Dispose();
                        downloadCts = null;
                    }
                }
            };
        }

        return dialog;
    }
}
