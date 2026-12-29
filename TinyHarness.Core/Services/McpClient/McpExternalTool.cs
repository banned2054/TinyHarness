using System.Globalization;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using ModelContextProtocol;
using ModelContextProtocol.Protocol;
using TinyHarness.Core.Models.ChatCompletions;
using TinyHarness.Core.Models.Tools;
using TinyHarness.Core.Services.Permissions;
using TinyHarness.Core.Services.Persistence.ContentStore;
using TinyHarness.Core.Services.Tools;

namespace TinyHarness.Core.Services.McpClient;

/// <summary>
///     <para>
///         一个已登记的外部工具：来源 server 与目的地、登记的原始工具名（派发始终使用它）、发布给模型的名称
///         与声明，以及准备时用来判断“连接与目录是否仍然有效”的配置和目录修订。
///     </para>
///     <para>
///         One registered external tool: its source server and destination, the registered original tool name (always used
///         for dispatch), the name and declaration published to the model, and the configuration and catalog revisions
///         used to decide at preparation time whether the connection and catalog are still current.
///     </para>
/// </summary>
internal sealed record McpToolRegistration
{
    public required string ServerId { get; init; }

    public required Uri Endpoint { get; init; }

    public required McpServerConnection Connection { get; init; }

    public required string OriginalToolName { get; init; }

    public required string ToolName { get; init; }

    public required string Description { get; init; }

    public required JsonObject Schema { get; init; }

    public required string ConfigFingerprint { get; init; }

    public required string CatalogFingerprint { get; init; }
}

/// <summary>
///     <para>一份准备计划的一次性派发许可：只允许尝试发送一次，消费后同一计划不能再派发。</para>
///     <para>
///         The one-shot dispatch permit of one prepared plan: exactly one send attempt is allowed, and the same plan
///         can never dispatch again once it is spent.
///     </para>
/// </summary>
internal sealed class McpDispatchPermit
{
    private int _consumed;

    internal bool TryConsume() => Interlocked.CompareExchange(ref _consumed, 1, 0) == 0;
}

/// <summary>
///     <para>
///         <see cref="McpExternalTool.Prepare" /> 冻结的执行计划：登记项、规范化后的参数、准备时的工作区修订，
///         以及绑定本次派发的一次性许可。执行只消费这份计划，不再解释原始模型参数。
///     </para>
///     <para>
///         The execution plan frozen by <see cref="McpExternalTool.Prepare" />: the registration, the normalized arguments,
///         the workspace revision at preparation, and the one-shot permit bound to this dispatch. Execution consumes only
///         this plan and never reinterprets raw model arguments.
///     </para>
/// </summary>
internal sealed class McpDispatchPlan
{
    internal required McpExternalTool Owner { get; init; }

    internal required McpToolRegistration Registration { get; init; }

    internal required JsonObject Arguments { get; init; }

    internal required long WorkspaceRevision { get; init; }

    internal McpImagePayload? ImagePayload { get; init; }

    internal McpDispatchPermit Permit { get; } = new();
}

/// <summary>
///     <para>
///         外部 MCP 工具对现有 <see cref="ITool" /> 协议的实现。Prepare 只做本地校验并冻结 server、目的地、
///         原始工具名、参数与修订；Execute 复核权限引擎的派发证据、一次性许可与冻结计划，然后只发送一条
///         tools/call，并把 server 的回答转成有界的 <see cref="ToolResult" />。失败按三层区分：未发送、
///         server 报错、已发送但结果未知。
///     </para>
///     <para>
///         The external MCP tool's implementation of the existing <see cref="ITool" /> protocol. Prepare only validates
///         locally and freezes the server, destination, original tool name, arguments and revisions; Execute rechecks the
///         permission engine's dispatch evidence, the one-shot permit and the frozen plan, sends exactly one tools/call,
///         and turns the server's answer into a bounded <see cref="ToolResult" />. Failures fall into three layers: not
///         sent, server-reported error, and sent with an unknown result.
///     </para>
/// </summary>
internal sealed class McpExternalTool : ITool
{
    private const string CredentialBlockReason = "the arguments contain a credential protected by TinyHarness.";

    private const string ExternalEffectNote =
        "external request sent from this computer; the tool runs on that server under its own permissions " +
        "and may change external systems";

    private static readonly JsonSerializerOptions DisplayJson = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    private readonly McpToolProvider     _owner;
    private readonly McpRunToolSet       _run;
    private readonly McpToolRegistration _registration;
    private readonly ExternalCallTarget _target;
    private readonly McpImageToolBinding? _imageBinding;
    private readonly McpImageMapping? _imageMapping;

    public ToolDefinition Definition { get; }

    internal McpExternalTool(McpToolProvider owner, McpRunToolSet run, McpToolRegistration registration,
                             McpImageToolBinding? imageBinding = null, McpImageMapping? imageMapping = null)
    {
        _owner        = owner;
        _run          = run;
        _registration = registration;
        _imageBinding = imageBinding;
        _imageMapping = imageMapping;
        _target       = new ExternalCallTarget(registration.ServerId, registration.OriginalToolName, registration.Endpoint);
        Definition = new ToolDefinition
        {
            Name              = imageBinding?.Definition.Name ?? registration.ToolName,
            Description       = imageBinding?.Definition.Description ?? BuildDescription(registration),
            Parameters        = imageBinding?.Definition.Parameters ?? (JsonObject)registration.Schema.DeepClone(),
            IsImageObservation = imageBinding is not null,
            ValidateExternalMcpArguments = ValidateModelArguments,
            ValidateRawModelArguments = imageBinding is null ? null : ValidateModelArguments,
            ValidateExternalMcpCredentials = RejectCredentialsAtModelBoundary,
            ExternalCallTarget = _target
        };
    }

    /// <summary>
    ///     <para>在模型适配层校验原始参数和已知凭据。</para>
    ///     <para>Validates raw arguments and known credentials at the model adapter.</para>
    /// </summary>
    private void ValidateModelArguments(ChatToolCall call)
    {
        var arguments = McpArguments.Parse(call, _owner.Limits);
        RejectCredentialsAtModelBoundary(call);
        _imageBinding?.ValidateArguments(arguments);
    }

    private void RejectCredentialsAtModelBoundary(ChatToolCall call) =>
        RejectProtectedCredentials(call.ArgumentsJson, "MCP call refused at the model boundary because ");

    private void RejectProtectedCredentials(string argumentsJson, string refusalPrefix)
    {
        if (string.IsNullOrEmpty(argumentsJson)) return;

        using var document = JsonDocument.Parse(argumentsJson);
        if (_run.ContainsArgumentCredential(document.RootElement))
            throw new InvalidDataException(refusalPrefix + CredentialBlockReason);
    }

    /// <summary>
    ///     <para>
    ///         解析并冻结一次调用：参数必须是大小与深度受限、不含重复键的 JSON 对象，保留数组、数字、布尔、
    ///         对象与显式 null；业务校验留给 MCP server。含有受保护凭据的参数不能安全展示，拒绝准备。
    ///     </para>
    ///     <para>
    ///         Parses and freezes one call: the arguments must be a JSON object within the size and depth limits and
    ///         without duplicate keys, preserving arrays, numbers, booleans, objects and explicit nulls; business validation
    ///         stays with the MCP server. Arguments containing protected credentials cannot be displayed safely and are
    ///         refused at preparation.
    ///     </para>
    /// </summary>
    public ToolPreparation Prepare(ChatToolCall call)
    {
        var arguments = McpArguments.Parse(call, _owner.Limits);
        var argumentsJson = arguments.ToJsonString();
        RejectProtectedCredentials(argumentsJson, "MCP call refused at preparation because ");
        McpImagePayload? images = null;
        if (_imageBinding is not null)
        {
            _imageBinding.ValidateArguments(arguments);
            var selected = _imageBinding.Prepare(arguments);
            if (_imageMapping is null || selected.Mapping != _imageMapping.Name)
                throw new InvalidDataException("The selected MCP image mapping does not match the discovered tool.");
            images = _imageMapping.Freeze(selected.Question, selected.Images, selected.ReadOriginal);
            using var question = JsonDocument.Parse(JsonValue.Create(images.Question)!.ToJsonString());
            if (_run.ContainsArgumentCredential(question.RootElement) ||
                images.Images.Any(image => _run.ContainsCredential(image.Label)))
                throw new InvalidDataException("MCP image call refused at preparation because " + CredentialBlockReason);
        }

        // 目的地取规范化 URI 的 scheme、主机与路径；已校验的 URL 不含 userinfo、查询串与片段。
        var endpoint = _registration.Endpoint.GetLeftPart(UriPartial.Path);
        var transport = _registration.Connection.Endpoint.Scheme == "stdio" ? "stdio" : "streamable-http";
        // 会话约束把这次操作绑定到 server、原始工具名、目的地与参数摘要：拒绝记忆据此精确匹配同一操作。
        var constraint = $"mcp.call;server={_registration.ServerId};tool={_registration.OriginalToolName};url={endpoint};" +
                         $"args={McpFingerprint.Of(argumentsJson)}";
        if (images is not null)
            constraint += $";mapping={images.Mapping};question={McpFingerprint.Of(images.Question)};images=" +
                          McpFingerprint.Of(string.Join('\n', images.Images.Select(image =>
                              $"{image.InputId:D}\n{image.Label}\n{image.Attachment.Id:D}\n" +
                              $"{image.Attachment.MimeType}\n{image.Attachment.Sha256}")));
        return new ToolPreparation
        {
            ToolName               = Definition.Name,
            CallId                 = call.Id,
            Arguments              = arguments,
            Capability             = ToolCapabilities.McpCall,
            Summary                = BuildSummary(endpoint, arguments),
            McpImageApproval       = images is null ? null : new McpImageApproval(images.Mapping, images.Question, images.Images),
            RiskLevel              = ToolRiskLevel.Standard,
            SessionConstraint      = constraint,
            SessionGrantConstraint = constraint,
            ExecutionPolicy        = $"transport={transport}"                                   +
                                      $";server={_registration.ServerId}"                    +
                                      $";endpoint={endpoint}"                                +
                                      $";config={_registration.ConfigFingerprint}"           +
                                      $";catalog={_registration.CatalogFingerprint}",
            // 审批展示据这份结构化注记呈现目的地，不解析摘要文本。
            ExternalCallTarget     = _target,
            TargetPaths            = [endpoint],
            ExecutionPlan          = new McpDispatchPlan
            {
                Owner             = this,
                Registration      = _registration,
                Arguments         = (JsonObject)arguments.DeepClone(),
                WorkspaceRevision = _owner.WorkspaceAccess.Revision,
                ImagePayload      = images
            }
        };
    }

    /// <summary>
    ///     <para>
    ///         重读配置后复核整轮，并在补充受理边界内确认冻结计划、工作区与原授权仍有效。
    ///         许可装填成功才从锁外发送一条 tools/call。
    ///     </para>
    ///     <para>
    ///         Rechecks the round after re-reading the configuration, then checks the frozen plan, workspace and
    ///         original authorization at the amendment boundary. An armed permit allows one tools/call outside the lock.
    ///     </para>
    /// </summary>
    /// <remarks>
    ///     <para>
    ///         结局分层：复核未过即“未执行”；server 返回结果或 JSON-RPC 错误即“已派发的确定结局”；
    ///         发送之后出现超时、断线、取消、响应无效或超限、自动重发被阻断，一律“结果未知”，返回
    ///         <see cref="ToolResult.ExecutionIncomplete" /> 或抛出 <see cref="ToolExecutionCanceledException" />，
    ///         由既有未知结果路径处理。任何 SDK、HTTP 或协议异常都在这里转成结果，异常报文不外泄。
    ///     </para>
    ///     <para>
    ///         Outcome layers: a failed recheck is "not executed"; a server result or JSON-RPC error is a "confirmed
    ///         outcome after dispatch"; a timeout, disconnect, cancellation, invalid or oversized response or blocked automatic
    ///         re-send after sending is always an "unknown result", returned as
    ///         <see cref="ToolResult.ExecutionIncomplete" /> or thrown as <see cref="ToolExecutionCanceledException" />
    ///         for the existing unknown-result path. Every SDK, HTTP or protocol exception is converted here and its
    ///         text never escapes.
    ///     </para>
    /// </remarks>
    public async Task<ToolResult> ExecuteAsync(ToolPreparation preparation, CancellationToken cancellationToken)
    {
        if (preparation.ExecutionPlan is not McpDispatchPlan plan || !ReferenceEquals(plan.Owner, this))
            return NotExecuted("it has no valid prepared plan.");

        var evidence = DispatchEvidenceScope.CurrentEvidence;
        if (evidence is null || !evidence.Matches(_owner.Permissions, preparation))
            return NotExecuted("it was not dispatched through an authorized permission-engine dispatch.");

        // 一次性派发许可：同一份准备计划只允许尝试一次。
        if (!plan.Permit.TryConsume())
            return NotExecuted("its single dispatch was already used; re-issue the call.");

        if (ValidateWorkspace(plan) is { } workspaceBlock) return NotExecuted(workspaceBlock);

        McpImageArguments? imageArguments = null;
        if (plan.ImagePayload is { } images)
        {
            if (preparation.McpImageApproval is not { } approved ||
                approved.Mapping != images.Mapping ||
                approved.Question != images.Question ||
                !approved.Images.SequenceEqual(images.Images) ||
                preparation.ExternalCallTarget != _target)
                return NotExecuted("the approved image manifest or destination changed.");

            try
            {
                imageArguments = await images.EncodeAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or
                                       InvalidOperationException or SessionContentStoreException)
            {
                return NotExecuted("an approved image could not be verified and encoded.");
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                return NotExecuted("the run was cancelled before the image request was sent.");
            }
        }

        // 普通参数仍来自冻结副本；图片参数仅对 SDK 可见。
        using var document = JsonDocument.Parse(plan.Arguments.ToJsonString());
        var parameters = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        foreach (var property in document.RootElement.EnumerateObject())
            parameters[property.Name] = property.Value.Clone();

        var voided = await ValidateConfigurationAsync(plan, cancellationToken).ConfigureAwait(false);
        if (_imageBinding is not null) await ValidateImageTargetAsync(cancellationToken).ConfigureAwait(false);

        async Task ValidateImageTargetAsync(CancellationToken token)
        {
            if (voided is not null || _imageBinding is null) return;
            try
            {
                if (!await _imageBinding.IsCurrentAsync(token).ConfigureAwait(false))
                    voided = "the selected MCP image mapping or target changed after approval.";
            }
            catch (Exception ex) when (ex is IOException or InvalidOperationException or UnauthorizedAccessException or InvalidDataException)
            {
                voided = "the selected MCP image mapping or target could not be verified.";
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                voided = "the run was cancelled before the image request was sent.";
            }
        }

        async Task RecheckImageDispatchAsync(CancellationToken token)
        {
            // 末次指令检查和等待补充受理期间，原批准的目标可能已被替换。
            await ValidateImageTargetAsync(token).ConfigureAwait(false);
            voided ??= await ValidateConfigurationAsync(plan, token).ConfigureAwait(false);
        }

        var connection    = plan.Registration.Connection;
        var attempt       = new McpDispatchAttempt(imageArguments is null ? null : _owner.Limits.MaxImageRequestBytes);
        var guard         = connection.Guard;
        var blockedBefore = guard.Blocked;

        void ArmIfCurrent()
        {
            voided ??= ValidateWorkspace(plan);
            if (voided is not null) return;
            if (!evidence.IsCurrent)
            {
                voided = "authorization changed after the call was approved; prepare and approve it again.";
                return;
            }

            // 等待审批期间宿主可能登记新密钥，必须在许可装填前再次检查冻结参数。
            if (_run.ContainsArgumentCredential(document.RootElement) ||
                imageArguments is not null && _run.ContainsArgumentCredential(imageArguments.Parameters["question"]) ||
                plan.ImagePayload?.Images.Any(image => _run.ContainsCredential(image.Label)) == true)
            {
                voided = CredentialBlockReason;
                return;
            }

            // 异步重读服务配置期间，宿主也可能切换当前图片目标。
            if (_imageBinding?.MatchesActiveTarget?.Invoke() == false)
            {
                voided = "the selected MCP image mapping or target changed after approval.";
                return;
            }
            guard.Arm(attempt);
        }

        // 这里的阻断须交回主循环结算，不能归入 SDK 发送失败。
        await evidence.RecheckAndCommitAsync(_imageBinding is null ? null : RecheckImageDispatchAsync,
                                             ArmIfCurrent, cancellationToken).ConfigureAwait(false);
        if (voided is not null) return NotExecuted(voided);

        ToolResult result;
        var serverReportedError = false;
        try
        {
            CallToolResult response;
            try
            {
                _run.Report(McpDiagnosticKind.Dispatch, _registration, preparation.CallId,
                            "Dispatching the approved single call to " + _registration.Endpoint + ".");
                // RequestOptions 没有超时，HttpClient.Timeout 在 SSE 响应下只覆盖到响应头：
                // 整次调用的时限只能由链接令牌约束。
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                timeout.CancelAfter(_run.ToolTimeout);
                response = await connection.Client.CallToolAsync(new CallToolRequestParams
                {
                    Name      = _registration.OriginalToolName,
                    Arguments = imageArguments?.Parameters ?? parameters
                }, timeout.Token).ConfigureAwait(false);
            }
            finally
            {
                // 调用结束或取消后，SDK 迟到的重发不得再借用尚未使用的许可。
                guard.Disarm(attempt);
            }

            serverReportedError = response.IsError == true;
            var limit = _owner.Limits.MaxResultCharacters;
            if (_imageBinding?.ResultCharacterLimit is { } observationLimit) limit = Math.Min(limit, observationLimit);
            result = McpResultFormatter.Format(_target, response, connection.Credentials, limit, imageArguments);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            return ClassifyFailure(ex, preparation.CallId, attempt, guard.Blocked - blockedBefore, cancellationToken);
        }

        _run.Report(McpDiagnosticKind.Outcome, _registration, preparation.CallId,
                    result.Succeeded ? "succeeded" : serverReportedError ? "dispatched once; the server reported an error (isError)" :
                    "dispatched once; the image result was rejected");
        return result;
    }

    private string? ValidateWorkspace(McpDispatchPlan plan)
    {
        var access = _owner.WorkspaceAccess;
        if (!plan.Registration.Connection.IsOpen)
            return "the connection to its MCP server was closed; re-issue the call.";

        return access.IsReadOnly || access.Revision != plan.WorkspaceRevision
            ? "workspace access changed after the call was prepared; prepare and approve it again."
            : null;
    }

    /// <summary>
    ///     <para>
    ///         派发前重读用户配置：server 被禁用、被删除或连接设置有任何变化，旧准备计划即作废。
    ///         配置读取失败或被取消同样按未发送处理，不跳过这次复核。
    ///     </para>
    ///     <para>
    ///         Re-reads the user config before dispatch: once the server is disabled, removed or its connection settings
    ///         changed in any way, the older prepared plan is void. A failed or cancelled config read is treated as not
    ///         sent as well, never as a reason to skip this recheck.
    ///     </para>
    /// </summary>
    private async Task<string?> ValidateConfigurationAsync(McpDispatchPlan plan, CancellationToken cancellationToken)
    {
        McpSettingsSnapshot snapshot;
        try
        {
            snapshot = await _owner.Settings.GetAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return "the run was cancelled before the MCP request was sent.";
        }
        catch (Exception ex)
        {
            return "the user config could not be re-read (" + ex.GetType().Name + "); re-issue the call.";
        }

        if (snapshot.LoadError is not null)
            return $"the user config could not be re-read ({snapshot.LoadError}); re-issue the call.";

        return snapshot.Settings.Servers.TryGetValue(_registration.ServerId, out var current) &&
               current.Enabled                                                       &&
               McpFingerprint.Of(McpToolProvider.ConfigIdentity(current)) == _registration.ConfigFingerprint
            ? null
            : "the MCP server configuration changed after the call was approved; re-issue the call.";
    }

    /// <summary>
    ///     <para>
    ///         把派发与结果解析阶段的异常归入故障分层：发送前失败是“未执行”；发送后的取消沿用
    ///         <see cref="ToolExecutionCanceledException" />；server 的 JSON-RPC 错误是“已派发的确定失败”；
    ///         其余一律“结果未知”。
    ///     </para>
    ///     <para>
    ///         Classifies dispatch and result decoding failures: a failure before sending is "not executed";
    ///         a cancellation after sending keeps <see cref="ToolExecutionCanceledException" />; a JSON-RPC error from
    ///         the server is a "confirmed failure after dispatch"; everything else is an "unknown result".
    ///     </para>
    /// </summary>
    private ToolResult ClassifyFailure(
        Exception failure, string callId, McpDispatchAttempt attempt, int blockedResends, CancellationToken cancellationToken)
    {
        if (McpFailures.Contains<OperationCanceledException>(failure))
        {
            var callerCancelled = cancellationToken.IsCancellationRequested;
            if (!attempt.Attempted)
                return NotExecuted(callerCancelled
                                       ? "the run was cancelled before the MCP request was sent."
                                       : "the request timed out before it could be sent.",
                                   timedOut : !callerCancelled);

            if (callerCancelled)
            {
                _run.Report(McpDiagnosticKind.Outcome, _registration, callId, "unknown result (cancelled after sending)");
                throw new ToolExecutionCanceledException(
                    Unknown("cancelled while waiting for the MCP server's answer"), cancellationToken, failure);
            }

            return OutcomeUnknown(callId,
                                  Unknown("it timed out after " + FormatTimeout(_run.ToolTimeout) +
                                          " while waiting for the server's answer", timedOut : true),
                                  "unknown result (timed out after sending)");
        }

        if (!attempt.Attempted && McpFailures.Contains<McpImageRequestTooLargeException>(failure))
            return NotExecuted("the encoded image request exceeds the transport limit.");

        if (!attempt.Attempted)
            return NotExecuted("the request could not be sent (" + McpFailures.Describe(failure) + ").");

        if (blockedResends > 0)
            return OutcomeUnknown(callId,
                                  Unknown("the server asked for additional input (input_required) instead of a result; " +
                                          "TinyHarness does not answer such requests and blocked the automatic re-send"),
                                  "unknown result (input_required; automatic re-send blocked)");

        if (McpFailures.Contains<McpResponseTooLargeException>(failure))
            return OutcomeUnknown(callId,
                                  Unknown("the server's response exceeded the transport limit of " +
                                          _owner.Limits.MaxTransportResponseBytes + " bytes"),
                                  "unknown result (response over the transport limit)");

        if (failure is McpProtocolException protocolError)
            return new ToolResult
            {
                Succeeded = false,
                Content   = $"MCP tool {McpResultFormatter.Quote(_registration.OriginalToolName)} on server " +
                            $"{McpResultFormatter.Quote(_registration.ServerId)}: the server rejected the tools/call " +
                            $"request with a JSON-RPC error ({protocolError.ErrorCode}). The request was delivered, so " +
                            "the tool may or may not have run there; TinyHarness does not re-send it automatically."
            };

        return OutcomeUnknown(callId, Unknown("the answer could not be obtained or understood (" + McpFailures.Describe(failure) + ")"),
                              "unknown result (" + McpFailures.Describe(failure) + ")");
    }

    private ToolResult OutcomeUnknown(string callId, ToolResult result, string outcome)
    {
        _run.Report(McpDiagnosticKind.Outcome, _registration, callId, outcome);
        return result;
    }

    private ToolResult NotExecuted(string reason, bool timedOut = false)
    {
        _run.Report(McpDiagnosticKind.Outcome, _registration, null, "not sent (" + reason + ")");
        return new ToolResult
        {
            Succeeded = false,
            ConfirmedNotDispatched = _imageBinding is not null,
            TimedOut  = timedOut,
            Content   = $"MCP tool {McpResultFormatter.Quote(_registration.OriginalToolName)} on server " +
                        $"{McpResultFormatter.Quote(_registration.ServerId)} was not executed: {reason}"
        };
    }

    private ToolResult Unknown(string reason, bool timedOut = false) => new()
    {
        Succeeded           = false,
        ExecutionIncomplete = true,
        TimedOut            = timedOut,
        Content             = $"MCP tool {McpResultFormatter.Quote(_registration.OriginalToolName)} on server " +
                              $"{McpResultFormatter.Quote(_registration.ServerId)} at {_registration.Endpoint}: the " +
                              $"tools/call request was sent, but its result is unknown ({reason}). TinyHarness never " +
                              "re-sends a tool call automatically. The tool may have run on that server; check the " +
                              "external service before retrying."
    };

    /// <summary>
    ///     <para>把时限写成不带尾随零的秒数，供结果文本使用。</para>
    ///     <para>Writes a timeout as seconds without trailing zeros for result text.</para>
    /// </summary>
    private static string FormatTimeout(TimeSpan timeout) =>
        timeout.TotalSeconds.ToString("0.###", CultureInfo.InvariantCulture) + "s";

    private string BuildSummary(string endpoint, JsonObject arguments) =>
        "mcp call: server " + McpResultFormatter.Quote(_registration.ServerId)       +
        " tool "           + McpResultFormatter.Quote(_registration.OriginalToolName) +
        " -> "             + endpoint                                             +
        $" ({ExternalEffectNote}) arguments: " + arguments.ToJsonString(DisplayJson);

    private static string BuildDescription(McpToolRegistration registration) =>
        $"[MCP server {registration.ServerId}; original tool name {registration.OriginalToolName}] " +
        "External tool: calling it sends the arguments to that server and needs the user's approval for this " +
        "single call. " + registration.Description;
}

/// <summary>
///     <para>
///         工具调用参数的严格解析：空串视为空对象；非对象 JSON、重复键、超限体积与超限深度一律拒绝。
///         JsonNode 延迟构建属性字典，重复键只有遍历整棵树时才会暴露，所以解析后立即物化每个节点。
///     </para>
///     <para>
///         Strict parsing of tool call arguments: an empty string is an empty object; non-object JSON, duplicate keys,
///         oversize payloads and excess depth are all refused. JsonNode materializes property dictionaries lazily and a
///         duplicate key only surfaces when the whole tree is walked, so every node is materialized right after parsing.
///     </para>
/// </summary>
internal static class McpArguments
{
    internal static JsonObject Parse(ChatToolCall call, McpClientLimits limits)
    {
        if (string.IsNullOrEmpty(call.ArgumentsJson)) return new JsonObject();

        if (Encoding.UTF8.GetByteCount(call.ArgumentsJson) > limits.MaxArgumentBytes)
            throw new InvalidDataException($"MCP tool '{call.FunctionName}' arguments exceed the " +
                                           $"{limits.MaxArgumentBytes}-byte limit; the call was not prepared.");

        JsonNode? node;
        try
        {
            node = JsonNode.Parse(call.ArgumentsJson);
        }
        catch (JsonException ex)
        {
            throw new InvalidDataException($"MCP tool '{call.FunctionName}' arguments are not valid JSON.", ex);
        }

        if (node is not JsonObject arguments)
            throw new InvalidDataException($"MCP tool '{call.FunctionName}' arguments were not a JSON object.");

        try
        {
            Materialize(arguments, 1, limits.MaxJsonDepth);
        }
        catch (ArgumentException ex)
        {
            throw new InvalidDataException($"MCP tool '{call.FunctionName}' arguments contain a duplicate JSON key.", ex);
        }

        return arguments;
    }

    private static void Materialize(JsonNode node, int depth, int maximumDepth)
    {
        if (depth > maximumDepth)
            throw new InvalidDataException($"MCP call arguments exceed the JSON depth limit of {maximumDepth}.");

        switch (node)
        {
            case JsonObject objectNode :
                _ = objectNode.Count;
                foreach (var (_, child) in objectNode)
                    if (child is not null) Materialize(child, depth + 1, maximumDepth);
                break;
            case JsonArray arrayNode :
                _ = arrayNode.Count;
                foreach (var child in arrayNode)
                    if (child is not null) Materialize(child, depth + 1, maximumDepth);
                break;
        }
    }
}
