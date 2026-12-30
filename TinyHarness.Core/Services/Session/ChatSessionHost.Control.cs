using System.Text.Json;
using TinyHarness.Core.Models.ChatCompletions;
using TinyHarness.Core.Models.Persistence;
using TinyHarness.Core.Models.Session;
using TinyHarness.Core.Services.Agent;
using TinyHarness.Core.Services.ChatCompletions;
using TinyHarness.Core.Services.Context;
using TinyHarness.Core.Services.Persistence;
using TinyHarness.Core.Services.Persistence.ContentStore;

namespace TinyHarness.Core.Services.Session;

public sealed partial class ChatSessionHost
{
    private SessionRunControl? _activeControl;

    /// <summary>
    ///     <para>是否已请求暂停；真正到达暂停边界由 RunControlChanged 事件确认。</para>
    ///     <para>Whether pause is requested; RunControlChanged confirms arrival at a paused boundary.</para>
    /// </summary>
    public bool PauseRequested => Volatile.Read(ref _activeControl)?.IsPaused == true;

    /// <summary>
    ///     <para>请求当前运行在下一模型或工具边界暂停；不打断正在执行的工具。</para>
    ///     <para>Requests a pause at the next model or tool boundary without interrupting an executing tool.</para>
    /// </summary>
    public bool RequestPause() => Volatile.Read(ref _activeControl)?.Pause() == true;

    /// <summary>
    ///     <para>继续当前暂停的运行；保留原审批和隔离检查。</para>
    ///     <para>Resumes the paused run while retaining normal approval and isolation checks.</para>
    /// </summary>
    public bool ResumeRun() => Volatile.Read(ref _activeControl)?.Resume() == true;

    /// <summary>
    ///     <para>取消当前运行并复用既有清理；此方法不表示进程已清理完毕。</para>
    ///     <para>Cancels the active run using existing cleanup; returning does not confirm process cleanup.</para>
    /// </summary>
    public bool CancelRun() => Volatile.Read(ref _activeControl)?.Cancel() == true;

    /// <summary>
    ///     <para>可靠记录运行中的补充原话，再送入有界队列；尚未生效的输入不会在重启时自动发送。</para>
    ///     <para>Durably records an amendment before bounded enqueue; unapplied input is never automatically sent on restart.</para>
    /// </summary>
    public Task<RunAmendment> QueueAmendmentAsync(string text, CancellationToken cancellationToken) =>
        QueueAmendmentCoreAsync(text, null, cancellationToken);

    internal Task<RunAmendment> QueueAmendmentAsync(PreparedUserImageInput images, CancellationToken cancellationToken) =>
        QueueAmendmentCoreAsync(images.Input.ValidateAndGetText(), images, cancellationToken);

    private async Task<RunAmendment> QueueAmendmentCoreAsync(
        string text, PreparedUserImageInput? images, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(text);
        var control = Volatile.Read(ref _activeControl)
                   ?? throw new InvalidOperationException("No active run; submit a new turn.");
        var amendmentId = Guid.NewGuid().ToString("N");
        var supportsImages = _sessionWriter is SessionStoreWriter or IIncrementalSessionStoreWriter;
        SessionImageInputFact? imageInput = null;
        if (images is not null)
        {
            if (control.ImageAvailability is not { IsAvailable: true } || !supportsImages)
                throw new InvalidOperationException(control.ImageAvailability?.Message ?? "The active run cannot accept images.");
            if (control.ImageAvailability.Route == ImageInputRoute.Native)
                UserImageRequestProjection.ValidateImageBytes([images.Input]);
            imageInput = new SessionImageInputFact(SessionImageInputFact.SchemaName, control.Run.TurnId, amendmentId,
                                                  control.Run.ModelSelection!.ContinuationEpoch, images.Input);
        }

        var amendment = new RunAmendment
        {
            Id           = amendmentId,
            TurnId       = control.Run.TurnId,
            RunId        = control.Run.Id,
            Text         = text,
            DisplayText  = text,
            ImageInputId = imageInput?.Input.Id,
            ImageInput   = imageInput
        };
        amendment.Validate();
        await control.EnqueueAsync(amendment, async () =>
        {
            if (_sessionWriter is not null)
            {
                var records = new List<SessionLogRecord>();
                IReadOnlyList<Guid> newOriginals = [];
                IReadOnlyList<SessionLogRecord> appended;
                try
                {
                    if (images is not null && imageInput is not null)
                    {
                        EnsureImageInputIsNew(images.Input.Id);
                        newOriginals = _sessionWriter switch
                        {
                            SessionStoreWriter legacyImageWriter =>
                                await legacyImageWriter.SaveImagesAsync(images, cancellationToken).ConfigureAwait(false),
                            IIncrementalSessionStoreWriter incrementalImageWriter =>
                                await incrementalImageWriter.SaveImagesAsync(images, cancellationToken).ConfigureAwait(false),
                            _ => throw new InvalidOperationException("The active run cannot accept images.")
                        };
                        records.Add(imageInput.ToRecord());
                    }
                    records.Add(AmendmentRecord(amendment));
                    if (control.AmendmentHistoryReady)
                        records.Add(UserHistoryRecord(control.Run, amendment.DisplayText, imageInput?.Input));
                    appended = await _sessionWriter.AppendRecordsAsync(records, cancellationToken).ConfigureAwait(false);
                }
                catch (Exception ex) when (supportsImages && newOriginals.Count > 0)
                {
                    if (_sessionWriter is SessionStoreWriter legacyImageWriter)
                        await legacyImageWriter.RollbackNewImagesAsync(newOriginals, ex).ConfigureAwait(false);
                    else if (_sessionWriter is IIncrementalSessionStoreWriter incrementalImageWriter)
                        await incrementalImageWriter.RollbackNewImagesAsync(newOriginals, ex).ConfigureAwait(false);
                    throw;
                }

                RecordUserHistory(control, appended);
            }

            Session.RecordAmendment(amendment);
        }, cancellationToken).ConfigureAwait(false);
        return amendment;
    }

    private SessionRunControl CreateRunControl(SessionRun run, CancellationToken cancellationToken) =>
        new(run, ApplyAmendmentAsync, cancellationToken,
            deferAmendmentHistory : _sessionWriter is (SessionStoreWriter or IIncrementalSessionStoreWriter) && _recorderFactory is null,
            persistenceFailure : GetRunPersistenceFailure);

    private string? GetRunPersistenceFailure()
    {
        if (_sessionWriter is not { IsHealthy: false } writer) return null;
        return PersistenceWarning = writer.WriteFailure ?? "The session journal is unhealthy.";
    }

    private Task OpenAmendmentHistoryAsync(
        SessionRunControl control, string? initialInput, CancellationToken cancellationToken,
        UserImageInput? initialImages = null) =>
        control.OpenAmendmentHistoryAsync(async amendments =>
        {
            var records = new List<SessionLogRecord>();
            if (initialInput is not null) records.Add(UserHistoryRecord(control.Run, initialInput, initialImages));
            records.AddRange(amendments.Select(amendment =>
                UserHistoryRecord(control.Run, amendment.DisplayText, amendment.ImageInput?.Input, amendment.Id)));
            if (records.Count == 0) return;
            var appended = await _sessionWriter!.AppendRecordsAsync(records, cancellationToken).ConfigureAwait(false);
            RecordUserHistory(control, appended);
        }, cancellationToken);

    private static void RecordUserHistory(SessionRunControl control, IReadOnlyList<SessionLogRecord> appended)
    {
        foreach (var record in appended)
        {
            if (record.Kind != "history") continue;
            var item = record.Payload.Deserialize(SessionHistoryJsonContext.Default.SessionHistoryItem)!;
            control.RecordHistory(item.WithImageInputDisplayId());
        }
    }

    private async Task PublishRemainingUserHistoryAsync(SessionRunControl control, RunEventCorrelator? events)
    {
        if (events is null) return;
        foreach (var item in control.DrainHistory())
        {
            try
            {
                await events.PublishHistoryItemAsync(item, CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                var message = _eventRedactor?.Redact(ex.Message) ?? ex.Message;
                DisplayWarning = $"Live history display failed: {message}";
            }
        }
    }

    private SessionLogRecord UserHistoryRecord(SessionRun run, string text, UserImageInput? images = null,
                                               string? amendmentId = null) =>
        new(string.Empty, "history", JsonSerializer.SerializeToElement(new SessionHistoryItem
        {
            Id = _sessionWriter is IIncrementalSessionStoreWriter
                ? images is not null ? SessionHistoryItem.ImageInputDisplayId(Session.Id, images.Id)
                : amendmentId is null ? $"{Session.Id}:turn:{run.TurnId}:user" : $"{Session.Id}:amend:{amendmentId}"
                : string.Empty,
            SessionId = Session.Id, TurnId = run.TurnId, RunId = run.Id,
            Kind = SessionHistoryKind.User, Text = text, ImageInput = images
        }, SessionHistoryJsonContext.Default.SessionHistoryItem));

    private static SessionLogRecord AmendmentRecord(RunAmendment amendment) =>
        new(string.Empty, "run-amendment",
            JsonSerializer.SerializeToElement(amendment, SessionLogJsonContext.Default.RunAmendment));

    private async Task ApplyAmendmentAsync(RunAmendment amendment, CancellationToken cancellationToken)
    {
        ChatHistoryInvariants.EnsureCompleteToolGroups(_context.Messages);
        var control = _activeControl!;
        control.CheckPersistence();
        var message = ChatMessage.User(amendment.Text) with { ImageInput = amendment.ImageInput };
        if (amendment.ImageInput is not null && _context.ImageProjection is { } projection)
        {
            _context.ValidateImageAdmission(message, projection, _systemPrompt, control.ModelTools,
                                            AgentLoop.BuildPermissionNotice(_permissions, RecordedApprovalMode()));
        }

        var index   = _context.Messages.Count;
        var applied = amendment with { CanonicalMessageIndex = index };
        _context.Append(message);
        try
        {
            if (_sessionWriter is not null)
                await _sessionWriter
                     .CommitControlAsync(Session, _context, [AmendmentRecord(applied)], cancellationToken)
                     .ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _context.TruncateToMessageCount(index);
            PersistenceWarning = ex.Message;
            throw new
                InvalidOperationException("The amendment was not reliably applied; no further work was dispatched.",
                                          ex);
        }

        Session.RecordAmendment(applied);
        if (_context.ImageProjection is { } images)
            control.SetImageAdmissionFloor(_context.MinimumEncodedImageBytes(images, _systemPrompt));
        // 用户补充生效：撤销全部活动授权；显式拒绝与中断检查保留。
        _permissions?.RevokeGrants();
    }

    private ConversationContext CompleteContextSnapshot()
    {
        var boundary = ChatHistoryInvariants.LastCompleteBoundary(_context.Messages);
        if (boundary < 0) throw new InvalidDataException("No complete conversation boundary is available.");
        var position = _context.Position;
        var snapshot = new ConversationContext(_context.CheckpointOptions)
        {
            DerivedContentCredentialGuard = _context.ContainsDerivedContentCredential
        };
        snapshot.Restore(_context.Messages.Take(boundary).ToArray(), _context.State, position.HasState,
                         position.FoldStartMessageIndex, position.FoldEndMessageIndex,
                         _context.CheckpointModelSelectionRevision);
        snapshot.RestoreProjectInstructions(RetainedInstructionRecords(boundary));
        snapshot.BindModel(Session.ModelSelection!);
        return snapshot;
    }
}
