using System.Text.Json;
using TinyHarness.Core.Exceptions;
using TinyHarness.Core.Models.Agent;
using TinyHarness.Core.Models.ChatCompletions;
using TinyHarness.Core.Models.Configuration;
using TinyHarness.Core.Models.Context;
using TinyHarness.Core.Models.Permissions;
using TinyHarness.Core.Models.Persistence;
using TinyHarness.Core.Models.ProjectInstructions;
using TinyHarness.Core.Models.Session;
using TinyHarness.Core.Models.Tools;
using TinyHarness.Core.Services.Agent;
using TinyHarness.Core.Services.Context;
using TinyHarness.Core.Services.Permissions;
using TinyHarness.Core.Services.Persistence;
using TinyHarness.Core.Services.Session;

namespace TinyHarness.Tests.SessionStorage.Contracts;

/// <summary>
///     <para>逐字段深度双后端比较器：核对协议消息全字段（含工具参数原文、TextItems、opaque 保护内容脱敏比较）、选择链、规则、观察、补丁与有效恢复边界。</para>
///     <para>Deep field-by-field dual-backend comparator checking verbatim tool arguments, TextItems, redacted protected reasoning, selection chains, rules, observations, patches, and effective resume boundaries.</para>
/// </summary>
internal static class DualBackendEquivalenceComparator
{
    public static DualBackendComparisonReport Compare(
        ParticipantObservationSnapshot legacy,
        ParticipantObservationSnapshot target)
    {
        var outcomes = new List<FieldComparisonOutcome>();

        void Check(string path, string? left, string? right,
                   EquivalenceClassification classification = EquivalenceClassification.MustBeEquivalent,
                   string? note = null) =>
            outcomes.Add(new FieldComparisonOutcome(path, classification,
                                                    string.Equals(left, right, StringComparison.Ordinal),
                                                    left, right, note));

        void CheckRedacted(string path, string? left, string? right) =>
            outcomes.Add(new FieldComparisonOutcome(
                path, EquivalenceClassification.MustBeEquivalent,
                string.Equals(left, right, StringComparison.Ordinal),
                left is null ? "(null)" : "(redacted)",
                right is null ? "(null)" : "(redacted)",
                "Protected payload compared verbatim with value redacted."));

        Check("session.id", legacy.SessionId, target.SessionId);
        Check("session.workspaceRoot", legacy.WorkspaceRoot, target.WorkspaceRoot);
        Check("session.initialModel.modelId", legacy.InitialModel.ModelId, target.InitialModel.ModelId);
        Check("session.initialModel.endpoint", legacy.InitialModel.Endpoint, target.InitialModel.Endpoint);
        Check("session.initialModel.chatApi", legacy.InitialModel.ChatApi.ToString(), target.InitialModel.ChatApi.ToString());
        Check("session.effectiveModel.modelId", legacy.EffectiveModel.ModelId, target.EffectiveModel.ModelId);
        Check("session.effectiveModel.endpoint", legacy.EffectiveModel.Endpoint, target.EffectiveModel.Endpoint);
        Check("session.effectiveModel.chatApi", legacy.EffectiveModel.ChatApi.ToString(), target.EffectiveModel.ChatApi.ToString());
        Check("session.title.name", legacy.Title.Name, target.Title.Name);
        Check("session.title.pending", legacy.Title.Pending.ToString(), target.Title.Pending.ToString());
        Check("session.projectId", legacy.ProjectId, target.ProjectId);
        Check("session.projectAssignmentState", legacy.ProjectAssignmentState.ToString(), target.ProjectAssignmentState.ToString());

        // 结构化比较 ModelSelections 选择链
        Check("session.modelSelections.count", legacy.ModelSelections.Count.ToString(), target.ModelSelections.Count.ToString());
        for (var i = 0; i < Math.Min(legacy.ModelSelections.Count, target.ModelSelections.Count); i++)
        {
            var ls = legacy.ModelSelections[i];
            var ts = target.ModelSelections[i];
            Check($"session.modelSelections[{i}].revision", ls.Revision.ToString(), ts.Revision.ToString());
            Check($"session.modelSelections[{i}].previousRevision", ls.PreviousRevision?.ToString(), ts.PreviousRevision?.ToString());
            Check($"session.modelSelections[{i}].modelId", ls.Model.ModelId, ts.Model.ModelId);
            Check($"session.modelSelections[{i}].endpoint", ls.Model.Endpoint, ts.Model.Endpoint);
            Check($"session.modelSelections[{i}].chatApi", ls.Model.ChatApi.ToString(), ts.Model.ChatApi.ToString());
            Check($"session.modelSelections[{i}].continuationEpoch", ls.ContinuationEpoch.ToString(), ts.ContinuationEpoch.ToString());
            Check($"session.modelSelections[{i}].messageBoundary", ls.MessageBoundary.ToString(), ts.MessageBoundary.ToString());
            Check($"session.modelSelections[{i}].reasoningStart", ls.ReasoningStartMessageIndex.ToString(), ts.ReasoningStartMessageIndex.ToString());
            Check($"session.modelSelections[{i}].projectionVersion", ls.ProjectionVersion, ts.ProjectionVersion);
            Check($"session.modelSelections[{i}].reasoningMappingVersion", ls.ReasoningMappingVersion, ts.ReasoningMappingVersion);
        }

        // 结构化比较权限选择与迁移
        Check("session.legacyPermission.revision", legacy.LegacyPermissionSelection?.Revision.ToString(), target.LegacyPermissionSelection?.Revision.ToString());
        Check("session.legacyPermission.mode", legacy.LegacyPermissionSelection?.Mode, target.LegacyPermissionSelection?.Mode);
        Check("session.permissionV2.revision", legacy.PermissionSelectionV2?.Revision.ToString(), target.PermissionSelectionV2?.Revision.ToString());
        Check("session.permissionV2.approvalMode", legacy.PermissionSelectionV2?.ApprovalMode.ToString(), target.PermissionSelectionV2?.ApprovalMode.ToString());
        Check("session.permissionMigration.revision", legacy.PermissionMigration?.Revision.ToString(), target.PermissionMigration?.Revision.ToString());
        Check("session.permissionMigration.previousMode", legacy.PermissionMigration?.PreviousMode, target.PermissionMigration?.PreviousMode);
        Check("session.permissionMigration.approvalMode", legacy.PermissionMigration?.ApprovalMode.ToString(), target.PermissionMigration?.ApprovalMode.ToString());

        Check("session.turnCount", legacy.TurnCount.ToString(), target.TurnCount.ToString());
        Check("session.runCount", legacy.RunCount.ToString(), target.RunCount.ToString());
        Check("resume.needsInspection", legacy.NeedsInspection.ToString(), target.NeedsInspection.ToString());
        Check("resume.rewoundTail", legacy.RewoundTail.ToString(), target.RewoundTail.ToString());
        Check("resume.permissionMigrationPending", legacy.PermissionMigrationPending.ToString(), target.PermissionMigrationPending.ToString());
        Check("compaction.hasState", legacy.HasCompactionState.ToString(), target.HasCompactionState.ToString());
        Check("compaction.foldStart", legacy.FoldStartMessageIndex.ToString(), target.FoldStartMessageIndex.ToString());
        Check("compaction.foldEnd", legacy.FoldEndMessageIndex.ToString(), target.FoldEndMessageIndex.ToString());
        Check("compaction.checkpointModelRev", legacy.CheckpointModelSelectionRevision?.ToString(), target.CheckpointModelSelectionRevision?.ToString());
        Check("compaction.summary", legacy.CompactionSummary, target.CompactionSummary);
        Check("compaction.retainedCount", legacy.RetainedUserMessages.Count.ToString(), target.RetainedUserMessages.Count.ToString());
        for (var i = 0; i < Math.Min(legacy.RetainedUserMessages.Count, target.RetainedUserMessages.Count); i++)
        {
            Check($"compaction.retained[{i}].index", legacy.RetainedUserMessages[i].MessageIndex.ToString(),
                  target.RetainedUserMessages[i].MessageIndex.ToString());
            Check($"compaction.retained[{i}].content", legacy.RetainedUserMessages[i].Content,
                  target.RetainedUserMessages[i].Content);
        }

        // 1. 原始落盘协议消息逐字段深度比较
        Check("protocol.rawMessageCount", legacy.CanonicalMessages.Count.ToString(), target.CanonicalMessages.Count.ToString());
        for (var i = 0; i < Math.Min(legacy.CanonicalMessages.Count, target.CanonicalMessages.Count); i++)
        {
            var lm = legacy.CanonicalMessages[i];
            var tm = target.CanonicalMessages[i];
            Check($"protocol.raw[{i}].role", lm.Role, tm.Role);
            Check($"protocol.raw[{i}].name", lm.Name, tm.Name);
            Check($"protocol.raw[{i}].content", lm.Content, tm.Content);
            Check($"protocol.raw[{i}].toolCallId", lm.ToolCallId, tm.ToolCallId);
            Check($"protocol.raw[{i}].imageInputId", lm.ImageInputId?.ToString("N"), tm.ImageInputId?.ToString("N"));

            var lti = lm.TextItems ?? [];
            var tti = tm.TextItems ?? [];
            Check($"protocol.raw[{i}].textItems.count", lti.Count.ToString(), tti.Count.ToString());
            for (var j = 0; j < Math.Min(lti.Count, tti.Count); j++)
            {
                Check($"protocol.raw[{i}].textItems[{j}].text", lti[j].Text, tti[j].Text);
                Check($"protocol.raw[{i}].textItems[{j}].messageId", lti[j].MessageId, tti[j].MessageId);
                Check($"protocol.raw[{i}].textItems[{j}].phase", lti[j].Phase, tti[j].Phase);
            }

            var ltc = lm.ToolCalls ?? [];
            var ttc = tm.ToolCalls ?? [];
            Check($"protocol.raw[{i}].toolCalls.count", ltc.Count.ToString(), ttc.Count.ToString());
            for (var j = 0; j < Math.Min(ltc.Count, ttc.Count); j++)
            {
                Check($"protocol.raw[{i}].toolCalls[{j}].id", ltc[j].Id, ttc[j].Id);
                Check($"protocol.raw[{i}].toolCalls[{j}].name", ltc[j].Name, ttc[j].Name);
                Check($"protocol.raw[{i}].toolCalls[{j}].arguments", ltc[j].Arguments, ttc[j].Arguments);
            }

            var lr = lm.Reasoning ?? [];
            var tr = tm.Reasoning ?? [];
            Check($"protocol.raw[{i}].reasoning.count", lr.Count.ToString(), tr.Count.ToString());
            for (var r = 0; r < Math.Min(lr.Count, tr.Count); r++)
            {
                Check($"protocol.raw[{i}].reasoning[{r}].text", lr[r].Text, tr[r].Text);
                Check($"protocol.raw[{i}].reasoning[{r}].itemId", lr[r].ItemId, tr[r].ItemId);
                Check($"protocol.raw[{i}].reasoning[{r}].opaqueHash", lr[r].OpaqueHash, tr[r].OpaqueHash);
                CheckRedacted($"protocol.raw[{i}].reasoning[{r}].protectedData", lr[r].ProtectedData, tr[r].ProtectedData);
            }
        }

        // 2. 严格恢复后的有效消息边界逐字段深度比较（含工具参数、TextItems、opaque 脱敏比较，防仅改有效视图漏报）
        Check("protocol.effectiveMessageCount", legacy.EffectiveCanonicalMessages.Count.ToString(),
              target.EffectiveCanonicalMessages.Count.ToString());
        Check("protocol.effectiveIsCompleteBoundary",
              (ChatHistoryInvariants.LastCompleteBoundary(legacy.EffectiveCanonicalMessages) == legacy.EffectiveCanonicalMessages.Count).ToString(),
              (ChatHistoryInvariants.LastCompleteBoundary(target.EffectiveCanonicalMessages) == target.EffectiveCanonicalMessages.Count).ToString());
        for (var i = 0; i < Math.Min(legacy.EffectiveCanonicalMessages.Count, target.EffectiveCanonicalMessages.Count); i++)
        {
            var le = legacy.EffectiveCanonicalMessages[i];
            var te = target.EffectiveCanonicalMessages[i];
            Check($"protocol.effective[{i}].role", le.Role.ToString(), te.Role.ToString());
            Check($"protocol.effective[{i}].name", le.Name, te.Name);
            Check($"protocol.effective[{i}].content", le.Content, te.Content);
            Check($"protocol.effective[{i}].toolCallId", le.ToolCallId, te.ToolCallId);
            Check($"protocol.effective[{i}].imageInputId", le.ImageInput?.Input.Id.ToString("N"), te.ImageInput?.Input.Id.ToString("N"));

            var lti = le.TextItems ?? [];
            var tti = te.TextItems ?? [];
            Check($"protocol.effective[{i}].textItems.count", lti.Count.ToString(), tti.Count.ToString());
            for (var j = 0; j < Math.Min(lti.Count, tti.Count); j++)
            {
                Check($"protocol.effective[{i}].textItems[{j}].text", lti[j].Text, tti[j].Text);
                Check($"protocol.effective[{i}].textItems[{j}].messageId", lti[j].MessageId, tti[j].MessageId);
                Check($"protocol.effective[{i}].textItems[{j}].phase", lti[j].Phase, tti[j].Phase);
            }

            var ltc = le.ToolCalls ?? [];
            var ttc = te.ToolCalls ?? [];
            Check($"protocol.effective[{i}].toolCalls.count", ltc.Count.ToString(), ttc.Count.ToString());
            for (var j = 0; j < Math.Min(ltc.Count, ttc.Count); j++)
            {
                Check($"protocol.effective[{i}].toolCalls[{j}].id", ltc[j].Id, ttc[j].Id);
                Check($"protocol.effective[{i}].toolCalls[{j}].name", ltc[j].FunctionName, ttc[j].FunctionName);
                Check($"protocol.effective[{i}].toolCalls[{j}].arguments", ltc[j].ArgumentsJson, ttc[j].ArgumentsJson);
            }

            var lr = le.Reasoning ?? [];
            var tr = te.Reasoning ?? [];
            Check($"protocol.effective[{i}].reasoning.count", lr.Count.ToString(), tr.Count.ToString());
            for (var r = 0; r < Math.Min(lr.Count, tr.Count); r++)
            {
                Check($"protocol.effective[{i}].reasoning[{r}].text", lr[r].Text, tr[r].Text);
                Check($"protocol.effective[{i}].reasoning[{r}].itemId", lr[r].ItemId, tr[r].ItemId);
                CheckRedacted($"protocol.effective[{i}].reasoning[{r}].protectedData", lr[r].ProtectedData, tr[r].ProtectedData);
            }
        }

        // 3. 结构化比较 Amendments（严格按原始有序序列比较，不排序掩盖乱序错误）、WorkItems、ProjectInstructions、ImageObservations
        var lAmends = legacy.Amendments;
        var tAmends = target.Amendments;
        Check("controls.amendments.count", lAmends.Count.ToString(), tAmends.Count.ToString());
        for (var i = 0; i < Math.Min(lAmends.Count, tAmends.Count); i++)
        {
            Check($"controls.amendments[{i}].id", lAmends[i].Id, tAmends[i].Id);
            Check($"controls.amendments[{i}].turnId", lAmends[i].TurnId, tAmends[i].TurnId);
            Check($"controls.amendments[{i}].runId", lAmends[i].RunId, tAmends[i].RunId);
            Check($"controls.amendments[{i}].text", lAmends[i].Text, tAmends[i].Text);
            Check($"controls.amendments[{i}].displayText", lAmends[i].DisplayText, tAmends[i].DisplayText);
            Check($"controls.amendments[{i}].canonicalIndex", lAmends[i].CanonicalMessageIndex?.ToString(), tAmends[i].CanonicalMessageIndex?.ToString());
            Check($"controls.amendments[{i}].imageInputId", lAmends[i].ImageInputId?.ToString("N"), tAmends[i].ImageInputId?.ToString("N"));
        }

        var lWork = legacy.WorkItems.OrderBy(w => w.Id, StringComparer.Ordinal).ToArray();
        var tWork = target.WorkItems.OrderBy(w => w.Id, StringComparer.Ordinal).ToArray();
        Check("controls.workItems.count", lWork.Length.ToString(), tWork.Length.ToString());
        for (var i = 0; i < Math.Min(lWork.Length, tWork.Length); i++)
        {
            Check($"controls.workItems[{i}].id", lWork[i].Id, tWork[i].Id);
            Check($"controls.workItems[{i}].sourceTurnId", lWork[i].SourceTurnId, tWork[i].SourceTurnId);
            Check($"controls.workItems[{i}].updatedRunId", lWork[i].UpdatedRunId, tWork[i].UpdatedRunId);
            Check($"controls.workItems[{i}].title", lWork[i].Title, tWork[i].Title);
            Check($"controls.workItems[{i}].status", lWork[i].Status, tWork[i].Status);
            Check($"controls.workItems[{i}].revision", lWork[i].Revision.ToString(), tWork[i].Revision.ToString());
            Check($"controls.workItems[{i}].evidence", string.Join(",", lWork[i].EvidenceMessageIndexes),
                  string.Join(",", tWork[i].EvidenceMessageIndexes));
        }

        Check("controls.projectInstructions.count", legacy.ProjectInstructions.Count.ToString(), target.ProjectInstructions.Count.ToString());
        for (var i = 0; i < Math.Min(legacy.ProjectInstructions.Count, target.ProjectInstructions.Count); i++)
        {
            var lp = legacy.ProjectInstructions[i];
            var tp = target.ProjectInstructions[i];
            Check($"controls.projectInstructions[{i}].action", lp.Action, tp.Action);
            Check($"controls.projectInstructions[{i}].revision", lp.Revision, tp.Revision);
            Check($"controls.projectInstructions[{i}].previousRevision", lp.PreviousRevision, tp.PreviousRevision);
            Check($"controls.projectInstructions[{i}].turnId", lp.TurnId, tp.TurnId);
            Check($"controls.projectInstructions[{i}].runId", lp.RunId, tp.RunId);
            Check($"controls.projectInstructions[{i}].canonicalIndex", lp.CanonicalMessageIndex?.ToString(), tp.CanonicalMessageIndex?.ToString());
            Check($"controls.projectInstructions[{i}].renderedHash", lp.Snapshot.RenderedHash, tp.Snapshot.RenderedHash);
            Check($"controls.projectInstructions[{i}].discoveryFingerprint", lp.Snapshot.DiscoveryFingerprint, tp.Snapshot.DiscoveryFingerprint);
        }

        var lObs = legacy.ImageObservations.OrderBy(o => o.Id).ToArray();
        var tObs = target.ImageObservations.OrderBy(o => o.Id).ToArray();
        Check("controls.imageObservations.count", lObs.Length.ToString(), tObs.Length.ToString());
        for (var i = 0; i < Math.Min(lObs.Length, tObs.Length); i++)
        {
            Check($"controls.imageObservations[{i}].id", lObs[i].Id.ToString("N"), tObs[i].Id.ToString("N"));
            Check($"controls.imageObservations[{i}].runId", lObs[i].RunId, tObs[i].RunId);
            Check($"controls.imageObservations[{i}].key", lObs[i].Key, tObs[i].Key);
            Check($"controls.imageObservations[{i}].status", lObs[i].Status.ToString(), tObs[i].Status.ToString());
            Check($"controls.imageObservations[{i}].output", lObs[i].Output, tObs[i].Output);
            Check($"controls.imageObservations[{i}].images",
                  string.Join(";", lObs[i].Images.Select(x => $"{x.InputId:N}/{x.ImageId:N}/{x.Number}/{x.Sha256}")),
                  string.Join(";", tObs[i].Images.Select(x => $"{x.InputId:N}/{x.ImageId:N}/{x.Number}/{x.Sha256}")));
        }

        // 4. 工具调用摘要逐项比较（使用强类型命名空间隔离键 LegacyToolKey）
        Check("tools.count", legacy.ToolSummaries.Count.ToString(), target.ToolSummaries.Count.ToString());
        foreach (var key in legacy.ToolSummaries.Keys.Union(target.ToolSummaries.Keys).OrderBy(k => k))
        {
            legacy.ToolSummaries.TryGetValue(key, out var lt);
            target.ToolSummaries.TryGetValue(key, out var tt);
            var label = $"tools[{key}]";
            Check($"{label}.present", (lt is not null).ToString(), (tt is not null).ToString());
            if (lt is null || tt is null) continue;
            Check($"{label}.invocationId", lt.InvocationId, tt.InvocationId);
            Check($"{label}.callId", lt.CallId, tt.CallId);
            Check($"{label}.toolName", lt.ToolName, tt.ToolName);
            Check($"{label}.capability", lt.Capability, tt.Capability);
            Check($"{label}.sideEffects", lt.SideEffects.ToString(), tt.SideEffects.ToString());
            Check($"{label}.outcomeState", lt.OutcomeState, tt.OutcomeState);
            Check($"{label}.notStartedReason", lt.NotStartedReason, tt.NotStartedReason);
            Check($"{label}.preparationError", lt.PreparationError, tt.PreparationError);
            Check($"{label}.approval", lt.Approval, tt.Approval);
        }

        // 5. 展示历史与逐文件补丁逐项深度比较
        Check("history.count", legacy.HistoryRows.Count.ToString(), target.HistoryRows.Count.ToString());
        for (var i = 0; i < Math.Min(legacy.HistoryRows.Count, target.HistoryRows.Count); i++)
        {
            var lh = legacy.HistoryRows[i];
            var th = target.HistoryRows[i];
            Check($"history[{i}].displayEntryId", lh.DisplayEntryId, th.DisplayEntryId);
            Check($"history[{i}].sequence", lh.Sequence.ToString(), th.Sequence.ToString());
            Check($"history[{i}].turnId", lh.TurnId, th.TurnId);
            Check($"history[{i}].runId", lh.RunId, th.RunId);
            Check($"history[{i}].invocationId", lh.InvocationId, th.InvocationId);
            Check($"history[{i}].callId", lh.CallId, th.CallId);
            Check($"history[{i}].toolName", lh.ToolName, th.ToolName);
            Check($"history[{i}].capability", lh.Capability, th.Capability);
            Check($"history[{i}].kind", lh.Kind, th.Kind);
            Check($"history[{i}].bodyText", lh.BodyText, th.BodyText);
            Check($"history[{i}].reasoningText", lh.ReasoningText, th.ReasoningText);
            Check($"history[{i}].toolState", lh.ToolState, th.ToolState);
            Check($"history[{i}].succeeded", lh.Succeeded?.ToString(), th.Succeeded?.ToString());
            Check($"history[{i}].notStartedReason", lh.NotStartedReason, th.NotStartedReason);

            var lp = lh.PatchChanges ?? [];
            var tp = th.PatchChanges ?? [];
            Check($"history[{i}].patchChanges.count", lp.Count.ToString(), tp.Count.ToString());
            for (var p = 0; p < Math.Min(lp.Count, tp.Count); p++)
            {
                Check($"history[{i}].patchChanges[{p}].path", lp[p].Path, tp[p].Path);
                Check($"history[{i}].patchChanges[{p}].operation", lp[p].Operation, tp[p].Operation);
                Check($"history[{i}].patchChanges[{p}].diff", lp[p].Diff, tp[p].Diff);
                Check($"history[{i}].patchChanges[{p}].state", lp[p].State, tp[p].State);
            }
        }

        return new DualBackendComparisonReport(outcomes);
    }
}
