using System.Globalization;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;

namespace HuiYi.Sync;

/// Coordinates bidirectional incremental cloud sync for completed sessions, organization, glossary, and templates.
/// UI-free and thread-safe; raises <see cref="Changed"/> on worker threads so AppModel can hop to the UI thread.
public sealed partial class SyncEngine : IDisposable
{
    private const string ManifestPath = "manifest.dat";
    private const string E2eeHeaderPath = "meta/e2ee.json";
    private const string GlossaryPath = "meta/glossary.dat";
    private const string TemplatesPath = "meta/templates.dat";
    private const string OrgPath = "meta/organization.dat";
    private const string VoicesPath = "meta/voices.dat";
    private const int MaxConflictRetries = 3;
    private static readonly TimeSpan TombstoneRetention = TimeSpan.FromDays(90);

    private readonly Func<SyncSettings> getSettings;
    private readonly SessionStore store;
    private readonly Glossary glossary;
    private readonly Func<List<NoteTemplate>> getTemplates;
    private readonly Action<List<NoteTemplate>> applyTemplates;
    private readonly VoiceLibrary? voices;
    private readonly Func<SyncSettings, ISyncTransport> transportFactory;
    private readonly Func<string?> readPassword;
    private readonly Func<string?> readPassphrase;
    private readonly string statePath;

    private readonly SemaphoreSlim syncGate = new(1, 1);
    private readonly object statusGate = new();
    private SyncStatus status = new(SyncState.Idle);
    private Timer? debounceTimer;
    private bool disposed;

    public event Action? Changed;

    public SyncStatus Status
    {
        get { lock (statusGate) return status; }
    }

    public SyncEngine(
        Func<SyncSettings> getSettings,
        SessionStore store,
        Glossary glossary,
        Func<List<NoteTemplate>> getTemplates,
        Action<List<NoteTemplate>> applyTemplates,
        Func<SyncSettings, ISyncTransport>? transportFactory = null,
        Func<string?>? readPassword = null,
        Func<string?>? readPassphrase = null,
        string? stateFilePath = null,
        VoiceLibrary? voices = null)
    {
        this.getSettings = getSettings;
        this.store = store;
        this.glossary = glossary;
        this.getTemplates = getTemplates;
        this.applyTemplates = applyTemplates;
        this.voices = voices;
        this.readPassword = readPassword ?? SyncSecrets.ReadPassword;
        this.readPassphrase = readPassphrase ?? SyncSecrets.ReadPassphrase;
        this.transportFactory = transportFactory ?? CreateWebDavTransport;
        statePath = stateFilePath ?? Path.Combine(Paths.Roaming, "sync-state.json");

        var initial = LoadState();
        if (initial.LastSyncAt is { } last)
            status = new(SyncState.Idle, LastSyncAt: last);
    }

    private ISyncTransport CreateDefaultTransport(SyncSettings cfg, string secret) =>
        cfg.BackendKind == SyncBackendKind.S3
            ? new S3Transport(
                cfg.NormalizedServerUrl(),
                cfg.Bucket.Trim(),
                cfg.EffectiveRegion(),
                cfg.NormalizedFolder(),
                cfg.Username.Trim(),
                secret,
                cfg.PathStyle)
            : new WebDavTransport(
                cfg.NormalizedServerUrl(),
                cfg.NormalizedFolder(),
                cfg.Username.Trim(),
                secret);

    private ISyncTransport CreateWebDavTransport(SyncSettings cfg) =>
        CreateDefaultTransport(cfg, readPassword() ?? "");

    /// Schedules a debounced background sync if cloud sync and auto-sync are enabled.
    public void RequestAutoSync(int delayMs = 3000)
    {
        if (disposed || Status.State == SyncState.Syncing) return;
        var cfg = getSettings();
        if (!cfg.Enabled || !cfg.AutoSync) return;
        if (!cfg.Validate(readPassword(), readPassphrase()).Ok) return;

        lock (statusGate)
        {
            if (disposed) return;
            debounceTimer ??= new Timer(_ => _ = SyncNowAsync(), null, Timeout.Infinite, Timeout.Infinite);
            debounceTimer.Change(Math.Max(200, delayMs), Timeout.Infinite);
        }
    }

    public async Task<SyncTestResult> TestConnectionAsync(SyncSettings cfg, string? password, string? passphrase, CancellationToken ct = default)
    {
        var validation = cfg.Validate(password, passphrase);
        if (!validation.Ok)
            return new(false, SyncFailure.NotConfigured, validation.Error.ToString());

        using var transport = transportFactory == CreateWebDavTransport
            ? CreateDefaultTransport(cfg, password!)
            : transportFactory(cfg);

        var conn = await transport.TestConnectionAsync(ct).ConfigureAwait(false);
        if (!conn.Ok) return conn;

        // Also validate E2EE compatibility against any existing remote header.
        try
        {
            var e2eeBlob = await transport.GetAsync(E2eeHeaderPath, null, ct).ConfigureAwait(false);
            if (e2eeBlob.Status == SyncBlobStatus.Ok && e2eeBlob.Data is { Length: > 0 })
            {
                var header = JsonSerializer.Deserialize<SyncE2eeHeader>(e2eeBlob.Data, Json.Options);
                if (header != null && !string.IsNullOrEmpty(header.Salt) && !string.IsNullOrEmpty(header.Check))
                {
                    if (!cfg.EncryptEnabled || string.IsNullOrWhiteSpace(passphrase))
                        return new(false, SyncFailure.PassphraseRequired);
                    var key = SyncCodec.DeriveKey(passphrase, Convert.FromBase64String(header.Salt));
                    if (!SyncCodec.VerifyKeyCheck(header.Check, key))
                        return new(false, SyncFailure.WrongPassphrase);
                }
            }
        }
        catch (SyncTransportException ex)
        {
            return new(false, ex.Failure, ex.Message);
        }
        catch (Exception ex) when (ex is JsonException or FormatException)
        {
            return new(false, SyncFailure.CorruptData, ex.GetType().Name);
        }

        return new(true);
    }

    public SessionStore.TranscriptChange ChangeLocalTranscript(SessionStore.TranscriptPreview preview, Session? replacement, AudioArchive.Identity? archive)
    {
        if (!syncGate.Wait(0)) return SessionStore.TranscriptChange.SyncEnabled;
        try { return store.ChangeTranscript(preview, replacement, () => getSettings().Enabled, archive); }
        finally { syncGate.Release(); }
    }

    public async Task<SyncResult> SyncNowAsync(CancellationToken ct = default)
    {
        // Settings can change while a prior sync or a local draft commit holds the gate.
        await syncGate.WaitAsync(ct).ConfigureAwait(false);
        var editsSince = store.MeetingEditVersion;
        try
        {
            var cfg = getSettings();
            if (!cfg.Enabled) return new(false, SyncFailure.NotConfigured);
            var password = readPassword();
            var passphrase = readPassphrase();
            var validation = cfg.Validate(password, passphrase);
            if (!validation.Ok)
            {
                var fail = new SyncResult(false, SyncFailure.NotConfigured, validation.Error.ToString());
                SetStatus(new(SyncState.Failed, Status.LastSyncAt, Status.LastSummary, fail.Failure, fail.Detail));
                return fail;
            }
            SetStatus(new(SyncState.Syncing, Status.LastSyncAt, Status.LastSummary));
            store.Flush();

            using var transport = transportFactory(cfg);
            var result = await RunSyncCoreAsync(cfg, passphrase, transport, editsSince, ct).ConfigureAwait(false);
            if (result.Ok)
            {
                SetStatus(new(SyncState.Succeeded, DateTime.UtcNow, result.Summary, SyncFailure.None, null));
                Log.Debug($"sync: ok (up={result.Summary?.UploadedSessions}, down={result.Summary?.DownloadedSessions}, del={result.Summary?.DeletedSessions}, meta={result.Summary?.UpdatedMetadata}, 304={result.Summary?.SkippedNotModified})");
            }
            else
            {
                SetStatus(new(SyncState.Failed, Status.LastSyncAt, result.Summary ?? Status.LastSummary, result.Failure, result.Detail));
                Log.Debug($"sync: failed ({result.Failure})");
            }
            return result;
        }
        catch (SyncTransportException ex)
        {
            SetStatus(new(SyncState.Failed, Status.LastSyncAt, Status.LastSummary, ex.Failure, ex.Message));
            Log.Debug($"sync: transport error ({ex.Failure})");
            return new(false, ex.Failure, ex.Message);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            SetStatus(new(SyncState.Idle, Status.LastSyncAt, Status.LastSummary));
            throw;
        }
        catch (Exception ex)
        {
            SetStatus(new(SyncState.Failed, Status.LastSyncAt, Status.LastSummary, SyncFailure.ServerError, ex.GetType().Name));
            Log.Debug($"sync: unexpected error ({ex.GetType().Name})");
            return new(false, SyncFailure.ServerError, ex.GetType().Name);
        }
        finally
        {
            syncGate.Release();
            // Sync itself raises Store.Changed, so only a real title or todo edit warrants a follow-up.
            if (!ct.IsCancellationRequested && store.MeetingEditVersion != editsSince) RequestAutoSync(200);
        }
    }

    private async Task<SyncResult> RunSyncCoreAsync(SyncSettings cfg, string? passphrase, ISyncTransport transport,
        long editsSince, CancellationToken ct)
    {
        var now = DateTime.UtcNow;
        var state = LoadState();
        var fingerprint = $"{cfg.Preset}|{cfg.NormalizedServerUrl()}|{cfg.Bucket.Trim()}|{cfg.EffectiveRegion()}|{cfg.NormalizedFolder()}|{cfg.Username.Trim()}|{cfg.EncryptEnabled}";
        if (!string.Equals(state.RemoteFingerprint, fingerprint, StringComparison.Ordinal))
        {
            // Switched remote target or encryption mode: reset ETag/known tracking without deleting any local data.
            state = new LocalSyncState { RemoteFingerprint = fingerprint };
        }

        // 1. Resolve optional E2EE key and check remote encryption header.
        var key = await ResolveEncryptionKeyAsync(cfg, passphrase, transport, ct).ConfigureAwait(false);

        var observedGlossaryIds = new HashSet<string>(StringComparer.Ordinal);
        for (var attempt = 0; attempt < MaxConflictRetries; attempt++)
        {
            var local = CaptureLocalSnapshot(state, now, observedGlossaryIds);
            observedGlossaryIds.UnionWith(local.GlossaryIds);
            var hasLocalDiff = HasLocalChanges(local, state);
            var heldCorrections = local.Sessions.Where(p => HoldsGlossaryCorrection(p.Value.Session)).Select(p => p.Key)
                .ToHashSet(StringComparer.Ordinal);
            var awaitingUndoSync = local.Sessions.Values.Any(item => item.Session.LocalTranscript?.UndoneGlossaryTranscriptHash != null
                && !heldCorrections.Contains(item.Session.Id));

            // 2. Fetch remote manifest with conditional If-None-Match on first attempt.
            var etagToCheck = attempt == 0 ? StrongManifestTag(state.LastManifestETag) : null;
            var manifestBlob = await transport.GetAsync(ManifestPath, etagToCheck, ct).ConfigureAwait(false);

            if (manifestBlob.Status == SyncBlobStatus.NotModified && !hasLocalDiff && !awaitingUndoSync &&
                store.OrganizationRevision == local.OrganizationRevision && glossary.TryApplySynced(local.GlossaryRevision, null))
            {
                state.LastSyncAt = now;
                SaveState(state);
                return new(true, Summary: new SyncSummary(0, 0, 0, false, true) { HeldGlossaryCorrections = heldCorrections.Count });
            }

            SyncManifest remoteManifest;
            string? remoteManifestETag = null;
            bool forceReencrypt = false;

            if (manifestBlob.Status == SyncBlobStatus.NotModified)
            {
                // Local has edits while remote is unchanged; pull full manifest so we can merge cleanly.
                manifestBlob = await transport.GetAsync(ManifestPath, null, ct).ConfigureAwait(false);
            }

            if (manifestBlob.Status == SyncBlobStatus.NotFound)
            {
                remoteManifest = new SyncManifest { Encrypted = key != null, UpdatedAt = now };
            }
            else if (manifestBlob.Status == SyncBlobStatus.Ok && manifestBlob.Data is { Length: > 0 })
            {
                remoteManifestETag = StrongManifestTag(manifestBlob.ETag);
                if (remoteManifestETag == null)
                    return new(false, SyncFailure.UnsafeManifest, "The existing manifest has no usable strong ETag. No meeting body or manifest was published or retired.");
                var plainManifest = SyncCodec.Decode(manifestBlob.Data, key);
                remoteManifest = Deserialize<SyncManifest>(plainManifest);
                if (key != null && !remoteManifest.Encrypted)
                    forceReencrypt = true;
            }
            else
            {
                return new(false, SyncFailure.CorruptData, "The existing manifest could not be read.");
            }

            var nextManifest = new SyncManifest
            {
                Version = 1,
                UpdatedAt = now,
                Encrypted = key != null,
                Sessions = new(remoteManifest.Sessions, StringComparer.Ordinal),
                Glossary = remoteManifest.Glossary,
                Templates = remoteManifest.Templates,
                Organization = remoteManifest.Organization,
                Voices = remoteManifest.Voices,
            };

            var uploadedSessions = 0;
            var downloadedSessions = 0;
            var deletedSessions = 0;
            var manifestChanged = forceReencrypt || manifestBlob.Status == SyncBlobStatus.NotFound;

            // Stage new bodies before publishing their manifest entries. A rejected If-Match
            // must not overwrite bytes referenced by someone else's committed manifest.
            await using var staged = new StagedSessionBodies(transport);
            var syncedUndos = new List<(string Id, Guid Revision)>();
            void ConfirmUndoAfterCommit(SerializedSession item)
            {
                if (item.Session.LocalTranscript is { UndoneGlossaryTranscriptHash: not null } undo)
                    syncedUndos.Add((item.Session.Id, undo.Revision));
            }

            async Task PublishSession(string id, SerializedSession item)
            {
                var path = SessionRemotePath(item.Session);
                staged.Paths.Add(path);
                await UploadBytesAsync(transport, path, item.Bytes, key, ct).ConfigureAwait(false);
                nextManifest.Sessions[id] = new SyncSessionEntry
                {
                    Id = id, Path = path, UpdatedAt = now, Sha256 = item.Sha256,
                };
                manifestChanged = true;
                uploadedSessions++;
                ConfirmUndoAfterCommit(item);
            }

            var readConflict = false;
            var quarantined = new HashSet<string>(StringComparer.Ordinal);
            var allSessionIds = local.Sessions.Keys.Concat(local.DeletedSessions.Keys)
                .Concat(remoteManifest.Sessions.Keys).Distinct(StringComparer.Ordinal).ToList();
            foreach (var id in allSessionIds)
            {
                // Keep the existing correction hold for old drafts that cannot safely travel
                // with a different transcript. A draft with explicit source provenance can.
                if (id == store.LiveId || heldCorrections.Contains(id)) continue;
                local.Sessions.TryGetValue(id, out var locItem);
                remoteManifest.Sessions.TryGetValue(id, out var remEntry);
                state.KnownSessions.TryGetValue(id, out var known);
                var localModified = locItem != null && locItem.Sha256 != known?.Sha256;

                if (remEntry is { Deleted: true })
                {
                    if (locItem == null) continue;
                    if (localModified && locItem.UpdatedAt > remEntry.UpdatedAt.AddSeconds(2))
                        await PublishSession(id, locItem).ConfigureAwait(false);
                    else if (store.DeleteSynced(id))
                    {
                        local.Sessions.Remove(id);
                        local.DeletedSessions[id] = remEntry.UpdatedAt;
                        deletedSessions++;
                    }
                    continue;
                }

                if (locItem == null && local.DeletedSessions.TryGetValue(id, out var deletedAt)
                    && (remEntry == null || remEntry.UpdatedAt <= deletedAt.AddSeconds(2)))
                {
                    nextManifest.Sessions[id] = new SyncSessionEntry
                    {
                        Id = id, Path = remEntry?.Path ?? "", UpdatedAt = deletedAt, Deleted = true,
                    };
                    manifestChanged = true;
                    if (remEntry != null) deletedSessions++;
                    continue;
                }

                if (remEntry == null)
                {
                    if (locItem != null) await PublishSession(id, locItem).ConfigureAwait(false);
                    continue;
                }
                if (locItem != null && locItem.Sha256 == remEntry.Sha256)
                {
                    if (forceReencrypt) await PublishSession(id, locItem).ConfigureAwait(false);
                    else ConfirmUndoAfterCommit(locItem);
                    continue;
                }
                var remoteModified = remEntry.Sha256 != (known?.RemoteSha256 ?? known?.Sha256);
                if (locItem != null && !remoteModified)
                {
                    if (localModified || forceReencrypt) await PublishSession(id, locItem).ConfigureAwait(false);
                    else ConfirmUndoAfterCommit(locItem);
                    continue;
                }

                var pulled = await DownloadSessionAsync(transport, remEntry, key, ct).ConfigureAwait(false);
                if (pulled == null)
                {
                    var latest = await transport.GetAsync(ManifestPath, remoteManifestETag, ct).ConfigureAwait(false);
                    if (latest.Status != SyncBlobStatus.NotModified && !manifestBlob.Data.AsSpan().SequenceEqual(latest.Data))
                    {
                        readConflict = true;
                        break; // A newer manifest may already have retired the requested body.
                    }
                    quarantined.Add(id);
                    continue; // The body disagrees with a stable manifest. Leave this meeting alone.
                }
                var merge = locItem != null && (localModified || locItem.Session.LocalTranscript?.HasSyncTranscriptProtection == true);
                var incoming = merge ? MergeSessions(locItem!.Session, pulled, localModified && locItem.UpdatedAt >= remEntry.UpdatedAt) : pulled;
                if (!store.UpsertSynced(incoming, editsSince, out var saved)) continue;
                var savedItem = SerializeSession(saved!, remEntry.UpdatedAt);
                local.DeletedSessions.Remove(id);
                local.Sessions[id] = savedItem;
                if (!merge) downloadedSessions++;
                // Publish real edits retained at save time, not mere reformatting of the remote JSON.
                if (forceReencrypt || savedItem.Sha256 != SerializeSession(pulled, remEntry.UpdatedAt).Sha256)
                    await PublishSession(id, savedItem).ConfigureAwait(false);
                else ConfirmUndoAfterCommit(savedItem);
            }
            if (readConflict) continue;

            // Prune expired tombstones (>90 days).
            foreach (var stale in nextManifest.Sessions.Values.Where(v => v.Deleted && now - v.UpdatedAt > TombstoneRetention).Select(v => v.Id).ToList())
            {
                nextManifest.Sessions.Remove(stale);
                manifestChanged = true;
            }

            // 4. Reconcile glossary, custom templates, and session organization.
            var metaUpdated = false;
            var (glChanged, glRef, glHash, glIds, glDeleted) = await SyncGlossaryAsync(transport, key, local, remoteManifest.Glossary, state, observedGlossaryIds, now, forceReencrypt, ct).ConfigureAwait(false);
            if (glChanged) { nextManifest.Glossary = glRef; manifestChanged = true; metaUpdated = true; }
            else if (glRef != null) nextManifest.Glossary = glRef;

            var (tplChanged, tplRef, tplHash, tplIds, tplDeleted) = await SyncTemplatesAsync(transport, key, local, remoteManifest.Templates, state, now, forceReencrypt, ct).ConfigureAwait(false);
            if (tplChanged) { nextManifest.Templates = tplRef; manifestChanged = true; metaUpdated = true; }
            else if (tplRef != null) nextManifest.Templates = tplRef;

            var organization = await SyncOrganizationAsync(transport, key, local, remoteManifest.Organization, state, now, forceReencrypt, ct).ConfigureAwait(false);
            if (organization is not { } syncedOrganization) continue;
            var (orgChanged, orgRef, orgHash, orgGroupIds, orgDeletedGroups, orgArchivedGroups) = syncedOrganization;
            if (orgChanged) { nextManifest.Organization = orgRef; manifestChanged = true; metaUpdated = true; }
            else if (orgRef != null) nextManifest.Organization = orgRef;

            var (voicesChanged, voicesRef, voicesHash, voiceIds, deletedVoiceIds) = voices != null
                ? await SyncVoicesAsync(transport, key, local, remoteManifest.Voices, state, now, forceReencrypt, ct).ConfigureAwait(false)
                : (false, remoteManifest.Voices, state.KnownVoicesHash ?? "", state.KnownVoiceIds, state.DeletedVoiceIds);
            if (voicesChanged) { nextManifest.Voices = voicesRef; manifestChanged = true; metaUpdated = true; }
            else if (voicesRef != null) nextManifest.Voices = voicesRef;

            // 5. Replace only the manifest we read, or create only when it still does not exist.
            string? finalETag = remoteManifestETag;
            if (manifestChanged)
            {
                var encodedManifest = SyncCodec.Encode(JsonSerializer.SerializeToUtf8Bytes(nextManifest, Json.Options), key);
                staged.MayBeReferenced = true; // A lost response cannot tell us whether the server committed it.
                var put = await transport.PutAsync(ManifestPath, encodedManifest, "application/octet-stream", remoteManifestETag, ct,
                    ifNoneMatch: manifestBlob.Status == SyncBlobStatus.NotFound ? "*" : null).ConfigureAwait(false);
                if (put.Status == SyncPutStatus.PreconditionFailed)
                {
                    Log.Debug($"sync: manifest 412 conflict, retrying ({attempt + 1}/{MaxConflictRetries})");
                    staged.MayBeReferenced = false;
                    continue;
                }
                finalETag = StrongManifestTag(put.ETag);
                if (finalETag == null)
                {
                    // Nutstore PUT does not return ETag header; read fresh ETag on next sync or leave null.
                    var check = await transport.GetAsync(ManifestPath, null, ct).ConfigureAwait(false);
                    finalETag = check.Data.AsSpan().SequenceEqual(encodedManifest) ? StrongManifestTag(check.ETag) : null;
                }
            }

            // 6. Persist updated local sync state.
            state.RemoteFingerprint = fingerprint;
            // Recheck held meetings and isolated bodies when their local or remote condition clears.
            state.LastManifestETag = quarantined.Count == 0 && heldCorrections.Count == 0 ? finalETag : null;
            if (quarantined.Count == 0) state.LastSyncAt = now;
            var knownSessions = local.Sessions.Where(kv => !quarantined.Contains(kv.Key) && !heldCorrections.Contains(kv.Key) && nextManifest.Sessions.ContainsKey(kv.Key))
                .ToDictionary(kv => kv.Key, kv =>
            {
                var entry = nextManifest.Sessions[kv.Key];
                return new LocalSyncItem
                {
                    Sha256 = kv.Value.Sha256,
                    RemoteSha256 = entry.Sha256 == kv.Value.Sha256 ? null : entry.Sha256,
                    UpdatedAt = entry.UpdatedAt,
                };
            }, StringComparer.Ordinal);
            foreach (var id in quarantined.Concat(heldCorrections))
                if (state.KnownSessions.TryGetValue(id, out var previous)) knownSessions[id] = previous;
            state.KnownSessions = knownSessions;
            state.DeletedSessions = PruneTombstones(local.DeletedSessions, now);

            state.KnownGlossaryHash = glHash;
            state.KnownGlossaryIds = glIds;
            state.DeletedGlossaryIds = PruneTombstones(glDeleted, now);

            state.KnownTemplatesHash = tplHash;
            state.KnownTemplateIds = tplIds;
            state.DeletedTemplateIds = PruneTombstones(tplDeleted, now);

            state.KnownOrgHash = orgHash;
            state.KnownGroupIds = orgGroupIds;
            state.KnownArchivedGroupIds = orgArchivedGroups;
            state.DeletedGroupIds = PruneTombstones(orgDeletedGroups, now);

            if (voices != null)
            {
                state.KnownVoicesHash = voicesHash;
                state.KnownVoiceIds = voiceIds;
                state.DeletedVoiceIds = PruneTombstones(deletedVoiceIds, now);
            }

            SaveState(state);
            // A staged body or a rejected manifest write is not an acknowledgment.
            foreach (var (id, revision) in syncedUndos) store.AcknowledgeGlossaryUndo(id, revision);
            var stillReferenced = nextManifest.Sessions.Values.Where(e => !e.Deleted).Select(e => e.Path).ToHashSet(StringComparer.Ordinal);
            var retired = remoteManifest.Sessions.Values.Where(e => !e.Deleted && !stillReferenced.Contains(e.Path)).Select(e => e.Path);
            await DeleteUnreferencedAsync(transport, retired, ct).ConfigureAwait(false);
            var summary = new SyncSummary(uploadedSessions, downloadedSessions, deletedSessions, metaUpdated, false)
                { HeldGlossaryCorrections = heldCorrections.Count };
            return quarantined.Count == 0 ? new(true, Summary: summary) : new(false, SyncFailure.SessionDataMismatch,
                "Session bodies did not match the manifest: " + string.Join(", ", quarantined.Order(StringComparer.Ordinal)), summary);
        }

        return new(false, SyncFailure.ConflictRetryExhausted, "Manifest conflict persisted after retries.");
    }

    private async Task<byte[]?> ResolveEncryptionKeyAsync(SyncSettings cfg, string? passphrase, ISyncTransport transport, CancellationToken ct)
    {
        var headerBlob = await transport.GetAsync(E2eeHeaderPath, null, ct).ConfigureAwait(false);
        if (headerBlob.Status == SyncBlobStatus.Ok && headerBlob.Data is { Length: > 0 })
        {
            var header = Deserialize<SyncE2eeHeader>(headerBlob.Data);
            if (!cfg.EncryptEnabled || string.IsNullOrWhiteSpace(passphrase))
                throw new SyncTransportException(SyncFailure.PassphraseRequired, "Remote sync folder is encrypted.");
            var salt = Convert.FromBase64String(header.Salt);
            var key = SyncCodec.DeriveKey(passphrase, salt);
            if (!SyncCodec.VerifyKeyCheck(header.Check, key))
                throw new SyncTransportException(SyncFailure.WrongPassphrase, "Wrong E2EE passphrase.");
            return key;
        }

        if (!cfg.EncryptEnabled) return null;
        if (string.IsNullOrWhiteSpace(passphrase))
            throw new SyncTransportException(SyncFailure.PassphraseRequired, "E2EE passphrase is empty.");

        var newSalt = SyncCodec.GenerateSalt();
        var newKey = SyncCodec.DeriveKey(passphrase, newSalt);
        var newHeader = new SyncE2eeHeader
        {
            Version = 1,
            Salt = Convert.ToBase64String(newSalt),
            Check = SyncCodec.CreateKeyCheck(newKey),
        };
        var headerBytes = JsonSerializer.SerializeToUtf8Bytes(newHeader, Json.Options);
        await transport.PutAsync(E2eeHeaderPath, headerBytes, "application/json", null, ct).ConfigureAwait(false);
        return newKey;
    }

    private async Task<(bool Changed, SyncBlobRef? Ref, string Hash, HashSet<string> Ids, Dictionary<string, DateTime> Deleted)> SyncGlossaryAsync(
        ISyncTransport transport,
        byte[]? key,
        LocalSnapshot local,
        SyncBlobRef? remoteRef,
        LocalSyncState state,
        HashSet<string> observedGlossaryIds,
        DateTime now,
        bool forceReencrypt,
        CancellationToken ct)
    {
        var localModified = !string.Equals(local.GlossaryHash, state.KnownGlossaryHash, StringComparison.Ordinal);
        var remoteExists = remoteRef != null && !string.IsNullOrEmpty(remoteRef.Path);
        var remoteModified = remoteExists && !string.Equals(remoteRef!.Sha256, state.KnownGlossaryHash, StringComparison.Ordinal);

        if (!localModified && !remoteModified && remoteExists && !forceReencrypt && glossary.TryApplySynced(local.GlossaryRevision, null))
            return (false, remoteRef, local.GlossaryHash, local.GlossaryIds, local.DeletedGlossaryIds);

        SyncGlossaryPayload? remotePayload = null;
        if (remoteExists)
        {
            var blob = await transport.GetAsync(remoteRef!.Path, null, ct).ConfigureAwait(false);
            if (blob.Status == SyncBlobStatus.Ok && blob.Data is { Length: > 0 })
                remotePayload = Deserialize<SyncGlossaryPayload>(SyncCodec.Decode(blob.Data, key));
        }

        var current = (Payload: local.Glossary, Hash: local.GlossaryHash, Ids: local.GlossaryIds, Revision: local.GlossaryRevision);
        SyncGlossaryPayload merged;
        byte[] mergedBytes;
        string mergedHash;
        while (true)
        {
            localModified = !string.Equals(current.Hash, state.KnownGlossaryHash, StringComparison.Ordinal);
            merged = MergeGlossary(current.Payload, remotePayload, localModified, remoteModified);
            mergedBytes = JsonSerializer.SerializeToUtf8Bytes(merged, Json.Options);
            mergedHash = SyncCodec.Sha256Hex(mergedBytes);
            var replacement = remotePayload != null && mergedHash != current.Hash ? merged : null;
            if (glossary.TryApplySynced(current.Revision, replacement)) break;

            // Rebase after the network wait. Removed IDs from the old snapshot become tombstones,
            // including a global term moved into a project. No project terms enter this payload.
            ct.ThrowIfCancellationRequested();
            current = CaptureGlossary(state, now, observedGlossaryIds);
            observedGlossaryIds.UnionWith(current.Ids);
        }

        var needsUpload = forceReencrypt || !remoteExists || !string.Equals(mergedHash, remoteRef!.Sha256, StringComparison.Ordinal);
        SyncBlobRef? finalRef = remoteRef;
        if (needsUpload)
        {
            await UploadBytesAsync(transport, GlossaryPath, mergedBytes, key, ct).ConfigureAwait(false);
            finalRef = new SyncBlobRef { Path = GlossaryPath, UpdatedAt = now, Sha256 = mergedHash };
        }

        var finalIds = merged.Terms.Select(t => t.Id).ToHashSet(StringComparer.Ordinal);
        observedGlossaryIds.UnionWith(finalIds);
        return (needsUpload || remoteModified, finalRef, mergedHash, finalIds, merged.DeletedIds);
    }

    private static SyncGlossaryPayload MergeGlossary(
        SyncGlossaryPayload local,
        SyncGlossaryPayload? remote,
        bool localModified,
        bool remoteModified)
    {
        if (remote == null) return local;

        var deleted = new Dictionary<string, DateTime>(local.DeletedIds, StringComparer.Ordinal);
        foreach (var (id, at) in remote.DeletedIds)
            if (!deleted.TryGetValue(id, out var existing) || at > existing) deleted[id] = at;

        var byId = new Dictionary<string, GlossaryTerm>(StringComparer.Ordinal);
        var localMap = local.Terms.ToDictionary(t => t.Id, StringComparer.Ordinal);
        var remoteMap = remote.Terms.ToDictionary(t => t.Id, StringComparer.Ordinal);

        foreach (var id in localMap.Keys.Concat(remoteMap.Keys).Distinct(StringComparer.Ordinal))
        {
            if (deleted.ContainsKey(id)) continue;
            var hasL = localMap.TryGetValue(id, out var l);
            var hasR = remoteMap.TryGetValue(id, out var r);
            if (hasL && !hasR) byId[id] = l!.Clone();
            else if (!hasL && hasR) byId[id] = r!.Clone();
            else if (hasL && hasR)
            {
                var winner = (localModified && !remoteModified ? l! : r!).Clone();
                var other = localModified && !remoteModified ? r! : l!;
                winner.Misheard = winner.Misheard.Concat(other.Misheard).Distinct(StringComparer.Ordinal).ToList();
                foreach (var (lang, tr) in other.Translations)
                    winner.Translations.TryAdd(lang, tr);
                if (string.IsNullOrEmpty(winner.Note)) winner.Note = other.Note;
                byId[id] = winner;
            }
        }

        // Deduplicate terms created independently on two devices with identical Text.
        var deduped = new List<GlossaryTerm>();
        var byText = new Dictionary<string, GlossaryTerm>(StringComparer.Ordinal);
        foreach (var term in byId.Values.OrderBy(t => t.Id, StringComparer.Ordinal))
        {
            if (byText.TryGetValue(term.Text, out var existing))
            {
                existing.Misheard = existing.Misheard.Concat(term.Misheard).Distinct(StringComparer.Ordinal).ToList();
                foreach (var (lang, tr) in term.Translations) existing.Translations.TryAdd(lang, tr);
                if (string.IsNullOrEmpty(existing.Note)) existing.Note = term.Note;
            }
            else
            {
                byText[term.Text] = term;
                deduped.Add(term);
            }
        }

        var mergedScopes = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        foreach (var (g, list) in remote.Scopes) mergedScopes[g] = list.Distinct(StringComparer.Ordinal).ToList();
        foreach (var (g, list) in local.Scopes)
        {
            if (mergedScopes.TryGetValue(g, out var existing))
                mergedScopes[g] = existing.Concat(list).Distinct(StringComparer.Ordinal).ToList();
            else
                mergedScopes[g] = list.Distinct(StringComparer.Ordinal).ToList();
        }
        var activeGroups = deduped.Select(t => t.Group).ToHashSet(StringComparer.Ordinal);
        foreach (var g in mergedScopes.Keys.Where(g => !activeGroups.Contains(g)).ToList())
            mergedScopes.Remove(g);

        return new SyncGlossaryPayload { Terms = deduped, Scopes = mergedScopes, DeletedIds = deleted };
    }

    private async Task<(bool Changed, SyncBlobRef? Ref, string Hash, HashSet<string> Ids, Dictionary<string, DateTime> Deleted)> SyncTemplatesAsync(
        ISyncTransport transport,
        byte[]? key,
        LocalSnapshot local,
        SyncBlobRef? remoteRef,
        LocalSyncState state,
        DateTime now,
        bool forceReencrypt,
        CancellationToken ct)
    {
        var localModified = !string.Equals(local.TemplatesHash, state.KnownTemplatesHash, StringComparison.Ordinal);
        var remoteExists = remoteRef != null && !string.IsNullOrEmpty(remoteRef.Path);
        var remoteModified = remoteExists && !string.Equals(remoteRef!.Sha256, state.KnownTemplatesHash, StringComparison.Ordinal);

        if (!localModified && !remoteModified && remoteExists && !forceReencrypt)
            return (false, remoteRef, local.TemplatesHash, local.TemplateIds, local.DeletedTemplateIds);

        SyncTemplatesPayload? remotePayload = null;
        if (remoteExists)
        {
            var blob = await transport.GetAsync(remoteRef!.Path, null, ct).ConfigureAwait(false);
            if (blob.Status == SyncBlobStatus.Ok && blob.Data is { Length: > 0 })
                remotePayload = Deserialize<SyncTemplatesPayload>(SyncCodec.Decode(blob.Data, key));
        }

        var merged = MergeTemplates(local.Templates, remotePayload, localModified, remoteModified);
        var mergedBytes = JsonSerializer.SerializeToUtf8Bytes(merged, Json.Options);
        var mergedHash = SyncCodec.Sha256Hex(mergedBytes);

        if (remotePayload != null && !string.Equals(mergedHash, local.TemplatesHash, StringComparison.Ordinal))
            applyTemplates(merged.Templates);

        var needsUpload = forceReencrypt || !remoteExists || !string.Equals(mergedHash, remoteRef!.Sha256, StringComparison.Ordinal);
        SyncBlobRef? finalRef = remoteRef;
        if (needsUpload)
        {
            await UploadBytesAsync(transport, TemplatesPath, mergedBytes, key, ct).ConfigureAwait(false);
            finalRef = new SyncBlobRef { Path = TemplatesPath, UpdatedAt = now, Sha256 = mergedHash };
        }

        var finalIds = merged.Templates.Select(t => t.Id).ToHashSet(StringComparer.Ordinal);
        return (needsUpload || remoteModified, finalRef, mergedHash, finalIds, merged.DeletedIds);
    }

    private static SyncTemplatesPayload MergeTemplates(
        SyncTemplatesPayload local,
        SyncTemplatesPayload? remote,
        bool localModified,
        bool remoteModified)
    {
        if (remote == null) return local;

        var deleted = new Dictionary<string, DateTime>(local.DeletedIds, StringComparer.Ordinal);
        foreach (var (id, at) in remote.DeletedIds)
            if (!deleted.TryGetValue(id, out var existing) || at > existing) deleted[id] = at;

        var localMap = local.Templates.Where(t => !t.BuiltIn).ToDictionary(t => t.Id, StringComparer.Ordinal);
        var remoteMap = remote.Templates.Where(t => !t.BuiltIn).ToDictionary(t => t.Id, StringComparer.Ordinal);
        var merged = new List<NoteTemplate>();

        foreach (var id in localMap.Keys.Concat(remoteMap.Keys).Distinct(StringComparer.Ordinal).OrderBy(x => x, StringComparer.Ordinal))
        {
            if (deleted.ContainsKey(id)) continue;
            var hasL = localMap.TryGetValue(id, out var l);
            var hasR = remoteMap.TryGetValue(id, out var r);
            if (hasL && !hasR) merged.Add(l!);
            else if (!hasL && hasR) merged.Add(r!);
            else if (hasL && hasR) merged.Add(localModified && !remoteModified ? l! : r!);
        }

        return new SyncTemplatesPayload { Templates = merged, DeletedIds = deleted };
    }

    private async Task<(bool Changed, SyncBlobRef? Ref, string Hash, HashSet<string> GroupIds,
        Dictionary<string, DateTime> DeletedGroups, HashSet<string> ArchivedGroupIds)?> SyncOrganizationAsync(
        ISyncTransport transport,
        byte[]? key,
        LocalSnapshot local,
        SyncBlobRef? remoteRef,
        LocalSyncState state,
        DateTime now,
        bool forceReencrypt,
        CancellationToken ct)
    {
        var localModified = !string.Equals(local.OrgHash, state.KnownOrgHash, StringComparison.Ordinal);
        var remoteExists = remoteRef != null && !string.IsNullOrEmpty(remoteRef.Path);
        var remoteModified = remoteExists && !string.Equals(remoteRef!.Sha256, state.KnownOrgHash, StringComparison.Ordinal);

        if (!localModified && !remoteModified && remoteExists && !forceReencrypt)
        {
            if (store.OrganizationRevision != local.OrganizationRevision) return null;
            return (false, remoteRef, local.OrgHash, local.GroupIds, local.DeletedGroupIds, ArchivedGroupIds(local.Organization.Groups));
        }

        SyncOrganizationPayload? remotePayload = null;
        if (remoteExists)
        {
            var blob = await transport.GetAsync(remoteRef!.Path, null, ct).ConfigureAwait(false);
            if (blob.Status == SyncBlobStatus.Ok && blob.Data is { Length: > 0 })
                remotePayload = Deserialize<SyncOrganizationPayload>(SyncCodec.Decode(blob.Data, key));
        }

        var merged = MergeOrganization(local.Organization, remotePayload, localModified, remoteModified, state);
        var mergedBytes = JsonSerializer.SerializeToUtf8Bytes(merged, Json.Options);
        var mergedHash = SyncCodec.Sha256Hex(mergedBytes);

        if (remotePayload != null && !string.Equals(mergedHash, local.OrgHash, StringComparison.Ordinal))
        {
            var groups = merged.Groups.Select(g => new SessionGroup(g.Id, g.Name) { Archived = g.Archived == true });
            var entries = merged.Sessions.ToDictionary(kv => kv.Key, kv => (kv.Value.GroupId, kv.Value.Archived), StringComparer.Ordinal);
            if (!store.TryApplyOrganizationSnapshot(groups, entries, local.OrganizationRevision)) return null;
        }
        else if (store.OrganizationRevision != local.OrganizationRevision) return null;

        var needsUpload = forceReencrypt || !remoteExists || !string.Equals(mergedHash, remoteRef!.Sha256, StringComparison.Ordinal);
        SyncBlobRef? finalRef = remoteRef;
        if (needsUpload)
        {
            await UploadBytesAsync(transport, OrgPath, mergedBytes, key, ct).ConfigureAwait(false);
            finalRef = new SyncBlobRef { Path = OrgPath, UpdatedAt = now, Sha256 = mergedHash };
        }

        var finalGroupIds = merged.Groups.Select(g => g.Id).ToHashSet(StringComparer.Ordinal);
        return (needsUpload || remoteModified, finalRef, mergedHash, finalGroupIds, merged.DeletedGroupIds, ArchivedGroupIds(merged.Groups));
    }

    private static HashSet<string> ArchivedGroupIds(IEnumerable<SyncOrganizationGroup> groups) =>
        groups.Where(g => g.Archived == true).Select(g => g.Id).ToHashSet(StringComparer.Ordinal);

    private static SyncOrganizationPayload MergeOrganization(
        SyncOrganizationPayload local,
        SyncOrganizationPayload? remote,
        bool localModified,
        bool remoteModified,
        LocalSyncState state)
    {
        if (remote == null) return local;

        var deletedGroups = new Dictionary<string, DateTime>(local.DeletedGroupIds, StringComparer.Ordinal);
        foreach (var (id, at) in remote.DeletedGroupIds)
            if (!deletedGroups.TryGetValue(id, out var existing) || at > existing) deletedGroups[id] = at;

        var groups = new List<SyncOrganizationGroup>();
        var idToCanonicalId = new Dictionary<string, string>(StringComparer.Ordinal);
        var nameToId = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        var orderedSources = localModified && !remoteModified
            ? local.Groups.Concat(remote.Groups)
            : remote.Groups.Concat(local.Groups);

        var localArchived = local.Groups.ToDictionary(g => g.Id, g => g.Archived, StringComparer.Ordinal);
        var remoteArchived = remote.Groups.DistinctBy(g => g.Id, StringComparer.Ordinal)
            .ToDictionary(g => g.Id, g => g.Archived, StringComparer.Ordinal);
        foreach (var g in orderedSources)
        {
            if (deletedGroups.ContainsKey(g.Id)) continue;
            if (idToCanonicalId.ContainsKey(g.Id)) continue;
            if (nameToId.TryGetValue(g.Name, out var existingId))
            {
                idToCanonicalId[g.Id] = existingId;
                continue;
            }
            idToCanonicalId[g.Id] = g.Id;
            nameToId[g.Name] = g.Id;
            // Missing on the remote means it expressed no change to the group's archive state.
            var localFlag = localArchived.GetValueOrDefault(g.Id);
            var remoteFlag = remoteArchived.GetValueOrDefault(g.Id);
            var archived = g.Archived ?? localFlag ?? (state.KnownArchivedGroupIds?.Contains(g.Id) == true);
            if (state.KnownArchivedGroupIds is { } knownArchived && state.KnownGroupIds.Contains(g.Id) &&
                localFlag is bool localValue && remoteFlag is bool remoteValue && localValue != remoteValue)
                archived = localValue != knownArchived.Contains(g.Id) ? localValue : remoteValue;
            groups.Add(g with { Archived = archived });
        }

        var archivedGroupIds = ArchivedGroupIds(groups);
        var sessions = new Dictionary<string, SyncOrganizationEntry>(StringComparer.Ordinal);
        var first = localModified && !remoteModified ? remote.Sessions : local.Sessions;
        var second = localModified && !remoteModified ? local.Sessions : remote.Sessions;

        foreach (var src in new[] { first, second })
        {
            foreach (var (sid, entry) in src)
            {
                var mappedGroup = entry.GroupId != null ? idToCanonicalId.GetValueOrDefault(entry.GroupId) : null;
                // A newer or remapped membership can arrive separately from a group's archive.
                var archived = entry.Archived || (mappedGroup != null && archivedGroupIds.Contains(mappedGroup));
                if (mappedGroup == null && !archived)
                {
                    sessions.Remove(sid);
                    continue;
                }
                sessions[sid] = new SyncOrganizationEntry { GroupId = mappedGroup, Archived = archived };
            }
        }

        return new SyncOrganizationPayload
        {
            Groups = groups,
            Sessions = sessions,
            DeletedGroupIds = deletedGroups,
        };
    }

    private async Task<(bool Changed, SyncBlobRef? Ref, string Hash, HashSet<string> Ids, Dictionary<string, DateTime> Deleted)> SyncVoicesAsync(
        ISyncTransport transport,
        byte[]? key,
        LocalSnapshot local,
        SyncBlobRef? remoteRef,
        LocalSyncState state,
        DateTime now,
        bool forceReencrypt,
        CancellationToken ct)
    {
        var localModified = !string.Equals(local.VoicesHash, state.KnownVoicesHash, StringComparison.Ordinal);
        var remoteExists = remoteRef != null && !string.IsNullOrEmpty(remoteRef.Path);
        var remoteModified = remoteExists && !string.Equals(remoteRef!.Sha256, state.KnownVoicesHash, StringComparison.Ordinal);

        if (!localModified && !remoteModified && remoteExists && !forceReencrypt)
            return (false, remoteRef, local.VoicesHash, local.VoiceIds, local.DeletedVoiceIds);

        SyncVoicesPayload? remotePayload = null;
        if (remoteExists)
        {
            var blob = await transport.GetAsync(remoteRef!.Path, null, ct).ConfigureAwait(false);
            if (blob.Status == SyncBlobStatus.Ok && blob.Data is { Length: > 0 })
                remotePayload = Deserialize<SyncVoicesPayload>(SyncCodec.Decode(blob.Data, key));
        }

        var merged = MergeVoices(local.Voices, remotePayload, localModified, remoteModified);
        var mergedBytes = JsonSerializer.SerializeToUtf8Bytes(merged, Json.Options);
        var mergedHash = SyncCodec.Sha256Hex(mergedBytes);

        if (remotePayload != null && !string.Equals(mergedHash, local.VoicesHash, StringComparison.Ordinal))
            voices!.ApplySynced(merged.Profiles);

        var needsUpload = forceReencrypt || !remoteExists || !string.Equals(mergedHash, remoteRef!.Sha256, StringComparison.Ordinal);
        SyncBlobRef? finalRef = remoteRef;
        if (needsUpload)
        {
            await UploadBytesAsync(transport, VoicesPath, mergedBytes, key, ct).ConfigureAwait(false);
            finalRef = new SyncBlobRef { Path = VoicesPath, UpdatedAt = now, Sha256 = mergedHash };
        }

        var finalIds = merged.Profiles.Select(p => p.Id).ToHashSet(StringComparer.Ordinal);
        return (needsUpload || remoteModified, finalRef, mergedHash, finalIds, merged.DeletedIds);
    }

    internal static SyncVoicesPayload MergeVoices(
        SyncVoicesPayload local,
        SyncVoicesPayload? remote,
        bool localModified,
        bool remoteModified)
    {
        if (remote == null) return local;

        var deleted = new Dictionary<string, DateTime>(local.DeletedIds, StringComparer.Ordinal);
        foreach (var (id, at) in remote.DeletedIds)
            if (!deleted.TryGetValue(id, out var existing) || at > existing) deleted[id] = at;

        var localMap = local.Profiles.ToDictionary(p => p.Id, StringComparer.Ordinal);
        var remoteMap = remote.Profiles.ToDictionary(p => p.Id, StringComparer.Ordinal);
        var byId = new List<VoiceProfile>();

        foreach (var id in localMap.Keys.Concat(remoteMap.Keys).Distinct(StringComparer.Ordinal).OrderBy(x => x, StringComparer.Ordinal))
        {
            if (deleted.ContainsKey(id)) continue;
            var hasL = localMap.TryGetValue(id, out var l);
            var hasR = remoteMap.TryGetValue(id, out var r);
            if (hasL && !hasR) byId.Add(l!);
            else if (!hasL && hasR) byId.Add(r!);
            else if (hasL && hasR)
            {
                var winner = l!.UpdatedAt > r!.UpdatedAt || (l.UpdatedAt == r.UpdatedAt && localModified && !remoteModified) ? l : r;
                byId.Add(KeepCentered(winner, ReferenceEquals(winner, l) ? r : l));
            }
        }

        // Deduplicate profiles sharing the same name across devices, keeping the newer / more-sampled one.
        var deduped = new Dictionary<string, VoiceProfile>(StringComparer.CurrentCultureIgnoreCase);
        foreach (var p in byId)
        {
            var key = p.Name.Trim();
            if (!deduped.TryGetValue(key, out var existing)) deduped[key] = p;
            else if (p.UpdatedAt > existing.UpdatedAt || (p.UpdatedAt == existing.UpdatedAt && p.Samples > existing.Samples))
                deduped[key] = KeepCentered(p, existing);
            else deduped[key] = KeepCentered(existing, p);
        }

        return new SyncVoicesPayload
        {
            Profiles = deduped.Values.OrderBy(p => p.Id, StringComparer.Ordinal).ToList(),
            DeletedIds = deleted,
        };

        // A legacy client can update the raw profile while dropping fields it cannot read.
        static VoiceProfile KeepCentered(VoiceProfile winner, VoiceProfile other) =>
            winner.Centered == null && other.Centered?.Length == winner.Embedding.Length
                ? new VoiceProfile
                {
                    Id = winner.Id, Name = winner.Name, UpdatedAt = winner.UpdatedAt,
                    Embedding = winner.Embedding, Samples = winner.Samples,
                    Centered = other.Centered, CenteredSamples = other.CenteredSamples,
                }
                : winner;
    }

    /// Merges concurrent meeting edits, using the unmodified remote transcript to resolve local adoption protection.
    internal static Session MergeSessions(Session local, Session remote, bool preferLocal)
    {
        var primary = preferLocal ? local : remote;
        var secondary = preferLocal ? remote : local;
        var copy = JsonSerializer.Deserialize<Session>(JsonSerializer.Serialize(primary, Json.Options), Json.Options)!;

        copy.TemplateId ??= secondary.TemplateId;
        copy.SpeakerDisplay ??= secondary.SpeakerDisplay;
        if (string.IsNullOrWhiteSpace(copy.UserNotes) && !string.IsNullOrWhiteSpace(secondary.UserNotes))
            copy.UserNotes = secondary.UserNotes;
        var reviewedOwner = ReviewedDraftOwner(local, remote);
        var protectedTranscript = reviewedOwner ?? SessionStore.ProtectedSyncTranscript(local, remote);
        if (protectedTranscript != null)
        {
            if (protectedTranscript != primary) SessionStore.CopySyncTranscript(copy, protectedTranscript);
        }
        else if (secondary.Lines.Count > copy.Lines.Count)
        {
            copy.Lines = Deserialize<List<TranscriptLine>>(JsonSerializer.SerializeToUtf8Bytes(secondary.Lines, Json.Options));
        }

        // A transcript choice is not a draft choice. Prefer its own drafts on ties, but a newer
        // independent draft from either device remains available to review, even when it is stale.
        var draftPrimary = protectedTranscript ?? primary;
        var draftSecondary = draftPrimary == local ? remote : local;
        var cleanedSource = reviewedOwner == null && draftSecondary.Cleaned is { } alternateClean
            && (draftPrimary.Cleaned == null || alternateClean.UpdatedAt > draftPrimary.Cleaned.UpdatedAt)
            ? draftSecondary : draftPrimary;
        if (cleanedSource != primary)
            copy.Cleaned = cleanedSource.Cleaned is { } clean
                ? Deserialize<CleanTranscript>(JsonSerializer.SerializeToUtf8Bytes(clean, Json.Options)) : null;

        copy.DraftReview = reviewedOwner?.DraftReview;
        copy.DraftConflicts = MergeDraftConflicts(local, remote, reviewedOwner);

        var notesSource = draftPrimary;
        var legacyStaleNotes = local.LocalTranscript?.NotesStale == true && local.Notes?.SyncTranscriptSource == null;
        if ((!legacyStaleNotes || protectedTranscript != null) && draftSecondary.Notes is { } alternate)
        {
            var current = draftPrimary.Notes;
            var newer = Nullable.Compare(alternate.UpdatedAt, current?.UpdatedAt);
            if (current == null || newer > 0 || newer == 0 && current.IsEmpty && current.Todos.Count == 0
                && (!alternate.IsEmpty || alternate.Todos.Count > 0))
                notesSource = draftSecondary;
        }
        if (notesSource != primary)
            copy.Notes = notesSource.Notes is { } notes
                ? Deserialize<MeetingNotes>(JsonSerializer.SerializeToUtf8Bytes(notes, Json.Options)) : null;
        var otherNotes = notesSource == local ? remote.Notes : local.Notes;

        var starred = local.Lines.Concat(remote.Lines).Where(l => l.Starred == true).Select(l => l.Id).ToHashSet(StringComparer.Ordinal);
        foreach (var line in copy.Lines)
            if (starred.Contains(line.Id)) line.Starred = true;

        if (protectedTranscript == null)
        {
            if (secondary.VoiceNames != null)
            {
                copy.VoiceNames ??= new();
                foreach (var (k, v) in secondary.VoiceNames)
                    copy.VoiceNames.TryAdd(k, v);
            }
            if (secondary.VoiceGuesses != null)
            {
                copy.VoiceGuesses ??= new();
                foreach (var (k, v) in secondary.VoiceGuesses)
                    copy.VoiceGuesses.TryAdd(k, v);
            }
            if (secondary.VoiceVectors != null)
            {
                copy.VoiceVectors ??= new();
                foreach (var (k, v) in secondary.VoiceVectors)
                    copy.VoiceVectors.TryAdd(k, (float[])v.Clone());
            }
        }
        if (reviewedOwner != null) MergeReviewedTranslations(copy, draftSecondary);
        SessionStore.ReconcileSyncDrafts(copy, local, notesSource, cleanedSource, protectedTranscript);
        var staleNotes = copy.NotesAreStale;
        if (!staleNotes && copy.Notes != null && otherNotes != null)
            MergeTodoStates(copy.Notes, otherNotes);

        // Meetings from older peers have no timestamps. Keep their legacy completed-wins rule.
        if (!staleNotes && copy.Notes != null && local.Notes != null && remote.Notes != null)
        {
            static string Key(NoteItem item) => TodoCenter.ItemKey(item.Text, item.Owner, item.Due);
            var completed = TodoCenter.RawItems(local.Notes).Concat(TodoCenter.RawItems(remote.Notes))
                .Where(t => t.Done == true && t.DoneAt == null).Select(Key)
                .Where(key => local.TodoCompletionEdits?.ContainsKey(key) != true && remote.TodoCompletionEdits?.ContainsKey(key) != true)
                .ToHashSet(StringComparer.Ordinal);
            if (TodoCenter.RawItems(copy.Notes).Any(t => t.DoneAt == null && t.Done != true && completed.Contains(Key(t))))
            {
                copy.Notes = Deserialize<MeetingNotes>(JsonSerializer.SerializeToUtf8Bytes(copy.Notes, Json.Options));
                foreach (var t in TodoCenter.RawItems(copy.Notes))
                    if (t.DoneAt == null && completed.Contains(Key(t))) t.Done = true;
            }
        }

        SessionStore.MergeMeetingEdits(copy, secondary);
        return copy;
    }

    private static void MergeTodoStates(MeetingNotes target, MeetingNotes other)
    {
        static bool IsNewerState(NoteItem candidate, NoteItem existing)
        {
            if (candidate.DoneAt is { } cAt)
                return existing.DoneAt == null || cAt > existing.DoneAt.Value;
            return existing.DoneAt == null && candidate.Done == true && existing.Done != true;
        }

        var byId = new Dictionary<string, NoteItem>(StringComparer.Ordinal);
        var byKey = new Dictionary<string, NoteItem>(StringComparer.Ordinal);
        foreach (var item in TodoCenter.RawItems(other))
        {
            if (!string.IsNullOrWhiteSpace(item.Id))
            {
                if (!byId.TryGetValue(item.Id, out var cur) || IsNewerState(item, cur))
                    byId[item.Id] = item;
            }
            var key = TodoCenter.ItemKey(item.Text, item.Owner, item.Due);
            if (!byKey.TryGetValue(key, out var curKey) || IsNewerState(item, curKey))
                byKey[key] = item;
        }

        // If `target` was regenerated more recently than `other`, do not let pre-regeneration checkmarks bleed into fresh todos.
        var targetRegenerated = other.UpdatedAt != default && target.UpdatedAt > other.UpdatedAt;

        foreach (var t in TodoCenter.RawItems(target))
        {
            NoteItem? match = null;
            if (!string.IsNullOrWhiteSpace(t.Id))
                byId.TryGetValue(t.Id, out match);
            if (match == null)
            {
                var key = TodoCenter.ItemKey(t.Text, t.Owner, t.Due);
                if (byKey.TryGetValue(key, out var byK)
                    && (string.IsNullOrWhiteSpace(t.Id) || string.IsNullOrWhiteSpace(byK.Id) || string.Equals(t.Id, byK.Id, StringComparison.Ordinal)))
                {
                    match = byK;
                }
            }
            if (match == null) continue;

            if (string.IsNullOrWhiteSpace(t.Id) && !string.IsNullOrWhiteSpace(match.Id))
                t.Id = match.Id;

            if (match.DoneAt is { } matchAt)
            {
                if (targetRegenerated && matchAt <= target.UpdatedAt) continue;
                if (t.DoneAt == null || matchAt > t.DoneAt.Value)
                {
                    t.Done = match.Done == true ? true : null;
                    t.DoneAt = matchAt;
                }
            }
            else if (t.DoneAt == null && !targetRegenerated && match.Done == true)
            {
                t.Done = true;
            }
        }
    }

    private sealed record SerializedSession(Session Session, byte[] Bytes, string Sha256, DateTime UpdatedAt);

    private sealed class LocalSnapshot
    {
        public Dictionary<string, SerializedSession> Sessions { get; init; } = new(StringComparer.Ordinal);
        public Dictionary<string, DateTime> DeletedSessions { get; init; } = new(StringComparer.Ordinal);
        public SyncGlossaryPayload Glossary { get; init; } = new();
        public string GlossaryHash { get; init; } = "";
        public long GlossaryRevision { get; init; }
        public HashSet<string> GlossaryIds { get; init; } = new(StringComparer.Ordinal);
        public Dictionary<string, DateTime> DeletedGlossaryIds { get; init; } = new(StringComparer.Ordinal);
        public SyncTemplatesPayload Templates { get; init; } = new();
        public string TemplatesHash { get; init; } = "";
        public HashSet<string> TemplateIds { get; init; } = new(StringComparer.Ordinal);
        public Dictionary<string, DateTime> DeletedTemplateIds { get; init; } = new(StringComparer.Ordinal);
        public SyncOrganizationPayload Organization { get; init; } = new();
        public string OrgHash { get; init; } = "";
        public long OrganizationRevision { get; init; }
        public HashSet<string> GroupIds { get; init; } = new(StringComparer.Ordinal);
        public Dictionary<string, DateTime> DeletedGroupIds { get; init; } = new(StringComparer.Ordinal);
        public SyncVoicesPayload Voices { get; init; } = new();
        public string VoicesHash { get; init; } = "";
        public HashSet<string> VoiceIds { get; init; } = new(StringComparer.Ordinal);
        public Dictionary<string, DateTime> DeletedVoiceIds { get; init; } = new(StringComparer.Ordinal);
    }

    private LocalSnapshot CaptureLocalSnapshot(LocalSyncState state, DateTime now, HashSet<string> observedGlossaryIds)
    {
        var liveId = store.LiveId;
        var sessions = new Dictionary<string, SerializedSession>(StringComparer.Ordinal);
        foreach (var s in store.All)
        {
            if (s.Id == liveId || !s.HasSyncableDrafts) continue;
            var snap = store.Snapshot(s.Id);
            if (snap?.HasSyncableDrafts != true) continue;
            var item = SerializeSession(snap, now);
            if (state.KnownSessions.TryGetValue(s.Id, out var known) && string.Equals(known.Sha256, item.Sha256, StringComparison.Ordinal))
                item = item with { UpdatedAt = known.UpdatedAt };
            sessions[s.Id] = item;
        }

        var deletedSessions = new Dictionary<string, DateTime>(state.DeletedSessions, StringComparer.Ordinal);
        foreach (var knownId in state.KnownSessions.Keys)
        {
            if (knownId != liveId && !sessions.ContainsKey(knownId) && !deletedSessions.ContainsKey(knownId))
                deletedSessions[knownId] = now;
        }
        foreach (var activeId in sessions.Keys)
            deletedSessions.Remove(activeId);

        var (glPayload, glHash, glIds, glRevision) = CaptureGlossary(state, now, observedGlossaryIds);

        var customTemplates = getTemplates().Where(t => !t.BuiltIn).ToList();
        var tplIds = customTemplates.Select(t => t.Id).ToHashSet(StringComparer.Ordinal);
        var tplDeleted = new Dictionary<string, DateTime>(state.DeletedTemplateIds, StringComparer.Ordinal);
        foreach (var oldId in state.KnownTemplateIds)
            if (!tplIds.Contains(oldId) && !tplDeleted.ContainsKey(oldId)) tplDeleted[oldId] = now;
        foreach (var id in tplIds) tplDeleted.Remove(id);
        var tplPayload = new SyncTemplatesPayload { Templates = customTemplates, DeletedIds = tplDeleted };
        var tplHash = SyncCodec.Sha256Hex(JsonSerializer.SerializeToUtf8Bytes(tplPayload, Json.Options));

        var (groups, orgEntries) = store.ExportOrganizationSnapshot(out var orgRevision);
        var groupIds = groups.Select(g => g.Id).ToHashSet(StringComparer.Ordinal);
        var groupDeleted = new Dictionary<string, DateTime>(state.DeletedGroupIds, StringComparer.Ordinal);
        foreach (var oldId in state.KnownGroupIds)
            if (!groupIds.Contains(oldId) && !groupDeleted.ContainsKey(oldId)) groupDeleted[oldId] = now;
        foreach (var id in groupIds) groupDeleted.Remove(id);
        var orgPayload = new SyncOrganizationPayload
        {
            Groups = groups.Select(g => new SyncOrganizationGroup(g.Id, g.Name, g.Archived)).ToList(),
            Sessions = orgEntries.ToDictionary(kv => kv.Key, kv => new SyncOrganizationEntry { GroupId = kv.Value.GroupId, Archived = kv.Value.Archived }, StringComparer.Ordinal),
            DeletedGroupIds = groupDeleted,
        };
        var orgHash = SyncCodec.Sha256Hex(JsonSerializer.SerializeToUtf8Bytes(orgPayload, Json.Options));

        var voiceProfiles = voices?.ExportSnapshot() ?? [];
        var voiceIds = voiceProfiles.Select(p => p.Id).ToHashSet(StringComparer.Ordinal);
        var voiceDeleted = new Dictionary<string, DateTime>(state.DeletedVoiceIds, StringComparer.Ordinal);
        foreach (var oldId in state.KnownVoiceIds)
            if (!voiceIds.Contains(oldId) && !voiceDeleted.ContainsKey(oldId)) voiceDeleted[oldId] = now;
        foreach (var id in voiceIds) voiceDeleted.Remove(id);
        var voicesPayload = new SyncVoicesPayload
        {
            Profiles = voiceProfiles.OrderBy(p => p.Id, StringComparer.Ordinal).ToList(),
            DeletedIds = voiceDeleted,
        };
        var voicesHash = voices != null
            ? SyncCodec.Sha256Hex(JsonSerializer.SerializeToUtf8Bytes(voicesPayload, Json.Options))
            : (state.KnownVoicesHash ?? "");

        return new LocalSnapshot
        {
            Sessions = sessions,
            DeletedSessions = deletedSessions,
            Glossary = glPayload,
            GlossaryHash = glHash,
            GlossaryIds = glIds,
            DeletedGlossaryIds = glPayload.DeletedIds,
            GlossaryRevision = glRevision,
            Templates = tplPayload,
            TemplatesHash = tplHash,
            TemplateIds = tplIds,
            DeletedTemplateIds = tplDeleted,
            Organization = orgPayload,
            OrgHash = orgHash,
            OrganizationRevision = orgRevision,
            GroupIds = groupIds,
            DeletedGroupIds = groupDeleted,
            Voices = voicesPayload,
            VoicesHash = voicesHash,
            VoiceIds = voiceIds,
            DeletedVoiceIds = voiceDeleted,
        };
    }

    private (SyncGlossaryPayload Payload, string Hash, HashSet<string> Ids, long Revision) CaptureGlossary(
        LocalSyncState state, DateTime now, IEnumerable<string> observedIds)
    {
        var (terms, scopes) = glossary.ExportSnapshot(out var revision);
        var glIds = terms.Select(t => t.Id).ToHashSet(StringComparer.Ordinal);
        var glDeleted = new Dictionary<string, DateTime>(state.DeletedGlossaryIds, StringComparer.Ordinal);
        foreach (var oldId in state.KnownGlossaryIds.Concat(observedIds))
            if (!glIds.Contains(oldId) && !glDeleted.ContainsKey(oldId)) glDeleted[oldId] = now;
        foreach (var id in glIds) glDeleted.Remove(id);
        var glPayload = new SyncGlossaryPayload { Terms = terms, Scopes = scopes, DeletedIds = glDeleted };
        var glHash = SyncCodec.Sha256Hex(JsonSerializer.SerializeToUtf8Bytes(glPayload, Json.Options));
        return (glPayload, glHash, glIds, revision);
    }

    private bool HasLocalChanges(LocalSnapshot local, LocalSyncState state)
    {
        if (local.Sessions.Count != state.KnownSessions.Count) return true;
        foreach (var (id, item) in local.Sessions)
            if (!state.KnownSessions.TryGetValue(id, out var known) || !string.Equals(known.Sha256, item.Sha256, StringComparison.Ordinal))
                return true;
        if (!string.Equals(local.GlossaryHash, state.KnownGlossaryHash, StringComparison.Ordinal)) return true;
        if (!string.Equals(local.TemplatesHash, state.KnownTemplatesHash, StringComparison.Ordinal)) return true;
        if (!string.Equals(local.OrgHash, state.KnownOrgHash, StringComparison.Ordinal)) return true;
        if (voices != null && !string.Equals(local.VoicesHash, state.KnownVoicesHash, StringComparison.Ordinal)) return true;
        return false;
    }

    private static SerializedSession SerializeSession(Session s, DateTime updatedAt)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(s, Json.Options);
        return new(s, bytes, SyncCodec.Sha256Hex(bytes), updatedAt);
    }

    private static string SessionRemotePath(Session s)
    {
        var bucket = s.StartedAt.ToUniversalTime().ToString("yyyy-MM", CultureInfo.InvariantCulture);
        return $"sessions/{bucket}/{s.Id}-{Guid.NewGuid():N}.dat";
    }

    private static async Task UploadBytesAsync(ISyncTransport transport, string path, byte[] plainBytes, byte[]? key, CancellationToken ct)
    {
        var encoded = SyncCodec.Encode(plainBytes, key);
        var put = await transport.PutAsync(path, encoded, "application/octet-stream", null, ct).ConfigureAwait(false);
        if (put.Status != SyncPutStatus.Ok)
            throw new SyncTransportException(SyncFailure.ServerError, "Payload upload was rejected.");
    }

    private static async Task<Session?> DownloadSessionAsync(ISyncTransport transport, SyncSessionEntry entry, byte[]? key, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(entry.Path)) return null;
        var blob = await transport.GetAsync(entry.Path, null, ct).ConfigureAwait(false);
        if (blob.Status != SyncBlobStatus.Ok || blob.Data is not { Length: > 0 }) return null;
        var plain = SyncCodec.Decode(blob.Data, key);
        if (SyncCodec.Sha256Hex(plain) != entry.Sha256) return null;
        var session = Deserialize<Session>(plain);
        return session.Id != entry.Id || !session.HasSyncableDrafts ? null : session;
    }

    private static string? StrongManifestTag(string? tag)
    {
        if (string.IsNullOrEmpty(tag)) return null;
        if (EntityTagHeaderValue.TryParse(tag, out var parsed) && !parsed.IsWeak && parsed.Tag != "*") return tag;
        // Nutstore uses bare opaque tokens; never accept weak tags, wildcard or a list of values.
        return tag.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.') ? tag : null;
    }

    private sealed class StagedSessionBodies(ISyncTransport transport) : IAsyncDisposable
    {
        internal List<string> Paths { get; } = [];
        internal bool MayBeReferenced { get; set; }

        public async ValueTask DisposeAsync()
        {
            if (!MayBeReferenced)
                await DeleteUnreferencedAsync(transport, Paths, CancellationToken.None).ConfigureAwait(false);
        }
    }

    private static async Task DeleteUnreferencedAsync(ISyncTransport transport, IEnumerable<string> paths, CancellationToken ct)
    {
        foreach (var path in paths)
        {
            try { await transport.DeleteAsync(path, ct).ConfigureAwait(false); }
            catch (SyncTransportException ex) { Log.Debug($"sync: could not remove an unreferenced body ({ex.Failure})"); }
        }
    }

    private static T Deserialize<T>(byte[] utf8Json)
    {
        try
        {
            return JsonSerializer.Deserialize<T>(utf8Json, Json.Options)
                ?? throw new SyncTransportException(SyncFailure.CorruptData, $"Null payload for {typeof(T).Name}");
        }
        catch (JsonException ex)
        {
            throw new SyncTransportException(SyncFailure.CorruptData, $"Invalid JSON for {typeof(T).Name}", inner: ex);
        }
    }

    private static Dictionary<string, DateTime> PruneTombstones(Dictionary<string, DateTime> source, DateTime now) =>
        source.Where(kv => now - kv.Value <= TombstoneRetention).ToDictionary(kv => kv.Key, kv => kv.Value, StringComparer.Ordinal);

    private LocalSyncState LoadState()
    {
        try
        {
            if (File.Exists(statePath))
                return JsonSerializer.Deserialize<LocalSyncState>(File.ReadAllText(statePath, Encoding.UTF8), Json.Options) ?? new();
        }
        catch (Exception e)
        {
            Log.Debug($"sync: state unreadable ({e.GetType().Name}), starting fresh");
        }
        return new();
    }

    private void SaveState(LocalSyncState state)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(statePath)!);
            var tmp = statePath + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(state, Json.Options), Encoding.UTF8);
            File.Move(tmp, statePath, overwrite: true);
        }
        catch (Exception e)
        {
            Log.Debug($"sync: state save failed ({e.GetType().Name})");
        }
    }

    private void SetStatus(SyncStatus next)
    {
        lock (statusGate) status = next;
        Changed?.Invoke();
    }

    public void Dispose()
    {
        lock (statusGate)
        {
            disposed = true;
            debounceTimer?.Dispose();
            debounceTimer = null;
        }
        syncGate.Dispose();
    }
}
