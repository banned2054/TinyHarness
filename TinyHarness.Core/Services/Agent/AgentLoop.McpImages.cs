using TinyHarness.Core.Models.Agent;
using TinyHarness.Core.Models.Persistence;
using TinyHarness.Core.Models.Session;
using TinyHarness.Core.Models.Tools;
using TinyHarness.Core.Services.Persistence;
using TinyHarness.Core.Services.Persistence.ContentStore;
using TinyHarness.Core.Services.Session;

namespace TinyHarness.Core.Services.Agent;

public sealed partial class AgentLoop
{
    internal RunMcpImageObservation? McpImages { private get; init; }

    /// <summary>
    ///     <para>仅在输入生效后执行预读，宿主操作不追加助手调用或协议工具结果。</para>
    ///     <para>Pre-reads only effective input without appending assistant calls or protocol tool results.</para>
    /// </summary>
    private async Task RegisterImageAsync(SessionImageInputFact input, CancellationToken token)
    {
        if (ImageObservation is { } vision)
            await vision.RegisterInputAsync(input, token).ConfigureAwait(false);
        if (McpImages is not { } images || await images.RegisterAsync(input, token).ConfigureAwait(false) is not { } preparation)
            return;
        if (_permissions is null || _recorder is not IHostImageRunRecorder recorder ||
            (_executionCheckpoint is null && _incrementalExecutionCheckpoint is null))
            throw new InvalidOperationException("MCP image pre-read requires human approval and durable tool recording.");

        if (_instructionBoundary is not null)
        {
            var check = await _instructionBoundary.CheckToolRoundAsync([preparation], token).ConfigureAwait(false);
            if (check.Status != InstructionBoundaryStatus.Unchanged)
                throw new InvalidOperationException("MCP image pre-read stopped because project instructions need review.");
            if (check.Coverage is { } coverage) preparation = preparation.WithInstructionCoverage(coverage);
        }

        var record = new ToolCallRecord
        {
            CallId = preparation.CallId, InvocationId = preparation.CallId, ToolName = preparation.ToolName,
            Capability = preparation.Capability, Summary = preparation.Summary, SideEffects = true,
            ExternalCallTarget = preparation.ExternalCallTarget, State = ToolCallExecutionState.KnownNotStarted
        };
        images.Track(preparation, record);
        _latestToolCallIndexByCallId[record.CallId] = _toolCallRecords.Count;
        _toolCallRecords.Add(record);
        await recorder.RecordHostImagePreparedAsync(preparation, token).ConfigureAwait(false);
        await PublishEventAsync(HostEventKind.ToolPrepared, preparation, token).ConfigureAwait(false);
        await WaitForControlAsync(token).ConfigureAwait(false);
        _budget!.CheckTool();
        var authorization = await AuthorizeAsync(preparation, new() { [record.CallId] = record }, token).ConfigureAwait(false);
        await DrainGrantEventsToRecorderAsync(token).ConfigureAwait(false);
        if (!authorization.Allowed)
        {
            await images.FinishAsync(preparation, authorization.RefusalStatus, authorization.Reason).ConfigureAwait(false);
            throw new InvalidOperationException("MCP image pre-read stopped. " + authorization.Reason);
        }

        Task RecheckAsync(CancellationToken cancellation) => EnsureFinalDispatchAsync([preparation], cancellation);

        ToolResult result;
        var executing = false;
        try
        {
            await WaitForControlAsync(token).ConfigureAwait(false);
            await RecheckAsync(token).ConfigureAwait(false);
            record.State = ToolCallExecutionState.UnknownResult;
            var atomicMcpIntent = _recorder is SessionContentRunRecorder
                ? images.CreateAtomicIntentFact(preparation)
                : null;
            await CommitExecutionIntentCheckpointAsync(record, _toolCallRecords.Count - 1, token, atomicMcpIntent)
               .ConfigureAwait(false);
            if (atomicMcpIntent is null)
                await images.RecordIntentAsync(preparation, token).ConfigureAwait(false);
            await PublishEventAsync(HostEventKind.ToolStarted, preparation, token).ConfigureAwait(false);
            await RecheckAsync(token).ConfigureAwait(false);
            executing = true;
            result = await ExecutePreparedAsync(images.Tool!, preparation, authorization.Dispatch, RecheckAsync, token)
               .ConfigureAwait(false);
        }
        catch (ToolExecutionCanceledException ex)
        {
            result = ex.Result;
        }
        catch (Exception ex) when (!executing || ex is FinalDispatchBlockedException)
        {
            record.State = ToolCallExecutionState.KnownNotStarted;
            await RecordImageNotStartedAsync(preparation, record, new ToolResult
            {
                Succeeded = false, Content = "MCP image pre-read stopped before dispatch."
            }).ConfigureAwait(false);
            if (ex is FinalDispatchBlockedException { Cancelled: true })
                throw new OperationCanceledException(ex.Message, ex, token);
            throw;
        }
        catch
        {
            _budget.ToolStarted();
            if (recorder is SessionContentRunRecorder)
            {
                var (unknownFact, _) = images.PrepareAtomicTerminalSettlement(
                    preparation, ImageObservationStatus.Unknown, "MCP image outcome unknown.");
                await images.ApplyConfirmedAtomicTerminalAsync(preparation, unknownFact, notify : true)
                            .ConfigureAwait(false);
            }
            else
            {
                await images.FinishAsync(preparation, ImageObservationStatus.Unknown, "MCP image outcome unknown.")
                            .ConfigureAwait(false);
            }
            throw;
        }

        if (result.ConfirmedNotDispatched)
        {
            await RecordImageNotStartedAsync(preparation, record, result).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            throw new InvalidOperationException(result.Content);
        }

        _budget.ToolStarted();
        result = ProtectImageResult(result);
        if (recorder is SessionContentRunRecorder contentRecorder)
        {
            var status = result.ExecutionIncomplete ? ImageObservationStatus.Unknown :
                !result.Succeeded ? ImageObservationStatus.Failed :
                result.OutputTruncated ? ImageObservationStatus.Partial : ImageObservationStatus.Completed;
            var (settledFact, atomicTerminal) = images.PrepareAtomicTerminalSettlement(preparation, status, result.Content);
            await contentRecorder.RecordResultWithMcpTerminalAsync(
                preparation, result, result.ExecutionIncomplete ? null : atomicTerminal, CancellationToken.None)
                .ConfigureAwait(false);
            if (!result.ExecutionIncomplete) record.State = ToolCallExecutionState.ConfirmedResult;
            await images.ApplyConfirmedAtomicTerminalAsync(preparation, settledFact, notify : true).ConfigureAwait(false);
        }
        else
        {
            await recorder.RecordResultAsync(preparation, result, CancellationToken.None).ConfigureAwait(false);
            await FinishMcpImageAsync(preparation, record, result).ConfigureAwait(false);
        }

        NotifyConfirmedToolDelta(record);
        await PublishEventAsync(HostEventKind.ToolFinished, new ToolExecutionOutcome(preparation, result),
                                CancellationToken.None).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        if (!result.Succeeded || result.ExecutionIncomplete)
            throw new InvalidOperationException("MCP image pre-read did not complete. Check the tool result.");
    }

    private ToolResult ProtectImageResult(ToolResult result) =>
        string.IsNullOrWhiteSpace(result.Content) || ImageObservationText.IsUnsafeToolResult(result.Content, IsImageCredential)
            ? result with { Succeeded = false, Content = "MCP image result was empty or contained protected content." }
            : result;

    private async Task RecordImageNotStartedAsync(ToolPreparation preparation, ToolCallRecord record, ToolResult result)
    {
        record.State = ToolCallExecutionState.KnownNotStarted;
        record.NotStartedReason = result.Content;
        if (_recorder is SessionContentRunRecorder contentRecorder && McpImages is not null)
        {
            var (settledFact, atomicTerminal) = McpImages.PrepareAtomicTerminalSettlement(
                preparation, ImageObservationStatus.NotDispatched, result.Content);
            await contentRecorder.RecordNotStartedWithMcpTerminalAsync(
                record.Snapshot(), atomicTerminal, CancellationToken.None).ConfigureAwait(false);
            NotifyConfirmedToolDelta(record);
            await McpImages.ApplyConfirmedAtomicTerminalAsync(preparation, settledFact, notify : true)
                           .ConfigureAwait(false);
        }
        else
        {
            if (_recorder is not null)
            {
                await _recorder.RecordNotStartedAsync(record.Snapshot(), CancellationToken.None).ConfigureAwait(false);
                NotifyConfirmedToolDelta(record);
            }
            if (McpImages is not null)
                await McpImages.FinishAsync(preparation, ImageObservationStatus.NotDispatched, result.Content)
                               .ConfigureAwait(false);
        }
        await PublishEventAsync(HostEventKind.ToolFinished, new ToolExecutionOutcome(preparation, result),
                                CancellationToken.None).ConfigureAwait(false);
    }

    private Task FinishMcpImageAsync(ToolPreparation preparation, ToolCallRecord record, ToolResult result)
    {
        if (!result.ExecutionIncomplete) record.State = ToolCallExecutionState.ConfirmedResult;
        var status = result.ExecutionIncomplete ? ImageObservationStatus.Unknown :
            !result.Succeeded ? ImageObservationStatus.Failed :
            result.OutputTruncated ? ImageObservationStatus.Partial : ImageObservationStatus.Completed;
        return McpImages!.FinishAsync(preparation, status, result.Content);
    }
}
