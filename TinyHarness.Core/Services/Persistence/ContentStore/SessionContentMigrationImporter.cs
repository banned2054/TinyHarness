using Microsoft.Data.Sqlite;
using System.Collections.Immutable;
using System.Globalization;
using System.Text.Json;
using TinyHarness.Core.Models.Persistence;
using static TinyHarness.Core.Services.Persistence.ContentStore.SessionContentBackupFiles;
using static TinyHarness.Core.Services.Persistence.ContentStore.SessionContentMigrationMarkers;
using static TinyHarness.Core.Services.Persistence.ContentStore.SessionContentSchema;
using Error = TinyHarness.Core.Services.Persistence.ContentStore.SessionContentErrorCategory;

namespace TinyHarness.Core.Services.Persistence.ContentStore;

/// <summary>
///     <para>独占导入旧正文并对账，仅停在 Importing。</para>
///     <para>Imports and reconciles legacy content exclusively, stopping at Importing.</para>
/// </summary>
internal static class SessionContentMigrationImporter
{
    internal const string SourceEvidenceRelativePath = "content-v2/.import-source.v1";
    private const string OriginEvidenceRelativePath = "content-v2/.origin-source.v1";

    internal static async Task ImportAsync(
        string directory, CancellationToken token, string? preservation = null, Action<string>? cut = null,
        MaintenanceEvidence? prepared = null, string? sidebar = null)
    {
        var root = Root(directory);
        var originState = "S2";
        var originPath = Resolve(root, OriginEvidenceRelativePath);
        var report = await SessionContentMigrationProbe.InspectAsync(root, 0, token).ConfigureAwait(false);
        if (report.Allowed.HasFlag(MigrationOperation.Organize))
        {
            originState = "S1";
            ArgumentNullException.ThrowIfNull(preservation);
            Separate(root, Root(preservation));
            var manifest = await SessionLegacyPreservation.VerifyAsync(preservation, token).ConfigureAwait(false);
            Require(manifest.State == "S1" && manifest.SourceFingerprint == report.SourceFingerprint);
            // 在组织迁移前持久化原始 S1 来源证据（content-v2 被 Probe/Snapshot 排除），防止迁完中断后误判为 S2。
            await WriteOrVerifyOriginEvidenceAsync(
                root, originPath, new MigrationOriginEvidence("S1", manifest.SourceFingerprint), token)
                .ConfigureAwait(false);
            await SessionStoreMigration.MigrateAsync(new(root) { SidebarPreferencesPath = sidebar }, token, async () =>
            {
                var names = Names(root);
                Require(!names.Contains(SessionStoreMigration.MarkerFileName) && !names.Contains(ContentFile) &&
                        !names.Contains(SessionStoreDatabase.DatabaseFileName));
                await CheckSourceAsync(root, manifest.SourceFingerprint, token).ConfigureAwait(false);
            }, prepared == null ? null : (db, tx, fingerprint, rows) =>
                SessionContentMaintenance.RecordPlacementAsync(db, tx, prepared!, fingerprint, rows, token),
                prepared == null ? null : async () =>
                {
                    prepared = await SessionContentMaintenance.PublishBindingAsync(root, prepared!, token);
                    cut?.Invoke("before-organization-marker");
                }, () => cut?.Invoke("organization-committed")).ConfigureAwait(false);
            cut?.Invoke("after-organize");
            report = await SessionContentMigrationProbe.InspectAsync(root, 0, token).ConfigureAwait(false);
            Require(report.Allowed.HasFlag(MigrationOperation.Import));
        }
        Require(report.Allowed.HasFlag(MigrationOperation.Import) || report.Allowed.HasFlag(MigrationOperation.Resume));
        if (prepared is { Origin: "S1", Identity: null })
            prepared = await SessionContentMaintenance.BindOrganizationAsync(root, prepared, token);
        using var lease = new Lease(root, token);
        var snapshot = await SessionLegacyRootSnapshot.CaptureAsync(root, token).ConfigureAwait(false);
        Require(snapshot.Fingerprint() == report.SourceFingerprint);
        using var pinned = SessionMigrationSourcePins.TryAcquire(root, snapshot, token);
        if (File.Exists(originPath))
        {
            var persistedOrigin = await ReadOriginEvidenceAsync(originPath, token).ConfigureAwait(false);
            Require(persistedOrigin.OriginState == "S1" &&
                    persistedOrigin.SourceFingerprint == snapshot.Fingerprint(), Error.IdentityOrOwnershipConflict);
            originState = "S1";
        }
        var org = ParseOrganization(await ReadAsync(SessionStoreMigration.MarkerFileName).ConfigureAwait(false));
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var resume = report.Authority.State == MigrationState.S3;
        var marker = resume ? ParseContent(await ReadAsync(ContentFile).ConfigureAwait(false)) :
            new ContentAuthorityMarker(ContentSchema, Guid.NewGuid().ToString("N"), org.MigrationId,
                                       org.StoreIdentity, "Importing", 3, 1, now, now, null);
        Require(org.Schema != V2 && marker.OrganizationMigrationId == org.MigrationId &&
                marker.StoreIdentity == org.StoreIdentity && marker.State == "Importing");

        var evidencePath = Resolve(root, SourceEvidenceRelativePath);
        if (resume)
        {
            // 即使在写外标后、首次提交 DB 前中断，也必须复核写外标前持久化的启动源指纹，阻止替换旧源重建基准。
            var evidence = await ReadSourceEvidenceAsync(evidencePath, token).ConfigureAwait(false);
            Require(evidence.ContentMigrationId == marker.ContentMigrationId &&
                    evidence.OrganizationMigrationId == org.MigrationId &&
                    evidence.StoreIdentity == org.StoreIdentity &&
                    evidence.SourceFingerprint == snapshot.Fingerprint(), Error.IdentityOrOwnershipConflict);
        }

        var options = new SqliteConnectionStringBuilder
        {
            DataSource = Resolve(root, SessionStoreDatabase.DatabaseFileName), Pooling = false,
            Mode = SqliteOpenMode.ReadWrite, ForeignKeys = true
        };
        await using var db = new SqliteConnection(options.ToString());
        await db.OpenAsync(token).ConfigureAwait(false);
        MigrationSource source;
        string[] ids;
        using (var tx = SessionContentDatabase.BeginImmediateTransaction(db))
        {
            var v2 = ReadMetaString(db, tx, "schema_version") == "2";
            var (identity, state) = v2 ? (VerifyV2UpgradePreconditions(db, tx), "None") :
                VerifyV3Structure(db, tx, requireNormalIsolatedCutoverNone: false);
            Require(identity == org.StoreIdentity && ReadMetaString(db, tx, "migration_id") == org.MigrationId &&
                    (state == "None" || resume && state == "Importing"));
            var files = new SortedDictionary<string, string>(snapshot.LegacyFileFingerprints, StringComparer.Ordinal);
            var deleted = report.Deleted.Order(StringComparer.Ordinal).ToArray();
            var epoch = SessionContentStoreEpoch.Read(db, tx);
            source = new(identity, org.MigrationId, marker.ContentMigrationId, epoch, snapshot.Fingerprint(),
                         files, deleted, SessionContentMigrationReconciler.Organization(db, tx, deleted));
            // 在导入事务内再次比对准备时的来源，防止预检后组织状态变化。
            if (prepared != null)
                Require(prepared.Fingerprint == source.Fingerprint && prepared.Origin == originState &&
                        (prepared.Identity == identity &&
                         prepared.OrganizationId == org.MigrationId &&
                         prepared.OrganizationDigest == source.OrganizationDigest),
                        Error.IdentityOrOwnershipConflict);
            var suffix = SessionLogFormat.LogFileSuffix;
            ids = files.Keys.Where(k => k.EndsWith(suffix, StringComparison.OrdinalIgnoreCase))
                       .Select(k => k[..^suffix.Length]).ToArray();
            Require(ids.All(IsId));
            if (!resume)
            {
                // 发布外标前先原子持久化启动源指纹证据，防止外标已落盘而 DB 尚未建标时源被替换。
                await WriteSourceEvidenceAsync(root, evidencePath,
                    new ImportSourceEvidence(marker.ContentMigrationId, org.MigrationId, org.StoreIdentity, source.Fingerprint, originState),
                    token).ConfigureAwait(false);
                var temp = Resolve(root, marker.ContentMigrationId + ".pending");
                await using (var stream = NewFile(temp))
                {
                    await JsonSerializer.SerializeAsync(stream, marker, MigrationMarkerContext.Default.ContentAuthorityMarker, token)
                                        .ConfigureAwait(false);
                    stream.Flush(true);
                }
                File.Move(temp, Resolve(root, ContentFile));
                cut?.Invoke("external");
            }
            if (state == "None")
            {
                if (v2)
                {
                    using var ddl = db.CreateCommand();
                    ddl.Transaction = tx;
                    ddl.CommandText = V3UpgradeSql;
                    ddl.ExecuteNonQuery();
                    UpsertMeta(db, tx, "schema_version", "3");
                    UpsertMeta(db, tx, ContentFormatVersionKey, "1");
                }
                using var empty = db.CreateCommand();
                empty.Transaction = tx;
                empty.CommandText = "SELECT 1 FROM session LIMIT 1";
                Require(empty.ExecuteScalar() == null);
                UpsertMeta(db, tx, ContentCutoverStateKey, "Importing");
                UpsertMeta(db, tx, ContentMigrationIdKey, marker.ContentMigrationId);
                UpsertMeta(db, tx, "store_epoch", epoch.ToString(CultureInfo.InvariantCulture));
                UpsertMeta(db, tx, SessionContentMigrationJournal.FingerprintKey, source.Fingerprint);
                foreach (var id in ids) new SessionContentMigrationJournal(id, source).Initialize(db, tx);
            }
            VerifyV3Structure(db, tx, identity, false);
            Require(ReadMetaString(db, tx, ContentMigrationIdKey) == marker.ContentMigrationId &&
                    ReadMetaString(db, tx, SessionContentMigrationJournal.FingerprintKey) == source.Fingerprint);
            await CheckSourceAsync(root, source.Fingerprint, token).ConfigureAwait(false);
            tx.Commit();
        }

        foreach (var id in ids)
        {
            var journal = new SessionContentMigrationJournal(id, source);
            List<MigrationMap> saved;
            using (var tx = db.BeginTransaction(deferred: true)) saved = [.. journal.Load(db, tx)];
            if (report.Deleted.Contains(id))
            {
                Require(saved.Count == 0);
                continue;
            }
            var lines = await SessionLegacyBatchConverter.ScanAsync(root, id, token).ConfigureAwait(false);
            Require(saved.Count <= lines.Count);
            var converter = new SessionLegacyBatchConverter(lines);
            foreach (var (batch, digest) in lines)
            {
                token.ThrowIfCancellationRequested();
                var plan = converter.ConvertBatch(batch, digest);
                using var tx = SessionContentDatabase.BeginImmediateTransaction(db);
                var fresh = batch.Sequence > saved.Count;
                if (fresh)
                {
                    Require(batch.Sequence == saved.Count + 1);
                    await AttachmentsAsync(root, plan, true, token, cut).ConfigureAwait(false);
                    Write(db, tx, source, converter.Identity!, plan, batch.WrittenUtc.ToUnixTimeMilliseconds(), cut);
                    saved.Add(plan.Map);
                    journal.Advance(db, tx, plan.Map);
                    cut?.Invoke("before");
                    if (pinned == null || batch.Sequence == lines.Count)
                        await CheckSourceAsync(root, source.Fingerprint, token).ConfigureAwait(false);
                    else
                        pinned.VerifyEntries(token);
                }
                journal.Verify(db, tx, saved[(int)batch.Sequence - 1], plan);
                tx.Commit();
                if (fresh) cut?.Invoke("after");
                converter.Accept(plan);
            }
        }
        await SessionContentMigrationReconciler.ReconcileAsync(root, db, source, ids, token).ConfigureAwait(false);

        async Task<byte[]> ReadAsync(string name)
        {
            await using var stream = SessionMigrationReadHandles.Read(Resolve(root, name));
            return await SessionContentMigrationProbe.ReadBoundedAsync(stream, token).ConfigureAwait(false);
        }
    }

    private static async Task WriteOrVerifyOriginEvidenceAsync(
        string root, string originPath, MigrationOriginEvidence expected, CancellationToken token)
    {
        if (File.Exists(originPath))
        {
            var existing = await ReadOriginEvidenceAsync(originPath, token).ConfigureAwait(false);
            Require(existing == expected, Error.IdentityOrOwnershipConflict);
            return;
        }
        var temp = originPath + ".tmp-" + Guid.NewGuid().ToString("N");
        using var pins = SessionMigrationReadHandles.EnsureDirectoryForPublish(root, Path.GetDirectoryName(originPath)!);
        try
        {
            await using (var stream = NewFile(temp))
            {
                await JsonSerializer.SerializeAsync(stream, expected,
                    SessionContentMigrationJsonContext.Default.MigrationOriginEvidence, token).ConfigureAwait(false);
                stream.Flush(true);
            }
            await MoveFileVerifiedByHandleAsync(temp, originPath, expectedSha256: null, expectedLength: null,
                                                replaceIfExists: false, token).ConfigureAwait(false);
        }
        catch
        {
            TryDeleteFile(temp);
            throw;
        }
    }

    internal static async Task<MigrationOriginEvidence> ReadOriginEvidenceAsync(string originPath, CancellationToken token)
    {
        var parent = Path.GetDirectoryName(originPath)
                  ?? throw new SessionContentStoreException(Error.InconsistentMigrationState, "Invalid origin evidence path.");
        using var pins = SessionMigrationReadHandles.Pin(parent);
        SessionLegacyRootSnapshot.CheckPath(originPath);
        await using var stream = SessionMigrationReadHandles.Read(originPath);
        var bytes = await SessionContentMigrationProbe.ReadBoundedAsync(stream, token).ConfigureAwait(false);
        try
        {
            var evidence = JsonSerializer.Deserialize(bytes, SessionContentMigrationJsonContext.Default.MigrationOriginEvidence)
                        ?? throw new SessionContentStoreException(Error.DataCorruption, "Empty origin evidence.");
            Require(evidence.OriginState is "S1" or "S2" &&
                    evidence.SourceFingerprint is { Length: 64 } &&
                    evidence.SourceFingerprint.All(char.IsAsciiHexDigitLower), Error.DataCorruption);
            return evidence;
        }
        catch (JsonException ex)
        {
            throw new SessionContentStoreException(Error.DataCorruption, "Corrupted origin evidence.", ex);
        }
    }

    private static async Task WriteSourceEvidenceAsync(
        string root, string evidencePath, ImportSourceEvidence evidence, CancellationToken token)
    {
        var temp = evidencePath + ".tmp-" + Guid.NewGuid().ToString("N");
        // 全程固定目录链（含创建、写入、原子发布与异常清理），消除重解析点替换窗口。
        using var pins = SessionMigrationReadHandles.EnsureDirectoryForPublish(root, Path.GetDirectoryName(evidencePath)!);
        try
        {
            await using (var stream = NewFile(temp))
            {
                await JsonSerializer.SerializeAsync(stream, evidence,
                    SessionContentMigrationJsonContext.Default.ImportSourceEvidence, token).ConfigureAwait(false);
                stream.Flush(true);
            }
            File.Move(temp, evidencePath, overwrite: true);
        }
        catch
        {
            TryDeleteFile(temp);
            throw;
        }
    }

    internal static async Task<ImportSourceEvidence> ReadSourceEvidenceAsync(string evidencePath, CancellationToken token)
    {
        var parent = Path.GetDirectoryName(evidencePath)
                  ?? throw new SessionContentStoreException(Error.InconsistentMigrationState, "Invalid import source evidence path.");
        if (!Directory.Exists(parent) || !File.Exists(evidencePath))
            throw new SessionContentStoreException(Error.InconsistentMigrationState, "Missing persisted import source evidence.");
        using var pins = SessionMigrationReadHandles.Pin(parent);
        SessionLegacyRootSnapshot.CheckPath(evidencePath);
        await using var stream = SessionMigrationReadHandles.Read(evidencePath);
        var bytes = await SessionContentMigrationProbe.ReadBoundedAsync(stream, token).ConfigureAwait(false);
        try
        {
            return JsonSerializer.Deserialize(bytes, SessionContentMigrationJsonContext.Default.ImportSourceEvidence)
                ?? throw new SessionContentStoreException(Error.DataCorruption, "Empty import source evidence.");
        }
        catch (JsonException ex)
        {
            throw new SessionContentStoreException(Error.DataCorruption, "Corrupted import source evidence.", ex);
        }
    }

    internal static async Task<(MigrationSource Source, string[] Ids)> RebuildAndVerifySourceAsync(
        string root, SqliteConnection db, SqliteTransaction tx,
        OrganizationMarker org, ContentAuthorityMarker marker,
        SessionLegacyRootSnapshot snapshot, ImmutableArray<string> deleted, CancellationToken token)
    {
        var evidencePath = Resolve(root, SourceEvidenceRelativePath);
        var evidence = await ReadSourceEvidenceAsync(evidencePath, token).ConfigureAwait(false);
        Require(evidence.ContentMigrationId == marker.ContentMigrationId &&
                evidence.OrganizationMigrationId == org.MigrationId &&
                evidence.StoreIdentity == org.StoreIdentity &&
                evidence.SourceFingerprint == snapshot.Fingerprint(), Error.IdentityOrOwnershipConflict);

        var (identity, state) = VerifyV3Structure(db, tx, requireNormalIsolatedCutoverNone: false);
        Require(identity == org.StoreIdentity &&
                ReadMetaString(db, tx, "migration_id") == org.MigrationId &&
                ReadMetaString(db, tx, ContentMigrationIdKey) == marker.ContentMigrationId &&
                ReadMetaString(db, tx, SessionContentMigrationJournal.FingerprintKey) == snapshot.Fingerprint() &&
                state is "Importing" or "Switching", Error.InconsistentMigrationState);

        var sortedDeleted = deleted.Order(StringComparer.Ordinal).ToArray();
        var files = new SortedDictionary<string, string>(snapshot.LegacyFileFingerprints, StringComparer.Ordinal);
        var epoch = SessionContentStoreEpoch.Read(db, tx);
        var source = new MigrationSource(identity, org.MigrationId, marker.ContentMigrationId, epoch,
                                         snapshot.Fingerprint(), files, sortedDeleted,
                                         SessionContentMigrationReconciler.Organization(db, tx, sortedDeleted));
        var suffix = SessionLogFormat.LogFileSuffix;
        var ids = files.Keys.Where(k => k.EndsWith(suffix, StringComparison.OrdinalIgnoreCase))
                       .Select(k => k[..^suffix.Length]).ToArray();
        Require(ids.All(IsId));
        return (source, ids);
    }

    internal static async Task CheckSourceAsync(string root, string expected, CancellationToken token)
    {
        Names(root);
        var snapshot = await SessionLegacyRootSnapshot.CaptureAsync(root, token).ConfigureAwait(false);
        Require(snapshot.Fingerprint() == expected);
    }

    internal static void Write(
        SqliteConnection db, SqliteTransaction tx, MigrationSource source, SessionLogIdentity identity,
        LegacyPlan plan, long writtenUtcMs, Action<string>? cut)
    {
        if (plan.Map.Sequence == 1)
        {
            using var cmd = db.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = """
                INSERT INTO session(session_id,workspace_root,initial_model_id,created_utc,updated_utc,last_activity_utc,
                                    legacy_source_fingerprint) VALUES($id,$root,$model,$time,$time,$time,$digest)
                """;
            cmd.Parameters.AddWithValue("$id", identity.Id);
            cmd.Parameters.AddWithValue("$root", identity.WorkspaceRoot);
            cmd.Parameters.AddWithValue("$model", identity.Model.ModelId);
            cmd.Parameters.AddWithValue("$time", identity.CreatedUtc.ToUnixTimeMilliseconds());
            cmd.Parameters.AddWithValue("$digest", source.Files[identity.Id + SessionLogFormat.LogFileSuffix]);
            cmd.ExecuteNonQuery();
        }
        foreach (var (i, request) in plan.Requests.Index())
        {
            var part = plan.Map.Parts[i];
            var payload = SessionContentIncrementalStore.BuildCanonicalBatchPayload(request);
            var receipt = SessionContentBatchCommitter.CommitBatchInTransaction(db, tx, request.SessionId,
                request.CommitId, part.Count, payload, request.WrittenUtcMs,
                (c, t, pos) => SessionContentIncrementalStore.ApplyImportedFacts(c, t, request, pos), part.LegacyId);
            Require(!receipt.WasIdempotentReplay && receipt.CommitPosition == part.Position);
            if (i + 1 < plan.Requests.Length) cut?.Invoke("between");
        }
        // 旧快照可早于协议声明。只在声明实际到达的源事务中补齐参数，不覆盖已有证据。
        foreach (var (run, invocation, tool) in plan.LateArguments)
        {
            var owner = SessionContentBlobStore.FormatToolInvocationOwner(run, invocation);
            var blob = SessionContentBlobStore.PutOrShare(db, tx, identity.Id, SessionContentSourceScope.ToolArguments,
                                                         owner, tool.Arguments, writtenUtcMs)
                    ?? throw new InvalidDataException("Missing legacy protocol arguments.");
            using var bind = db.CreateCommand();
            bind.Transaction = tx;
            bind.CommandText = """
                UPDATE tool_call SET arguments_content_id = $blob
                WHERE session_id=$sid AND run_id=$run AND invocation_id=$inv AND call_id=$call AND tool_name=$name
                  AND (arguments_content_id IS NULL OR arguments_content_id=$blob)
                """;
            bind.Parameters.AddWithValue("$sid", identity.Id);
            bind.Parameters.AddWithValue("$run", run);
            bind.Parameters.AddWithValue("$inv", invocation);
            bind.Parameters.AddWithValue("$call", tool.Id);
            bind.Parameters.AddWithValue("$name", tool.Name);
            bind.Parameters.AddWithValue("$blob", blob.ContentId);
            Require(bind.ExecuteNonQuery() == 1);
        }
        if (plan.StandaloneTimelineEntries.Length > 0)
        {
            var anchor = plan.Map.Records.SelectMany(r => r).FirstOrDefault()?.Position ?? 0;
            SessionContentIncrementalStore.InsertStandaloneImportedTimelineEntries(
                db, tx, identity.Id, anchor, writtenUtcMs, plan.StandaloneTimelineEntries);
        }
    }

    internal static async Task AttachmentsAsync(
        string root, LegacyPlan plan, bool publish, CancellationToken token, Action<string>? cut = null)
    {
        foreach (var request in plan.Requests)
        foreach (var fact in request.Facts)
        {
            var input = fact switch
            {
                StartTurnWithUserMessageFact start => start.ImageInput,
                RecordImageInputFact record => record.ImageInput,
                _ => null
            };
            if (input == null) continue;
            foreach (var attachment in input.Attachments)
            {
                var original = Resolve(root, $"{request.SessionId}.images/{attachment.AttachmentId}.original");
                var bytes = await ReadVerifiedAsync(original).ConfigureAwait(false);
                var target = Resolve(root, attachment.RelativePath.Replace('\\', '/'));
                if (File.Exists(target))
                {
                    // 既有目标文件必须与源附件严格一致；不一致时保护现场并明确拒绝，禁止静默覆盖。
                    byte[] existing;
                    try
                    {
                        existing = await ReadVerifiedAsync(target).ConfigureAwait(false);
                    }
                    catch (Exception ex) when (ex is SessionContentStoreException or Exceptions.SessionStoreDatabaseException or IOException or InvalidDataException)
                    {
                        throw new SessionContentStoreException(
                            Error.IdentityOrOwnershipConflict,
                            $"Existing target attachment '{attachment.RelativePath}' failed verification and will not be overwritten.",
                            ex);
                    }
                    Require(bytes.SequenceEqual(existing), Error.IdentityOrOwnershipConflict);
                    continue;
                }
                if (publish)
                {
                    var temp = target + ".tmp-" + Guid.NewGuid().ToString("N");
                    // 全程固定目标父目录链（创建、写入、校验、发布与清理），拒绝目录替换/重解析重定向。
                    using var pins = SessionMigrationReadHandles.EnsureDirectoryForPublish(root, Path.GetDirectoryName(target)!);
                    try
                    {
                        await using (var output = NewFile(temp))
                        {
                            await output.WriteAsync(bytes, token).ConfigureAwait(false);
                            output.Flush(true);
                        }
                        var staged = await ReadVerifiedAsync(temp).ConfigureAwait(false);
                        Require(bytes.SequenceEqual(staged));
                        cut?.Invoke("attachment-write");
                        File.Move(temp, target, overwrite: false);
                    }
                    catch
                    {
                        TryDeleteFile(temp);
                        throw;
                    }
                }
                var copied = await ReadVerifiedAsync(target).ConfigureAwait(false);
                Require(bytes.SequenceEqual(copied));

                Task<byte[]> ReadVerifiedAsync(string path)
                {
                    SessionLegacyRootSnapshot.CheckPath(path);
                    return SessionContentAttachmentStore.ReadBoundedVerifiedFileAsync(path, attachment.MimeType,
                        attachment.ByteLength, attachment.Sha256, token);
                }
            }
        }
    }

    private static void TryDeleteFile(string path)
    {
        try
        {
            if (File.Exists(path)) File.Delete(path);
        }
        catch
        {
            // 保留原始主错误；若清理临时文件失败由调用方与收尾检查暴露。
        }
    }
}
