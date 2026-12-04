using System.Diagnostics;
using System.Net.Http.Headers;
using Android.Content;
using Android.Content.PM;
using Android.OS;
using AndroidX.Core.Content;
using HuiYi.Localization;
using File = System.IO.File;
using JavaFile = Java.IO.File;

namespace HuiYi.App.Platform;

public enum ApkInstallResult
{
    Launched,
    NeedsPermission,
    Failed,
}

public enum ApkDownloadStage
{
    Connecting,
    Downloading,
    Verifying,
    Ready,
    Failed,
}

public sealed record ApkDownloadProgress(
    ApkDownloadStage Stage,
    int Percent,
    long DownloadedBytes,
    long TotalBytes,
    double BytesPerSecond,
    string? Error = null);

/// Checks GitHub Releases for newer HuiYi versions, downloads the matching ABI APK, and hands it
/// to Android's package installer via FileProvider.
public sealed class AndroidUpdater
{
    private readonly Context appContext;
    private readonly Action<Action> ui;
    private readonly HttpClient http;
    private readonly object gate = new();

    private Func<string> status = () => "";
    private string? downloadedVersion;
    private string? downloadedApkPath;
    private bool checking;
    private bool downloading;

    public event Action? Changed;

    public string CurrentVersion { get; }
    public IReadOnlyList<string> SupportedAbis { get; }
    public ReleaseInfo? Available { get; private set; }
    public bool IsChecking => checking;
    public bool IsDownloading => downloading;
    public string Status => status();

    public AndroidUpdater(Context context, Action<Action> uiDispatcher)
    {
        appContext = context.ApplicationContext ?? context;
        ui = uiDispatcher;
        CurrentVersion = ReadInstalledVersion(appContext);
        SupportedAbis = ReadSupportedAbis();

        var handler = new SocketsHttpHandler
        {
            ConnectTimeout = TimeSpan.FromSeconds(12),
            PooledConnectionLifetime = TimeSpan.FromMinutes(2),
        };
        http = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(15) };
        http.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("HuiYi-Android", SanitizeProductVersion(CurrentVersion)));
        http.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));
    }

    private void SetStatus(Func<string> message) => status = L.Capture(message);

    private void NotifyChanged() => ui(() => Changed?.Invoke());

    /// Queries GitHub Releases for a newer version. Downloads nothing.
    public async Task<bool> CheckAsync(bool silent = false, CancellationToken ct = default)
    {
        lock (gate)
        {
            if (checking) return Available != null;
            checking = true;
        }

        if (!silent)
        {
            SetStatus(() => L.T("正在检查更新…"));
            NotifyChanged();
        }

        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, ReleaseCheck.LatestReleaseApiUrl);
            using var resp = await http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct);
            resp.EnsureSuccessStatusCode();
            var json = await resp.Content.ReadAsStringAsync(ct);

            var found = ReleaseCheck.ParseLatestRelease(json, CurrentVersion, SupportedAbis);
            lock (gate)
            {
                Available = found;
            }

            if (found != null)
            {
                SetStatus(() => L.F("发现新版本 {0}", found.Version));
                Log.Debug($"updates: {found.Version} available (apk={found.ApkAsset?.Name ?? "none"})");
                return true;
            }

            if (!silent)
            {
                SetStatus(() => L.T("已是最新版本"));
            }
            Log.Debug($"updates: up to date ({CurrentVersion})");
            return false;
        }
        catch (System.OperationCanceledException)
        {
            return Available != null;
        }
        catch (Exception e)
        {
            Log.Debug($"updates: check failed ({e.GetType().Name})");
            if (!silent)
            {
                SetStatus(() => L.T("检查更新失败，请检查网络后再试"));
            }
            return false;
        }
        finally
        {
            lock (gate) checking = false;
            NotifyChanged();
        }
    }

    /// Downloads the release's matching ABI APK into cache/updates/ and reports live stage, percentage, bytes, and speed.
    public async Task<string?> DownloadApkAsync(
        ReleaseInfo release,
        Action<ApkDownloadProgress>? onProgress = null,
        CancellationToken ct = default)
    {
        var asset = release.ApkAsset;
        if (asset == null) return null;

        lock (gate)
        {
            if (downloadedVersion == release.Version
                && !string.IsNullOrEmpty(downloadedApkPath)
                && File.Exists(downloadedApkPath)
                && (asset.Size <= 0 || new FileInfo(downloadedApkPath).Length == asset.Size))
            {
                var cachedSize = new FileInfo(downloadedApkPath).Length;
                onProgress?.Invoke(new ApkDownloadProgress(ApkDownloadStage.Ready, 100, cachedSize, cachedSize, 0));
                return downloadedApkPath;
            }
            if (downloading) return null;
            downloading = true;
        }

        NotifyChanged();
        var updatesDir = Path.Combine(appContext.CacheDir?.AbsolutePath ?? Paths.Local, "updates");
        Directory.CreateDirectory(updatesDir);
        var safeName = Path.GetFileName(asset.Name);
        if (string.IsNullOrWhiteSpace(safeName)) safeName = $"HuiYi-Android-{release.Version}.apk";
        var targetPath = Path.Combine(updatesDir, safeName);
        var partPath = targetPath + ".part";

        try
        {
            CleanOldApks(updatesDir, safeName);
            onProgress?.Invoke(new ApkDownloadProgress(ApkDownloadStage.Connecting, 0, 0, asset.Size, 0));

            using var dlHandler = new SocketsHttpHandler
            {
                ConnectTimeout = TimeSpan.FromSeconds(15),
                PooledConnectionLifetime = TimeSpan.FromMinutes(2),
            };
            using var dlHttp = new HttpClient(dlHandler) { Timeout = Timeout.InfiniteTimeSpan };
            dlHttp.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("HuiYi-Android", SanitizeProductVersion(CurrentVersion)));

            HttpResponseMessage resp;
            using (var connectCts = CancellationTokenSource.CreateLinkedTokenSource(ct))
            {
                connectCts.CancelAfter(TimeSpan.FromSeconds(20));
                resp = await dlHttp.GetAsync(asset.DownloadUrl, HttpCompletionOption.ResponseHeadersRead, connectCts.Token);
            }

            using (resp)
            {
                if (!resp.IsSuccessStatusCode)
                {
                    var code = $"HTTP {(int)resp.StatusCode}";
                    var msg = L.F("下载失败（{0}），可重试或点「浏览器下载」", code);
                    SetStatus(() => msg);
                    onProgress?.Invoke(new ApkDownloadProgress(ApkDownloadStage.Failed, 0, 0, asset.Size, 0, msg));
                    return null;
                }

                var totalBytes = resp.Content.Headers.ContentLength ?? asset.Size;
                var watch = Stopwatch.StartNew();
                var lastEmitMs = -1000L;
                var lastPercent = -1;
                onProgress?.Invoke(new ApkDownloadProgress(ApkDownloadStage.Downloading, 0, 0, totalBytes, 0));

                await using (var input = await resp.Content.ReadAsStreamAsync(ct))
                await using (var output = File.Create(partPath))
                {
                    var buffer = new byte[64 * 1024];
                    long downloaded = 0;
                    while (true)
                    {
                        int read;
                        using (var idleCts = CancellationTokenSource.CreateLinkedTokenSource(ct))
                        {
                            idleCts.CancelAfter(TimeSpan.FromSeconds(25));
                            read = await input.ReadAsync(buffer, idleCts.Token);
                        }
                        if (read <= 0) break;

                        await output.WriteAsync(buffer.AsMemory(0, read), ct);
                        downloaded += read;
                        var pct = totalBytes > 0 ? (int)Math.Clamp(downloaded * 100L / totalBytes, 0, 100) : 0;
                        var nowMs = watch.ElapsedMilliseconds;
                        if (pct != lastPercent || nowMs - lastEmitMs >= 250)
                        {
                            lastPercent = pct;
                            lastEmitMs = nowMs;
                            var speed = nowMs > 0 ? downloaded / (nowMs / 1000.0) : 0;
                            onProgress?.Invoke(new ApkDownloadProgress(ApkDownloadStage.Downloading, pct, downloaded, totalBytes, speed));
                        }
                    }
                }
            }

            onProgress?.Invoke(new ApkDownloadProgress(ApkDownloadStage.Verifying, 100, asset.Size, asset.Size, 0));
            if (File.Exists(targetPath)) File.Delete(targetPath);
            File.Move(partPath, targetPath);

            var finalSize = new FileInfo(targetPath).Length;
            lock (gate)
            {
                downloadedVersion = release.Version;
                downloadedApkPath = targetPath;
            }
            SetStatus(() => L.F("新版本 {0} 已下载", release.Version));
            Log.Debug($"updates: downloaded {safeName} ({finalSize} B)");
            onProgress?.Invoke(new ApkDownloadProgress(ApkDownloadStage.Ready, 100, finalSize, finalSize, 0));
            return targetPath;
        }
        catch (System.OperationCanceledException) when (ct.IsCancellationRequested)
        {
            TryDelete(partPath);
            throw;
        }
        catch (System.OperationCanceledException)
        {
            TryDelete(partPath);
            Log.Debug("updates: download timed out");
            var msg = L.T("连接超时，请检查网络或点「浏览器下载」");
            SetStatus(() => msg);
            onProgress?.Invoke(new ApkDownloadProgress(ApkDownloadStage.Failed, 0, 0, asset.Size, 0, msg));
            return null;
        }
        catch (Exception e)
        {
            TryDelete(partPath);
            Log.Debug($"updates: download failed ({e.GetType().Name})");
            var msg = L.F("下载失败（{0}），可重试或点「浏览器下载」", e.GetType().Name);
            SetStatus(() => msg);
            onProgress?.Invoke(new ApkDownloadProgress(ApkDownloadStage.Failed, 0, 0, asset.Size, 0, msg));
            return null;
        }
        finally
        {
            lock (gate) downloading = false;
            NotifyChanged();
        }
    }

    /// Launches Android's package installer for a downloaded APK, or opens unknown-source permission settings if needed.
    public ApkInstallResult InstallApk(Context activityContext, string apkPath)
    {
        if (string.IsNullOrWhiteSpace(apkPath) || !File.Exists(apkPath))
            return ApkInstallResult.Failed;

        try
        {
            if (OperatingSystem.IsAndroidVersionAtLeast(26))
            {
                var pm = activityContext.PackageManager;
                if (pm != null && !pm.CanRequestPackageInstalls())
                {
                    var permIntent = new Intent(
                        global::Android.Provider.Settings.ActionManageUnknownAppSources,
                        global::Android.Net.Uri.Parse($"package:{activityContext.PackageName}"));
                    permIntent.AddFlags(ActivityFlags.NewTask);
                    activityContext.StartActivity(permIntent);
                    return ApkInstallResult.NeedsPermission;
                }
            }

            var authority = $"{activityContext.PackageName}.fileprovider";
            var contentUri = FileProvider.GetUriForFile(activityContext, authority, new JavaFile(apkPath));
            var installIntent = new Intent(Intent.ActionView);
            installIntent.SetDataAndType(contentUri, "application/vnd.android.package-archive");
            installIntent.AddFlags(ActivityFlags.GrantReadUriPermission | ActivityFlags.NewTask);
            activityContext.StartActivity(installIntent);
            return ApkInstallResult.Launched;
        }
        catch (Exception e)
        {
            Log.Debug($"updates: install launch failed ({e.GetType().Name})");
            return ApkInstallResult.Failed;
        }
    }

    public static void OpenReleasePage(Context context, string url)
    {
        try
        {
            var intent = new Intent(Intent.ActionView, global::Android.Net.Uri.Parse(url));
            intent.AddFlags(ActivityFlags.NewTask);
            context.StartActivity(intent);
        }
        catch (Exception e)
        {
            Log.Debug($"updates: open release page failed ({e.GetType().Name})");
        }
    }

    private static string ReadInstalledVersion(Context ctx)
    {
        try
        {
            var pm = ctx.PackageManager;
            var pkg = ctx.PackageName;
            if (pm != null && !string.IsNullOrEmpty(pkg))
            {
                PackageInfo? info = OperatingSystem.IsAndroidVersionAtLeast(33)
                    ? pm.GetPackageInfo(pkg, PackageManager.PackageInfoFlags.Of(0L))
                    : pm.GetPackageInfo(pkg, 0);
                if (!string.IsNullOrWhiteSpace(info?.VersionName))
                    return info.VersionName.Trim();
            }
        }
        catch { }
        return "0.4.0";
    }

    private static IReadOnlyList<string> ReadSupportedAbis()
    {
        try
        {
            var abis = Build.SupportedAbis;
            if (abis != null && abis.Count > 0)
                return abis.Where(a => !string.IsNullOrWhiteSpace(a)).ToList();
        }
        catch { }
        return ["arm64-v8a"];
    }

    private static string SanitizeProductVersion(string v)
    {
        var clean = new string(v.Where(c => char.IsLetterOrDigit(c) || c is '.' or '-' or '_').ToArray());
        return clean.Length > 0 ? clean : "0.4.0";
    }

    private static void CleanOldApks(string dir, string keepFileName)
    {
        try
        {
            foreach (var file in Directory.EnumerateFiles(dir))
            {
                var name = Path.GetFileName(file);
                if (!string.Equals(name, keepFileName, StringComparison.OrdinalIgnoreCase))
                    TryDelete(file);
            }
        }
        catch { }
    }

    private static void TryDelete(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); } catch { }
    }
}
