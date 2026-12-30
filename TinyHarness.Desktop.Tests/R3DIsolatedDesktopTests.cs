using NUnit.Framework;
using TinyHarness.Core.Exceptions;
using TinyHarness.Core.Models.Agent;
using TinyHarness.Core.Models.ChatCompletions;
using TinyHarness.Core.Models.Configuration;
using TinyHarness.Core.Models.Context;
using TinyHarness.Core.Models.Permissions;
using TinyHarness.Core.Models.Persistence;
using TinyHarness.Core.Services.Persistence;
using TinyHarness.Core.Models.Session;
using TinyHarness.Core.Models.Tools;
using TinyHarness.Core.Services.ChatCompletions;
using TinyHarness.Core.Services.Context;
using TinyHarness.Core.Services.Persistence.ContentStore;
using TinyHarness.Core.Services.Session;
using TinyHarness.Core.Services.Tools;
using TinyHarness.Desktop.Runtime;
using TinyHarness.Desktop.Models;
using TinyHarness.Desktop.ViewModels;
using System.Text.Json.Nodes;
using System.Text.Json;
using System.Collections.Immutable;
using System.Security.Cryptography;
using Microsoft.Data.Sqlite;
using System.Runtime.InteropServices;

namespace TinyHarness.Desktop.Tests;

[TestFixture]
public sealed class R3DIsolatedDesktopTests
{
    [TestCase(false)]
    [TestCase(true)]
    public async Task R4B_ObservationRequiresMatchingAcceptedAndAppliedAmendment(bool recovered)
    {
        var root = CreateTempRoot("r4b-image-amendment");
        try
        {
            var db = await SessionContentIsolatedRuntime.OpenOrCreateDatabaseAsync(Path.Combine(root, "store"), default);
            await using var store = new SessionContentIncrementalStore(db);
            var id = Guid.NewGuid().ToString("N");
            using var writer = new SessionContentStoreWriter(store, id);
            var session = new ChatSession(id, root, ModelId);
            var context = new ConversationContext();
            context.Append(ChatMessage.System(SystemPrompt));
            var turn = new SessionTurn(Guid.NewGuid().ToString("N"), "question");
            var run = new SessionRun(Guid.NewGuid().ToString("N"), id, turn.Id, modelSelection: session.ModelSelection);
            turn.AddRun(run);
            session.AddTurn(turn);
            context.Append(ChatMessage.User("question"));
            var recorder = (SessionContentRunRecorder)writer.CreateRunRecorder(id, turn.Id, run.Id,
                token => writer.CommitAsync(session, context, token), null);
            await recorder.StartAsync(SystemPrompt, "question", default);
            var bytes = Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAIAAACQd1PeAAAADElEQVR42mP4z8AAAAMBAQD3A0FDAAAAAElFTkSuQmCC");
            var image = new UserImageAttachment(Guid.NewGuid(), 1, "image/png", bytes.Length,
                Convert.ToHexStringLower(SHA256.HashData(bytes)), 1, 1);
            var input = new UserImageInput(Guid.NewGuid(), [UserInputPart.FromText("more"), UserInputPart.FromImage(image.Id)], [image]);
            await writer.SaveImagesAsync(new PreparedUserImageInput(input,
                ImmutableDictionary<Guid, ImmutableArray<byte>>.Empty.Add(image.Id, ImmutableArray.CreateRange(bytes))), default);
            var fact = new SessionImageInputFact(SessionImageInputFact.SchemaName, turn.Id, Guid.NewGuid().ToString("N"), 0, input);
            var amendment = new RunAmendment
            {
                Id = fact.AmendmentId!, TurnId = turn.Id, RunId = run.Id, Text = fact.ValidateAndGetText(),
                DisplayText = "more", ImageInputId = input.Id
            };
            static SessionLogRecord Record(RunAmendment value) => new("", "run-amendment",
                JsonSerializer.SerializeToElement(value, SessionLogJsonContext.Default.RunAmendment));
            if (recovered)
            {
                var hidden = ChatMessage.Assistant("rewound");
                context.Append(hidden);
                await recorder.RecordAssistantAsync(hidden, default);
                await writer.CommitControlAsync(session, context, [Record(amendment)], default);
            }
            await writer.AppendRecordsAsync([fact.ToRecord(), Record(amendment)], default);
            amendment = amendment with { CanonicalMessageIndex = context.Messages.Count };
            context.Append(ChatMessage.User(amendment.Text) with { ImageInput = fact });
            await writer.CommitControlAsync(session, context, [Record(amendment)], default);
            var observation = new SessionImageObservation(SessionImageObservation.SchemaName, Guid.NewGuid(), run.Id, null,
                Convert.ToHexStringLower(SHA256.HashData(bytes)), "vision-profile", "vision-model", ModelId.Endpoint, "responses",
                [new ImageObservationReference(input.Id, image.Id, image.Number, image.Sha256)],
                "Describe", null, "source", ImageObservationStatus.Completed, "Image");
            await writer.CommitHostMcpObservationAsync(run.Id, RunMcpImageObservation.ToContentObservationFact(observation), default);
            await using var connection = await db.OpenVerifiedV3ConnectionAsync(default);
            using var command = connection.CreateCommand();
            command.CommandText = "SELECT sql FROM sqlite_schema WHERE name='trg_control_event_no_update'";
            var restore = (string)(await command.ExecuteScalarAsync())!;
            if (recovered)
            {
                // 模拟物理索引 2 的消息被回退，随后物理索引 3 的追加输入占用逻辑索引 2。
                command.CommandText = $"""
                    DROP TRIGGER trg_control_event_no_update;
                    UPDATE session_control_event SET event_kind='audit',
                        payload_json=json_object('event','session.recovered','rewoundBoundary',2)
                    WHERE event_kind='run-amendment' AND commit_position=(
                        SELECT min(commit_position) FROM session_control_event WHERE event_kind='run-amendment');
                    UPDATE session_control_event SET payload_json=json_set(payload_json,'$.canonicalMessageIndex',2)
                    WHERE event_kind='run-amendment' AND json_extract(payload_json,'$.canonicalMessageIndex') IS NOT NULL;
                    {restore}
                    """;
                await command.ExecuteNonQueryAsync();
            }
            var catalog = await SessionHistoryCatalog.OpenContentAsync(db, id, default);
            var page = await catalog.ReadSegmentedWindowAsync(new(HistoryWindowDirection.Tail, null, 10, 65536), default);
            Assert.That(page.Items.Single(item => item.ImageInput is not null).ImageInput!.Matches(input), Is.True);
            foreach (var index in new long[] { 1, -1, 3, 2147483648, 2 })
            {
                command.CommandText = $"""
                    DROP TRIGGER trg_control_event_no_update;
                    UPDATE session_control_event SET payload_json=json_set(payload_json,'$.canonicalMessageIndex',$index)
                    WHERE event_kind='run-amendment' AND json_extract(payload_json,'$.canonicalMessageIndex') IS NOT NULL;
                    {restore}
                    """;
                command.Parameters.Clear();
                command.Parameters.AddWithValue("$index", index);
                await command.ExecuteNonQueryAsync();
                if (index == 2) break;
                var invalid = await Assert.ThrowsAsync<SessionContentStoreException>(async () =>
                    await SessionHistoryCatalog.OpenContentAsync(db, id, default));
                Assert.That(invalid!.Category, Is.EqualTo(SessionContentErrorCategory.DataCorruption));
            }
            command.Parameters.Clear();
            command.CommandText = $"""
                DROP TRIGGER trg_control_event_no_update;
                UPDATE session_control_event SET payload_json=json_set(payload_json,'$.id','0123456789abcdef0123456789abcdef')
                WHERE event_kind='run-amendment' AND json_extract(payload_json,'$.canonicalMessageIndex') IS NULL;
                {restore}
                """;
            await command.ExecuteNonQueryAsync();
            var error = await Assert.ThrowsAsync<SessionContentStoreException>(async () =>
                await SessionHistoryCatalog.OpenContentAsync(db, id, default));
            Assert.That(error!.Message, Does.Contain("ownership"));
        }
        finally
        {
            DeleteTempRoot(root);
        }
    }

    [TestCase(2, "role")]
    [TestCase(4, "turn")]
    [TestCase(8, "amendment")]
    [TestCase(64, "vm-steps")]
    public async Task R4B_ImageWindowBudgetAndObservationOwnership(int count, string corruption)
    {
        var root = CreateTempRoot("r4b-image-budget");
        try
        {
            var db = await SessionContentIsolatedRuntime.OpenOrCreateDatabaseAsync(Path.Combine(root, "store"), default);
            await using var store = new SessionContentIncrementalStore(db);
            var id = Guid.NewGuid().ToString("N");
            using var writer = new SessionContentStoreWriter(store, id);
            var session = new ChatSession(id, root, ModelId);
            var context = new ConversationContext();
            context.Append(ChatMessage.System(SystemPrompt));
            var bytes = Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAIAAACQd1PeAAAADElEQVR42mP4z8AAAAMBAQD3A0FDAAAAAElFTkSuQmCC");
            var inputs = new List<UserImageInput>();
            var lastRun = "";
            long smallSteps = 0;
            for (var index = 0; index < count; index++)
            {
                var image = new UserImageAttachment(Guid.NewGuid(), 1, "image/png", bytes.Length,
                    Convert.ToHexStringLower(SHA256.HashData(bytes)), 1, 1);
                var input = new UserImageInput(Guid.NewGuid(),
                    [UserInputPart.FromText(new string('x', corruption == "vm-steps" ? 128 : 128 * 1024)),
                     UserInputPart.FromImage(image.Id)], [image]);
                inputs.Add(input);
                await writer.SaveImagesAsync(new PreparedUserImageInput(input,
                    ImmutableDictionary<Guid, ImmutableArray<byte>>.Empty.Add(image.Id, ImmutableArray.CreateRange(bytes))), default);
                var turnId = Guid.NewGuid().ToString("N");
                var fact = new SessionImageInputFact(SessionImageInputFact.SchemaName, turnId, null, 0, input);
                var text = fact.ValidateAndGetText();
                var turn = new SessionTurn(turnId, text) { ImageInput = fact };
                lastRun = Guid.NewGuid().ToString("N");
                var run = new SessionRun(lastRun, id, turnId, modelSelection: session.ModelSelection);
                turn.AddRun(run);
                session.AddTurn(turn);
                context.Append(ChatMessage.User(text) with { ImageInput = fact });
                var recorder = (SessionContentRunRecorder)writer.CreateRunRecorder(id, turnId, lastRun,
                    token => writer.CommitAsync(session, context, token), null);
                await recorder.StartAsync(SystemPrompt, text, default);
                var reply = ChatMessage.Assistant($"reply {index}");
                context.Append(reply);
                await recorder.RecordAssistantAsync(reply, default);
                run.Finish(new AgentResult { Status = AgentStatus.Completed, FinalMessage = reply.Content });
                await writer.CommitAsync(session, context, default);
                if (corruption != "vm-steps" || inputs.Count is not (8 or 64)) continue;

                var measured = await SessionHistoryCatalog.OpenContentAsync(db, id, default);
                long steps = 0;
                var counts = new List<long>();
                measured.TestWindowMeasurement = connection => StartVmMeasurement(connection, value =>
                {
                    counts.Add(value);
                    steps += value;
                });
                var window = await measured.ReadSegmentedWindowAsync(new(HistoryWindowDirection.Tail, null, 4, 65536), default);
                var seen = new List<Guid>();
                while (true)
                {
                    seen.AddRange(window.Items.Reverse().Where(row => row.ImageInput is not null).Select(row => row.ImageInput!.Id));
                    if (!window.HasEarlier) break;
                    window = await measured.ReadSegmentedWindowAsync(
                        new(HistoryWindowDirection.Earlier, window.DisplayPositions[0], 4, 65536), default);
                }
                Assert.That(seen, Is.EqualTo(inputs.Select(item => item.Id).Reverse()));
                Assert.That(measured.Metadata.ImageInputs, Is.Empty);
                Assert.That(counts.Count, Is.EqualTo(inputs.Count / 2));
                Assert.That(counts.Skip(1).Max(), Is.LessThanOrEqualTo(counts[1] * 1.1));
                Assert.That(steps, Is.Positive);
                if (inputs.Count == 8) smallSteps = steps;
                else
                {
                    TestContext.Progress.WriteLine($"Image window VM steps: 8={smallSteps}, 64={steps}");
                    Assert.That(steps, Is.LessThanOrEqualTo(smallSteps * 10));
                    await using var direct = await db.OpenVerifiedV3ConnectionAsync(default);
                    var tail = SessionContentQueryStore.SelectTail(direct, null, id, SessionContentWindowScope.Main, 4, 65536);
                    var locations = tail.EarlierCursor!.Scope.Images;
                    Assert.That(locations, Is.Not.Null);
                    var prior = SessionContentQueryStore.ReadEarlier(direct, null, tail.EarlierCursor, 4, 65536);
                    Assert.That(prior.LaterCursor!.Scope.Images, Is.SameAs(locations));
                    var later = SessionContentQueryStore.ReadLater(direct, null, prior.LaterCursor, 4, 65536);
                    Assert.That(later.EarlierCursor!.Scope.Images, Is.SameAs(locations));
                    Assert.That(later.Items.Select(row => row.ImageInputId), Is.EqualTo(tail.Items.Select(row => row.ImageInputId)));
                    return;
                }
            }

            var refreshed = await SessionHistoryCatalog.OpenContentAsync(db, id, default);
            Assert.That(refreshed.Metadata.ImageObservations, Is.Empty);
            foreach (var input in inputs)
            for (var i = 0; i < 2; i++)
            {
                var image = input.Attachments.Single();
                var observation = new SessionImageObservation(SessionImageObservation.SchemaName, Guid.NewGuid(), lastRun, null,
                    Convert.ToHexStringLower(SHA256.HashData(Guid.NewGuid().ToByteArray())),
                    "vision-profile", "vision-model", ModelId.Endpoint, "responses",
                    [new ImageObservationReference(input.Id, image.Id, image.Number, image.Sha256)],
                    "Describe", null, "source", ImageObservationStatus.Completed, "Image");
                await writer.CommitHostMcpObservationAsync(lastRun, RunMcpImageObservation.ToContentObservationFact(observation), default);
            }

            SessionHistoryCatalog catalog;
            var checks = 0;
            using var cancellation = new CancellationTokenSource();
            try
            {
                SessionHistoryCatalog.ImageReferenceChecked.Value = () => checks++;
                catalog = await SessionHistoryCatalog.OpenContentAsync(db, id, default);
                Assert.That(checks, Is.EqualTo(count * 2));
                Assert.That(catalog.ContentImageInputsValidated, Is.EqualTo(count));
                Assert.That(catalog.ContentImageAttachmentRowsValidated, Is.EqualTo(count));
                Assert.That(catalog.Metadata.ImageObservations.Count, Is.EqualTo(count * 2));
                checks = 0;
                SessionHistoryCatalog.ImageReferenceChecked.Value = () =>
                {
                    checks++;
                    cancellation.Cancel();
                };
                await Assert.CatchAsync<OperationCanceledException>(async () =>
                    await SessionHistoryCatalog.OpenContentAsync(db, id, cancellation.Token));
                Assert.That(checks, Is.EqualTo(1));
            }
            finally
            {
                SessionHistoryCatalog.ImageReferenceChecked.Value = null;
            }
            foreach (var limit in new[] { 1024, 131200, 200000 })
            {
                var small = await catalog.ReadSegmentedWindowAsync(new(HistoryWindowDirection.Tail, null, 50, limit), default);
                Assert.That(small.Overflow.Count, Is.EqualTo(count));
                Assert.That(small.Items.Select(item => item.Text), Is.EqualTo(Enumerable.Range(0, count).Select(i => $"reply {i}")));
                Assert.That(catalog.ContentImageInputsValidated, Is.EqualTo(count));
            }

            const int budget = 300000;
            await refreshed.EnsureFreshAsync(default);
            var refreshedTail = await refreshed.ReadSegmentedWindowAsync(new(HistoryWindowDirection.Tail, null, 50, budget), default);
            Assert.That(refreshedTail.Items.Count(item => item.ImageInput is not null), Is.EqualTo(1));
            Assert.That(refreshed.ContentWindowImageReferencesVisited, Is.EqualTo(2));
            Assert.That(catalog.ContentWindowImageReferencesVisited, Is.Zero);
            var page = await catalog.ReadSegmentedWindowAsync(new(HistoryWindowDirection.Tail, null, 50, budget), default);
            for (var pass = 0; pass < 4; pass++)
            {
                var earlier = pass % 2 == 0;
                for (var step = 0; step < count; step++)
                {
                    var item = page.Items.Single(row => row.ImageInput is not null);
                    Assert.That(item.ImageInput!.Matches(inputs[earlier ? count - 1 - step : step]), Is.True);
                    Assert.That(page.BytesRead, Is.InRange(262144L, (long)budget));
                    Assert.That(catalog.Metadata.ImageInputs, Is.Empty);
                    if (step == count - 1) break;
                    Assert.That(earlier ? page.HasEarlier : page.HasLater, Is.True);
                    page = await catalog.ReadSegmentedWindowAsync(new(earlier ? HistoryWindowDirection.Earlier : HistoryWindowDirection.Later,
                        earlier ? page.DisplayPositions[0] : page.DisplayPositions[^1], 50, budget), default);
                }
                Assert.That(catalog.ContentWindowImageReferencesVisited, Is.EqualTo(2 * (count + pass * (count - 1))));
            }

            await using var connection = await db.OpenVerifiedV3ConnectionAsync(default);
            using var command = connection.CreateCommand();
            var table = corruption == "role" ? "protocol_message" : "content_blob";
            var trigger = $"trg_{table}_no_update";
            command.CommandText = $"SELECT sql FROM sqlite_schema WHERE name='{trigger}'";
            var restore = (string)(await command.ExecuteScalarAsync())!;
            var field = corruption == "turn" ? "turnId" : "amendmentId";
            var mutation = corruption == "role"
                ? "UPDATE protocol_message SET role='Assistant' WHERE image_input_id IS NOT NULL"
                : $"""
                  UPDATE content_blob SET body_text=json_set(body_text,'$.{field}','0123456789abcdef0123456789abcdef'),
                      byte_length=length(CAST(json_set(body_text,'$.{field}','0123456789abcdef0123456789abcdef') AS BLOB))
                  WHERE source_owner_id GLOB 'imgmeta:*'
                  """;
            command.CommandText = $"DROP TRIGGER {trigger}; {mutation}; {restore}";
            await command.ExecuteNonQueryAsync();
            var error = await Assert.ThrowsAsync<SessionContentStoreException>(async () =>
                await SessionHistoryCatalog.OpenContentAsync(db, id, default));
            Assert.That(error!.Message, Does.Contain(corruption == "role" ? "user message" : "ownership"));
        }
        finally
        {
            DeleteTempRoot(root);
        }
    }

    [TestCase("  首行  \u2028下一行", "  首行")]
    [TestCase("🙂\r\n第二行", "🙂")]
    [TestCase("", null)]
    public async Task R4B_TitlePreviewReadsOnlyMissingTitlePrefix(string prefix, string? expected)
    {
        var root = CreateTempRoot("r4b-title");
        try
        {
            var db = await SessionContentIsolatedRuntime.OpenOrCreateDatabaseAsync(Path.Combine(root, "store"), default);
            await using var store = new SessionContentIncrementalStore(db);
            var id = Guid.NewGuid().ToString("N");
            using var writer = new SessionContentStoreWriter(store, id);
            var session = new ChatSession(id, root, ModelId);
            var text = prefix + new string('a', 47) + "🙂" + new string('x', 128 * 1024);
            var context = new ConversationContext();
            context.Append(ChatMessage.System(SystemPrompt));
            session.AddTurn(new SessionTurn(Guid.NewGuid().ToString("N"), text));
            context.Append(ChatMessage.User(text));
            await writer.CommitAsync(session, context, default);
            var reads = new List<string?>();
            var rows = await MainWindowViewModel.ReadContentRowsAsync(db, 10, default, reads.Add);
            Assert.That(reads.Single()!.Length, Is.LessThanOrEqualTo(49));
            Assert.That(rows.Single().Summary!.Title, Is.EqualTo(expected ?? new string('a', 47) + "🙂"));
            await using var connection = await db.OpenVerifiedV3ConnectionAsync(default);
            using var command = connection.CreateCommand();
            command.CommandText = "UPDATE session SET title='formal'";
            await command.ExecuteNonQueryAsync();
            reads.Clear();
            rows = await MainWindowViewModel.ReadContentRowsAsync(db, 10, default, reads.Add);
            Assert.That(reads.Single(), Is.Null);
            Assert.That(rows.Single().Summary!.Title, Is.EqualTo("formal"));
        }
        finally
        {
            DeleteTempRoot(root);
        }
    }

    [Test]
    public async Task R4B_ContentMetadataKeepsAllWorkItemsAndListOwnershipWithoutResume()
    {
        var root = CreateTempRoot("r4b-metadata-controls");
        try
        {
            var db = await SessionContentIsolatedRuntime.OpenOrCreateDatabaseAsync(Path.Combine(root, "store"), default);
            await using var store = new SessionContentIncrementalStore(db);
            var id = Guid.NewGuid().ToString("N");
            var session = new ChatSession(id, root, ModelId);
            var context = new ConversationContext();
            context.Append(ChatMessage.System(SystemPrompt));
            var turn = new SessionTurn(Guid.NewGuid().ToString("N"), "question");
            var run = new SessionRun(Guid.NewGuid().ToString("N"), id, turn.Id, modelSelection: session.ModelSelection);
            turn.AddRun(run);
            session.AddTurn(turn);
            context.Append(ChatMessage.User("question"));
            using var writer = new SessionContentStoreWriter(store, id);
            var jsonDirectory = Path.Combine(root, "jsonl");
            var jsonWriter = new LegacyJsonlFixture(jsonDirectory, id);
            await writer.CommitAsync(session, context, default);
            await jsonWriter.CommitAsync(session, context, default);
            var first = new SessionWorkItem
            {
                Id = Guid.NewGuid().ToString("N"), SourceTurnId = turn.Id,
                UpdatedRunId = run.Id, Title = "first", DisplayTitle = "first",
                Status = "in_progress", Revision = 1
            };
            var second = first with { Id = Guid.NewGuid().ToString("N"), Title = "second", DisplayTitle = "second" };
            SessionLogRecord Record(SessionWorkItem item) => new(Guid.NewGuid().ToString("N"), "work-item",
                JsonSerializer.SerializeToElement(item, SessionLogJsonContext.Default.SessionWorkItem));
            var records = new List<SessionLogRecord> { Record(first), Record(second) };
            for (var revision = 2; revision <= 260; revision++)
                records.Add(Record(first with { Title = "updated", DisplayTitle = "updated", Revision = revision }));
            await writer.CommitControlAsync(session, context, records, default);
            await jsonWriter.CommitControlAsync(session, context, records.Select(record => record with { Id = string.Empty }).ToArray(), default);
            var legacyPermission = new LegacyPermissionSelection { Revision = 1, Mode = "ProjectWrite" };
            var permission = new SessionPermissionSelectionV2 { Revision = 2, ApprovalMode = SessionApprovalMode.AIAutoReview };
            var migration = new PermissionMigrationRecord
            {
                Revision = 2, PreviousMode = legacyPermission.Mode, ApprovalMode = permission.ApprovalMode,
                CompletedUtc = DateTimeOffset.UtcNow
            };
            SessionLogRecord[] permissionRecords =
            [
                new(string.Empty, "permission-selection", JsonSerializer.SerializeToElement(legacyPermission, PermissionPersistenceJsonContext.Default.LegacyPermissionSelection)),
                new(string.Empty, "permission-selection", JsonSerializer.SerializeToElement(permission, PermissionPersistenceJsonContext.Default.SessionPermissionSelectionV2)),
                new(string.Empty, "permission-migration", JsonSerializer.SerializeToElement(migration, PermissionPersistenceJsonContext.Default.PermissionMigrationRecord))
            ];
            await writer.CommitControlAsync(session, context, permissionRecords, default);
            await jsonWriter.CommitControlAsync(session, context, permissionRecords, default);
            var before = db.StrictResumeReadCount;
            var rows = await MainWindowViewModel.ReadContentRowsAsync(db, 10, default);
            var catalog = await SessionHistoryCatalog.OpenContentAsync(db, id, default);
            await DesktopSessionHistory.MigrateAsync(jsonDirectory);
            var jsonCatalog = await SessionHistoryCatalog.OpenContentAsync(await DesktopSessionHistory.DatabaseAsync(jsonDirectory), id, default);
            Assert.That(db.StrictResumeReadCount, Is.EqualTo(before));
            Assert.That(rows.Single().Summary!.ProjectAssignmentState, Is.EqualTo(SessionProjectAssignmentState.PendingInitialization));
            Assert.That(rows.Single().Summary!.TurnCount, Is.EqualTo(1));
            Assert.That(catalog.Metadata.WorkItems.Select(item => item.DisplayTitle), Is.EqualTo(new[] { "updated", "second" }));
            Assert.That(catalog.Metadata.WorkItems.Select(item => (item.Id, item.SourceTurnId, item.UpdatedRunId, item.DisplayTitle, item.Status, item.Revision)),
                        Is.EqualTo(jsonCatalog!.Metadata.WorkItems.Select(item => (item.Id, item.SourceTurnId, item.UpdatedRunId, item.DisplayTitle, item.Status, item.Revision))));
            Assert.That(catalog.Metadata.Model!.ModelId, Is.EqualTo(jsonCatalog.Metadata.Model!.ModelId));
            Assert.That(catalog.Metadata.Title, Is.EqualTo(jsonCatalog.Metadata.Title));
            Assert.That(catalog.Metadata.PermissionSelection, Is.EqualTo(jsonCatalog.Metadata.PermissionSelection));
            Assert.That(catalog.Metadata.PermissionSelectionV2, Is.EqualTo(jsonCatalog.Metadata.PermissionSelectionV2));
            Assert.That(catalog.Metadata.PermissionMigration, Is.EqualTo(jsonCatalog.Metadata.PermissionMigration));
            Assert.That(rows.Single().Summary!.PermissionModeName, Is.EqualTo(permission.ApprovalMode.ToString()));
            await using var manager = new DesktopSessionManager();
            var factory = new DesktopSessionFactory();
            var contentPage = new SessionViewModel(manager, factory, root, id, db.StoreDirectory) { IsolatedDatabase = db };
            var jsonPage = new SessionViewModel(manager, factory, root, id, jsonDirectory);
            await contentPage.LoadHistoryAsync();
            await jsonPage.LoadHistoryAsync();
            Assert.That(contentPage.WorkItems.Select(item => item.Title), Is.EqualTo(jsonPage.WorkItems.Select(item => item.Title)));
            Assert.That(db.StrictResumeReadCount, Is.EqualTo(before));
            Assert.That(catalog.ContentControlEventsRead, Is.GreaterThanOrEqualTo(264));
            Assert.That(catalog.ContentControlPayloadsParsed, Is.EqualTo(catalog.ContentControlEventsRead));
            await using var connection = await db.OpenVerifiedV3ConnectionAsync(default);
            using var controlBytes = connection.CreateCommand();
            controlBytes.CommandText = """
                SELECT COALESCE(sum(length(CAST(payload_json AS BLOB))), 0) FROM session_control_event
                WHERE session_id=$sid AND commit_position <= $upper AND event_kind IN
                    ('model-selection','permission-selection','permission-migration','work-item','image-observation')
                    OR (session_id=$sid AND commit_position <= $upper AND event_kind='audit'
                        AND (instr(payload_json, 'session.recovered') > 0 OR (commit_position=1 AND instr(payload_json, 'session.initial-model') > 0)))
                """;
            controlBytes.Parameters.AddWithValue("$sid", id);
            controlBytes.Parameters.AddWithValue("$upper", catalog.Metadata.CommitSequence);
            Assert.That(catalog.ContentControlPayloadUtf8Bytes, Is.EqualTo((long)(await controlBytes.ExecuteScalarAsync())!));
            Assert.That(catalog.ContentBodiesMaterialized, Is.Zero);
        }
        finally
        {
            DeleteTempRoot(root);
        }
    }

    [TestCase(null, SessionProjectAssignmentState.NoProject)]
    [TestCase("0123456789abcdef0123456789abcdef", SessionProjectAssignmentState.Project)]
    public async Task R4B_ContentMetadataValidatesAllImageObservationReferences(
        string? projectId, SessionProjectAssignmentState assignmentState)
    {
        var root = CreateTempRoot("r4b-image-observation-metadata");
        try
        {
            var bytes = Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAIAAACQd1PeAAAADElEQVR42mP4z8AAAAMBAQD3A0FDAAAAAElFTkSuQmCC");
            var image = new UserImageAttachment(Guid.NewGuid(), 1, "image/png", bytes.Length,
                Convert.ToHexStringLower(SHA256.HashData(bytes)), 1, 1);
            const int outsideWindowTextLength = 128 * 1024;
            var outsideWindowText = new string('x', outsideWindowTextLength);
            var input = new UserImageInput(Guid.NewGuid(),
                [UserInputPart.FromText(outsideWindowText), UserInputPart.FromImage(image.Id)], [image]);
            var prepared = new PreparedUserImageInput(input, ImmutableDictionary<Guid, ImmutableArray<byte>>.Empty
                .Add(image.Id, ImmutableArray.CreateRange(bytes)));
            var id = Guid.NewGuid().ToString("N");
            var jsonDirectory = Path.Combine(root, "jsonl");
            if (projectId is not null)
                projectId = (await ProjectStore.GetOrCreateAsync(ProjectStore.FilePath(jsonDirectory), root, null, default)).Id;
            var session = new ChatSession(id, root, ModelId, null, projectId, assignmentState);
            session.RecordModelSelection(new SessionModelSelection
            {
                Revision = 1,
                PreviousRevision = 0,
                SelectedUtc = DateTimeOffset.UtcNow,
                Model = ModelId,
                ProfileHint = "offline",
                Context = new ContextOptions { ContextWindowTokens = 64_000 },
                ReasoningEffort = ModelReasoningEffort.Medium,
                ReasoningMappingVersion = ReasoningEffortMappings.CurrentVersion,
                ProjectionVersion = SessionModelSelection.CurrentProjectionVersion
            });
            var context = new ConversationContext();
            var firstTurnId = Guid.NewGuid().ToString("N");
            var imageFact = new SessionImageInputFact(SessionImageInputFact.SchemaName, firstTurnId, null, 0, input);
            var firstTurn = new SessionTurn(firstTurnId, imageFact.ValidateAndGetText()) { ImageInput = imageFact };
            var firstRun = new SessionRun(Guid.NewGuid().ToString("N"), id, firstTurnId, modelSelection: session.ModelSelection);
            firstTurn.AddRun(firstRun);
            session.AddTurn(firstTurn);
            context.Append(ChatMessage.System(SystemPrompt));
            context.Append(ChatMessage.User(imageFact.ValidateAndGetText()) with { ImageInput = imageFact });

            var database = await SessionContentIsolatedRuntime.OpenOrCreateDatabaseAsync(Path.Combine(root, "store"), default);
            await using var store = new SessionContentIncrementalStore(database);
            using var contentWriter = new SessionContentStoreWriter(store, id);
            var jsonWriter = new LegacyJsonlFixture(jsonDirectory, id);
            var sourceContext = new ConversationContext();
            sourceContext.Append(context.Messages[0]);
            sourceContext.Append(context.Messages[1]);
            await contentWriter.SaveImagesAsync(prepared, default);
            await jsonWriter.SaveImagesAsync(prepared, default);
            await jsonWriter.CommitAsync(session, sourceContext, default);
            var recorder = (SessionContentRunRecorder)contentWriter.CreateRunRecorder(id, firstTurnId, firstRun.Id,
                token => contentWriter.CommitAsync(session, context, token), async (item, token) =>
                {
                    if (item.Kind == SessionHistoryKind.Final && item.Text != "image done")
                        await jsonWriter.AppendRecordsAsync([new SessionLogRecord(string.Empty, "history",
                            JsonSerializer.SerializeToElement(item, SessionHistoryJsonContext.Default.SessionHistoryItem))], token);
                });
            await recorder.StartAsync(SystemPrompt, imageFact.ValidateAndGetText(), default);
            for (var index = 0; index < 55; index++)
            {
                var assistant = index == 54
                    ? ChatMessage.Assistant("image done", null, [new ReasoningContent("private thought")])
                    : ChatMessage.Assistant($"image done {index}");
                context.Append(assistant);
                await recorder.RecordAssistantAsync(assistant, default);
            }
            firstRun.Finish(new AgentResult { Status = AgentStatus.Completed, FinalMessage = "image done" });
            await contentWriter.CommitAsync(session, context, default);
            sourceContext.Append(context.Messages[^1]);
            await jsonWriter.CommitAsync(session, sourceContext, default);
            await using (var connection = await database.OpenVerifiedV3ConnectionAsync(default))
            using (var placement = connection.CreateCommand())
            {
                if (projectId is not null)
                {
                    placement.CommandText = "INSERT INTO project (id, name, root_path, root_key, revision, is_deleting, created_utc, updated_utc) VALUES ($id, 'fixture', $root, $root, 1, 0, 1, 1)";
                    placement.Parameters.AddWithValue("$id", projectId);
                    placement.Parameters.AddWithValue("$root", Path.GetFullPath(root));
                    await placement.ExecuteNonQueryAsync();
                    placement.Parameters.Clear();
                }
                placement.CommandText = "INSERT INTO session_placement (session_id, project_id, updated_utc) VALUES ($sid, $project, 1)";
                placement.Parameters.AddWithValue("$sid", id);
                placement.Parameters.AddWithValue("$project", (object?)projectId ?? DBNull.Value);
                await placement.ExecuteNonQueryAsync();
            }

            var observation = new SessionImageObservation(
                SessionImageObservation.SchemaName, Guid.NewGuid(), firstRun.Id, null,
                Convert.ToHexStringLower(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes("observation-key"))),
                "vision-profile", "vision-model", ModelId.Endpoint, "responses",
                [new ImageObservationReference(input.Id, image.Id, image.Number, image.Sha256)],
                "Describe this image", null, "selected image source", ImageObservationStatus.Completed,
                "A small image.");
            var observationRecord = observation.ToRecord();
            await contentWriter.CommitHostMcpObservationAsync(firstRun.Id,
                RunMcpImageObservation.ToContentObservationFact(observation), default);
            await jsonWriter.CommitControlAsync(session, sourceContext, [observationRecord], default);

            var strictReadsBefore = database.StrictResumeReadCount;
            var catalog = await SessionHistoryCatalog.OpenContentAsync(database, id, default);
            await DesktopSessionHistory.MigrateAsync(jsonDirectory);
            var jsonCatalog = await SessionHistoryCatalog.OpenContentAsync(await DesktopSessionHistory.DatabaseAsync(jsonDirectory), id, default);
            Assert.That(jsonCatalog, Is.Not.Null);
            Assert.That(catalog.Metadata.ProjectAssignmentState, Is.EqualTo(assignmentState));
            Assert.That(catalog.Metadata.ProjectAssignmentState, Is.EqualTo(jsonCatalog!.Metadata.ProjectAssignmentState));
            Assert.That(catalog.Metadata.ProjectId, Is.EqualTo(jsonCatalog.Metadata.ProjectId));
            Assert.That(catalog.Metadata.ImageInputs, Is.Empty);
            Assert.That(catalog.ContentBodyBytesMaterialized, Is.Zero);
            Assert.That(catalog.Metadata.ImageObservations.Select(item =>
                    (item.Id, item.RunId, item.Key, item.Status, item.Question, item.Output,
                     Images: string.Join("|", item.Images.Select(image =>
                         $"{image.InputId:N}:{image.ImageId:N}:{image.Number}:{image.Sha256}")))),
                Is.EqualTo(jsonCatalog.Metadata.ImageObservations.Select(item =>
                    (item.Id, item.RunId, item.Key, item.Status, item.Question, item.Output,
                     Images: string.Join("|", item.Images.Select(image =>
                         $"{image.InputId:N}:{image.ImageId:N}:{image.Number}:{image.Sha256}"))))));
            Assert.That(catalog.Metadata.RunRevisions.Select(item => (item.RunId, item.ModelSelectionRevision)),
                Is.EqualTo(jsonCatalog.Metadata.RunRevisions.Select(item => (item.RunId, item.ModelSelectionRevision))));
            Assert.That(catalog.Metadata.ModelSelections.Select(item =>
                    (item.Revision, item.Model, item.ProfileHint, item.ReasoningEffort, item.MessageBoundary,
                     item.ReasoningMappingVersion, item.ProjectionVersion)),
                Is.EqualTo(jsonCatalog.Metadata.ModelSelections.Select(item =>
                    (item.Revision, item.Model, item.ProfileHint, item.ReasoningEffort, item.MessageBoundary,
                     item.ReasoningMappingVersion, item.ProjectionVersion))));
            Assert.That(catalog.Metadata.Model?.ModelId, Is.EqualTo(jsonCatalog.Metadata.Model?.ModelId));
            Assert.That(catalog.ContentImageInputsValidated, Is.EqualTo(1));
            Assert.That(catalog.ContentImageAttachmentRowsValidated, Is.EqualTo(1));
            var expectedRunRevisionBytes = System.Text.Encoding.UTF8.GetByteCount(firstRun.Id) + sizeof(long);
            Assert.That(catalog.ContentRunRevisionRowsRead, Is.EqualTo(1));
            Assert.That(catalog.ContentRunRevisionLogicalBytes, Is.EqualTo(expectedRunRevisionBytes));
            long fullImageMetadataBytes;
            int expectedControlRows;
            long expectedControlBytes;
            await using (var connection = await database.OpenVerifiedV3ConnectionAsync(default))
            {
                using var imageMetadata = connection.CreateCommand();
                imageMetadata.CommandText = """
                    SELECT byte_length FROM content_blob
                    WHERE session_id=$sid AND source_scope='user_input' AND source_owner_id=$owner
                    """;
                imageMetadata.Parameters.AddWithValue("$sid", id);
                imageMetadata.Parameters.AddWithValue("$owner", $"imgmeta:{input.Id:N}");
                fullImageMetadataBytes = Convert.ToInt64(await imageMetadata.ExecuteScalarAsync());

                using var controlAccounting = connection.CreateCommand();
                controlAccounting.CommandText = """
                    SELECT count(*), COALESCE(sum(length(CAST(payload_json AS BLOB))), 0)
                    FROM session_control_event
                    WHERE session_id=$sid AND commit_position <= $upper AND event_kind IN
                        ('model-selection','permission-selection','permission-migration','work-item','image-observation')
                    OR (session_id=$sid AND commit_position <= $upper AND event_kind='audit'
                        AND (instr(payload_json, 'session.recovered') > 0 OR (commit_position=1 AND instr(payload_json, 'session.initial-model') > 0)))
                    """;
                controlAccounting.Parameters.AddWithValue("$sid", id);
                controlAccounting.Parameters.AddWithValue("$upper", catalog.Metadata.CommitSequence);
                await using var reader = await controlAccounting.ExecuteReaderAsync();
                Assert.That(await reader.ReadAsync(), Is.True);
                expectedControlRows = reader.GetInt32(0);
                expectedControlBytes = reader.GetInt64(1);
            }
            var expectedReferenceMetadataBytes = System.Text.Encoding.UTF8.GetByteCount(SessionImageInputFact.SchemaName) +
                                                 System.Text.Encoding.UTF8.GetByteCount(firstTurnId) +
                                                 System.Text.Encoding.UTF8.GetByteCount("0") +
                                                 System.Text.Encoding.UTF8.GetByteCount(input.Id.ToString("D")) +
                                                 System.Text.Encoding.UTF8.GetByteCount(image.Id.ToString("D")) +
                                                 System.Text.Encoding.UTF8.GetByteCount("1") +
                                                 System.Text.Encoding.UTF8.GetByteCount(image.MimeType) +
                                                 System.Text.Encoding.UTF8.GetByteCount(image.ByteLength.ToString(System.Globalization.CultureInfo.InvariantCulture)) +
                                                 System.Text.Encoding.UTF8.GetByteCount(image.Sha256) +
                                                 System.Text.Encoding.UTF8.GetByteCount("1") * 2;
            Assert.That(catalog.ContentImageMetadataUtf8Bytes, Is.EqualTo(expectedReferenceMetadataBytes));
            Assert.That(catalog.ContentImageMetadataUtf8Bytes, Is.LessThan(fullImageMetadataBytes));
            Assert.That(catalog.ContentControlEventsRead, Is.EqualTo(expectedControlRows));
            Assert.That(catalog.ContentControlPayloadsParsed, Is.EqualTo(expectedControlRows));
            Assert.That(catalog.ContentControlPayloadUtf8Bytes, Is.EqualTo(expectedControlBytes));
            Assert.That(database.StrictResumeReadCount, Is.EqualTo(strictReadsBefore));
            await using var manager = new DesktopSessionManager();
            var contentPage = new SessionViewModel(manager, new DesktopSessionFactory(), root, id, database.StoreDirectory)
            {
                IsolatedDatabase = database
            };
            var jsonPage = new SessionViewModel(manager, new DesktopSessionFactory(), root, id, jsonDirectory)
            {
            };
            await contentPage.LoadHistoryAsync();
            await jsonPage.LoadHistoryAsync();
            var pageCatalog = contentPage.CatalogForTests!;
            var contentMessages = contentPage.Items.OfType<MessageItemViewModel>()
                .Select(message => (message.Role, message.Content)).ToArray();
            var jsonTailMessages = jsonPage.Items.OfType<MessageItemViewModel>()
                .TakeLast(50).Select(message => (message.Role, message.Content)).ToArray();
            Assert.That(contentMessages, Is.EqualTo(jsonTailMessages));
            Assert.That(contentPage.Items.OfType<MessageItemViewModel>().Any(message => message.IsUserMessage), Is.False);
            Assert.That(jsonPage.Items.OfType<MessageItemViewModel>().TakeLast(50).Any(message => message.IsUserMessage), Is.False);
            var contentGroup = contentPage.Items.OfType<ProcessGroupItemViewModel>().Single();
            var jsonGroup = jsonPage.Items.OfType<ProcessGroupItemViewModel>().Single();
            Assert.That(contentGroup.ModelLabel, Is.EqualTo(jsonGroup.ModelLabel));
            Assert.That(contentGroup.ModelLabel, Does.Contain(ModelId.ModelId));
            Assert.That(pageCatalog.ContentRowsRead, Is.EqualTo(50));
            Assert.That(pageCatalog.ContentBodiesMaterialized, Is.EqualTo(50));
            Assert.That(pageCatalog.ContentBodyBytesMaterialized, Is.LessThanOrEqualTo(65536));
            Assert.That(pageCatalog.Metadata.ImageInputs, Is.Empty);
            Assert.That(pageCatalog.ContentImageInputsValidated, Is.EqualTo(1));
            Assert.That(pageCatalog.ContentImageMetadataUtf8Bytes, Is.EqualTo(expectedReferenceMetadataBytes));
            Assert.That(pageCatalog.ContentRunRevisionRowsRead, Is.EqualTo(2));
            Assert.That(pageCatalog.ContentRunRevisionLogicalBytes, Is.EqualTo(expectedRunRevisionBytes * 2));
            Assert.That(database.StrictResumeReadCount, Is.EqualTo(strictReadsBefore));

            await RewriteV3ImageObservationReferenceAsync(database, id, observation.Id,
                ("$.runId", Guid.NewGuid().ToString("N")));
            var unknownRun = await Assert.ThrowsAsync<SessionContentStoreException>(async () =>
                await SessionHistoryCatalog.OpenContentAsync(database, id, default));
            Assert.That(unknownRun!.Category, Is.EqualTo(SessionContentErrorCategory.DataCorruption));
            Assert.That(unknownRun.Message, Does.Contain("references unknown run"));

            var unknownInputId = Guid.NewGuid().ToString("N");
            await RewriteV3ImageObservationReferenceAsync(database, id, observation.Id,
                ("$.runId", firstRun.Id),
                ("$.inputId", unknownInputId),
                ("$.images[0].inputId", unknownInputId));
            var unknownInput = await Assert.ThrowsAsync<SessionContentStoreException>(async () =>
                await SessionHistoryCatalog.OpenContentAsync(database, id, default));
            Assert.That(unknownInput!.Category, Is.EqualTo(SessionContentErrorCategory.DataCorruption));
            Assert.That(unknownInput.Message, Does.Contain("non-canonical or unknown image input"));

            var invalidAttachmentId = Guid.NewGuid().ToString("N");
            await RewriteV3ImageObservationReferenceAsync(database, id, observation.Id,
                ("$.runId", firstRun.Id),
                ("$.inputId", input.Id.ToString("N")),
                ("$.images[0].inputId", input.Id.ToString("N")),
                ("$.attachmentId", invalidAttachmentId),
                ("$.images[0].attachmentId", invalidAttachmentId));
            var unknownAttachment = await Assert.ThrowsAsync<SessionContentStoreException>(async () =>
                await SessionHistoryCatalog.OpenContentAsync(database, id, default));
            Assert.That(unknownAttachment!.Category, Is.EqualTo(SessionContentErrorCategory.DataCorruption));
            Assert.That(unknownAttachment.Message, Does.Contain("does not match canonical image input metadata"));

            var invalidSha = new string('0', 64);
            await RewriteV3ImageObservationReferenceAsync(database, id, observation.Id,
                ("$.runId", firstRun.Id),
                ("$.inputId", input.Id.ToString("N")),
                ("$.images[0].inputId", input.Id.ToString("N")),
                ("$.attachmentId", image.Id.ToString("N")),
                ("$.images[0].attachmentId", image.Id.ToString("N")),
                ("$.sha256", invalidSha),
                ("$.images[0].sha256", invalidSha));
            var mismatchedReference = await Assert.ThrowsAsync<SessionContentStoreException>(async () =>
                await SessionHistoryCatalog.OpenContentAsync(database, id, default));
            Assert.That(mismatchedReference!.Category, Is.EqualTo(SessionContentErrorCategory.DataCorruption));
            Assert.That(mismatchedReference.Message, Does.Contain("does not match canonical image input metadata"));
        }
        finally
        {
            DeleteTempRoot(root);
        }
    }

    [Test]
    public async Task R4B_MainWindowListContinuesThroughBoundIsolatedFactory()
    {
        var root = CreateTempRoot("r4b-main-window");
        try
        {
            var db = await SessionContentIsolatedRuntime.OpenOrCreateDatabaseAsync(Path.Combine(root, "store"), default);
            await using var store = new SessionContentIncrementalStore(db);
            var factory = new DesktopSessionFactory();
            string id;
            await using (var session = await factory.OpenIsolatedV3Async(store, root, ModelId, CreateOptions(),
                new ScriptedChatClient("first"), new ToolRegistry([]), SystemPrompt))
            {
                id = session.Id;
                await session.SubmitAsync("first question");
            }
            var config = Path.Combine(root, "user.json");
            await DesktopOfflineConfig.SaveAsync(config, db.StoreDirectory, ModelId.Endpoint);
            await using (var unboundManager = new DesktopSessionManager())
            {
                var unbound = new SessionViewModel(unboundManager, factory, root, id, db.StoreDirectory)
                {
                    IsolatedDatabase = db
                };
                var error = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
                    await unbound.SelectPermissionModeAsync(SessionApprovalMode.HumanApproval));
                Assert.That(error!.Message, Does.Contain("隔离会话缺少对应的运行时工厂"));
            }
            await using var window = new MainWindowViewModel(factory, config, action =>
            {
                action();
                return ValueTask.CompletedTask;
            })
            {
                IsolatedDatabase = db,
                IsolatedRuntimeFactory = (sessionId, events, approvals, token) => factory.OpenIsolatedV3Async(
                    store, root, ModelId, CreateOptions(), new ScriptedChatClient("continued"), new ToolRegistry([]),
                    SystemPrompt, sessionId: sessionId, onEvent: events, onApprovalChanged: approvals,
                    cancellationToken: token)
            };
            await window.InitializeAsync();
            var row = window.Sessions.Single(session => session.Id == id);
            window.SelectedSession = row;
            await row.LoadHistoryAsync();
            row.Draft = "continue";
            await row.SendAsync();
            await row.Completion.WaitAsync(TimeSpan.FromSeconds(30));
            Assert.That(row.Status, Is.EqualTo("Completed"));
            var reopened = await SessionHistoryCatalog.OpenContentAsync(db, id, default);
            var history = await reopened.ReadSegmentedWindowAsync(new(HistoryWindowDirection.Tail, null, 10, 65536), default);
            Assert.That(history.Items.Select(item => item.Text), Does.Contain("continued"));
        }
        finally
        {
            DeleteTempRoot(root);
        }
    }

    [Test]
    public async Task R4B_CopyAndReasoningRejectCancellationDeletionAndReplacedStore()
    {
        var root = CreateTempRoot("r4b-bound-details");
        try
        {
            var db = await SessionContentIsolatedRuntime.OpenOrCreateDatabaseAsync(Path.Combine(root, "store"), default);
            string id;
            await using (var store = new SessionContentIncrementalStore(db))
            await using (var runtime = await new DesktopSessionFactory().OpenIsolatedV3Async(store, root, ModelId,
                CreateOptions(), new ReasoningClient(), new ToolRegistry([]), SystemPrompt))
            {
                id = runtime.Id;
                Assert.That((await runtime.SubmitAsync("question")).Result?.Status, Is.EqualTo(AgentStatus.Completed));
            }
            await using var manager = new DesktopSessionManager();
            var page = new SessionViewModel(manager, new DesktopSessionFactory(), root, id, db.StoreDirectory) { IsolatedDatabase = db };
            await page.LoadHistoryAsync();
            var catalog = page.CatalogForTests!;
            var secondCatalog = await SessionHistoryCatalog.OpenContentAsync(db, id, default);
            var reply = page.Items.OfType<MessageItemViewModel>().Single(item => item.IsAssistantMessage);
            Assert.That(await catalog.ReadContentReasoningAsync(reply.Id, 65536, default), Is.EqualTo("private thought"));
            var projection = reply.GetProcessReasoningProjection()!;
            var beforeReasoning = page.ResidentBodyBytes;
            var group = page.Items.OfType<ProcessGroupItemViewModel>().Single();
            var beforeGroup = group.ResidentBodyBytes;
            var reading = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var resume = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var loaded = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            catalog.TestPageGate = async _ =>
            {
                catalog.TestPageGate = null;
                reading.TrySetResult();
                await resume.Task;
            };
            projection.PropertyChanged += (_, args) =>
            {
                if (args.PropertyName == nameof(MessageItemViewModel.ReasoningDisplayText) &&
                    projection.ReasoningDisplayText == "private thought") loaded.TrySetResult();
            };
            page.IsSelected = true;
            projection.ToggleReasoningCommand.Execute(null);
            await reading.Task.WaitAsync(TimeSpan.FromSeconds(10));
            page.IsSelected = false;
            page.IsSelected = true;
            resume.TrySetResult();
            await loaded.Task.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.That(projection.ReasoningDisplayText, Is.EqualTo("private thought"));
            Assert.That(page.ResidentBodyBytes, Is.EqualTo(beforeReasoning + 15));
            Assert.That(group.ResidentBodyBytes, Is.EqualTo(beforeGroup + 15));
            projection.ReasoningLoaded!("private thought");
            Assert.That(page.ResidentBodyBytes, Is.EqualTo(beforeReasoning + 15));
            Assert.That(group.ResidentBodyBytes, Is.EqualTo(beforeGroup + 15));
            projection.ToggleReasoningCommand.Execute(null);
            Assert.That(page.ResidentBodyBytes, Is.EqualTo(beforeReasoning + 15));
            var residentAfterDetailLoad = page.ResidentBodyBytes;
            var oldProjection = projection;
            page.EvictTopLevelForTests(group);
            Assert.That(page.Items.OfType<ProcessGroupItemViewModel>(), Is.Empty);
            Assert.That(page.ResidentBodyBytes, Is.EqualTo(residentAfterDetailLoad));
            Assert.That(await page.ReadTailWindowForTestsAsync(50), Is.True);
            var reboundGroup = page.Items.OfType<ProcessGroupItemViewModel>().Single(item => item.RunId == reply.RunId);
            var reboundProjection = reboundGroup.Items.OfType<MessageItemViewModel>()
                .Single(item => item.IsProcessReasoningProjection);
            Assert.That(reboundProjection, Is.Not.SameAs(oldProjection));
            reboundProjection.ToggleReasoningCommand.Execute(null);
            Assert.That(reboundProjection.ReasoningDisplayText, Is.EqualTo("private thought"));
            Assert.That(page.ResidentBodyBytes, Is.EqualTo(residentAfterDetailLoad));
            Assert.That(reboundGroup.ResidentBodyBytes, Is.GreaterThanOrEqualTo(15));
            var expandedText = "private thought with added detail";
            var growthBytes = System.Text.Encoding.UTF8.GetByteCount(expandedText) - 15;
            reply.AppendReasoning(" with added detail");
            Assert.That(reply.Reasoning, Is.EqualTo(expandedText));
            Assert.That(page.ResidentBodyBytes, Is.EqualTo(residentAfterDetailLoad + growthBytes));
            Assert.That(reboundGroup.ResidentBodyBytes, Is.GreaterThanOrEqualTo(15 + growthBytes));
            reboundProjection.ReasoningLoaded!(expandedText);
            var afterGrowth = page.ResidentBodyBytes;
            oldProjection.ReasoningLoaded!("late stale detail");
            Assert.That(page.ResidentBodyBytes, Is.EqualTo(afterGrowth));
            page.TestHistoryBudget = new HistoryBudget(2400, 50, 600, 32L * 1024 * 1024, 1, 10);
            page.EnforceGroupBudgetForTests(reboundGroup);
            Assert.That(reboundGroup.Items.OfType<MessageItemViewModel>().Any(item => item.IsProcessReasoningProjection), Is.False);
            Assert.That(reboundGroup.ResidentBodyBytes, Is.Zero);
            Assert.That(page.ResidentBodyBytes, Is.EqualTo(afterGrowth));
            page.TestHistoryBudget = null;
            page.EvictTopLevelForTests(reboundGroup);
            Assert.That(page.Items.OfType<ProcessGroupItemViewModel>(), Is.Empty);
            Assert.That(await page.ReadTailWindowForTestsAsync(50), Is.True);
            var budgetReboundGroup = page.Items.OfType<ProcessGroupItemViewModel>().Single(item => item.RunId == reply.RunId);
            var budgetReboundProjection = budgetReboundGroup.Items.OfType<MessageItemViewModel>()
                .Single(item => item.IsProcessReasoningProjection);
            Assert.That(budgetReboundProjection.ReasoningDisplayText, Is.EqualTo(expandedText));
            Assert.That(budgetReboundGroup.ResidentBodyBytes,
                Is.EqualTo(System.Text.Encoding.UTF8.GetByteCount(expandedText)));
            Assert.That(page.ResidentBodyBytes, Is.EqualTo(afterGrowth));
            budgetReboundProjection.ReasoningLoaded!(expandedText);
            reboundProjection.ReasoningLoaded!("stale after budget eviction");
            oldProjection.ReasoningLoaded!("late stale detail after reload");
            Assert.That(page.ResidentBodyBytes, Is.EqualTo(afterGrowth));
            Assert.That(budgetReboundGroup.ResidentBodyBytes,
                Is.EqualTo(System.Text.Encoding.UTF8.GetByteCount(expandedText)));
            using var cancelled = new CancellationTokenSource();
            catalog.TestPageGate = _ => { catalog.TestPageGate = null; cancelled.Cancel(); return Task.CompletedTask; };
            Assert.That(await page.GetTurnCopyTextAsync(reply, cancelled.Token), Is.Null);
            await using (var connection = await db.OpenVerifiedV3ConnectionAsync(default))
            {
                using var command = connection.CreateCommand();
                command.CommandText = "INSERT INTO session_tombstone (session_id,state,requested_utc,updated_utc) VALUES ($id,'pending',1,1)";
                command.Parameters.AddWithValue("$id", id);
                catalog.TestPageGate = async token =>
                {
                    catalog.TestPageGate = null;
                    await command.ExecuteNonQueryAsync(token);
                };
                await Assert.CatchAsync<Exception>(async () => await page.GetTurnCopyTextAsync(reply, default));
                command.CommandText = "DELETE FROM session_tombstone WHERE session_id=$id";
                await command.ExecuteNonQueryAsync();
            }
            var replacement = Path.Combine(root, "replacement.db");
            await using (var source = await db.OpenVerifiedV3ConnectionAsync(default))
            await using (var destination = new SqliteConnection(SessionSqlite.ConnectionString(replacement, SqliteOpenMode.ReadWriteCreate)))
            {
                await destination.OpenAsync();
                source.BackupDatabase(destination);
                using var command = destination.CreateCommand();
                command.CommandText = "UPDATE store_meta SET value=$identity WHERE key='store_identity'";
                command.Parameters.AddWithValue("$identity", Guid.NewGuid().ToString("N"));
                await command.ExecuteNonQueryAsync();
            }
            catalog.TestPageGate = _ =>
            {
                catalog.TestPageGate = null;
                File.Move(db.DatabasePath, Path.Combine(root, "original.db"));
                File.Move(replacement, db.DatabasePath);
                return Task.CompletedTask;
            };
            var mountedBefore = page.Items.ToArray();
            await Assert.CatchAsync<Exception>(async () => await catalog.ReadSegmentedWindowAsync(
                new(HistoryWindowDirection.Tail, null, 10, 65536), default));
            Assert.That(page.Items, Is.EqualTo(mountedBefore));
            await Assert.CatchAsync<Exception>(async () => await page.GetTurnCopyTextAsync(reply, default));
            await Assert.CatchAsync<Exception>(async () => await secondCatalog.ReadContentReasoningAsync(reply.Id, 65536, default));
        }
        finally
        {
            DeleteTempRoot(root);
        }
    }

    [Test]
    public async Task R4B_ReasoningLoadSurvivesGroupRecreationAndConsumesOnce()
    {
        var root = CreateTempRoot("r4b-reasoning-rebind-inflight");
        try
        {
            var database = await SessionContentIsolatedRuntime.OpenOrCreateDatabaseAsync(Path.Combine(root, "store"), default);
            string sessionId;
            await using (var store = new SessionContentIncrementalStore(database))
            await using (var runtime = await new DesktopSessionFactory().OpenIsolatedV3Async(store, root, ModelId,
                CreateOptions(), new ReasoningClient(), new ToolRegistry([]), SystemPrompt))
            {
                sessionId = runtime.Id;
                Assert.That((await runtime.SubmitAsync("question")).Result?.Status, Is.EqualTo(AgentStatus.Completed));
            }

            await using var manager = new DesktopSessionManager();
            var page = new SessionViewModel(manager, new DesktopSessionFactory(), root, sessionId, database.StoreDirectory)
            {
                IsolatedDatabase = database
            };
            await page.LoadHistoryAsync();
            var reply = page.Items.OfType<MessageItemViewModel>().Single(item => item.IsAssistantMessage);
            var projection = reply.GetProcessReasoningProjection()!;
            var initialGroup = page.Items.OfType<ProcessGroupItemViewModel>().Single();
            var requestCount = 0;
            var loadStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var releaseLoad = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var loaded = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            reply.DeferReasoning(async () =>
            {
                Interlocked.Increment(ref requestCount);
                loadStarted.TrySetResult();
                await releaseLoad.Task;
                return "private thought";
            });
            page.IsSelected = true;
            projection.ToggleReasoningCommand.Execute(null);
            await loadStarted.Task.WaitAsync(TimeSpan.FromSeconds(10));
            page.EvictTopLevelForTests(initialGroup);
            Assert.That(await page.ReadTailWindowForTestsAsync(50), Is.True);
            var reboundGroup = page.Items.OfType<ProcessGroupItemViewModel>().Single(item => item.RunId == reply.RunId);
            var reboundProjection = reboundGroup.Items.OfType<MessageItemViewModel>()
                .Single(item => item.IsProcessReasoningProjection);
            Assert.That(reboundProjection.IsReasoningExpanded, Is.True);
            reboundProjection.PropertyChanged += (_, args) =>
            {
                if (args.PropertyName == nameof(MessageItemViewModel.ReasoningDisplayText) &&
                    reboundProjection.ReasoningDisplayText == "private thought")
                    loaded.TrySetResult();
            };
            var pageBytesBefore = page.ResidentBodyBytes;
            var groupBytesBefore = reboundGroup.ResidentBodyBytes;

            page.IsSelected = false;
            page.IsSelected = true;
            releaseLoad.TrySetResult();
            await loaded.Task.WaitAsync(TimeSpan.FromSeconds(10));

            Assert.That(reboundProjection.ReasoningDisplayText, Is.EqualTo("private thought"));
            Assert.That(reply.Reasoning, Is.EqualTo("private thought"));
            Assert.That(Volatile.Read(ref requestCount), Is.EqualTo(1));
            Assert.That(page.ResidentBodyBytes, Is.EqualTo(pageBytesBefore + 15));
            Assert.That(reboundGroup.ResidentBodyBytes, Is.EqualTo(groupBytesBefore + 15));
        }
        finally
        {
            DeleteTempRoot(root);
        }
    }

    private sealed class ReasoningClient : IChatCompletionClient
    {
        public async IAsyncEnumerable<ChatStreamEvent> CompleteAsync(ChatCompletionRequest request,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken)
        {
            await Task.CompletedTask;
            yield return new ChatStreamEvent { Kind = ChatStreamEventKind.ReasoningDelta, ReasoningDelta = "private thought" };
            yield return new ChatStreamEvent { Kind = ChatStreamEventKind.ContentDelta, ContentDelta = "answer" };
            yield return new ChatStreamEvent { Kind = ChatStreamEventKind.End, FinishReason = "stop" };
        }
    }

    [Test]
    public async Task R4B_ProcessReasoningRetriesAfterSelectionReturns()
    {
        var root = CreateTempRoot("r4b-process-reasoning");
        try
        {
            var db = await SessionContentIsolatedRuntime.OpenOrCreateDatabaseAsync(Path.Combine(root, "store"), default);
            await using var store = new SessionContentIncrementalStore(db);
            var factory = new DesktopSessionFactory();
            string id;
            await using (var session = await factory.OpenIsolatedV3Async(store, root, ModelId, CreateOptions(),
                new ProcessReasoningClient(), new ToolRegistry([new ImmediateReadTool()]), SystemPrompt))
            {
                id = session.Id;
                Assert.That((await session.SubmitAsync("question")).Result?.Status, Is.EqualTo(AgentStatus.Completed));
            }
            await using var manager = new DesktopSessionManager();
            var page = new SessionViewModel(manager, factory, root, id, db.StoreDirectory) { IsolatedDatabase = db };
            await page.LoadHistoryAsync();
            var message = page.Items.OfType<ProcessGroupItemViewModel>().Single().Items
                              .OfType<MessageItemViewModel>().Single(item => item.HasReasoning);
            var reading = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var resume = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var loaded = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            page.CatalogForTests!.TestPageGate = async _ =>
            {
                page.CatalogForTests.TestPageGate = null;
                reading.TrySetResult();
                await resume.Task;
            };
            message.PropertyChanged += (_, args) =>
            {
                if (args.PropertyName == nameof(MessageItemViewModel.ReasoningDisplayText) &&
                    message.ReasoningDisplayText == "process thought") loaded.TrySetResult();
            };
            page.IsSelected = true;
            message.ToggleReasoningCommand.Execute(null);
            await reading.Task.WaitAsync(TimeSpan.FromSeconds(10));
            page.IsSelected = false;
            page.IsSelected = true;
            resume.TrySetResult();
            await loaded.Task.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.That(message.ReasoningDisplayText, Is.EqualTo("process thought"));
        }
        finally
        {
            DeleteTempRoot(root);
        }
    }

    private sealed class ProcessReasoningClient : IChatCompletionClient
    {
        private int _calls;
        public async IAsyncEnumerable<ChatStreamEvent> CompleteAsync(ChatCompletionRequest request,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken)
        {
            await Task.CompletedTask;
            if (_calls++ == 0)
            {
                yield return new ChatStreamEvent { Kind = ChatStreamEventKind.ReasoningDelta, ReasoningDelta = "process thought" };
                yield return new ChatStreamEvent { Kind = ChatStreamEventKind.ToolCallDelta, ToolCallIndex = 0,
                    ToolCallId = "read", ToolCallFunctionName = "fake_read", ToolCallArgumentsDelta = "{}" };
                yield return new ChatStreamEvent { Kind = ChatStreamEventKind.End, FinishReason = "tool_calls" };
            }
            else
            {
                yield return new ChatStreamEvent { Kind = ChatStreamEventKind.ContentDelta, ContentDelta = "answer" };
                yield return new ChatStreamEvent { Kind = ChatStreamEventKind.End, FinishReason = "stop" };
            }
        }
    }

    [Test]
    public async Task R4B_FirstLiveImageReadsFromBoundContentStore()
    {
        var root = CreateTempRoot("r4b-live-image");
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        try
        {
            var bytes = Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAIAAACQd1PeAAAADElEQVR42mP4z8AAAAMBAQD3A0FDAAAAAElFTkSuQmCC");
            var image = new UserImageAttachment(Guid.NewGuid(), 1, "image/png", bytes.Length,
                Convert.ToHexStringLower(SHA256.HashData(bytes)), 1, 1);
            var input = new UserImageInput(Guid.NewGuid(), [UserInputPart.FromText("image "), UserInputPart.FromImage(image.Id)], [image]);
            var prepared = new PreparedUserImageInput(input, ImmutableDictionary<Guid, ImmutableArray<byte>>.Empty
                .Add(image.Id, ImmutableArray.CreateRange(bytes)));
            var db = await SessionContentIsolatedRuntime.OpenOrCreateDatabaseAsync(Path.Combine(root, "store"), default);
            await using var store = new SessionContentIncrementalStore(db);
            await using var manager = new DesktopSessionManager();
            var factory = new DesktopSessionFactory();
            var model = new GatedImageClient(entered, release);
            SessionViewModel? page = null;
            await using var runtime = await factory.OpenIsolatedV3Async(store, root, ModelId, CreateOptions(), model,
                new ToolRegistry([]), SystemPrompt, onEvent: update =>
                {
                    page?.ApplyLiveEvent(update);
                    return ValueTask.CompletedTask;
                });
            page = new SessionViewModel(manager, factory, root, runtime.Id, db.StoreDirectory) { IsolatedDatabase = db };
            var binding = new SessionModelBinding(ModelId, model, CreateOptions().Context, null,
                "route", "profile", null, ownsClient: false) { SupportsImageInput = true };
            await runtime.Host.ChangeModelAsync(binding, default);
            var run = runtime.SubmitAsync(prepared);
            try
            {
                await entered.Task.WaitAsync(TimeSpan.FromSeconds(15));
                Assert.That(page.CatalogForTests, Is.Null);
                var message = page.Items.OfType<MessageItemViewModel>().Single(item => item.ImageInput is not null);
                Assert.That(await message.ReadImage!(image, default), Is.EqualTo(bytes));
                release.TrySetResult();
                Assert.That((await run).Result?.Status, Is.EqualTo(AgentStatus.Completed));
                var reopened = new SessionViewModel(manager, factory, root, runtime.Id, db.StoreDirectory) { IsolatedDatabase = db };
                await reopened.LoadHistoryAsync();
                var cold = reopened.Items.OfType<MessageItemViewModel>().Single(item => item.ImageInput is not null);
                Assert.That(await cold.ReadImage!(image, default), Is.EqualTo(bytes));
            }
            finally
            {
                release.TrySetResult();
                await run;
            }
        }
        finally
        {
            DeleteTempRoot(root);
        }
    }

    private sealed class GatedImageClient(TaskCompletionSource entered, TaskCompletionSource release) : IChatCompletionClient
    {
        public async IAsyncEnumerable<ChatStreamEvent> CompleteAsync(ChatCompletionRequest request,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken)
        {
            entered.TrySetResult();
            await release.Task.WaitAsync(cancellationToken);
            yield return new ChatStreamEvent { Kind = ChatStreamEventKind.ContentDelta, ContentDelta = "image reply" };
            yield return new ChatStreamEvent { Kind = ChatStreamEventKind.End, FinishReason = "stop" };
        }
    }

    [Test]
    public async Task R4B_DeferredArgumentsRetryAfterCancellationAndDoNotOverwriteSettlement()
    {
        var first = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var second = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var started = 0;
        var card = new ToolActivityItemViewModel(new ToolActivity(1, "run:call", "read_file", null,
            ToolActivityStatus.Running, null, null, DateTimeOffset.Now));
        card.DeferArguments(() => ++started == 1 ? first.Task : second.Task);
        card.IsExpanded = true;
        Assert.That(started, Is.EqualTo(1));
        card.RetryArguments();
        first.SetResult(null);
        await first.Task;
        await Task.Yield();
        Assert.That(started, Is.EqualTo(2));
        card.SettleCore(new ToolActivity(2, "run:call", "read_file", "live args", ToolActivityStatus.Succeeded,
            "result", null, DateTimeOffset.Now));
        second.SetResult("old args");
        await second.Task;
        await Task.Yield();
        Assert.That(card.ArgumentsText, Is.EqualTo("live args"));
        Assert.That(card.ResultText, Is.EqualTo("result"));
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task R4B_LiveLongRunsEvictAndRemainReachable(bool measureComplexity)
    {
        var root = CreateTempRoot("r4b-live-long-runs");
        try
        {
            var db = await SessionContentIsolatedRuntime.OpenOrCreateDatabaseAsync(Path.Combine(root, "store"), default);
            await using var store = new SessionContentIncrementalStore(db);
            await using var manager = new DesktopSessionManager();
            var factory = new DesktopSessionFactory();
            var client = new ManyToolsClient();
            var options = CreateOptions() with { MaxAgentSteps = 20 };
            var page = new SessionViewModel(manager, factory, root, storeDirectory: db.StoreDirectory,
                dispatch: action => { action(); return ValueTask.CompletedTask; })
            {
                IsolatedDatabase = db,
                IsolatedRuntimeFactory = (events, approvals, token) => factory.OpenIsolatedV3Async(
                    store, root, ModelId, options, client, new ToolRegistry([new ImmediateReadTool()]),
                    SystemPrompt, onApprovalChanged: approvals, cancellationToken: token, onEvent: events)
            };
            page.Draft = "first long run";
            await page.SendAsync().WaitAsync(TimeSpan.FromSeconds(30));
            await page.Completion.WaitAsync(TimeSpan.FromMinutes(3));
            Assert.That(page.Status, Is.EqualTo("Completed"));
            var firstGroup = page.Items.OfType<ProcessGroupItemViewModel>().Single();
            Assert.That(firstGroup.Items.Count, Is.LessThanOrEqualTo(400));
            Assert.That(firstGroup.HasEarlierItems, Is.True);
            var firstRun = firstGroup.RunId;
            var firstWindow = await page.CatalogForTests!.ReadRunWindowAsync(firstRun,
                new(HistoryWindowDirection.Tail, null, 10, 65536), default);
            var earliest = firstWindow;
            while (earliest.HasEarlier)
                earliest = await page.CatalogForTests.ReadRunWindowAsync(firstRun,
                    new(HistoryWindowDirection.Earlier, earliest.DisplayPositions[0], 100, 65536), default);
            var firstTools = earliest.Items.Where(item => item.Kind == SessionHistoryKind.Tool).Take(5).ToArray();
            Assert.That(firstTools, Has.Length.EqualTo(5));
            var firstKey = firstTools[0].Id;
            page.Draft = "second long run";
            await page.SendAsync().WaitAsync(TimeSpan.FromSeconds(30));
            await page.Completion.WaitAsync(TimeSpan.FromMinutes(3));
            Assert.That(page.Status, Is.EqualTo("Completed"));
            Assert.That(page.CatalogForTests!.SnapshotEntries().Entries.All(entry => entry.RunId != firstRun), Is.True);
            page.IsSelected = true;
            page.TestHistoryBudget = new HistoryBudget(2400, 50, 600, 32L * 1024 * 1024, 5, 4L * 1024 * 1024);
            Assert.That(await page.ReloadGroupAroundKeyAsync(firstRun, firstTools[2].Id), Is.True);
            Assert.That(firstGroup.Items.OfType<ToolActivityItemViewModel>().Any(tool =>
                tool.ContentRow?.DisplayEntryId == firstKey), Is.True);
            Assert.That(firstGroup.HasLaterItems, Is.True);
            if (!firstGroup.IsExpanded) firstGroup.ToggleCommand.Execute(null);
            var lastMounted = firstGroup.Items.OfType<ToolActivityItemViewModel>().Last();
            lastMounted.Settle(new ToolActivity(lastMounted.ContentRow!.LastSettledCommitPosition, lastMounted.CallId,
                lastMounted.Name, lastMounted.ArgumentsText, lastMounted.Status, lastMounted.ResultText,
                lastMounted.ErrorReason, DateTimeOffset.Now));
            firstGroup.ToggleCommand.Execute(null);
            firstGroup.ToggleCommand.Execute(null);
            Assert.That(lastMounted.SettledSequence, Is.GreaterThan(lastMounted.ContentRow!.FirstPosition.CommitPosition));
            Assert.That(firstGroup.MountedLastPosition,
                Is.EqualTo((lastMounted.ContentRow.FirstPosition.CommitPosition, lastMounted.ContentRow.FirstPosition.EventIndex)));
            var next = await page.CatalogForTests.ReadRunWindowAsync(firstRun,
                new(HistoryWindowDirection.Later, firstGroup.MountedLastPosition, 5, 65536), default);
            Assert.That(await page.ReadGroupWindowForTestsAsync(firstRun, HistoryWindowDirection.Later, 5), Is.True);
            Assert.That(firstGroup.Items.OfType<ToolActivityItemViewModel>().Select(tool => tool.ContentRow!.DisplayEntryId),
                        Is.EqualTo(next.Items.Select(item => item.Id)));
            Assert.That(await page.ReadGroupWindowForTestsAsync(firstRun, HistoryWindowDirection.Earlier, 5), Is.True);
            Assert.That(firstGroup.Items.OfType<ToolActivityItemViewModel>().Select(tool => tool.ContentRow!.DisplayEntryId),
                        Is.EqualTo(firstTools.Select(item => item.Id)));
            var firstReply = page.Items.OfType<MessageItemViewModel>().First(item => item.IsAssistantMessage && item.RunId == firstRun);
            Assert.That(await page.GetTurnCopyTextAsync(firstReply, default), Does.Contain("long reply 1"));
            if (!measureComplexity) return;
            await using var connection = await db.OpenVerifiedV3ConnectionAsync(default);
            using (var command = connection.CreateCommand())
            {
                command.CommandText = "UPDATE tool_call SET capability='mcp.call' WHERE session_id=$sid AND run_id=$run AND invocation_id IN ('call-00000001','call-00000064')";
                command.Parameters.AddWithValue("$sid", page.Id!);
                command.Parameters.AddWithValue("$run", firstRun);
                Assert.That(command.ExecuteNonQuery(), Is.EqualTo(2));
            }
            var shortId = firstKey;
            var longId = firstKey.Replace("call-00000001", "call-00000064", StringComparison.Ordinal);
            long MeasureEntry(string id) => MeasureVmSteps(connection, () =>
                SessionContentQueryStore.ReadAroundKey(connection, null, page.Id!, SessionContentWindowScope.Main,
                    id, 0, 0, 65536));
            var shortSteps = MeasureEntry(shortId);
            var longSteps = MeasureEntry(longId);
            var runs = page.Items.OfType<ProcessGroupItemViewModel>().Select(group => group.RunId).ToArray();
            long MeasureRanges(int count) => MeasureVmSteps(connection, () =>
            {
                foreach (var run in runs.Take(count))
                {
                    using var command = connection.CreateCommand();
                    command.Parameters.AddWithValue("$sid", page.Id!);
                    command.Parameters.AddWithValue("$run", run);
                    command.Parameters.AddWithValue("$upper", long.MaxValue);
                    const string filter = "FROM timeline_entry WHERE session_id=$sid AND run_id=$run AND first_commit_position <= $upper AND entry_kind IN ('process','tool')";
                    command.CommandText = "SELECT count(*) " + filter;
                    command.ExecuteScalar();
                    command.CommandText = "SELECT first_commit_position, first_event_index " + filter + " ORDER BY first_commit_position, first_event_index LIMIT 1";
                    command.ExecuteScalar();
                    command.CommandText = "SELECT first_commit_position, first_event_index " + filter + " ORDER BY first_commit_position DESC, first_event_index DESC LIMIT 1";
                    command.ExecuteScalar();
                }
            });
            var oneRange = MeasureRanges(1);
            var twoRanges = MeasureRanges(2);
            TestContext.Progress.WriteLine($"VM steps: MCP short={shortSteps}, long={longSteps}, range one={oneRange}, two={twoRanges}");
            Assert.That(longSteps, Is.LessThanOrEqualTo(shortSteps * 2 + 5000));
            Assert.That(twoRanges, Is.LessThanOrEqualTo(oneRange * 3 + 5000));
        }
        finally
        {
            DeleteTempRoot(root);
        }
    }

    private static long MeasureVmSteps(SqliteConnection connection, Action action)
    {
        long result = 0;
        using (StartVmMeasurement(connection, steps => result = steps)) action();
        return result;
    }

    private sealed class VmMeasurement(Action stop) : IDisposable
    {
        private Action? _stop = stop;

        public void Dispose() => Interlocked.Exchange(ref _stop, null)?.Invoke();
    }

    private static IDisposable StartVmMeasurement(SqliteConnection connection, Action<long> report)
    {
        var nativeName = OperatingSystem.IsWindows() ? "e_sqlite3.dll"
            : OperatingSystem.IsLinux() ? "libe_sqlite3.so" : "libe_sqlite3.dylib";
        var path = Path.Combine(AppContext.BaseDirectory, "runtimes", RuntimeInformation.RuntimeIdentifier, "native", nativeName);
        if (!File.Exists(path)) path = Directory.GetFiles(AppContext.BaseDirectory, nativeName, SearchOption.AllDirectories).First();
        var module = NativeLibrary.Load(path);
        var setter = Marshal.GetDelegateForFunctionPointer<ProgressHandlerSetter>(NativeLibrary.GetExport(module, "sqlite3_progress_handler"));
        var handle = connection.Handle!.DangerousGetHandle();
        long steps = 0;
        ProgressCallback callback = _ => { steps++; return 0; };
        setter(handle, 1, Marshal.GetFunctionPointerForDelegate(callback), IntPtr.Zero);
        return new VmMeasurement(() =>
        {
            setter(handle, 0, IntPtr.Zero, IntPtr.Zero);
            GC.KeepAlive(callback);
            NativeLibrary.Free(module);
            report(steps);
        });
    }

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate void ProgressHandlerSetter(IntPtr db, int operations, IntPtr callback, IntPtr context);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int ProgressCallback(IntPtr context);

    private sealed class ImmediateReadTool : ITool
    {
        public ToolDefinition Definition { get; } = new() { Name = "fake_read", Description = "Read test data", Parameters = new JsonObject { ["type"] = "object" } };
        public ToolPreparation Prepare(ChatToolCall call) => new()
        {
            ToolName = Definition.Name, CallId = call.Id, Arguments = new JsonObject(),
            Capability = "filesystem.read", Summary = "read test data"
        };
        public Task<ToolResult> ExecuteAsync(ToolPreparation preparation, CancellationToken cancellationToken) =>
            Task.FromResult(new ToolResult { Succeeded = true, Content = "ok" });
    }

    private sealed class ManyToolsClient : IChatCompletionClient
    {
        private int _request;
        public async IAsyncEnumerable<ChatStreamEvent> CompleteAsync(ChatCompletionRequest request,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken)
        {
            await Task.CompletedTask;
            var step = _request++;
            if (step is 7 or 12)
            {
                yield return new ChatStreamEvent { Kind = ChatStreamEventKind.ContentDelta, ContentDelta = step == 7 ? "long reply 1" : "long reply 2" };
                yield return new ChatStreamEvent { Kind = ChatStreamEventKind.End, FinishReason = "stop" };
                yield break;
            }
            for (var i = 0; i < 64; i++)
                yield return new ChatStreamEvent { Kind = ChatStreamEventKind.ToolCallDelta, ToolCallIndex = i,
                    ToolCallId = $"call-{step}-{i}", ToolCallFunctionName = "fake_read", ToolCallArgumentsDelta = "{}" };
            yield return new ChatStreamEvent { Kind = ChatStreamEventKind.End, FinishReason = "tool_calls" };
        }
    }

    [Test]
    public async Task R4B_PageMergesRealPendingToolAndSettlement()
    {
        var root = CreateTempRoot("r4b-page-tool");
        var tool = new GateReadTool();
        try
        {
            var db = await SessionContentIsolatedRuntime.OpenOrCreateDatabaseAsync(Path.Combine(root, "store"), default);
            await using var store = new SessionContentIncrementalStore(db);
            await using var manager = new DesktopSessionManager();
            var factory = new DesktopSessionFactory();
            var page = new SessionViewModel(manager, factory, root, storeDirectory: db.StoreDirectory,
                dispatch: action => { action(); return ValueTask.CompletedTask; })
            {
                IsolatedDatabase = db,
                IsolatedRuntimeFactory = (events, approvals, token) => factory.OpenIsolatedV3Async(
                    store, root, ModelId, CreateOptions(), new ToolThenReplyClient(), new ToolRegistry([tool]),
                    SystemPrompt, onApprovalChanged: approvals, cancellationToken: token, onEvent: events)
            };
            try
            {
            page.Draft = "run read";
            await page.SendAsync().WaitAsync(TimeSpan.FromSeconds(20));
            await tool.Entered.Task.WaitAsync(TimeSpan.FromSeconds(20));
            Assert.That(page.RunningToolCountForTests, Is.EqualTo(1));
            await page.LoadHistoryAsync();
            var history = await page.CatalogForTests!.ReadSegmentedWindowAsync(
                new(HistoryWindowDirection.Tail, null, 50, 65536), default);
            var pending = history.Items.Single(item => item.Kind == SessionHistoryKind.Tool);
            var pendingCards = page.Items.OfType<ProcessGroupItemViewModel>().SelectMany(group => group.Items)
                                   .OfType<ToolActivityItemViewModel>().ToArray();
            Assert.That(pendingCards, Has.Length.EqualTo(1));
            Assert.That(pendingCards[0].Status.ToString(), Is.EqualTo("Running"));
            Assert.That(pendingCards[0].ContentRow!.RowVersion, Is.EqualTo(pending.ContentRow!.RowVersion));
            Assert.That(page.RunningToolCountForTests, Is.EqualTo(1));
            tool.Release.TrySetResult();
            await page.Completion.WaitAsync(TimeSpan.FromSeconds(20));
            var live = page.Items.OfType<ProcessGroupItemViewModel>().SelectMany(group => group.Items)
                           .OfType<ToolActivityItemViewModel>().ToArray();
            Assert.That(live, Has.Length.EqualTo(1));
            Assert.That(live[0].Status.ToString(), Is.EqualTo("Succeeded"));
            Assert.That(live[0].ResultText, Is.EqualTo("read result"));
            Assert.That(live[0].ContentRow!.RowVersion, Is.GreaterThan(pending.ContentRow.RowVersion));
            Assert.That(page.RunningToolCountForTests, Is.Zero);
            page.ApplyHistory(pending);
            Assert.That(page.Items.OfType<ProcessGroupItemViewModel>().SelectMany(group => group.Items)
                            .OfType<ToolActivityItemViewModel>().Count(), Is.EqualTo(1));
            Assert.That(live[0].Status.ToString(), Is.EqualTo("Succeeded"));
            Assert.That(page.RunningToolCountForTests, Is.Zero);
            var id = page.Id!;
            await manager.RemoveAsync(id);
            var reopened = new SessionViewModel(manager, factory, root, id, db.StoreDirectory) { IsolatedDatabase = db };
            await reopened.LoadHistoryAsync();
            var cold = reopened.Items.OfType<ProcessGroupItemViewModel>().SelectMany(group => group.Items)
                               .OfType<ToolActivityItemViewModel>().Single();
            Assert.That(cold.Status, Is.EqualTo(live[0].Status));
            Assert.That(cold.ResultText, Is.EqualTo(live[0].ResultText));
            }
            finally
            {
                tool.Release.TrySetResult();
                await page.Completion.WaitAsync(TimeSpan.FromSeconds(20));
                page.CancelViewportLoads();
                await page.HistoryPumpCompletion;
            }
        }
        finally
        {
            tool.Release.TrySetResult();
            DeleteTempRoot(root);
        }
    }

    private sealed class GateReadTool : ITool
    {
        internal TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public ToolDefinition Definition { get; } = new() { Name = "fake_read", Description = "Read test data", Parameters = new JsonObject { ["type"] = "object" } };
        public ToolPreparation Prepare(ChatToolCall call) => new()
        {
            ToolName = Definition.Name, CallId = call.Id, Arguments = new JsonObject(),
            Capability = "filesystem.read", Summary = "read test data"
        };
        public async Task<ToolResult> ExecuteAsync(ToolPreparation preparation, CancellationToken cancellationToken)
        {
            Entered.TrySetResult();
            await Release.Task.WaitAsync(cancellationToken);
            return new ToolResult { Succeeded = true, Content = "read result" };
        }
    }

    private sealed class ToolThenReplyClient : IChatCompletionClient
    {
        private int _call;
        public async IAsyncEnumerable<ChatStreamEvent> CompleteAsync(ChatCompletionRequest request,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken)
        {
            await Task.CompletedTask;
            if (_call++ == 0)
            {
                yield return new ChatStreamEvent { Kind = ChatStreamEventKind.ToolCallDelta, ToolCallIndex = 0,
                    ToolCallId = "read-call", ToolCallFunctionName = "fake_read", ToolCallArgumentsDelta = "{}" };
                yield return new ChatStreamEvent { Kind = ChatStreamEventKind.End, FinishReason = "tool_calls" };
            }
            else
            {
                yield return new ChatStreamEvent { Kind = ChatStreamEventKind.ContentDelta, ContentDelta = "done" };
                yield return new ChatStreamEvent { Kind = ChatStreamEventKind.End, FinishReason = "stop" };
            }
        }
    }

    [Test]
    public async Task R4B_ImageHistoryReopensAndReadsVerifiedOriginal()
    {
        var root = CreateTempRoot("r4b-image-history");
        try
        {
            var bytes = Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAIAAACQd1PeAAAADElEQVR42mP4z8AAAAMBAQD3A0FDAAAAAElFTkSuQmCC");
            var image = new UserImageAttachment(Guid.NewGuid(), 1, "image/png", bytes.Length,
                Convert.ToHexStringLower(SHA256.HashData(bytes)), 1, 1);
            var input = new UserImageInput(Guid.NewGuid(), [UserInputPart.FromText("image "), UserInputPart.FromImage(image.Id)], [image]);
            var prepared = new PreparedUserImageInput(input, ImmutableDictionary<Guid, ImmutableArray<byte>>.Empty
                .Add(image.Id, ImmutableArray.CreateRange(bytes)));
            var db = await SessionContentIsolatedRuntime.OpenOrCreateDatabaseAsync(Path.Combine(root, "store"), default);
            await using var store = new SessionContentIncrementalStore(db);
            var factory = new DesktopSessionFactory();
            var model = new ScriptedChatClient("image reply");
            string id;
            await using (var runtime = await factory.OpenIsolatedV3Async(store, root, ModelId, CreateOptions(),
                model, new ToolRegistry([]), SystemPrompt))
            {
                id = runtime.Id;
                var binding = new SessionModelBinding(ModelId, model, CreateOptions().Context, null,
                    "route", "profile", null, ownsClient: false) { SupportsImageInput = true };
                await runtime.Host.ChangeModelAsync(binding, default);
                Assert.That((await runtime.SubmitAsync(prepared)).Result?.Status, Is.EqualTo(AgentStatus.Completed));
            }
            await using var manager = new DesktopSessionManager();
            var page = new SessionViewModel(manager, factory, root, id, db.StoreDirectory) { IsolatedDatabase = db };
            await page.LoadHistoryAsync();
            var message = page.Items.OfType<MessageItemViewModel>().Single(item => item.ImageInput is not null);
            Assert.That(message.ImageInput!.Matches(input), Is.True);
            Assert.That(await message.ReadImage!(image, default), Is.EqualTo(bytes));
            var mountedBytes = page.ResidentBodyBytes;
            page.EvictTopLevelForTests(message);
            Assert.That(page.ResidentBodyBytes, Is.LessThan(mountedBytes));
            Assert.That(page.CatalogForTests!.Metadata.ImageInputs, Is.Empty);
            Assert.That(await page.ReadTailWindowForTestsAsync(50), Is.True);
            message = page.Items.OfType<MessageItemViewModel>().Single(item => item.ImageInput is not null);
            Assert.That(message.ImageInput!.Matches(input), Is.True);
            Assert.That(await message.ReadImage!(image, default), Is.EqualTo(bytes));
            Assert.That(page.ResidentBodyBytes, Is.EqualTo(mountedBytes));
            Assert.That(page.CatalogForTests.Metadata.ImageInputs, Is.Empty);
            await using var connection = await db.OpenVerifiedV3ConnectionAsync(default);
            using var command = connection.CreateCommand();
            command.CommandText = "INSERT INTO session_tombstone (session_id,state,requested_utc,updated_utc) VALUES ($id,'pending',1,1)";
            command.Parameters.AddWithValue("$id", id);
            await command.ExecuteNonQueryAsync();
            await Assert.CatchAsync<Exception>(async () => await message.ReadImage!(image, default));
        }
        finally
        {
            DeleteTempRoot(root);
        }
    }

    [Test]
    public async Task R4B_PageRunsThroughIsolatedRuntimeAndReopens()
    {
        var root = CreateTempRoot("r4b-page-runtime");
        try
        {
            var db = await SessionContentIsolatedRuntime.OpenOrCreateDatabaseAsync(Path.Combine(root, "store"), default);
            await using var store = new SessionContentIncrementalStore(db);
            await using var manager = new DesktopSessionManager();
            var factory = new DesktopSessionFactory();
            var page = new SessionViewModel(manager, factory, root, storeDirectory: db.StoreDirectory,
                dispatch: action => { action(); return ValueTask.CompletedTask; })
            {
                IsolatedDatabase = db,
                IsolatedRuntimeFactory = (events, approvals, token) => factory.OpenIsolatedV3Async(
                    store, root, ModelId, CreateOptions(), new ScriptedChatClient("live reply"), new ToolRegistry([]),
                    SystemPrompt, onApprovalChanged: approvals, cancellationToken: token, onEvent: events)
            };
            page.Draft = "live question";
            await page.SendAsync().WaitAsync(TimeSpan.FromSeconds(20));
            await page.Completion.WaitAsync(TimeSpan.FromSeconds(20));
            Assert.That(page.Status, Is.EqualTo("Completed"));
            var id = page.Id!;
            Assert.That(page.Items.OfType<MessageItemViewModel>().Select(message => message.Content),
                        Does.Contain("live reply"));
            await manager.RemoveAsync(id);
            var reopened = new SessionViewModel(manager, factory, root, id, db.StoreDirectory) { IsolatedDatabase = db };
            await reopened.LoadHistoryAsync();
            Assert.That(reopened.Items.OfType<MessageItemViewModel>().Select(message => message.Content),
                        Is.EquivalentTo(new[] { "live question", "live reply" }));
        }
        finally
        {
            DeleteTempRoot(root);
        }
    }

    [Test]
    public async Task R4B_RealRecorderSettlesMountedPendingAndRejectsLatePage()
    {
        var root = CreateTempRoot("r4b-real-settlement");
        try
        {
            var db = await SessionContentIsolatedRuntime.OpenOrCreateDatabaseAsync(Path.Combine(root, "store"), default);
            await using var store = new SessionContentIncrementalStore(db);
            await using var manager = new DesktopSessionManager();
            var id = Guid.NewGuid().ToString("N");
            var session = new ChatSession(id, root, ModelId);
            var turn = new SessionTurn(Guid.NewGuid().ToString("N"), "question");
            var run = new SessionRun(Guid.NewGuid().ToString("N"), id, turn.Id, modelSelection: session.ModelSelection);
            turn.AddRun(run);
            session.AddTurn(turn);
            var context = new ConversationContext();
            context.Append(ChatMessage.System(SystemPrompt));
            context.Append(ChatMessage.User("question"));
            using var writer = new SessionContentStoreWriter(store, id);
            var page = new SessionViewModel(manager, new DesktopSessionFactory(), root, id, db.StoreDirectory);
            SessionHistoryItem? settlement = null;
            var recorder = (SessionContentRunRecorder)writer.CreateRunRecorder(id, turn.Id, run.Id,
                ct => writer.CommitAsync(session, context, ct), (item, _) =>
                {
                    if (item.Kind == SessionHistoryKind.Tool) { settlement = item; page.ApplyHistory(item); }
                    return ValueTask.CompletedTask;
                });
            await recorder.StartAsync(SystemPrompt, "question", default);
            await recorder.RecordAssistantAsync(ChatMessage.Assistant(string.Empty, [new ChatToolCall("call", "read_file", "{\"path\":\"file.txt\"}")]), default);
            var catalog = await SessionHistoryCatalog.OpenContentAsync(db, id, default);
            var pendingPage = await catalog.ReadSegmentedWindowAsync(new(HistoryWindowDirection.Tail, null, 50, 65536), default);
            var pending = pendingPage.Items.Single(item => item.Kind == SessionHistoryKind.Tool);
            page.ApplyHistory(pending);
            var prep = new ToolPreparation
            {
                CallId = "call", ToolName = "read_file", Capability = "filesystem.read",
                Summary = "read", Arguments = new JsonObject { ["path"] = "file.txt" }
            };
            await recorder.RecordPreparedAsync(prep, default);
            await recorder.RecordStructuredPermissionAsync(prep, PermissionDecision.Allow,
                SessionContentAuthorizationStatus.NotRequired, "allowed", null, default);
            await recorder.RecordResultAsync(prep, new ToolResult { Succeeded = true, Content = "result" }, default);
            Assert.That(settlement?.ContentRow, Is.Not.Null);
            page.ApplyHistory(pending);
            var tool = page.Items.OfType<ProcessGroupItemViewModel>().Single().Items.OfType<ToolActivityItemViewModel>().Single();
            Assert.That(tool.Status.ToString(), Is.EqualTo("Succeeded"));
            Assert.That(tool.ResultText, Is.EqualTo("result"));
            await catalog.EnsureFreshAsync(default);
            var reopened = await catalog.ReadSegmentedWindowAsync(new(HistoryWindowDirection.Tail, null, 50, 65536), default);
            var persisted = reopened.Items.Single(item => item.Kind == SessionHistoryKind.Tool);
            Assert.That(persisted.ContentRow!.RowVersion, Is.EqualTo(settlement!.ContentRow!.RowVersion));
            Assert.That(persisted.Text, Is.EqualTo(settlement.Text));
            var coldPage = new SessionViewModel(manager, new DesktopSessionFactory(), root, id, db.StoreDirectory)
            {
                IsolatedDatabase = db
            };
            await coldPage.LoadHistoryAsync();
            var coldTool = coldPage.Items.OfType<ProcessGroupItemViewModel>().Single().Items.OfType<ToolActivityItemViewModel>().Single();
            Assert.That(coldTool.ArgumentsText, Is.Null);
            var coldGroup = coldPage.Items.OfType<ProcessGroupItemViewModel>().Single();
            var beforeArguments = coldPage.ResidentBodyBytes;
            var beforeGroupArguments = coldGroup.ResidentBodyBytes;
            var loaded = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var reading = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var resume = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            coldPage.CatalogForTests!.TestPageGate = async _ =>
            {
                coldPage.CatalogForTests.TestPageGate = null;
                reading.TrySetResult();
                await resume.Task;
            };
            coldTool.PropertyChanged += (_, args) =>
            {
                if (args.PropertyName == nameof(ToolActivityItemViewModel.ArgumentsText)) loaded.TrySetResult();
            };
            coldPage.IsSelected = true;
            coldTool.IsExpanded = true;
            await reading.Task.WaitAsync(TimeSpan.FromSeconds(10));
            coldPage.IsSelected = false;
            coldPage.IsSelected = true;
            resume.TrySetResult();
            await loaded.Task.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.That(coldTool.ArgumentsText, Is.EqualTo("{\"path\":\"file.txt\"}"));
            var argumentBytes = System.Text.Encoding.UTF8.GetByteCount(coldTool.ArgumentsText!);
            Assert.That(coldPage.ResidentBodyBytes, Is.EqualTo(beforeArguments + argumentBytes));
            Assert.That(coldGroup.ResidentBodyBytes, Is.EqualTo(beforeGroupArguments + argumentBytes));
            coldTool.ArgumentsLoaded!(coldTool.ArgumentsText!);
            Assert.That(coldPage.ResidentBodyBytes, Is.EqualTo(beforeArguments + argumentBytes));
            Assert.That(coldGroup.ResidentBodyBytes, Is.EqualTo(beforeGroupArguments + argumentBytes));
            coldTool.IsExpanded = false;
            Assert.That(coldPage.ResidentBodyBytes, Is.EqualTo(beforeArguments + argumentBytes));
            coldTool.IsExpanded = true;
            coldPage.EvictGroupChildAt(coldGroup, coldGroup.Items.IndexOf(coldTool), false);
            var baseline = (coldPage.ResidentBodyBytes, coldGroup.ResidentBodyBytes);
            ToolActivityItemViewModel? remounted = null;
            coldGroup.Items.CollectionChanged += (_, args) =>
            {
                if (args.NewItems?[0] is not ToolActivityItemViewModel card) return;
                remounted = card;
                card.DeferArguments(() => Task.FromResult(coldTool.ArgumentsText));
            };
            coldPage.ApplyHistory(persisted);
            Assert.That(remounted, Is.Not.Null);
            Assert.That(remounted!.IsExpanded, Is.True);
            Assert.That(remounted.ArgumentsText, Is.EqualTo(coldTool.ArgumentsText));
            Assert.That(coldPage.ResidentBodyBytes, Is.EqualTo(beforeArguments + argumentBytes));
            Assert.That(coldGroup.ResidentBodyBytes, Is.EqualTo(beforeGroupArguments + argumentBytes));
            coldPage.EvictGroupChildAt(coldGroup, coldGroup.Items.IndexOf(remounted), false);
            Assert.That((coldPage.ResidentBodyBytes, coldGroup.ResidentBodyBytes), Is.EqualTo(baseline));
            foreach (var earlier in coldPage.Items.TakeWhile(item => item != coldGroup).ToArray())
                coldPage.EvictTopLevelForTests(earlier);
            var remaining = coldPage.ResidentBodyBytes;
            coldPage.TestHistoryBudget = new HistoryBudget(2400, 50, 600, remaining + beforeGroupArguments, 400, 4194304);
            remounted = null;
            coldPage.ApplyHistory(persisted);
            Assert.That(remounted, Is.Not.Null);
            Assert.That(remounted!.ArgumentsText, Is.EqualTo(coldTool.ArgumentsText));
            Assert.That(coldPage.Items, Does.Not.Contain(coldGroup));
            Assert.That(coldGroup.Items, Is.Empty);
            Assert.That(coldGroup.ResidentBodyBytes, Is.Zero);
            Assert.That(coldPage.ResidentBodyBytes, Is.EqualTo(remaining));
            Assert.That(coldPage.HasToolResidencyForTests(remounted), Is.False);
            Assert.That(remounted.ArgumentsLoadCurrent!(), Is.False);
            remounted.ArgumentsLoaded!("stale");
            Assert.That(coldPage.ResidentBodyBytes, Is.EqualTo(remaining));
            await recorder.RecordAssistantAsync(ChatMessage.Assistant(string.Empty,
                [new ChatToolCall("mcp-call", "mcp_tool", "{}")]), default);
            var mcp = new ToolPreparation
            {
                CallId = "mcp-call", ToolName = "mcp_tool", Capability = ToolCapabilities.McpCall,
                Summary = "mcp call: server \"srv\" tool \"lookup\" -> read", Arguments = new JsonObject()
            };
            await recorder.RecordPreparedAsync(mcp, default);
            await recorder.RecordStructuredPermissionAsync(mcp, PermissionDecision.Deny,
                SessionContentAuthorizationStatus.ExplicitlyDenied, "denied", "denied by user", default);
            await catalog.EnsureFreshAsync(default);
            var afterDenial = await catalog.ReadSegmentedWindowAsync(new(HistoryWindowDirection.Tail, null, 50, 65536), default);
            var denied = afterDenial.Items.Single(item => item.CallId == "mcp-call");
            Assert.That(denied.Approval, Is.EqualTo("Denied"));
            Assert.That(denied.NotStartedReason, Is.EqualTo("denied by user"));
            Assert.That(denied.Summary, Is.EqualTo(mcp.Summary));
            await recorder.RecordAssistantAsync(ChatMessage.Assistant(string.Empty,
                [new ChatToolCall("bad-call", "bad_tool", "{")]), default);
            await recorder.RecordNotStartedAsync(new ToolCallRecord
            {
                CallId = "bad-call", ToolName = "bad_tool", State = ToolCallExecutionState.KnownNotStarted,
                PreparationError = "invalid arguments"
            }, default);
            await catalog.EnsureFreshAsync(default);
            var afterFailure = await catalog.ReadSegmentedWindowAsync(new(HistoryWindowDirection.Tail, null, 50, 65536), default);
            Assert.That(afterFailure.Items.Single(item => item.CallId == "bad-call").PreparationError,
                        Is.EqualTo("invalid arguments"));
            await VerifySelectionRetryAsync(false);
            await VerifySelectionRetryAsync(true);

            async Task VerifySelectionRetryAsync(bool evictPage)
            {
                var retryPage = new SessionViewModel(manager, new DesktopSessionFactory(), root, id, db.StoreDirectory)
                {
                    IsolatedDatabase = db
                };
                await retryPage.LoadHistoryAsync();
                retryPage.IsSelected = true;
                var group = retryPage.Items.OfType<ProcessGroupItemViewModel>().Single();
                foreach (var earlier in retryPage.Items.TakeWhile(item => item != group).ToArray())
                    retryPage.EvictTopLevelForTests(earlier);
                var cards = group.Items.OfType<ToolActivityItemViewModel>().ToArray();
                Assert.That(cards, Has.Length.EqualTo(3));
                retryPage.ApplyHistory(new SessionHistoryItem
                {
                    Id = "later", SessionId = id, RunId = "later-run", TurnId = turn.Id, Sequence = 10000,
                    Kind = SessionHistoryKind.Tool, ToolName = "read_file", CallId = "later", Text = "ok", Succeeded = true
                });
                var laterGroup = retryPage.Items.OfType<ProcessGroupItemViewModel>().Single(item => item != group);
                var later = laterGroup.Items.OfType<ToolActivityItemViewModel>().Single();
                var original = retryPage.ResidentBodyBytes;
                var groupBytes = group.ResidentBodyBytes;
                var laterBytes = laterGroup.ResidentBodyBytes;
                var attempts = new Dictionary<ToolActivityItemViewModel, int>();
                var pending = new TaskCompletionSource<string?>();
                foreach (var card in cards.Append(later))
                {
                    attempts[card] = 0;
                    card.DeferArguments(() => ++attempts[card] == 1 ? pending.Task :
                        Task.FromResult<string?>(card == cards[0] ? new string('x', 4096) : "x"));
                    card.IsExpanded = true;
                }
                retryPage.IsSelected = false;
                // 读取边界将取消转换为 null，切回时已没有在途请求。
                pending.SetResult(null);
                retryPage.TestHistoryBudget = new HistoryBudget(2400, 50, 600, evictPage ? original : 65536,
                                                               400, evictPage ? 65536 : groupBytes);
                Assert.DoesNotThrow(() => retryPage.IsSelected = true);
                Assert.That(retryPage.IsSelected, Is.True);
                Assert.That(attempts[cards[0]], Is.EqualTo(2));
                Assert.That(retryPage.HasToolResidencyForTests(cards[0]), Is.False);
                Assert.That(group.Items, Does.Not.Contain(cards[0]));
                Assert.That(retryPage.Items.Contains(group), Is.EqualTo(!evictPage));
                foreach (var card in cards.Skip(1))
                {
                    Assert.That(attempts[card], Is.EqualTo(evictPage ? 1 : 2));
                    Assert.That(retryPage.HasToolResidencyForTests(card), Is.EqualTo(!evictPage));
                    Assert.That(group.Items.Contains(card), Is.EqualTo(!evictPage));
                }
                Assert.That(attempts[later], Is.EqualTo(2));
                Assert.That(later.ArgumentsText, Is.EqualTo("x"));
                Assert.That(retryPage.HasToolResidencyForTests(later), Is.True);
                Assert.That(laterGroup.ResidentBodyBytes, Is.EqualTo(laterBytes + 1));
                var retained = evictPage ? 0 : groupBytes - beforeGroupArguments + 2;
                Assert.That(group.ResidentBodyBytes, Is.EqualTo(retained));
                Assert.That(retryPage.ResidentBodyBytes, Is.EqualTo(original - groupBytes + retained + 1));
            }
        }
        finally
        {
            DeleteTempRoot(root);
        }
    }

    private static readonly SessionModelIdentity ModelId =
        new("gpt-5-mini", "https://example.invalid/v1", ChatApiKind.ChatCompletions);
    private const string SystemPrompt = "You are a concise R3-D desktop test assistant.";

    private static AgentOptions CreateOptions() => new()
    {
        Model                     = ModelId.ModelId,
        MaxAgentSteps             = 8,
        DefaultToolTimeoutSeconds = 30,
        Context                   = new ContextOptions { ContextWindowTokens = 64_000 }
    };

    private static async Task RewriteV3ImageObservationReferenceAsync(
        SessionContentDatabase database, string sessionId, Guid observationId,
        params (string Path, string Value)[] replacements)
    {
        await using var connection = new SqliteConnection(
            SessionSqlite.ConnectionString(database.DatabasePath, SqliteOpenMode.ReadWrite));
        await connection.OpenAsync();
        await using var transaction = await connection.BeginTransactionAsync();
        using (var dropTrigger = connection.CreateCommand())
        {
            dropTrigger.Transaction = (SqliteTransaction)transaction;
            dropTrigger.CommandText = "DROP TRIGGER trg_control_event_no_update";
            await dropTrigger.ExecuteNonQueryAsync();
        }

        using var command = connection.CreateCommand();
        command.Transaction = (SqliteTransaction)transaction;
        var arguments = new List<string>(replacements.Length * 2);
        for (var index = 0; index < replacements.Length; index++)
        {
            var pathName = $"$path{index}";
            var valueName = $"$value{index}";
            arguments.Add(pathName);
            arguments.Add(valueName);
            command.Parameters.AddWithValue(pathName, replacements[index].Path);
            command.Parameters.AddWithValue(valueName, replacements[index].Value);
        }
        command.CommandText = $"""
            UPDATE session_control_event
            SET payload_json=json_set(payload_json, {string.Join(", ", arguments)})
            WHERE session_id=$sid AND event_kind='image-observation'
                AND json_extract(payload_json, '$.observationId')=$observation
            """;
        command.Parameters.AddWithValue("$sid", sessionId);
        command.Parameters.AddWithValue("$observation", observationId.ToString("N"));
        Assert.That(await command.ExecuteNonQueryAsync(), Is.EqualTo(1));

        using (var restoreTrigger = connection.CreateCommand())
        {
            restoreTrigger.Transaction = (SqliteTransaction)transaction;
            restoreTrigger.CommandText = """
                CREATE TRIGGER trg_control_event_no_update
                BEFORE UPDATE ON session_control_event
                BEGIN
                    SELECT RAISE(ABORT, 'session_control_event is append-only and cannot be updated.');
                END;
                """;
            await restoreTrigger.ExecuteNonQueryAsync();
        }
        await transaction.CommitAsync();
    }

    private static string CreateTempRoot(string prefix)
    {
        var dir = Path.Combine(Path.GetTempPath(), "TinyHarness.Tests", $"{prefix}-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        return dir;
    }

    private static void DeleteTempRoot(string dir)
    {
        if (Directory.Exists(dir))
            Directory.Delete(dir, recursive : true);
    }

    [Test]
    public async Task R4B_LatePendingToolCannotReplaceSettlement()
    {
        await using var manager = new DesktopSessionManager();
        var page = new SessionViewModel(manager, new DesktopSessionFactory(), Path.GetTempPath(), "session");
        var pending = new SessionContentTimelineEntry("tool-id", new(1, 0), 1, 1, "turn", "run", "inv", "tool", "", null);
        var settled = pending with
        {
            LastSettledCommitPosition = 2, RowVersion = 2, ToolOutcome = SessionContentToolOutcome.ConfirmedResult,
            BodyText = "result", BusinessSucceeded = true
        };
        foreach (var row in new[] { pending, settled, pending })
            page.ApplyHistory(new SessionHistoryItem
            {
                Id = row.DisplayEntryId, SessionId = "session", TurnId = row.TurnId, RunId = row.RunId,
                Sequence = 1, InvocationId = row.InvocationId, Kind = row.Kind, ToolName = "read_file",
                Text = row.BodyText, State = row.ToolOutcome.ToString(), Succeeded = row.BusinessSucceeded, ContentRow = row
            });
        var group = page.Items.OfType<ProcessGroupItemViewModel>().Single();
        Assert.That(group.Items.OfType<ToolActivityItemViewModel>().Single().ContentRow, Is.EqualTo(settled));
    }

    [Test]
    public async Task R4B_DesktopPagesAndCopiesIsolatedHistory()
    {
        var root = CreateTempRoot("r4b-query");
        try
        {
            var db = await SessionContentIsolatedRuntime.OpenOrCreateDatabaseAsync(Path.Combine(root, "store"), default);
            await using var store = new SessionContentIncrementalStore(db);
            var factory = new DesktopSessionFactory();
            await using var manager = new DesktopSessionManager();
            var ids = new List<string>();
            for (var i = 0; i < 3; i++)
            {
                var session = await manager.OpenAsync(null, ct => factory.OpenIsolatedV3Async(
                    store, root, ModelId, CreateOptions(), new ScriptedChatClient("reply"), new ToolRegistry([]),
                    SystemPrompt, cancellationToken: ct));
                ids.Add(session.Id);
                Assert.That((await session.SubmitAsync("question")).Result?.Status, Is.EqualTo(AgentStatus.Completed));
                if (i == 1)
                    for (var turn = 0; turn < 26; turn++)
                        Assert.That((await session.SubmitAsync($"turn-{turn}")).Result?.Status, Is.EqualTo(AgentStatus.Completed));
                await manager.RemoveAsync(session.Id);
            }

            var rows = await MainWindowViewModel.ReadContentRowsAsync(db, 1, default);
            Assert.That(rows.Select(row => row.Summary!.Id), Is.EquivalentTo(ids));
            var page = new SessionViewModel(manager, factory, root, ids[0], db.StoreDirectory) { IsolatedDatabase = db };
            await page.LoadHistoryAsync();
            var messages = page.Items.OfType<MessageItemViewModel>().ToArray();
            Assert.That(messages.Select(m => m.Content), Is.EqualTo(new[] { "question", "reply" }));
            Assert.That(await page.GetTurnCopyTextAsync(messages[^1], default), Is.EqualTo("reply"));
            var legacyStore = Path.Combine(root, "jsonl");
            var identity = new SessionModelIdentity("offline", "https://example.invalid/v1", ChatApiKind.ChatCompletions);
            var legacy = new ChatSession(Guid.NewGuid().ToString("N"), root, identity);
            var legacyTurn = new SessionTurn(Guid.NewGuid().ToString("N"), "question");
            var legacyRun = new SessionRun(Guid.NewGuid().ToString("N"), legacy.Id, legacyTurn.Id);
            legacyTurn.AddRun(legacyRun);
            legacy.AddTurn(legacyTurn);
            var legacyContext = new ConversationContext();
            legacyContext.Append(ChatMessage.System(SystemPrompt));
            legacyContext.Append(ChatMessage.User("question"));
            var source = new LegacyJsonlFixture(legacyStore, legacy.Id);
            await source.CommitAsync(legacy, legacyContext, default);
            legacyContext.Append(ChatMessage.Assistant("reply"));
            legacyRun.Finish(new AgentResult { Status = AgentStatus.Completed, FinalMessage = "reply" });
            await source.CommitAsync(legacy, legacyContext, default);
            var legacyProjection = await SessionStoreReader.ReadLogProjectionAsync(legacyStore, legacy.Id, default);
            Assert.That(legacyProjection!.Conversation!.Messages.Last().Content, Is.EqualTo("reply"));
            await DesktopSessionHistory.MigrateAsync(legacyStore);
            var jsonPage = new SessionViewModel(manager, factory, root, legacy.Id, legacyStore);
            await jsonPage.LoadHistoryAsync();
            var jsonMessages = jsonPage.Items.OfType<MessageItemViewModel>().ToArray();
            Assert.That(jsonMessages.Select(m => (m.IsAssistantMessage, m.Content)),
                        Is.EqualTo(messages.Select(m => (m.IsAssistantMessage, m.Content))));
            Assert.That(await jsonPage.GetTurnCopyTextAsync(jsonMessages[^1], default), Is.EqualTo("reply"));
            var longPage = new SessionViewModel(manager, factory, root, ids[1], db.StoreDirectory) { IsolatedDatabase = db };
            await longPage.LoadHistoryAsync();
            var catalog = longPage.CatalogForTests!;
            Assert.That(catalog.ContentRowsRead, Is.EqualTo(50));
            var tail = await catalog.ReadSegmentedWindowAsync(new(HistoryWindowDirection.Tail, null, 50, 65536), default);
            var earlier = await catalog.ReadSegmentedWindowAsync(
                new(HistoryWindowDirection.Earlier, tail.DisplayPositions[0], 50, 65536), default);
            Assert.That(earlier.Items.Count, Is.EqualTo(4));
            Assert.That(earlier.Items[0].Text, Is.EqualTo("question"));
            Assert.That(earlier.Items.Concat(tail.Items).Select(item => item.Id).Distinct().Count(), Is.EqualTo(54));
            var active = await manager.OpenAsync(ids[1], ct => factory.OpenIsolatedV3Async(
                store, root, ModelId, CreateOptions(), new ScriptedChatClient("new reply"), new ToolRegistry([]),
                SystemPrompt, sessionId: ids[1], cancellationToken: ct));
            catalog.TestPageGate = async _ =>
            {
                catalog.TestPageGate = null;
                Assert.That((await active.SubmitAsync("append")).Result?.Status, Is.EqualTo(AgentStatus.Completed));
            };
            var oldPage = await catalog.ReadSegmentedWindowAsync(
                new(HistoryWindowDirection.Later, earlier.DisplayPositions[^1], 100, 65536), default);
            Assert.That(oldPage.UpperSequence, Is.EqualTo(tail.UpperSequence));
            Assert.That(oldPage.Items.Select(i => i.Id), Is.EqualTo(tail.Items.Select(i => i.Id)));
            await catalog.EnsureFreshAsync(default);
            var appended = await catalog.ReadSegmentedWindowAsync(
                new(HistoryWindowDirection.Later, tail.DisplayPositions[^1], 100, 65536), default);
            Assert.That(appended.Items.Select(i => i.Text), Is.EqualTo(new[] { "append", "new reply" }));
            await manager.RemoveAsync(ids[1]);
            var reopened = await SessionHistoryCatalog.OpenContentAsync(db, ids[1], default);
            var latest = await reopened.ReadSegmentedWindowAsync(new(HistoryWindowDirection.Tail, null, 2, 65536), default);
            Assert.That(latest.Items, Is.EqualTo(appended.Items));
            using var cancellation = new CancellationTokenSource();
            cancellation.Cancel();
            await Assert.CatchAsync<OperationCanceledException>(async () =>
                await catalog.ReadSegmentedWindowAsync(new(HistoryWindowDirection.Tail, null, 1, 1024), cancellation.Token));

            await using var connection = await db.OpenVerifiedV3ConnectionAsync(default);
            using var command = connection.CreateCommand();
            command.CommandText = "INSERT INTO session_tombstone (session_id,state,requested_utc,updated_utc) VALUES ($id,'pending',1,1)";
            command.Parameters.AddWithValue("$id", ids[1]);
            catalog.TestPageGate = async token =>
            {
                catalog.TestPageGate = null;
                Assert.That(await command.ExecuteNonQueryAsync(token), Is.EqualTo(1));
            };
            await Assert.ThrowsAsync<SessionContentStoreException>(async () =>
                await catalog.ReadSegmentedWindowAsync(new(HistoryWindowDirection.Earlier, tail.DisplayPositions[0], 1, 1024), default));
            Assert.That(catalog.TestPageGate, Is.Null);
            await Assert.ThrowsAsync<SessionContentStoreException>(async () => await catalog.EnsureFreshAsync(default));
        }
        finally
        {
            DeleteTempRoot(root);
        }
    }

    [Test]
    public async Task DesktopRuntime_IsolatedV3_MultiTurn_ApprovalChange_Reopen_StrictResume_And_Relock()
    {
        var root     = CreateTempRoot("r3d-desktop-v3");
        var storeDir = Path.Combine(root, "isolated-store");
        var workDir  = Path.Combine(root, "workspace");
        Directory.CreateDirectory(workDir);

        try
        {
            var db = await SessionContentIsolatedRuntime.OpenOrCreateDatabaseAsync(storeDir, CancellationToken.None);
            await using (var store = new SessionContentIncrementalStore(db))
            {
                var factory = new DesktopSessionFactory();
                string sessionId;

                await using (var manager = new DesktopSessionManager())
                {
                    var model1 = new ScriptedChatClient("Desktop reply 1.", "Desktop reply 2.");
                    var session1 = await manager.OpenAsync(null, ct => factory.OpenIsolatedV3Async(
                        store, workDir, ModelId, CreateOptions(), model1, new ToolRegistry([]), SystemPrompt,
                        approvalMode : SessionApprovalMode.HumanApproval, cancellationToken : ct));
                    sessionId = session1.Id;

                    var run1 = await session1.SubmitAsync("First turn");
                    Assert.That(run1.Result?.Status, Is.EqualTo(AgentStatus.Completed), run1.Result?.Error);

                    await session1.ChangeApprovalModeAsync(SessionApprovalMode.AIAutoReview);
                    var run2 = await session1.SubmitAsync("Second turn");
                    Assert.That(run2.Result?.Status, Is.EqualTo(AgentStatus.Completed), run2.Result?.Error);

                    // 打开期间同 Session 执行锁必须互斥。
                    try
                    {
                        await factory.OpenIsolatedV3Async(
                            store, workDir, ModelId, CreateOptions(), new ScriptedChatClient(), new ToolRegistry([]),
                            SystemPrompt, sessionId : sessionId, cancellationToken : CancellationToken.None);
                        Assert.Fail("Expected SessionStoreException while session lock is held.");
                    }
                    catch (SessionStoreException)
                    {
                    }

                    await manager.RemoveAsync(sessionId);
                }

                // 首屏列表与轻量详情不触发完整协议恢复。
                var list = await SessionContentIsolatedRuntime.ListSessionsAsync(db, 10, CancellationToken.None);
                Assert.That(list.Count, Is.EqualTo(1));
                Assert.That(list[0].SessionId, Is.EqualTo(sessionId));

                var detail = await SessionContentIsolatedRuntime.ReadSessionDetailAsync(db, sessionId, CancellationToken.None);
                Assert.That(detail, Is.Not.Null);
                Assert.That(detail!.CompleteProtocolBoundary, Is.GreaterThanOrEqualTo(4));

                // 重开并严格续聊第三轮。
                await using (var manager2 = new DesktopSessionManager())
                {
                    var model2 = new ScriptedChatClient("Desktop reply 3.");
                    var session2 = await manager2.OpenAsync(sessionId, ct => factory.OpenIsolatedV3Async(
                        store, workDir, ModelId, CreateOptions(), model2, new ToolRegistry([]), SystemPrompt,
                        sessionId : sessionId, cancellationToken : ct));
                    Assert.That(session2.Host.Session.Turns.Count, Is.EqualTo(2));

                    var run3 = await session2.SubmitAsync("Third turn");
                    Assert.That(run3.Result?.Status, Is.EqualTo(AgentStatus.Completed), run3.Result?.Error);
                    Assert.That(run3.Result?.FinalMessage, Is.EqualTo("Desktop reply 3."));
                }

                // 释放后应可再次获取同 Session 独占执行锁。
                using var relock = SessionContentIsolatedRuntime.AcquireSessionLock(storeDir, sessionId);
                Assert.That(relock.CanRead, Is.True);
            }
        }
        finally
        {
            DeleteTempRoot(root);
        }
    }

    [Test]
    public async Task DesktopRuntime_IsolatedV3_MidStreamCancel_Reopen_PreservesAnchorAndExcludesUncommitted()
    {
        var root     = CreateTempRoot("r3d-desktop-cancel");
        var storeDir = Path.Combine(root, "isolated-store");
        var workDir  = Path.Combine(root, "workspace");
        Directory.CreateDirectory(workDir);

        string sessionId;
        try
        {
            var factory = new DesktopSessionFactory();
            {
                var db = await SessionContentIsolatedRuntime.OpenOrCreateDatabaseAsync(storeDir, CancellationToken.None);
                await using var store = new SessionContentIncrementalStore(db);
                var enteredStream     = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                var model1            = new CancelAwareChatClient("ANCHOR_REPLY_1", "UNCOMMITTED_DESKTOP_CHUNK", enteredStream);

                await using var session1 = await factory.OpenIsolatedV3Async(
                    store, workDir, ModelId, CreateOptions(), model1, new ToolRegistry([]), SystemPrompt,
                    cancellationToken : CancellationToken.None);
                sessionId = session1.Id;

                var r1 = await session1.SubmitAsync("Turn 1 anchor");
                Assert.That(r1.Result?.Status, Is.EqualTo(AgentStatus.Completed), r1.Result?.Error);

                var r2Task = session1.SubmitAsync("Turn 2 cancel mid-stream");
                await enteredStream.Task.WaitAsync(TimeSpan.FromSeconds(10));
                Assert.That(session1.Cancel(), Is.True);
                var r2 = await r2Task.WaitAsync(TimeSpan.FromSeconds(10));
                Assert.That(r2.Result?.Status, Is.EqualTo(AgentStatus.Cancelled));
            }

            // 释放并重建 store 与宿主，验证 Cancelled 终态持久化且下一请求保留锚点、排除未提交分片。
            {
                var db2 = await SessionContentIsolatedRuntime.OpenOrCreateDatabaseAsync(storeDir, CancellationToken.None);
                await using var store2 = new SessionContentIncrementalStore(db2);
                var model2             = new CancelAwareChatClient("AFTER_CANCEL_OK");

                await using var session2 = await factory.OpenIsolatedV3Async(
                    store2, workDir, ModelId, CreateOptions(), model2, new ToolRegistry([]), SystemPrompt,
                    sessionId : sessionId, cancellationToken : CancellationToken.None);

                Assert.That(session2.Host.Session.Turns.Count, Is.EqualTo(2));
                Assert.That(session2.Host.Session.Turns[1].Runs[^1].Result?.Status, Is.EqualTo(AgentStatus.Cancelled));

                var r3 = await session2.SubmitAsync("Turn 3 after cancel");
                Assert.That(r3.Result?.Status, Is.EqualTo(AgentStatus.Completed), r3.Result?.Error);

                var nextMessages = model2.Requests[0].Messages;
                Assert.That(nextMessages.Any(m => m.Content?.Contains("ANCHOR_REPLY_1", StringComparison.Ordinal) == true), Is.True);
                Assert.That(nextMessages.Any(m => m.Content?.Contains("Turn 3 after cancel", StringComparison.Ordinal) == true), Is.True);
                Assert.That(nextMessages.Any(m => m.Content?.Contains("UNCOMMITTED_DESKTOP_CHUNK", StringComparison.Ordinal) == true), Is.False);
            }
        }
        finally
        {
            DeleteTempRoot(root);
        }
    }

    private sealed class CancelAwareChatClient(
        string firstReply,
        string? secondUncommittedChunk = null,
        TaskCompletionSource? enteredSecondStream = null) : IChatCompletionClient
    {
        private int _call;
        public List<ChatCompletionRequest> Requests { get; } = [];

        public async IAsyncEnumerable<ChatStreamEvent> CompleteAsync(
            ChatCompletionRequest request,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken)
        {
            Requests.Add(request);
            var step = _call++;
            if (step == 0)
            {
                yield return new ChatStreamEvent { Kind = ChatStreamEventKind.ContentDelta, ContentDelta = firstReply };
                yield return new ChatStreamEvent { Kind = ChatStreamEventKind.End, FinishReason = "stop" };
                yield break;
            }

            yield return new ChatStreamEvent
            {
                Kind         = ChatStreamEventKind.ContentDelta,
                ContentDelta = secondUncommittedChunk ?? "uncommitted"
            };
            enteredSecondStream?.TrySetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
        }
    }

    private sealed class ScriptedChatClient(params string[] replies) : IChatCompletionClient
    {
        private readonly Queue<string> _replies = new(replies);

        public async IAsyncEnumerable<ChatStreamEvent> CompleteAsync(
            ChatCompletionRequest request,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken)
        {
            await Task.CompletedTask;
            var text = _replies.Count > 0 ? _replies.Dequeue() : "Done.";
            yield return new ChatStreamEvent { Kind = ChatStreamEventKind.ContentDelta, ContentDelta = text };
            yield return new ChatStreamEvent { Kind = ChatStreamEventKind.End, FinishReason = "stop" };
        }
    }
}
