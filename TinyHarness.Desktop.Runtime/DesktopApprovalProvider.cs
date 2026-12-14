using System.Globalization;
using System.Text;
using TinyHarness.Core.Models.Permissions;
using TinyHarness.Core.Models.Session;
using TinyHarness.Core.Services.Session;
using TinyHarness.Core.Models.Tools;
using TinyHarness.Core.Services.Permissions;

namespace TinyHarness.Desktop.Runtime;

/// <summary>
///     <para>
///         一个会话中等待人工裁决的审批请求；标识只在本次等待有效。
///     </para>
///     <para>
///         One approval request awaiting a human decision in one session; its identifier is valid only for this
///         wait.
///     </para>
/// </summary>
/// <param name="IsExternalCall">
///     <para>本次请求是一次外部 MCP 调用：卡片用独立的标题与类型说明，不把它显示成宿主进程执行。</para>
///     <para>
///         This request is an external MCP call: the card uses its own title and type line instead of presenting it
///         as host-process execution.
///     </para>
/// </param>
public sealed record DesktopApproval(
    string                    Id,
    string                    ToolName,
    string                    Summary,
    string                    Arguments,
    IReadOnlyList<string>     TargetPaths,
    string?                   ExecutionPolicy,
    PermissionLevel           Level,
    IReadOnlyList<GrantScope> AllowedScopes,
    string?                   ReviewerNote          = null,
    AiReviewResult?           Review                = null,
    IReadOnlyList<string>?    DisplayNotes          = null,
    bool                      CanSavePersistentRule = false,
    bool                      IsRuleChange          = false,
    bool                      IsExternalCall        = false)
{
    public bool IsImageObservation => ImagePreviews.Count > 0;
    public IReadOnlyList<DesktopImageApprovalPreview> ImagePreviews { get; internal init; } = [];
}

public sealed class DesktopImageApprovalPreview
{
    private readonly Func<bool> _isPending;

    internal DesktopImageApprovalPreview(string label, ReadOnlyMemory<byte> bytes, Func<bool> isPending)
    {
        Label = label;
        Bytes = bytes;
        _isPending = isPending;
    }

    public string Label { get; }
    internal ReadOnlyMemory<byte> Bytes { get; }
    internal bool IsPending => _isPending();
}

/// <summary>
///     <para>将 Core 审批等待交给桌面；取消或过期的裁决不能批准下一次调用。</para>
///     <para>Bridges Core approval waits to the desktop; cancelled or stale decisions cannot approve a later invocation.</para>
/// </summary>
public sealed class DesktopApprovalProvider(
    Func<DesktopApproval?, ValueTask>? changed,
    Func<string, string>              redact) : IApprovalProvider
{
    private readonly object                                                                          _sync = new();
    private          (DesktopApproval Request, TaskCompletionSource<ApprovalResolution> Completion)? _pending;

    /// <summary>
    ///     <para>发布脱敏审批并等待裁决；取消时撤销该请求，不产生默认允许。</para>
    ///     <para>Publishes a redacted approval and awaits a decision; cancellation withdraws it without a default allow.</para>
    /// </summary>
    public Task<ApprovalResolution> PromptAsync(ApprovalRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        cancellationToken.ThrowIfCancellationRequested();
        if (changed is null)
            return Task.FromResult(ApprovalResolution.Unavailable("No desktop approval channel is available."));

        var preparation = request.Preparation;
        if (preparation.Capability == McpStdioLaunchApprovalRequest.Capability &&
            (redact(preparation.ToolName) != preparation.ToolName || redact(preparation.Summary) != preparation.Summary ||
             preparation.TargetPaths.Any(path => redact(path) != path) ||
             request.DisplayNotes?.Any(note => redact(note) != note) == true))
            return Task.FromResult(ApprovalResolution.Unavailable("The MCP launch details could not be displayed safely."));

        var pending = new DesktopApproval(
                                          Guid.NewGuid().ToString("N"),
                                          redact(request.Preparation.ToolName),
                                          redact(request.Preparation.Summary),
                                          redact(request.Preparation.Arguments.ToJsonString()),
                                          request.Preparation.TargetPaths.Select(redact).ToArray(),
                                          request.Preparation.ExecutionPolicy is { } policy ? redact(policy) : null,
                                          request.Level,
                                          request.AllowedScopes,
                                          request.ReviewerNote is { } note ? redact(note) : null,
                                          request.Review,
                                          request.DisplayNotes?.Select(redact).ToArray(),
                                          request.CanSavePersistentRule,
                                          request.IsRuleChange,
                                          request.IsExternalCall);
        return PromptAsync(changed, pending, cancellationToken);
    }

    /// <summary>
    ///     <para>显示冻结的视觉请求，仅接受单次批准。无法完整显示或取得答复时报告审批不可用。</para>
    ///     <para>Shows the frozen vision request and accepts only one-time approval. Reports when presentation or a reply is unavailable.</para>
    /// </summary>
    internal async Task<bool> PromptImageObservationAsync(ImageObservationApproval request, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var target = $"{request.Target.Profile} / {request.Target.Id}\n{request.Endpoint} · {request.Api}";
        var text = request.Text;
        if (changed is null ||
            request.Images.IsDefaultOrEmpty ||
            !CanShowLine(request.Target.Profile) ||
            !CanShowLine(request.Target.Id) ||
            !CanShowLine(request.Endpoint) ||
            !CanShow(target) ||
            request.Images.Any(image => image.Bytes.IsEmpty || image.Bytes.Length != image.Attachment.ByteLength ||
                                        !CanShowLine(image.Attachment.MimeType)) ||
            !CanShow(text))
            throw new ImageObservationApprovalUnavailableException("The desktop cannot present the full image request safely.");

        var id = Guid.NewGuid().ToString("N");
        bool IsPending()
        {
            lock (_sync)
                return !cancellationToken.IsCancellationRequested &&
                       _pending is { } approval && approval.Request.Id == id && !approval.Completion.Task.IsCompleted;
        }

        var images = request.Images.Select(image =>
        {
            var item = image.Attachment;
            return new DesktopImageApprovalPreview(
                $"{item.Label} · {image.InputId:N} · {item.Width} × {item.Height} · {item.MimeType} · {item.ByteLength} 字节",
                image.Bytes, IsPending);
        }).ToArray();
        var pending = new DesktopApproval(id, request.IsPreRead ? "预读" : "按需读取", target,
                                          text, [], null, PermissionLevel.Level3, [GrantScope.SingleOperation])
        {
            ImagePreviews = Array.AsReadOnly(images)
        };
        ApprovalResolution resolution;
        try
        {
            resolution = await PromptAsync(changed, pending, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            cancellationToken.ThrowIfCancellationRequested();
            throw new ImageObservationApprovalUnavailableException("The desktop image approval could not be displayed.");
        }

        if (resolution.Kind == ApprovalResolutionKind.Denied) return false;
        if (resolution is
        {
            Kind: ApprovalResolutionKind.Granted,
            Scope: GrantScope.SingleOperation,
            SavePersistentRuleMatch: null
        }) return true;
        throw new ImageObservationApprovalUnavailableException("The desktop image approval channel could not obtain a valid reply.");
    }

    private bool CanShow(string value)
    {
        if (redact(value) != value) return false;
        for (var index = 0; index < value.Length;)
        {
            if (!Rune.TryGetRuneAt(value, index, out var rune)) return false;
            if (rune.Value == '\r' && index + 1 < value.Length && value[index + 1] == '\n')
            {
                index += 2;
                continue;
            }

            if (rune.Value is not ('\n' or '\t') &&
                Rune.GetUnicodeCategory(rune) is UnicodeCategory.Control or UnicodeCategory.Format or
                                                 UnicodeCategory.LineSeparator or UnicodeCategory.ParagraphSeparator)
                return false;
            index += rune.Utf16SequenceLength;
        }

        return true;
    }

    private bool CanShowLine(string value) =>
        !string.IsNullOrWhiteSpace(value) && !value.Any(char.IsControl) && CanShow(value);

    private Task<ApprovalResolution> PromptAsync(
        Func<DesktopApproval?, ValueTask> notify, DesktopApproval pending, CancellationToken cancellationToken)
    {
        var completion =
            new TaskCompletionSource<ApprovalResolution>(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (_sync)
        {
            if (_pending is not null)
                throw new InvalidOperationException("This session already has a pending approval.");
            _pending = (pending, completion);
        }

        return AwaitAsync(notify, pending, completion, cancellationToken);
    }

    /// <summary>
    ///     <para>等待裁决并在结束后撤销等待；取消使请求失效，不产生默认允许。</para>
    ///     <para>
    ///         Awaits the decision and withdraws the wait afterwards; cancellation voids the request without a default
    ///         allow.
    ///     </para>
    /// </summary>
    private async Task<ApprovalResolution> AwaitAsync(
        Func<DesktopApproval?, ValueTask> notify, DesktopApproval pending, TaskCompletionSource<ApprovalResolution> completion,
        CancellationToken cancellationToken)
    {
        try
        {
            await notify(pending).ConfigureAwait(false);
            var resolution = await completion.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            return resolution;
        }
        finally
        {
            lock (_sync)
            {
                _pending = null;
            }

            await notify(null).ConfigureAwait(false);
        }
    }

    /// <summary>
    ///     <para>只裁决身份匹配且仍待决的审批；过期标识一律不接受。</para>
    ///     <para>Resolves only a matching, still-pending approval; stale identifiers are always rejected.</para>
    /// </summary>
    public bool Respond(string id, ApprovalResolution resolution)
    {
        ArgumentNullException.ThrowIfNull(resolution);
        lock (_sync)
        {
            return _pending is { } pending && pending.Request.Id == id && pending.Completion.TrySetResult(resolution);
        }
    }
}
