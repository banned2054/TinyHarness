using System.Security.Cryptography;
using System.Text;
using TinyHarness.Core.Models.Agent;
using TinyHarness.Core.Models.ChatCompletions;
using TinyHarness.Core.Models.Context;
using TinyHarness.Core.Models.Permissions;
using TinyHarness.Core.Models.ProjectInstructions;
using TinyHarness.Core.Models.Session;
using TinyHarness.Core.Models.Tools;
using TinyHarness.Core.Services.Context;
using TinyHarness.Core.Services.Session;
using System.Text.Json;
using TinyHarness.Core.Models.Configuration;
using TinyHarness.Core.Models.Persistence;
using TinyHarness.Core.Services.Persistence;
using TinyHarness.Core.Services.Persistence.ContentStore;
using TinyHarness.Tests.SessionStorage.R2C;
using static TinyHarness.Tests.SessionStorage.R5.MarkerTests;

using static TinyHarness.Tests.SessionStorage.R5.MigrationImportTests;

namespace TinyHarness.Tests.SessionStorage.R5;

public class LegacyConversionTests
{
    private const string ModelId = "r1c-22kinds-model";
    private const string Endpoint = "https://example.invalid/v1";
    private const string SystemPrompt = "You are the R1-C 22-kind compatibility test harness.";

    private static readonly SessionModelIdentity ModelIdentity =
        new(ModelId, Endpoint, ChatApiKind.Responses);

    private static ContextOptions DefaultContextOptions() => new()
    {
        ContextWindowTokens  = 100_000,
        ReservedOutputTokens = 1_000
    };

    [Test]
    public async Task RealLegacyWriterWithLateHistory()
    {
        using var dir = new TestTempDir();
        using var ws  = new TestTempDir();
        var sessionId = Guid.NewGuid().ToString("N");
        var projectId = new string('a', 32);
        var now       = new DateTimeOffset(2026, 12, 23, 12, 0, 0, TimeSpan.Zero);

        var session = new ChatSession(sessionId, ws.Root, ModelIdentity, now, projectId,
                                      SessionProjectAssignmentState.Project);
        var context = new ConversationContext(DefaultContextOptions());
        context.Append(ChatMessage.System(SystemPrompt));

        var modelSel1 = new SessionModelSelection
        {
            Revision                   = 1,
            PreviousRevision           = 0,
            Model                      = ModelIdentity,
            ContinuationEpoch          = 0,
            MessageBoundary            = 0,
            ReasoningStartMessageIndex = 0,
            ReasoningMappingVersion    = ReasoningEffortMappings.CurrentVersion,
            ProjectionVersion          = SessionModelSelection.CurrentProjectionVersion,
            Context                    = DefaultContextOptions(),
            SelectedUtc                = now.AddSeconds(5)
        };
        session.RecordModelSelection(modelSel1);

        var turn1 = new SessionTurn(Guid.NewGuid().ToString("N"), "Turn 1 user prompt", now.AddSeconds(1));
        var run1  = new SessionRun(Guid.NewGuid().ToString("N"), sessionId, turn1.Id, now.AddSeconds(2), modelSel1);
        session.AddTurn(turn1);
        turn1.AddRun(run1);

        const string ruleBody = "Rule: keep tests deterministic.";
        var ruleBytes = Encoding.UTF8.GetBytes(ruleBody);
        var ruleDoc = new ProjectInstructionDocument
        {
            SourcePath     = "AGENTS.md",
            ScopeDirectory = ".",
            Content        = ruleBody,
            ContentHash    = Convert.ToHexString(SHA256.HashData(ruleBytes)),
            ByteCount      = ruleBytes.Length,
            HasUtf8Bom     = false,
            LoadedUtc      = now
        };
        var ruleSnapshot1 = ProjectInstructionRenderer.Create([ruleDoc], ["."]);
        var ruleSnapshot2 = ProjectInstructionRenderer.Create([ruleDoc], [".", "src"]);

        context.StageProjectInstructions(ruleSnapshot1, "initial-load", turn1.Id, run1.Id);
        context.ConfirmProjectInstructions();

        context.Append(ChatMessage.User(turn1.UserInput));
        context.Append(ChatMessage.Assistant("Calling read_file.",
                                             [new ChatToolCall("c1", "read_file", """{"path":"a.cs"}""")],
                                             [new ReasoningContent("thinking", "opaque-r1c-1", "rs_r1c_1")]) with
        {
            TextItems = [new AssistantTextItem("Calling read_file.", "msg_1", "commentary")]
        });
        context.Append(ChatMessage.Tool("read_file", "c1", "file body\r\nline2"));
        var toolEvidenceIndex = context.Messages.Count - 1;
        context.Append(ChatMessage.Assistant("Turn 1 complete.") with
        {
            TextItems = [new AssistantTextItem("Turn 1 complete.", "msg_2", "final_answer")]
        });

        var readCall = new ToolCallRecord
        {
            CallId       = "c1",
            InvocationId = "call-00000001",
            ToolName     = "read_file",
            Capability   = "filesystem.read",
            SideEffects  = false,
            Summary      = "read a.cs",
            State        = ToolCallExecutionState.ConfirmedResult
        };
        run1.Finish(new AgentResult
        {
            Status         = AgentStatus.Completed,
            FinalMessage   = "Turn 1 complete.",
            Steps          = 2,
            ToolExecutions = 1,
            ToolCalls      = [readCall]
        }, now.AddSeconds(10));

        var permV1 = new LegacyPermissionSelection { Revision = 1, Mode = "ReadOnly" };
        var permV2 = new SessionPermissionSelectionV2 { Revision = 2, ApprovalMode = SessionApprovalMode.HumanApproval };
        var permMig = new PermissionMigrationRecord
        {
            Revision     = 2,
            CompletedUtc = now.AddSeconds(3),
            PreviousMode = "ReadOnly",
            ApprovalMode = SessionApprovalMode.HumanApproval
        };
        var grantEvent = new PermissionGrantEventRecord
        {
            Schema                 = PermissionGrantEventRecord.CurrentSchema,
            GrantId                = "grant-1",
            Event                  = "granted",
            Scope                  = "single-operation",
            Capability             = "filesystem.read",
            Targets                = ["a.cs"],
            PolicyIdentityRevision = "policy-v1",
            Reason                 = "test grant",
            Utc                    = now.AddSeconds(4)
        };
        var title = new SessionTitle { Name = SessionTitle.Normalize("R1-C 22-Kind Session"), Pending = false };
        session.Title = title;
        session.PermissionSelection = permV1;
        session.PermissionSelectionV2 = permV2;
        session.PermissionMigration = permMig;

        var amendId = Guid.NewGuid().ToString("N");
        var amendAccepted = new RunAmendment
        {
            Id          = amendId,
            TurnId      = turn1.Id,
            RunId       = run1.Id,
            Text        = "Follow-up amendment text",
            DisplayText = "Follow-up amendment text",
            CreatedUtc  = now.AddSeconds(6)
        };
        var workItemId = Guid.NewGuid().ToString("N");
        var workItem = new SessionWorkItem
        {
            Id                     = workItemId,
            SourceTurnId           = turn1.Id,
            UpdatedRunId           = run1.Id,
            Title                  = "Verify 22 kinds",
            DisplayTitle           = "Verify 22 kinds",
            Status                 = "completed",
            Revision               = 1,
            EvidenceMessageIndexes = [toolEvidenceIndex],
            UpdatedUtc             = now.AddSeconds(7)
        };

        using (var writer = new LegacyJsonlFixture(dir.Root, sessionId))
        {
            await writer.CommitAsync(session, context, CancellationToken.None);
            await writer.CommitControlAsync(session, context, [
                new SessionLogRecord(string.Empty, "permission-selection",
                                     JsonSerializer.SerializeToElement(permV1, PermissionPersistenceJsonContext.Default.LegacyPermissionSelection)),
                new SessionLogRecord(string.Empty, "permission-selection",
                                     JsonSerializer.SerializeToElement(permV2, PermissionPersistenceJsonContext.Default.SessionPermissionSelectionV2)),
                new SessionLogRecord(string.Empty, "permission-migration",
                                     JsonSerializer.SerializeToElement(permMig, PermissionPersistenceJsonContext.Default.PermissionMigrationRecord)),
                new SessionLogRecord(string.Empty, "permission-grant-event",
                                     JsonSerializer.SerializeToElement(grantEvent, PermissionPersistenceJsonContext.Default.PermissionGrantEventRecord)),
                new SessionLogRecord(string.Empty, "session-title",
                                     JsonSerializer.SerializeToElement(title, SessionLogJsonContext.Default.SessionTitle)),
                new SessionLogRecord(string.Empty, "work-item",
                                     JsonSerializer.SerializeToElement(workItem, SessionLogJsonContext.Default.SessionWorkItem)),
                new SessionLogRecord(string.Empty, "run-amendment",
                                     JsonSerializer.SerializeToElement(amendAccepted, SessionLogJsonContext.Default.RunAmendment))
            ], CancellationToken.None);

            var amendMsgIndex = context.Messages.Count;
            context.Append(ChatMessage.User(amendAccepted.Text));
            var amendApplied = amendAccepted with { CanonicalMessageIndex = amendMsgIndex };
            session.RecordAmendment(amendApplied);
            await writer.CommitControlAsync(session, context, [
                new SessionLogRecord(string.Empty, "run-amendment",
                                     JsonSerializer.SerializeToElement(amendApplied, SessionLogJsonContext.Default.RunAmendment))
            ], CancellationToken.None);

            context.StageProjectInstructions(ruleSnapshot2, "scope-expanded", turn1.Id, run1.Id);
            context.ConfirmProjectInstructions();
            var compState = new CompactionState
            {
                Summary              = "Compacted Turn 1 summary.",
                RetainedUserMessages = [new RetainedUserMessage(2, turn1.UserInput)]
            };
            var allMsgs = context.Messages.ToArray();
            var instrRecs = context.ProjectInstructionRecords.ToArray();
            context.Restore(allMsgs, compState, true, 1, 6, modelSel1.Revision);
            context.RestoreProjectInstructions(instrRecs);
            session.InspectionAcknowledgedUtc = now.AddSeconds(12);
            await writer.CommitAsync(session, context, CancellationToken.None);
        }
        using (var reopened = await LegacyJsonlFixture.OpenExistingAsync(dir.Root, sessionId, CancellationToken.None))
        {
            await reopened.AppendRecordsAsync([
                new SessionLogRecord(string.Empty, "project-unassignment",
                                     JsonSerializer.SerializeToElement(
                                         new SessionLogProjectUnassignment(SessionLogProjectUnassignment.SchemaName, projectId),
                                         SessionLogJsonContext.Default.SessionLogProjectUnassignment))
            ], CancellationToken.None);

            var auditRec = new AuditRecord
            {
                RunId        = run1.Id,
                TimestampUtc = now.AddSeconds(13),
                Kind         = "run.started",
                UserInput    = "[REDACTED-AUDIT-ONLY]"
            };
            var historyTool = new SessionHistoryItem
            {
                Id           = string.Empty,
                SessionId    = sessionId,
                TurnId       = turn1.Id,
                RunId        = run1.Id,
                Kind         = SessionHistoryKind.Tool,
                CallId       = "c1",
                InvocationId = "call-00000001",
                ToolName     = "read_file",
                Capability   = "filesystem.read",
                Summary      = "read a.cs",
                State        = nameof(ToolCallExecutionState.ConfirmedResult),
                Succeeded    = true,
                Text         = "file body\r\nline2"
            };
            await reopened.AppendRecordsAsync([
                new SessionLogRecord(string.Empty, "audit",
                                     JsonSerializer.SerializeToElement(auditRec, PersistenceJsonContext.Default.AuditRecord)),
                new SessionLogRecord(string.Empty, "history",
                                     JsonSerializer.SerializeToElement(historyTool, SessionHistoryJsonContext.Default.SessionHistoryItem))
            ], CancellationToken.None);
        }
        PreflightTests.CreateDatabase(dir.Root, false, "");
        var lines = await SessionLegacyBatchConverter.ScanAsync(dir.Root, sessionId, default);
        Assert.That(lines.SelectMany(l => l.Batch.Records).Select(r => r.Kind).Distinct().Count(), Is.EqualTo(18));
        await SessionContentMigrationImporter.ImportAsync(dir.Root, default);
        Assert.That(Sql(dir.Root, "SELECT business_succeeded FROM tool_call"), Is.EqualTo(1));
    }

    internal static PersistedToolCallRecord Read(string? id = "a") => new()
    {
        CallId = "call", InvocationId = id, ToolName = "read_file", Capability = "filesystem.read",
        State = "ConfirmedResult", Summary = "read"
    };

    internal static (string, JsonElement) Run(params PersistedToolCallRecord[] calls) =>
        ("run", JsonSerializer.SerializeToElement(new SessionLogRun("turn",
            new() { Id = "run", StartedUtc = Now, ToolCalls = calls }), Json.SessionLogRun));

    private static (string, JsonElement) History(string? id, string capability = "filesystem.read") =>
        ("history", JsonSerializer.SerializeToElement(new SessionHistoryItem
        {
            SessionId = Store, Id = "h", TurnId = "turn", RunId = "run", Kind = "tool",
            CallId = "call", ToolName = "read_file", InvocationId = id, Capability = capability,
            State = "ConfirmedResult", Succeeded = true
        }, SessionHistoryJsonContext.Default.SessionHistoryItem));

    [TestCase(null, null)]
    [TestCase(null, "a")]
    [TestCase("a", null)]
    [TestCase("a", "a")]
    public void ReadOnlyCorrelation(string? run, string? history)
    {
        var result = new SessionLegacyRunReducer().Stage(Batch(1, Run(Read(run)), History(history)));
        var call = result.Runs["run"].Single();
        Assert.That(call.ResolvedInvocationId, Is.EqualTo(run ?? history));
        Assert.That(call.Key, Is.EqualTo(run ?? history ?? "legacy-call:call"));
        Assert.That(call.IsSynthetic, Is.EqualTo(run == null && history == null));
        Assert.That(result.Warnings.Count, Is.EqualTo(run == history ? 0 : 1));
    }

    [Test]
    public void SeparateRunsCanReuseCallIdWithoutCrossRunCorrelation()
    {
        var reducer = new SessionLegacyRunReducer();
        var run1 = ("run", JsonSerializer.SerializeToElement(
            new SessionLogRun("turn1", new() { Id = "run1", StartedUtc = Now, ToolCalls = [Read(null)] }),
            Json.SessionLogRun));
        var run2 = ("run", JsonSerializer.SerializeToElement(
            new SessionLogRun("turn2", new() { Id = "run2", StartedUtc = Now, ToolCalls = [Read(null)] }),
            Json.SessionLogRun));
        var hist1 = ("history", JsonSerializer.SerializeToElement(new SessionHistoryItem
        {
            SessionId = Store, Id = "h1", TurnId = "turn1", RunId = "run1", Kind = "tool",
            CallId = "call", ToolName = "read_file", InvocationId = null, Capability = "filesystem.read",
            State = "ConfirmedResult", Succeeded = true
        }, SessionHistoryJsonContext.Default.SessionHistoryItem));
        var hist2 = ("history", JsonSerializer.SerializeToElement(new SessionHistoryItem
        {
            SessionId = Store, Id = "h2", TurnId = "turn2", RunId = "run2", Kind = "tool",
            CallId = "call", ToolName = "read_file", InvocationId = null, Capability = "filesystem.read",
            State = "ConfirmedResult", Succeeded = true
        }, SessionHistoryJsonContext.Default.SessionHistoryItem));

        var first = reducer.Stage(Batch(1, run1, hist1));
        reducer.Accept(first);
        var second = reducer.Stage(Batch(2, run2, hist2));

        Assert.That(first.Runs["run1"].Single().History?.Id, Is.EqualTo("h1"));
        Assert.That(second.Runs["run2"].Single().History?.Id, Is.EqualTo("h2"));
        Assert.That(second.Warnings, Is.Empty);
    }

    [Test]
    public void RejectAmbiguityConflictsAndMissingIntent()
    {
        var reducer = new SessionLegacyRunReducer();
        foreach (var id in new[] { "call", "[REDACTED]" })
        {
            var call = Read(null) with { CallId = id };
            Assert.Throws<InvalidDataException>(() => reducer.Stage(Batch(1, Run(call, call))));
        }
        Assert.Throws<InvalidDataException>(() => reducer.Stage(Batch(1, Run(Read()), History("b"))));
        Assert.Throws<InvalidDataException>(() => reducer.Stage(Batch(1, Run(Read()), History(null, "filesystem.write"))));
        var side = Read() with { SideEffects = true, Capability = "filesystem.write", State = "UnknownResult" };
        Assert.Throws<InvalidDataException>(() => reducer.Stage(Batch(1, Run(side))));
        var intent = ("session-state", JsonSerializer.SerializeToElement(new SessionLogSessionState(null, "risk", true),
                                                                        Json.SessionLogSessionState));
        Assert.Throws<InvalidDataException>(() =>
            reducer.Stage(Batch(1, Run(side), intent, History(null, "filesystem.write"))));
        var first = reducer.Stage(Batch(1, Run(side), intent));
        Assert.That(first.Changes.Single().Intent, Is.EqualTo(LegacyIntent.Explicit));
        reducer.Accept(first);
        var second = reducer.Stage(Batch(2, Run(side, side with { InvocationId = "b", CallId = "2" })));
        Assert.That(second.Changes.Single().Intent, Is.EqualTo(LegacyIntent.Deduplicated));
    }

    private static (string, JsonElement) Intent() =>
        ("session-state", JsonSerializer.SerializeToElement(new SessionLogSessionState(null, "risk", true),
                                                           Json.SessionLogSessionState));

    [TestCase(SessionHistoryKind.Process)]
    [TestCase(SessionHistoryKind.Final)]
    public void RejectAssistantImageBeforeMatchingTextOnlyHistory(string kind)
    {
        var turn = new SessionLogTurn("turn", "input", Now);
        var start = Batch(1, ("turn", JsonSerializer.SerializeToElement(turn, Json.SessionLogTurn)),
                          Run(), Message("User", "input"));
        var history = new SessionHistoryItem
        {
            Id = SessionLogFormat.RecordId(Store, 2, 0), Sequence = 2, SessionId = Store,
            TurnId = "turn", RunId = "run", Kind = kind, Text = "same"
        };
        var assistant = new SessionLogMessage(new PersistedMessage
        {
            Role = "Assistant", Content = "same", ImageInputId = Guid.NewGuid()
        });
        var output = Batch(2,
            ("history", JsonSerializer.SerializeToElement(history, SessionHistoryJsonContext.Default.SessionHistoryItem)),
            ("message", JsonSerializer.SerializeToElement(assistant, Json.SessionLogMessage)));
        var finish = Batch(3, ("run", JsonSerializer.SerializeToElement(new SessionLogRun("turn", new()
        {
            Id = "run", StartedUtc = Now, FinishedUtc = Now.AddSeconds(1), Status = "Completed",
            FinalMessage = kind == SessionHistoryKind.Final ? "same" : "other"
        }), Json.SessionLogRun)));

        var error = Assert.Throws<InvalidDataException>(() => ValidateSource(start, output, finish));
        Assert.That(error!.Message, Does.Contain("Only User messages").And.Contain(output.Records[1].Id));
    }

    [Test]
    public void CoverageCannotCrossRunsOrReverseHistoryOrder()
    {
        var turn = new SessionLogTurn("turn", "input", Now);
        var start = Batch(1, ("turn", JsonSerializer.SerializeToElement(turn, Json.SessionLogTurn)),
                          Run(), Message("User", "input"));
        var rows = Batch(2, Process(0, "first"), Process(1, "second"), Process(2, "again"));
        var messages = Batch(3, Message("Assistant", "second"), Message("Assistant", "first"),
                             Message("Assistant", "second"));
        var other = Batch(4, ("run", JsonSerializer.SerializeToElement(new SessionLogRun("turn",
            new() { Id = "other", StartedUtc = Now }), Json.SessionLogRun)), Message("Assistant", "again"));
        var correlation = new SessionLegacyCorrelation([(start, ""), (rows, ""), (messages, ""), (other, "")]);

        Assert.That(correlation.IsCovered(messages.Records[0].Id), Is.True);
        Assert.That(correlation.IsCovered(messages.Records[1].Id), Is.False);
        Assert.That(correlation.IsCovered(messages.Records[2].Id), Is.False);
        Assert.That(correlation.IsCovered(other.Records[1].Id), Is.False);

        static (string, JsonElement) Process(int index, string text) =>
            ("history", JsonSerializer.SerializeToElement(new SessionHistoryItem
            {
                Id = SessionLogFormat.RecordId(Store, 2, index), Sequence = 2, SessionId = Store,
                TurnId = "turn", RunId = "run", Kind = SessionHistoryKind.Process, Text = text
            }, SessionHistoryJsonContext.Default.SessionHistoryItem));
    }

    private static SessionLegacyBatchConverter ValidateSource(params SessionLogBatch[] batches) =>
        new(batches.Select(b => (b, "digest")));

    private static SessionLogBatch SideHistory(long sequence, string state)
    {
        var json = SessionHistoryJsonContext.Default.SessionHistoryItem;
        var item = History("a", "filesystem.write").Item2.Deserialize(json)! with
        {
            State = state, Succeeded = state == "ConfirmedResult" ? true : null
        };
        return Batch(sequence, ("history", JsonSerializer.SerializeToElement(item, json)));
    }

    [TestCase(false)]
    [TestCase(true)]
    public void DelayedNeverStartedCallDoesNotAcquireFutureIntent(bool futureIntent)
    {
        var identity = new SessionLogIdentity(Store, "root", ModelIdentity, Now);
        var turn = new SessionLogTurn("turn", "input", Now);
        var call = Read() with { SideEffects = true, Capability = "filesystem.write", State = "KnownNotStarted" };
        SessionLogBatch[] batches =
        [
            Batch(1, ("identity", JsonSerializer.SerializeToElement(identity, Json.SessionLogIdentity))),
            Batch(2, ("turn", JsonSerializer.SerializeToElement(turn, Json.SessionLogTurn)), Run(), Message("User", "input")),
            SideHistory(3, call.State),
            futureIntent ? Batch(4, Run(call), Intent()) : Batch(4, Run(call)),
            Batch(5, Run(call))
        ];
        var converter = ValidateSource(batches);
        var facts = new List<SessionContentFact>();
        foreach (var batch in batches)
        {
            var plan = converter.ConvertBatch(batch, "digest");
            facts.AddRange(plan.Requests.SelectMany(r => r.Facts));
            converter.Accept(plan);
        }
        Assert.That(facts.OfType<CommitExecutionIntentFact>(), Is.Empty);
        Assert.That(facts.OfType<SettleToolKnownNotStartedFact>().Count(), Is.EqualTo(1));
    }

    [TestCase("UnknownResult")]
    [TestCase("ConfirmedResult")]
    public void DelayedNeverStartedHistoryRejectsConflictingSnapshots(string state)
    {
        var call = Read() with { SideEffects = true, Capability = "filesystem.write", State = "KnownNotStarted" };
        var first = Batch(1, Run(), Intent());
        var history = SideHistory(2, call.State);
        var conflict = Batch(3, Run(call with { State = state }));
        Assert.Throws<InvalidDataException>(() => ValidateSource(first, history, conflict));
        Assert.Throws<InvalidDataException>(() => ValidateSource(first, history, conflict, Batch(4, Run(call))));
        Assert.Throws<InvalidDataException>(() => ValidateSource(first, history, Batch(3, Run(call)),
            Batch(4, Run(call with { State = state })), Batch(5, Run(call))));
    }

    [TestCase("UnknownResult")]
    [TestCase("ConfirmedResult")]
    public void DelayedExecutionCannotBorrowIntentFromFirstSnapshot(string state)
    {
        var call = Read() with { SideEffects = true, Capability = "filesystem.write", State = state };
        var error = Assert.Throws<InvalidDataException>(() =>
            ValidateSource(Batch(1, Run()), SideHistory(2, state), Batch(3, Run(call), Intent())));
        Assert.That(error!.Message, Does.Contain("original history batch 2"));
    }

    [Test]
    public void DelayedSideEffectRequiresIntentAtOriginalHistory()
    {
        var call = Read() with { SideEffects = true, Capability = "filesystem.write", State = "UnknownResult" };
        var json = SessionHistoryJsonContext.Default.SessionHistoryItem;
        var item = History("a", call.Capability).Item2.Deserialize(json)! with { State = call.State, Succeeded = null };
        var history = Batch(2, ("history", JsonSerializer.SerializeToElement(item, json)));
        var future = Batch(3, Run(call), Intent());
        Assert.Throws<InvalidDataException>(() => ValidateSource(Batch(1, Run()), history, future));
        Assert.DoesNotThrow(() => ValidateSource(Batch(1, Run(), Intent()), history, Batch(3, Run(call))));
        var reset = ("session-state", JsonSerializer.SerializeToElement(new SessionLogSessionState(null, null),
                                                                       Json.SessionLogSessionState));
        Assert.Throws<InvalidDataException>(() => ValidateSource(Batch(1, Run(), Intent()), Batch(2, reset),
            history with { Sequence = 3 }, Batch(4, Run(call), Intent())));
    }

    [TestCase(false)]
    [TestCase(true)]
    public void SameTextAmendmentAfterPairedTurnIsNotAnotherCandidate(bool split)
    {
        var identity = new SessionLogIdentity(Store, "root", ModelIdentity, Now);
        var first = Batch(1, ("identity", JsonSerializer.SerializeToElement(identity, Json.SessionLogIdentity)));
        var turn = ("turn", JsonSerializer.SerializeToElement(new SessionLogTurn("turn", "继续", Now), Json.SessionLogTurn));
        var user = Message("User", "继续");
        var amendment = new RunAmendment
        {
            Id = Guid.NewGuid().ToString("N"), TurnId = "turn", RunId = "run",
            Text = "继续", DisplayText = "继续", CreatedUtc = Now
        };
        var batches = new List<SessionLogBatch> { first, split ? Batch(2, turn, Run()) : Batch(2, turn, Run(), user) };
        if (split) batches.Add(Batch(3, user));
        batches.Add(Batch(batches.Count + 1, ("run-amendment", JsonSerializer.SerializeToElement(amendment, Json.RunAmendment)), user));
        var converter = ValidateSource(batches.ToArray());
        var facts = new List<SessionContentFact>();
        foreach (var batch in batches)
        {
            var plan = converter.ConvertBatch(batch, "digest");
            facts.AddRange(plan.Requests.SelectMany(r => r.Facts));
            converter.Accept(plan);
        }
        Assert.That(facts.OfType<StartTurnWithUserMessageFact>().Count(), Is.EqualTo(1));
        Assert.That(facts.OfType<RecordAmendmentTimelineEntryFact>().Count(), Is.EqualTo(1));
    }

    [Test]
    public void RejectMismatchedTurnImageIdentity()
    {
        var turn = new SessionLogTurn("turn", "input", Now) { ImageInputId = Guid.NewGuid() };
        var start = Batch(1, ("turn", JsonSerializer.SerializeToElement(turn, Json.SessionLogTurn)), Run());
        Assert.Throws<InvalidDataException>(() => ValidateSource(start, Batch(2, Message("User", "input"))));
    }

    [TestCase("turn", "null")]
    [TestCase("history", "null")]
    [TestCase("project-instructions", "null")]
    [TestCase("message", "{\"message\":null}")]
    [TestCase("run", "{\"run\":null}")]
    [TestCase("run", "{\"run\":false}")]
    public void MalformedSourcePayloadHasCorruptionCategory(string kind, string payload)
    {
        using var document = JsonDocument.Parse(payload);
        var batch = Batch(7, (kind, document.RootElement));
        var error = Assert.Throws<InvalidDataException>(() => ValidateSource(batch))!;
        Assert.That(error.InnerException, Is.InstanceOf<JsonException>());
        Assert.That(error.Message, Does.Contain("batch 7").And.Contain(batch.Records[0].Id));
        Assert.That(SessionContentErrorClassifier.ClassifyException(error), Is.EqualTo(SessionContentErrorCategory.DataCorruption));
    }

    [Test]
    public async Task ResumeEmptyV1MappingTwicePreservesImportedBatches()
    {
        using var dir = new TestTempDir();
        var path = Seed(dir.Root);
        var first = (await File.ReadAllLinesAsync(path))[0];
        var turn = ("turn", JsonSerializer.SerializeToElement(new SessionLogTurn("turn", "hello", Now), Json.SessionLogTurn));
        await File.WriteAllTextAsync(path, first + "\n" + Line(Batch(2, turn, Run())) +
            Line(Batch(3, Message("System", "system"), Message("User", "hello"))));

        // 复现旧导入器初始化已经提交、首批尚未提交的 S3 持久化边界。
        await Assert.ThrowsAsync<IOException>(() => SessionContentMigrationImporter.ImportAsync(dir.Root, default, cut: point =>
        {
            if (point == "before") throw new IOException("interrupted");
        }));
        const string mapping = "SELECT value FROM store_meta WHERE key='content_migration_v1.mapping." + Store + "'";
        Assert.That((await SessionContentMigrationProbe.InspectAsync(dir.Root, 0, default)).Authority.State,
                    Is.EqualTo(MigrationState.S3));
        Assert.That(Sql(dir.Root, mapping), Is.EqualTo("[]"));
        Assert.That(Sql(dir.Root, "SELECT COUNT(*) FROM commit_batch"), Is.EqualTo(0));
        await SessionContentMigrationImporter.ImportAsync(dir.Root, default);
        var saved = Sql(dir.Root, mapping);
        var count = Sql(dir.Root, "SELECT COUNT(*) FROM commit_batch");
        Assert.That(saved, Is.Not.EqualTo("[]"));
        Assert.That(count, Is.GreaterThan(0));
        await SessionContentMigrationImporter.ImportAsync(dir.Root, default);
        Assert.That(Sql(dir.Root, mapping), Is.EqualTo(saved));
        Assert.That(Sql(dir.Root, "SELECT COUNT(*) FROM commit_batch"), Is.EqualTo(count));
        Assert.That(Sql(dir.Root, "SELECT COUNT(DISTINCT legacy_batch_id) FROM commit_batch"), Is.EqualTo(count));
        Assert.That(Sql(dir.Root, "SELECT COUNT(*) FROM session"), Is.EqualTo(1));
        Assert.That(Sql(dir.Root, "PRAGMA integrity_check"), Is.EqualTo("ok"));
    }

    [Test]
    public void DelayedSnapshotRequiresExactIdentityAndFinalState()
    {
        var history = Batch(2, History("a"));
        var first = Batch(1, Run());
        Assert.DoesNotThrow(() => ValidateSource(first, history, Batch(3, Run(Read()))));
        Assert.Throws<InvalidDataException>(() => ValidateSource(first, history));
        Assert.Throws<InvalidDataException>(() => ValidateSource(first, history, Batch(3, Run(Read("b")))));
        Assert.Throws<InvalidDataException>(() => ValidateSource(first, history, Batch(3, Run(Read(), Read()))));
        var other = new SessionLogRun("turn", new() { Id = "other", StartedUtc = Now, ToolCalls = [Read()] });
        Assert.Throws<InvalidDataException>(() => ValidateSource(first, history,
            Batch(3, ("run", JsonSerializer.SerializeToElement(other, Json.SessionLogRun)))));
        var pending = Read() with { State = "KnownNotStarted" };
        Assert.Throws<InvalidDataException>(() => ValidateSource(first, history, Batch(3, Run(pending))));
        Assert.Throws<InvalidDataException>(() => ValidateSource(Batch(1, Run(pending)), history, Batch(3, Run(Read()))));
        Assert.DoesNotThrow(() => ValidateSource(Batch(1, Run(pending), Intent()), history, Batch(3, Run(Read()))));
        Assert.Throws<InvalidDataException>(() => ValidateSource(Batch(1, Run(pending), Intent()), history,
            Batch(3, Run(Read())), Batch(4, Run(pending))));
        Assert.That(SessionContentErrorClassifier.ClassifyException(new InvalidDataException()),
                    Is.EqualTo(SessionContentErrorCategory.DataCorruption));
    }

    [Test]
    public void RetainOnlyExistingIntentAcrossPassiveRecords()
    {
        var side = Read() with { SideEffects = true, Capability = "filesystem.write", State = "UnknownResult" };
        var audit = ("audit", JsonSerializer.SerializeToElement(new AuditRecord
        {
            Kind = "run.started", RunId = "run", TimestampUtc = Now
        }, PersistenceJsonContext.Default.AuditRecord));
        var placeholder = side with { State = "KnownNotStarted" };
        Assert.DoesNotThrow(() => ValidateSource(Batch(1, Run(placeholder), Intent()), Batch(2, audit), Batch(3, Run(side))));
        Assert.Throws<InvalidDataException>(() => ValidateSource(Batch(1, Run(placeholder)), Batch(2, Run(side))));
        var gap = Batch(2, audit, History("a"));
        var next = Batch(3, Run(Read(), side with { InvocationId = "b", CallId = "other" }));
        Assert.DoesNotThrow(() => ValidateSource(Batch(1, Run(Read()), Intent()), gap, next));
        Assert.Throws<InvalidDataException>(() => ValidateSource(Batch(1, Run(Read())), gap, next));
    }

    [Test]
    public void SplitTurnConsumesOnlyTheUniqueNonInstructionUser()
    {
        var turn = ("turn", JsonSerializer.SerializeToElement(new SessionLogTurn("turn", "input", Now), Json.SessionLogTurn));
        var start = Batch(2, turn, Run());
        var snapshot = ProjectInstructionRenderer.Create([], ["."]);
        var instruction = ("project-instructions", JsonSerializer.SerializeToElement(new ProjectInstructionRecord
        {
            Action = "applied", TurnId = "turn", RunId = "run", Reason = "test", Revision = snapshot.Revision,
            Snapshot = snapshot, CanonicalMessageIndex = 0
        }, Json.ProjectInstructionRecord));
        var user = Message("User", "input");
        var identity = new SessionLogIdentity(Store, "root", ModelIdentity, Now);
        var first = Batch(1, ("identity", JsonSerializer.SerializeToElement(identity, Json.SessionLogIdentity)));
        var end = Batch(3, Message("User", "instructions"), user, instruction);
        var converter = ValidateSource(first, start, end);
        var facts = new List<SessionContentFact>();
        foreach (var batch in new[] { first, start, end })
        {
            var plan = converter.ConvertBatch(batch, "digest");
            facts.AddRange(plan.Requests.SelectMany(r => r.Facts));
            converter.Accept(plan);
        }
        Assert.That(facts.OfType<StartTurnWithUserMessageFact>().Count(), Is.EqualTo(1));
        Assert.That(facts.OfType<RecordAmendmentTimelineEntryFact>(), Is.Empty);
        Assert.Throws<InvalidDataException>(() => ValidateSource(start, Batch(3, Message("User", "other"))));
        Assert.Throws<InvalidDataException>(() => ValidateSource(start, Batch(3, user, user)));
        Assert.Throws<InvalidDataException>(() => ValidateSource(start, Batch(3, turn, user)));
    }

    [Test]
    public async Task EarlyProtocolAndHistoryWaitForMatchingSnapshot()
    {
        using var dir = new TestTempDir();
        var path = Seed(dir.Root);
        var declaration = new SessionLogMessage(new()
        {
            Role = "Assistant", Content = "", ToolCalls = [new("call", "read_file", "{}")]
        });
        var result = new SessionLogMessage(new() { Role = "Tool", ToolCallId = "call", Content = "ok" });
        var history = History("a").Item2.Deserialize(SessionHistoryJsonContext.Default.SessionHistoryItem)! with
        {
            Id = SessionLogFormat.RecordId(Store, 3, 0), Sequence = 3
        };
        var entry = JsonSerializer.SerializeToElement(history, SessionHistoryJsonContext.Default.SessionHistoryItem);
        await File.AppendAllTextAsync(path, Line(Batch(3, ("history", entry))) +
            Line(Batch(4, ("message", JsonSerializer.SerializeToElement(declaration, Json.SessionLogMessage)),
                          ("message", JsonSerializer.SerializeToElement(result, Json.SessionLogMessage)))) +
            Line(Batch(5, Run(Read()))));
        var count = 0;
        await Assert.ThrowsAsync<IOException>(() => SessionContentMigrationImporter.ImportAsync(dir.Root, default, cut: point =>
        {
            if (point == "after" && ++count == 4) throw new IOException("interrupted");
        }));
        Assert.That(Sql(dir.Root, "SELECT lifecycle FROM tool_call"), Is.EqualTo("Declared"));
        await SessionContentMigrationImporter.ImportAsync(dir.Root, default);
        Assert.That(Sql(dir.Root, "SELECT outcome FROM tool_call"), Is.EqualTo("ConfirmedResult"));
    }

    [Test]
    public async Task ProtocolArgumentsBindOnlyWhenTheMessageArrivesAndSurviveResume()
    {
        using var dir = new TestTempDir();
        var path = Seed(dir.Root);
        var declaration = new SessionLogMessage(new()
        {
            Role = "Assistant", Content = "", ToolCalls = [new("call", "read_file", "{}")]
        });
        var result = new SessionLogMessage(new() { Role = "Tool", ToolCallId = "call", Content = "ok" });
        var history = History("a").Item2.Deserialize(SessionHistoryJsonContext.Default.SessionHistoryItem)! with
        {
            Id = SessionLogFormat.RecordId(Store, 5, 0), Sequence = 5
        };
        await File.AppendAllTextAsync(path, Line(Batch(3, Run(Read()))) +
            Line(Batch(4, ("message", JsonSerializer.SerializeToElement(declaration, Json.SessionLogMessage)),
                          ("message", JsonSerializer.SerializeToElement(result, Json.SessionLogMessage)))) +
            Line(Batch(5, ("history", JsonSerializer.SerializeToElement(history, SessionHistoryJsonContext.Default.SessionHistoryItem)))));
        var count = 0;
        await Assert.ThrowsAsync<IOException>(() => SessionContentMigrationImporter.ImportAsync(dir.Root, default, cut: point =>
        {
            if (point == "after" && ++count == 3) throw new IOException("interrupted");
        }));
        Assert.That(Sql(dir.Root, "SELECT arguments_content_id IS NULL FROM tool_call"), Is.EqualTo(1));
        await SessionContentMigrationImporter.ImportAsync(dir.Root, default);
        await SessionContentMigrationImporter.ImportAsync(dir.Root, default);
        Assert.That(Sql(dir.Root, "SELECT count(*) FROM tool_call WHERE arguments_content_id IS NOT NULL"), Is.EqualTo(1));
    }

    [Test]
    public void PrefixIsOrderedAndOnlyUnknownCanChange()
    {
        var reducer = new SessionLegacyRunReducer();
        var a = Read();
        var b = Read("b") with { CallId = "second", State = "UnknownResult" };
        reducer.Accept(reducer.Stage(Batch(1, Run(a, b))));
        Assert.That(reducer.Stage(Batch(2, Run(a, b))).Changes, Is.Empty);
        Assert.Throws<InvalidDataException>(() => reducer.Stage(Batch(2, Run(b, a))));
        Assert.Throws<InvalidDataException>(() => reducer.Stage(Batch(2, Run(a))));
        Assert.Throws<InvalidDataException>(() => reducer.Stage(Batch(2, Run(a with { State = "KnownNotStarted" }, b))));
        foreach (var state in new[] { "KnownNotStarted", "ConfirmedResult" })
            Assert.That(reducer.Stage(Batch(2, Run(a, b with { State = state }))).Changes.Count, Is.EqualTo(1));
    }

    [TestCase(true)]
    [TestCase(false)]
    public async Task BrokenPrefix(bool partial)
    {
        using var dir = new TestTempDir();
        var path = Seed(dir.Root);
        var text = File.ReadAllText(path);
        File.WriteAllText(path, partial ? text.TrimEnd() : text.Insert(text.IndexOf('\n') + 1, "{broken}\n"));
        await Assert.ThrowsAsync<InvalidDataException>(() => SessionLegacyBatchConverter.ScanAsync(dir.Root, Store, default));
    }

    [Test]
    public void AssignmentAndImageKinds()
    {
        var identity = new SessionLogIdentity(Store, @"C:\workspace", ModelIdentity, Now);
        var assignment = new SessionLogProjectAssignment(SessionLogProjectAssignment.SchemaName, "no-project");
        var sha = new string('b', 64);
        var image = new UserImageAttachment(Guid.NewGuid(), 1, "image/png", 32, sha, 1, 1);
        var input = new UserImageInput(Guid.NewGuid(), [UserInputPart.FromImage(image.Id)], [image]);
        var fact = new SessionImageInputFact(SessionImageInputFact.SchemaName, "turn", null, 0, input).ToRecord();
        var observation = new SessionImageObservation(SessionImageObservation.SchemaName, Guid.NewGuid(), "run", null,
            sha, "profile", "model", Endpoint, "responses", [new(input.Id, image.Id, 1, sha)], "", null, "",
            ImageObservationStatus.Unread, "unread").ToRecord();
        var turn = new SessionLogTurn("turn", input.ValidateAndGetText(), Now) { ImageInputId = input.Id };
        var user = new SessionLogMessage(new() { Role = "User", Content = turn.UserInput, ImageInputId = input.Id });
        var batch = Batch(1, ("identity", JsonSerializer.SerializeToElement(identity, Json.SessionLogIdentity)),
            ("project-assignment", JsonSerializer.SerializeToElement(assignment, Json.SessionLogProjectAssignment)),
            (fact.Kind, fact.Payload), ("turn", JsonSerializer.SerializeToElement(turn, Json.SessionLogTurn)), Run(),
            ("message", JsonSerializer.SerializeToElement(user, Json.SessionLogMessage)), (observation.Kind, observation.Payload));
        var plan = new SessionLegacyBatchConverter().ConvertBatch(batch, sha);
        var facts = plan.Requests.SelectMany(r => r.Facts).ToArray();
        Assert.That(facts.OfType<StartTurnWithUserMessageFact>().Single().ImageInput?.Attachments.Single().Sha256, Is.EqualTo(sha));
        Assert.That(facts.OfType<RecordHostMcpImageObservationFact>().Single().Observation.State, Is.EqualTo("Unread"));
    }

    [TestCase("checkpoint")]
    [TestCase("unsupported")]
    public void RejectUnknownOrObsolete(string kind) =>
        Assert.Throws<InvalidDataException>(() => new SessionLegacyBatchConverter().ConvertBatch(
            Batch(1, (kind, JsonDocument.Parse("{}").RootElement)), "hash"));

    [Test]
    public void ReducerResetsIntentAcrossPlainCommit_PreservesO24NullSnapshots_AndAvoidsLegacyPrefixCollision()
    {
        var reducer = new SessionLegacyRunReducer();
        var side = Read("s1") with { SideEffects = true, Capability = "filesystem.write", State = "UnknownResult" };
        var intent = ("session-state", JsonSerializer.SerializeToElement(
            new SessionLogSessionState(null, "risk", true), Json.SessionLogSessionState));
        reducer.Accept(reducer.Stage(Batch(1, Run(side), intent)));
        // 无状态且无 Run 的普通提交必须清零 _intentRun，后续副作用不能误用去重意图。
        var title = ("session-title", JsonSerializer.SerializeToElement(
            new SessionTitle { Name = "plain-commit", Pending = false }, Json.SessionTitle));
        reducer.Accept(reducer.Stage(Batch(2, title)));
        var side2 = side with { InvocationId = "s2", CallId = "call2" };
        Assert.Throws<InvalidDataException>(() => reducer.Stage(Batch(3, Run(side, side2))));

        // O2-4 之后连续到达原始 null 快照不得误判冲突。
        var o24 = new SessionLegacyRunReducer();
        var first = o24.Stage(Batch(1, Run(Read(null)), History("real-id")));
        Assert.That(first.Runs["run"].Single().ResolvedInvocationId, Is.EqualTo("real-id"));
        Assert.That(first.Warnings, Has.Count.EqualTo(1));
        o24.Accept(first);
        var repeatNull = o24.Stage(Batch(2, Run(Read(null))));
        Assert.That(repeatNull.Changes, Is.Empty);
        Assert.That(repeatNull.Runs["run"].Single().ResolvedInvocationId, Is.EqualTo("real-id"));

        // 真实 InvocationId 带 "legacy-call:" 前缀时与同 Run 缺失 InvocationId 调用不碰撞且区分 synthetic。
        var collide = new SessionLegacyRunReducer();
        var realPrefixed = Read("legacy-call:c2") with { CallId = "c1" };
        var missingId = Read(null) with { CallId = "c2" };
        var staged = collide.Stage(Batch(1, Run(realPrefixed, missingId)));
        var rows = staged.Runs["run"];
        Assert.That(rows[0].Key, Is.EqualTo("legacy-call:c2"));
        Assert.That(rows[0].IsSynthetic, Is.False);
        Assert.That(rows[1].Key, Is.Not.EqualTo(rows[0].Key));
        Assert.That(rows[1].IsSynthetic, Is.True);
    }

    [Test]
    public void RejectStatelessCheckpointAndSameBatchHostMcpAck()
    {
        var identity = new SessionLogIdentity(Store, @"C:\workspace", ModelIdentity, Now);
        var turn = new SessionLogTurn("turn", "hello", Now);
        var converter = new SessionLegacyBatchConverter();
        converter.Accept(converter.ConvertBatch(Batch(1,
            ("identity", JsonSerializer.SerializeToElement(identity, Json.SessionLogIdentity)),
            ("turn", JsonSerializer.SerializeToElement(turn, Json.SessionLogTurn)),
            Run(), Message("System", "sys"), Message("User", "hello")), "h1"));

        // 无状态 compaction-checkpoint 必须明确拒绝而非静默跳过。
        var stateless = new SessionLogCheckpoint(null, false, 1, 2);
        Assert.Throws<InvalidDataException>(() => converter.ConvertBatch(Batch(2,
            ("compaction-checkpoint", JsonSerializer.SerializeToElement(stateless, Json.SessionLogCheckpoint))), "h2"));

        // 同批存在宿主 MCP 图片观察未知风险时禁止同批确认。
        var sha = new string('c', 64);
        var obs = new SessionImageObservation(SessionImageObservation.SchemaName, Guid.NewGuid(), "run", null,
            sha, "profile", "model", Endpoint, "responses", [new(Guid.NewGuid(), Guid.NewGuid(), 1, sha)], "describe image", null, "",
            ImageObservationStatus.Unknown, "unknown").ToRecord();
        var ack = ("session-state", JsonSerializer.SerializeToElement(
            new SessionLogSessionState(Now.AddSeconds(10), null, false), Json.SessionLogSessionState));
        Assert.Throws<SessionContentStoreException>(() => converter.ConvertBatch(Batch(2,
            (obs.Kind, obs.Payload), ack), "h2"));
    }

    [Test]
    public async Task PartialUnknownPatchAndStandaloneDisplayHistoryAreMigratedAndReconciled()
    {
        using var dir = new TestTempDir();
        var path = Seed(dir.Root);
        var patchCall = new PersistedToolCallRecord
        {
            CallId = "p1", InvocationId = "inv-patch-1", ToolName = "apply_patch",
            Capability = "filesystem.write", SideEffects = true, Summary = "patch two files",
            State = "UnknownResult"
        };
        var intent = ("session-state", JsonSerializer.SerializeToElement(
            new SessionLogSessionState(null, "side-effect", true), Json.SessionLogSessionState));
        var patchHistory = new SessionHistoryItem
        {
            Id = SessionLogFormat.RecordId(Store, 3, 2), Sequence = 3, SessionId = Store, TurnId = "turn", RunId = "run",
            Kind = SessionHistoryKind.Tool, CallId = "p1", InvocationId = "inv-patch-1",
            ToolName = "apply_patch", Capability = "filesystem.write", Summary = "patch two files",
            State = "UnknownResult", Succeeded = null, Text = "partial output",
            OutputIncomplete = true, OutputWarning = "second file uncertain",
            PatchChanges =
            [
                new PatchChange("a.cs", PatchChange.ModifyOperation, "@@ -1 +1 @@\n-old\n+new", PatchChange.ConfirmedState),
                new PatchChange("b.cs", PatchChange.CreateOperation, "+created", PatchChange.UnknownState)
            ]
        };
        var standaloneProcess = new SessionHistoryItem
        {
            Id = SessionLogFormat.RecordId(Store, 4, 0), Sequence = 4, SessionId = Store, TurnId = "turn", RunId = "run",
            Kind = SessionHistoryKind.Process, Text = "standalone process body", Reasoning = "visible thought"
        };
        var standaloneFinal = new SessionHistoryItem
        {
            Id = SessionLogFormat.RecordId(Store, 4, 1), Sequence = 4, SessionId = Store, TurnId = "turn", RunId = "run",
            Kind = SessionHistoryKind.Final, Text = "standalone final body"
        };

        File.AppendAllText(path, Line(Batch(3, Run(patchCall), intent,
            ("history", JsonSerializer.SerializeToElement(patchHistory, SessionHistoryJsonContext.Default.SessionHistoryItem)))));
        File.AppendAllText(path, Line(Batch(4,
            ("history", JsonSerializer.SerializeToElement(standaloneProcess, SessionHistoryJsonContext.Default.SessionHistoryItem)),
            ("history", JsonSerializer.SerializeToElement(standaloneFinal, SessionHistoryJsonContext.Default.SessionHistoryItem)))));

        await SessionContentMigrationImporter.ImportAsync(dir.Root, default);

        var procId = SessionLogFormat.RecordId(Store, 4, 0);
        var finalId = SessionLogFormat.RecordId(Store, 4, 1);
        Assert.That(Sql(dir.Root, "SELECT count(*) FROM tool_patch_file WHERE invocation_id='inv-patch-1'"), Is.EqualTo(2));
        Assert.That(Sql(dir.Root, "SELECT patch_state FROM tool_patch_file WHERE target_path='b.cs'"), Is.EqualTo("Unknown").IgnoreCase);
        Assert.That(Sql(dir.Root, "SELECT output_incomplete FROM tool_call WHERE invocation_id='inv-patch-1'"), Is.EqualTo(1));
        Assert.That(Sql(dir.Root, "SELECT output_warning FROM tool_call WHERE invocation_id='inv-patch-1'"), Is.EqualTo("second file uncertain"));
        Assert.That(Sql(dir.Root, $"SELECT entry_kind FROM timeline_entry WHERE display_entry_id='{procId}'"), Is.EqualTo("process"));
        Assert.That(Sql(dir.Root, $"SELECT entry_kind FROM timeline_entry WHERE display_entry_id='{finalId}'"), Is.EqualTo("final"));
    }

    [Test]
    public async Task ModelSwitchAndUsageDisambiguationAreMigratedAndReconciled()
    {
        using var dir = new TestTempDir();
        var path = Seed(dir.Root, protocol: ChatApiKind.ChatCompletions);
        var switched = new SessionModelSelection
        {
            Revision = 1, PreviousRevision = 0,
            Model = new SessionModelIdentity("switched-model", "https://offline.invalid", ChatApiKind.Responses),
            ContinuationEpoch = 1, MessageBoundary = 2, ReasoningStartMessageIndex = 2,
            ReasoningMappingVersion = ReasoningEffortMappings.CurrentVersion,
            ProjectionVersion = SessionModelSelection.CurrentProjectionVersion,
            Context = DefaultContextOptions(), SelectedUtc = Now.AddSeconds(5)
        };
        var req1 = new AuditRecord
        {
            Kind = "model.request", RunId = "run", TimestampUtc = Now.AddSeconds(6),
            ModelRequest = new ModelRequestProgress(1, false, 50, "ok") { InputTokens = 100, OutputTokens = 20 }
        };
        var usage1 = new AuditRecord { Kind = "model_usage", RunId = "run", TimestampUtc = Now.AddSeconds(6), InputTokens = 100, OutputTokens = 20 };
        var orphanUsage = new AuditRecord { Kind = "model_usage", RunId = "run", TimestampUtc = Now.AddSeconds(7), InputTokens = 77, OutputTokens = null };
        var ambig1 = new AuditRecord { Kind = "model_usage", RunId = "run", TimestampUtc = Now.AddSeconds(8), InputTokens = 50, OutputTokens = 10 };
        var ambig2 = new AuditRecord { Kind = "model_usage", RunId = "run", TimestampUtc = Now.AddSeconds(8), InputTokens = 50, OutputTokens = 10 };
        var ambigReq = new AuditRecord
        {
            Kind = "model.request", RunId = "run", TimestampUtc = Now.AddSeconds(8),
            ModelRequest = new ModelRequestProgress(2, false, 40, "ok") { InputTokens = 50, OutputTokens = 10 }
        };

        File.AppendAllText(path, Line(Batch(3,
            ("model-selection", JsonSerializer.SerializeToElement(switched, Json.SessionModelSelection)),
            ("audit", JsonSerializer.SerializeToElement(req1, PersistenceJsonContext.Default.AuditRecord)),
            ("audit", JsonSerializer.SerializeToElement(usage1, PersistenceJsonContext.Default.AuditRecord)),
            ("audit", JsonSerializer.SerializeToElement(orphanUsage, PersistenceJsonContext.Default.AuditRecord)),
            ("audit", JsonSerializer.SerializeToElement(ambigReq, PersistenceJsonContext.Default.AuditRecord)),
            ("audit", JsonSerializer.SerializeToElement(ambig1, PersistenceJsonContext.Default.AuditRecord)),
            ("audit", JsonSerializer.SerializeToElement(ambig2, PersistenceJsonContext.Default.AuditRecord)))));

        await SessionContentMigrationImporter.ImportAsync(dir.Root, default);

        // req1+usage1 唯一归并(1)，orphanUsage 独立保留(1)，ambigReq+ambig1+ambig2 歧义各独立保留(3) => 共 5 行，均使用切换后的模型与协议。
        Assert.That(Sql(dir.Root, "SELECT count(*) FROM model_request WHERE model_id='switched-model' AND protocol='responses'"), Is.EqualTo(5));
        Assert.That(Sql(dir.Root, "SELECT count(*) FROM model_request WHERE raw_input_tokens=77 AND raw_output_tokens IS NULL"), Is.EqualTo(1));
    }

    [Test]
    public async Task CrossBatchMissingIdDoesNotCollideWithSubsequentRealLegacyPrefixedId()
    {
        using var dir = new TestTempDir();
        var path = Seed(dir.Root);
        var missing = Read(null) with { CallId = "x" };
        var realPrefixed = Read("legacy-call:x") with { CallId = "y" };
        var h1 = new SessionHistoryItem
        {
            Id = SessionLogFormat.RecordId(Store, 3, 1), Sequence = 3, SessionId = Store, TurnId = "turn", RunId = "run",
            Kind = SessionHistoryKind.Tool, CallId = "x", InvocationId = null, ToolName = "read_file",
            Capability = "filesystem.read", Summary = "read", State = "ConfirmedResult", Succeeded = true, Text = "body-x"
        };
        var h2 = new SessionHistoryItem
        {
            Id = SessionLogFormat.RecordId(Store, 4, 1), Sequence = 4, SessionId = Store, TurnId = "turn", RunId = "run",
            Kind = SessionHistoryKind.Tool, CallId = "y", InvocationId = "legacy-call:x", ToolName = "read_file",
            Capability = "filesystem.read", Summary = "read", State = "ConfirmedResult", Succeeded = true, Text = "body-y"
        };
        File.AppendAllText(path, Line(Batch(3, Run(missing),
            ("history", JsonSerializer.SerializeToElement(h1, SessionHistoryJsonContext.Default.SessionHistoryItem)))));
        File.AppendAllText(path, Line(Batch(4, Run(missing, realPrefixed),
            ("history", JsonSerializer.SerializeToElement(h2, SessionHistoryJsonContext.Default.SessionHistoryItem)))));

        await SessionContentMigrationImporter.ImportAsync(dir.Root, default);

        Assert.That(Sql(dir.Root, "SELECT count(*) FROM tool_call"), Is.EqualTo(2));
        Assert.That(Sql(dir.Root, "SELECT invocation_id_is_synthetic FROM tool_call WHERE call_id='x'"), Is.EqualTo(1));
        Assert.That(Sql(dir.Root, "SELECT invocation_id_is_synthetic FROM tool_call WHERE call_id='y'"), Is.EqualTo(0));
        Assert.That(Sql(dir.Root, "SELECT invocation_id FROM tool_call WHERE call_id='y'"), Is.EqualTo("legacy-call:x"));
        Assert.That(Sql(dir.Root, "SELECT invocation_id FROM tool_call WHERE call_id='x'"), Is.Not.EqualTo("legacy-call:x"));
    }

    [Test]
    public void RejectUnknownCheckpointRevisionWithoutModelSelection()
    {
        var identity = new SessionLogIdentity(Store, @"C:\workspace", ModelIdentity, Now);
        var turn = new SessionLogTurn("turn", "hello", Now);
        var converter = new SessionLegacyBatchConverter();
        converter.Accept(converter.ConvertBatch(Batch(1,
            ("identity", JsonSerializer.SerializeToElement(identity, Json.SessionLogIdentity)),
            ("turn", JsonSerializer.SerializeToElement(turn, Json.SessionLogTurn)),
            Run(), Message("System", "sys"), Message("User", "hello")), "h1"));

        var futureRev = new SessionLogCheckpoint(new CompactionState { Summary = "sum" }, true, 1, 2, ModelSelectionRevision: 1);
        Assert.Throws<InvalidDataException>(() => converter.ConvertBatch(Batch(2,
            ("compaction-checkpoint", JsonSerializer.SerializeToElement(futureRev, Json.SessionLogCheckpoint))), "h2"));
    }

    [Test]
    public async Task ExplicitNullAckAndNewRiskAfterPriorAckRestoresPendingInspection()
    {
        using var dir = new TestTempDir();
        var path = Seed(dir.Root);
        var side1 = Read("s1") with { CallId = "c1", SideEffects = true, Capability = "filesystem.write", State = "UnknownResult" };
        var side2 = Read("s2") with { CallId = "c2", SideEffects = true, Capability = "filesystem.write", State = "UnknownResult" };
        var intent1 = ("session-state", JsonSerializer.SerializeToElement(
            new SessionLogSessionState(null, "first risk", true), Json.SessionLogSessionState));
        var ack1 = ("session-state", JsonSerializer.SerializeToElement(
            new SessionLogSessionState(Now.AddSeconds(10), null, false), Json.SessionLogSessionState));
        var intent2 = ("session-state", JsonSerializer.SerializeToElement(
            new SessionLogSessionState(null, "second risk after ack", true), Json.SessionLogSessionState));

        File.AppendAllText(path, Line(Batch(3, Run(side1), intent1)));
        File.AppendAllText(path, Line(Batch(4, ack1)));
        File.AppendAllText(path, Line(Batch(5, Run(side1, side2), intent2)));

        await SessionContentMigrationImporter.ImportAsync(dir.Root, default);

        using var conn = new Microsoft.Data.Sqlite.SqliteConnection(new Microsoft.Data.Sqlite.SqliteConnectionStringBuilder
        {
            DataSource = Path.Combine(dir.Root, SessionStoreDatabase.DatabaseFileName), Pooling = false
        }.ToString());
        conn.Open();
        using var tx = conn.BeginTransaction(deferred: true);
        var (restored, _) = SessionContentResumeReader.ReadPersistedSessionInTransaction(conn, tx, Store);
        var snapshot = SessionContentIncrementalStore.ReadSessionSnapshotInTransaction(conn, tx, Store);

        Assert.That(restored.PendingInspectionReason, Is.Not.Null);
        Assert.That(restored.InspectionAcknowledgedUtc, Is.Null);
        Assert.That(snapshot.RequiresInspection, Is.True);
        Assert.That(snapshot.CanDispatchSideEffects, Is.False);
        Assert.That(snapshot.UnacknowledgedUnknownInvocations, Has.Count.EqualTo(1));
    }
}
