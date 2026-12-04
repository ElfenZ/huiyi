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

/// Shows the "发现新版本" dialog with bounded scrollable release notes, an always-visible pinned
/// download progress card (stage, percentage, MB/s speed, clear timeout/error feedback), browser fallback,
/// and direct handoff to Android's package installer.
public static class AndroidUpdateDialog
{
    private static readonly int ColorInk = Color.Rgb(0x1E, 0x22, 0x35);
    private static readonly int ColorMuted = Color.Rgb(0x64, 0x6B, 0x80);
    private static readonly int ColorGround = Color.Rgb(0xF5, 0xF6, 0xFA);
    private static readonly int ColorLine = Color.Rgb(0xE3, 0xE6, 0xEE);
    private static readonly int ColorPrimary = Color.Rgb(0x4F, 0x5B, 0xD5);
    private static readonly int ColorPrimarySoft = Color.Rgb(0xEC, 0xEE, 0xFC);
    private static readonly int ColorWarn = Color.Rgb(0xD9, 0x82, 0x2B);

    public static AndroidX.AppCompat.App.AlertDialog Show(
        Activity activity,
        AndroidUpdater updater,
        ReleaseInfo release,
        Action<Action> ui)
    {
        var metrics = activity.Resources!.DisplayMetrics!;
        var dp = metrics.Density;
        var hasApk = release.ApkAsset != null;
        var sizeMb = release.ApkAsset is { Size: > 0 } a ? $"{a.Size / (1024.0 * 1024.0):0.0} MB" : "";

        var root = new LinearLayout(activity)
        {
            Orientation = Orientation.Vertical,
        };
        root.SetPadding((int)(22 * dp), (int)(12 * dp), (int)(22 * dp), (int)(4 * dp));

        // Top row: version jump pill + optional APK size badge
        var topRow = new LinearLayout(activity)
        {
            Orientation = Orientation.Horizontal,
            LayoutParameters = new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent),
        };
        topRow.SetGravity(GravityFlags.CenterVertical);

        var versionRow = new LinearLayout(activity) { Orientation = Orientation.Horizontal };
        versionRow.SetGravity(GravityFlags.CenterVertical);
        versionRow.SetPadding((int)(10 * dp), (int)(5 * dp), (int)(10 * dp), (int)(5 * dp));
        versionRow.Background = LiveNotesViewBuilder.MakeRounded(ColorPrimarySoft, 10 * dp);

        var versionText = new TextView(activity)
        {
            Text = $"v{updater.CurrentVersion}  →  v{release.Version}",
            TextSize = 13f,
        };
        versionText.SetTypeface(Typeface.DefaultBold, TypefaceStyle.Bold);
        versionText.SetTextColor(new Color(ColorPrimary));
        versionRow.AddView(versionText);
        topRow.AddView(versionRow, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.WrapContent, ViewGroup.LayoutParams.WrapContent));

        if (!string.IsNullOrEmpty(sizeMb))
        {
            var sizeTv = new TextView(activity)
            {
                Text = sizeMb,
                TextSize = 12f,
                LayoutParameters = new LinearLayout.LayoutParams(ViewGroup.LayoutParams.WrapContent, ViewGroup.LayoutParams.WrapContent)
                {
                    LeftMargin = (int)(8 * dp),
                },
            };
            sizeTv.SetTextColor(new Color(ColorMuted));
            topRow.AddView(sizeTv);
        }
        root.AddView(topRow);

        // Bounded scrollable release notes so long changelogs never push the progress card off-screen.
        var maxNotesHeight = Math.Min((int)(220 * dp), (int)(metrics.HeightPixels * 0.32f));
        var notesScroll = new MaxHeightScrollView(activity, maxNotesHeight)
        {
            ScrollbarFadingEnabled = false,
        };
        var notesBox = new LinearLayout(activity) { Orientation = Orientation.Vertical };
        var bullets = release.Notes.Count > 0
            ? release.Notes
            : new List<string> { L.T("改进了使用体验，修复了一些问题。") };

        foreach (var line in bullets)
        {
            var item = new TextView(activity)
            {
                Text = $"• {line}",
                TextSize = 13f,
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

        // Pinned inline progress card (always visible right above the dialog buttons once download starts).
        var progressCard = new LinearLayout(activity)
        {
            Orientation = Orientation.Vertical,
            Visibility = ViewStates.Gone,
            LayoutParameters = new LinearLayout.LayoutParams(
                ViewGroup.LayoutParams.MatchParent,
                ViewGroup.LayoutParams.WrapContent)
            {
                TopMargin = (int)(12 * dp),
            },
        };
        var cardBg = LiveNotesViewBuilder.MakeRounded(ColorGround, 12 * dp);
        cardBg.SetStroke((int)Math.Max(1, dp), new Color(ColorLine));
        progressCard.Background = cardBg;
        progressCard.SetPadding((int)(12 * dp), (int)(10 * dp), (int)(12 * dp), (int)(10 * dp));

        var stageRow = new LinearLayout(activity)
        {
            Orientation = Orientation.Horizontal,
            LayoutParameters = new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent),
        };
        stageRow.SetGravity(GravityFlags.CenterVertical);

        var stageText = new TextView(activity)
        {
            TextSize = 12.5f,
            LayoutParameters = new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 1f),
        };
        stageText.SetTypeface(Typeface.DefaultBold, TypefaceStyle.Bold);
        stageText.SetTextColor(new Color(ColorInk));
        stageRow.AddView(stageText);

        var pctText = new TextView(activity)
        {
            TextSize = 12.5f,
        };
        pctText.SetTypeface(Typeface.DefaultBold, TypefaceStyle.Bold);
        pctText.SetTextColor(new Color(ColorPrimary));
        stageRow.AddView(pctText);
        progressCard.AddView(stageRow);

        var progressBar = new LinearProgressIndicator(activity)
        {
            Max = 100,
            Progress = 0,
            TrackColor = ColorPrimarySoft,
            TrackThickness = (int)(6 * dp),
            TrackCornerRadius = (int)(3 * dp),
        };
        progressBar.SetIndicatorColor(ColorPrimary);
        progressCard.AddView(progressBar, new LinearLayout.LayoutParams(
            ViewGroup.LayoutParams.MatchParent,
            ViewGroup.LayoutParams.WrapContent)
        {
            TopMargin = (int)(8 * dp),
        });

        var detailText = new TextView(activity)
        {
            TextSize = 11.5f,
            LayoutParameters = new LinearLayout.LayoutParams(
                ViewGroup.LayoutParams.MatchParent,
                ViewGroup.LayoutParams.WrapContent)
            {
                TopMargin = (int)(6 * dp),
            },
        };
        detailText.SetTextColor(new Color(ColorMuted));
        progressCard.AddView(detailText);
        root.AddView(progressCard);

        var positiveLabel = hasApk ? L.T("立即更新") : L.T("前往发布页下载");
        CancellationTokenSource? downloadCts = null;
        var dismissed = false;

        var builder = new MaterialAlertDialogBuilder(activity)
            .SetTitle(L.T("发现新版本"))!
            .SetView(root)!
            .SetNegativeButton(L.T("下次提醒"), (_, _) => { })!
            .SetPositiveButton(positiveLabel, (_, _) => { })!;

        if (hasApk)
        {
            builder.SetNeutralButton(L.T("浏览器下载"), (_, _) =>
            {
                var url = release.ApkAsset?.DownloadUrl ?? release.HtmlUrl;
                AndroidUpdater.OpenReleasePage(activity, url);
            });
        }

        var dialog = builder.Create()!;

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

                void RenderProgress(ApkDownloadProgress p)
                {
                    if (dismissed || activity.IsDestroyed || activity.IsFinishing) return;
                    progressCard.Visibility = ViewStates.Visible;
                    switch (p.Stage)
                    {
                        case ApkDownloadStage.Connecting:
                            positiveBtn.Text = L.T("连接中…");
                            stageText.SetTextColor(new Color(ColorInk));
                            stageText.Text = L.T("正在连接下载服务器…");
                            pctText.Text = "";
                            if (!progressBar.Indeterminate)
                            {
                                progressBar.Visibility = ViewStates.Invisible;
                                progressBar.Indeterminate = true;
                                progressBar.Visibility = ViewStates.Visible;
                            }
                            detailText.SetTextColor(new Color(ColorMuted));
                            detailText.Text = string.IsNullOrEmpty(sizeMb) ? "" : sizeMb;
                            detailText.Visibility = string.IsNullOrEmpty(sizeMb) ? ViewStates.Gone : ViewStates.Visible;
                            break;

                        case ApkDownloadStage.Downloading:
                            positiveBtn.Text = L.F("下载中 {0}%", p.Percent);
                            stageText.SetTextColor(new Color(ColorInk));
                            stageText.Text = L.F("正在下载新版本… {0}%", p.Percent);
                            pctText.Text = $"{p.Percent}%";
                            if (progressBar.Indeterminate)
                                progressBar.SetProgressCompat(p.Percent, false);
                            else
                                progressBar.Progress = p.Percent;
                            detailText.SetTextColor(new Color(ColorMuted));
                            detailText.Text = FormatTransferStats(p.DownloadedBytes, p.TotalBytes, p.BytesPerSecond);
                            detailText.Visibility = ViewStates.Visible;
                            break;

                        case ApkDownloadStage.Verifying:
                            positiveBtn.Text = L.T("安装中…");
                            stageText.SetTextColor(new Color(ColorInk));
                            stageText.Text = L.T("正在校验安装包…");
                            pctText.Text = "100%";
                            progressBar.SetProgressCompat(100, true);
                            detailText.SetTextColor(new Color(ColorMuted));
                            detailText.Text = L.T("正在打开系统安装程序…");
                            detailText.Visibility = ViewStates.Visible;
                            break;

                        case ApkDownloadStage.Ready:
                            positiveBtn.Text = L.T("安装中…");
                            stageText.SetTextColor(new Color(ColorInk));
                            stageText.Text = L.T("正在打开系统安装程序…");
                            pctText.Text = "100%";
                            progressBar.SetProgressCompat(100, false);
                            detailText.Visibility = ViewStates.Gone;
                            break;

                        case ApkDownloadStage.Failed:
                            positiveBtn.Text = L.T("重试");
                            stageText.SetTextColor(new Color(ColorWarn));
                            stageText.Text = L.T("下载失败");
                            pctText.Text = "";
                            progressBar.SetProgressCompat(0, false);
                            detailText.SetTextColor(new Color(ColorWarn));
                            detailText.Text = p.Error ?? L.T("下载失败，请检查网络后再试");
                            detailText.Visibility = ViewStates.Visible;
                            break;
                    }
                }

                positiveBtn.Enabled = false;
                RenderProgress(new ApkDownloadProgress(ApkDownloadStage.Connecting, 0, 0, release.ApkAsset?.Size ?? 0, 0));

                try
                {
                    var apkPath = await updater.DownloadApkAsync(
                        release,
                        p => ui(() => RenderProgress(p)),
                        token);

                    if (dismissed || activity.IsDestroyed || activity.IsFinishing) return;

                    if (string.IsNullOrEmpty(apkPath))
                    {
                        positiveBtn.Enabled = true;
                        positiveBtn.Text = L.T("重试");
                        return;
                    }

                    var result = updater.InstallApk(activity, apkPath);
                    if (result == ApkInstallResult.Launched)
                    {
                        dialog.Dismiss();
                    }
                    else if (result == ApkInstallResult.NeedsPermission)
                    {
                        progressCard.Visibility = ViewStates.Visible;
                        stageText.SetTextColor(new Color(ColorWarn));
                        stageText.Text = L.T("请先允许安装未知应用，授权后再次点击「立即更新」");
                        pctText.Text = "";
                        detailText.Visibility = ViewStates.Gone;
                        positiveBtn.Text = L.T("立即更新");
                        positiveBtn.Enabled = true;
                    }
                    else
                    {
                        RenderProgress(new ApkDownloadProgress(ApkDownloadStage.Failed, 0, 0, 0, 0, L.T("安装程序没有启动")));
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

    private static string FormatTransferStats(long downloaded, long total, double bytesPerSec)
    {
        var downMb = downloaded / (1024.0 * 1024.0);
        var sizePart = total > 0
            ? $"{downMb:0.0} / {total / (1024.0 * 1024.0):0.0} MB"
            : $"{downMb:0.0} MB";
        if (bytesPerSec <= 1) return sizePart;
        var speedPart = bytesPerSec >= 1024 * 1024
            ? $"{bytesPerSec / (1024.0 * 1024.0):0.0} MB/s"
            : $"{bytesPerSec / 1024.0:0} KB/s";
        return $"{sizePart}  ·  {speedPart}";
    }

    private sealed class MaxHeightScrollView(Context context, int maxHeightPx) : ScrollView(context)
    {
        protected override void OnMeasure(int widthMeasureSpec, int heightMeasureSpec)
        {
            var capped = MeasureSpec.MakeMeasureSpec(maxHeightPx, MeasureSpecMode.AtMost);
            base.OnMeasure(widthMeasureSpec, capped);
        }
    }
}
