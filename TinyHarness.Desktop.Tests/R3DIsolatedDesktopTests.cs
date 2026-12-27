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
            using var jsonWriter = new SessionStoreWriter(jsonDirectory, id);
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
            var jsonCatalog = await SessionHistoryCatalog.LoadAsync(jsonDirectory, id, default);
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
            var jsonDirectory = Path.Combine(root, "jsonl");
            using var jsonWriter = new SessionStoreWriter(jsonDirectory, id);
            await contentWriter.SaveImagesAsync(prepared, default);
            await jsonWriter.SaveImagesAsync(prepared, default);
            await jsonWriter.CommitAsync(session, context, default);
            var recorder = (SessionContentRunRecorder)contentWriter.CreateRunRecorder(id, firstTurnId, firstRun.Id,
                token => contentWriter.CommitAsync(session, context, token), async (item, token) =>
                {
                    if (item.Kind == SessionHistoryKind.Final)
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
            await jsonWriter.CommitAsync(session, context, default);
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
            await jsonWriter.CommitControlAsync(session, context, [observationRecord], default);

            var strictReadsBefore = database.StrictResumeReadCount;
            var catalog = await SessionHistoryCatalog.OpenContentAsync(database, id, default);
            var jsonCatalog = await SessionHistoryCatalog.LoadAsync(jsonDirectory, id, default);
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
            var jsonPage = new SessionViewModel(manager, new DesktopSessionFactory(), root, id, jsonDirectory);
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
