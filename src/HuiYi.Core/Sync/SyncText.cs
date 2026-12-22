using HuiYi.Localization;

namespace HuiYi.Sync;

/// Shared localized status and error messages for Windows and Android sync UIs.
public static class SyncText
{
    public static string ValidationMessage(SyncValidationError error, SyncBackendKind kind = SyncBackendKind.WebDav) => error switch
    {
        SyncValidationError.InvalidServerUrl => kind == SyncBackendKind.S3
            ? L.T("请填写正确的 Endpoint 地址（以 http:// 或 https:// 开头）")
            : L.T("请填写正确的 WebDAV 服务器地址（以 http:// 或 https:// 开头）"),
        SyncValidationError.MissingBucket => L.T("请填写存储桶（Bucket）名称"),
        SyncValidationError.MissingUsername => kind == SyncBackendKind.S3
            ? L.T("请填写 Access Key ID / SecretId")
            : L.T("请填写 WebDAV 账号"),
        SyncValidationError.MissingPassword => kind == SyncBackendKind.S3
            ? L.T("请填写 Access Key Secret / SecretKey")
            : L.T("请填写 WebDAV 应用密码"),
        SyncValidationError.MissingPassphrase => L.T("已开启端到端加密，请先填写加密口令"),
        _ => "",
    };

    public static string FailureMessage(SyncFailure failure, SyncBackendKind kind = SyncBackendKind.WebDav) => failure switch
    {
        SyncFailure.NotConfigured => L.T("请先填写完整的同步信息并保存"),
        SyncFailure.AuthFailed => kind == SyncBackendKind.S3
            ? L.T("Access Key / Secret Key 无效或无存储桶读写权限，请检查密钥、地域（Region）和权限策略")
            : L.T("账号或应用密码不对，请检查（坚果云需使用第三方应用密码，而非登录密码）"),
        SyncFailure.BucketNotFound => L.T("找不到指定的存储桶（Bucket），请检查桶名与地域是否匹配（腾讯云 COS 桶名需包含 -APPID）"),
        SyncFailure.NetworkError => L.T("无法连接同步服务器，请检查网络或服务器地址"),
        SyncFailure.RateLimited => L.T("同步请求过于频繁，请稍后再试"),
        SyncFailure.ConflictRetryExhausted => L.T("多端同时写入冲突，请稍后重试"),
        SyncFailure.PassphraseRequired => L.T("云端数据已开启端到端加密，请开启加密并填写相同口令"),
        SyncFailure.WrongPassphrase => L.T("加密口令不对，无法解密云端数据"),
        SyncFailure.CorruptData => L.T("云端同步数据格式异常，请检查同步目录"),
        SyncFailure.UnsafeManifest => L.T("服务器未提供可靠的同步版本标记（ETag），已停止同步以保护数据。"),
        SyncFailure.SessionDataMismatch => L.T("部分云端会议记录与同步清单不一致，已跳过；其他会议正常同步。请恢复云端记录后重试。"),
        _ => L.T("同步失败，请稍后重试"),
    };

    public static string FormatStatus(SyncSettings settings, SyncStatus status)
    {
        if (!settings.Enabled)
            return L.T("未开启：填写下方同步信息并测试连接后即可在电脑与手机间同步");

        if (status.State == SyncState.Syncing)
            return L.T("正在同步…");

        if (status.State == SyncState.Failed && status.LastFailure != SyncFailure.None)
            return FailureMessage(status.LastFailure, settings.BackendKind);

        if (status.LastSyncAt is { } last)
        {
            var local = last.ToLocalTime().ToString("MM-dd HH:mm");
            var text = status.LastSummary is { AnyChanges: true } sum
                ? L.F("上次同步 {0}（上传 {1} 场、下载 {2} 场）", local, sum.UploadedSessions, sum.DownloadedSessions)
                : L.F("已同步 · 上次检查 {0}", local);
            return status.LastSummary is { HeldGlossaryCorrections: > 0 } held
                ? text + "\n" + L.F("有 {0} 场已校正的会议仍有旧稿待更新，已跳过同步。", held.HeldGlossaryCorrections)
                : text;
        }

        return L.T("已开启，等待首次同步");
    }
}
