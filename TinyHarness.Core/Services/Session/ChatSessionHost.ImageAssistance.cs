using TinyHarness.Core.Exceptions;
using TinyHarness.Core.Models.ChatCompletions;
using TinyHarness.Core.Models.Configuration;
using TinyHarness.Core.Models.Persistence;
using TinyHarness.Core.Models.Session;
using TinyHarness.Core.Services.Agent;
using TinyHarness.Core.Services.ChatCompletions;
using TinyHarness.Core.Services.ChatCompletions.Configuration;
using TinyHarness.Core.Services.McpClient;
using TinyHarness.Core.Services.Persistence;
using TinyHarness.Core.Services.Persistence.ContentStore;
using TinyHarness.Core.Services.Runtime;

namespace TinyHarness.Core.Services.Session;

public sealed partial class ChatSessionHost
{
    private ImageAssistanceConfiguration? _imageAssistance;
    internal Func<UserProfile, UserProfileModel, IChatCompletionClient>? CreateImageClientForTests { get; set; }

    /// <summary>
    ///     <para>为后续运行设置可信图片目标和外发确认；活动运行保留自己的快照。</para>
    ///     <para>Sets trusted image targeting and outbound confirmation for future runs; an active run retains its snapshot.</para>
    /// </summary>
    internal void ConfigureImageAssistance(
        UserConfig user, Func<ImageObservationApproval, CancellationToken, Task<bool>>? confirm,
        ICredentialStore? credentials = null, Func<string, IDisposable>? registerScopedSecret = null) =>
        Volatile.Write(ref _imageAssistance, new ImageAssistanceConfiguration(user, confirm,
                                                                               credentials ?? new WindowsCredentialStore(),
                                                                               registerScopedSecret));

    /// <summary>
    ///     <para>报告当前输入可走的路径，补充输入以活动运行的能力为准。</para>
    ///     <para>Reports the available input route, with amendments governed by the active run.</para>
    /// </summary>
    internal ImageInputAvailability GetImageInputAvailability(bool isAmendment = false)
    {
        var active = isAmendment ? Volatile.Read(ref _activeControl) : null;
        if (active?.ImageAvailability is { } availability) return availability;
        if (isAmendment) return new(ImageInputRoute.Unavailable, "No active run can accept image amendments.");
        if (_sessionWriter is not SessionStoreWriter and not IIncrementalSessionStoreWriter)
            return new(ImageInputRoute.Unavailable, "Image input requires a persistent session.");
        if (SupportsImageInput) return new(ImageInputRoute.Native, "Images are read by the current model.");
        return ResolveImageAssistance(Volatile.Read(ref _imageAssistance), out _);
    }

    /// <summary>
    ///     <para>只用目录声明计算辅助路径，供宿主显示草稿提示。</para>
    ///     <para>Uses catalog declarations alone to describe the auxiliary route for draft presentation.</para>
    /// </summary>
    internal static ImageInputAvailability DescribeImageAssistance(UserConfig? user)
    {
        var image = user?.Settings?.Media?.Image;
        if (image?.ConfigurationError is { } error) return new(ImageInputRoute.Unavailable, error);
        if (image is null || image.Backend == ImageAssistanceBackend.Disabled)
            return new(ImageInputRoute.Unavailable, "The current model cannot read images and image assistance is disabled.");
        if (image.Backend == ImageAssistanceBackend.Mcp)
        {
            if (image.Model is not null ||
                !Enum.IsDefined(image.Timing) ||
                image.Mcp is not { Mapping: "image-v1" or "images-v1" } mcp ||
                string.IsNullOrWhiteSpace(mcp.ServerId) ||
                string.IsNullOrWhiteSpace(mcp.Tool) ||
                user!.Settings?.McpServers?.Servers.TryGetValue(mcp.ServerId, out var server) != true ||
                server is not { Enabled: true } ||
                server.Id != mcp.ServerId ||
                !server.AllowedTools.Contains(mcp.Tool, StringComparer.Ordinal))
                return new(ImageInputRoute.Unavailable, "The selected MCP image server, allowed tool or mapping is unavailable.");
            var route = image.Timing == ImageAssistanceTiming.PreRead ? ImageInputRoute.PreRead : ImageInputRoute.OnDemand;
            return new(route, $"MCP {mcp.ServerId}/{mcp.Tool} requires discovery and human approval for each image request.",
                       McpTarget: mcp);
        }
        if (image.Backend != ImageAssistanceBackend.Model ||
            image.Mcp is not null ||
            !Enum.IsDefined(image.Timing) ||
            image.Model is not { } target ||
            ModelCatalogLookup.FindByName(user!.Profiles, target.Profile, target.Id) is not { } entry ||
            !entry.Model.SupportsImageInput)
            return new(ImageInputRoute.Unavailable, "The selected auxiliary vision model is missing or does not declare image input.");
        if (string.IsNullOrWhiteSpace(entry.Profile.Endpoint))
            return new(ImageInputRoute.Unavailable, "The auxiliary vision provider has no Endpoint configured.");
        if (!IsImageAssistanceEndpointUsable(entry.Profile.Endpoint))
            return new(ImageInputRoute.Unavailable, "The auxiliary vision provider Endpoint is invalid.");
        return image.Timing == ImageAssistanceTiming.PreRead
            ? new(ImageInputRoute.PreRead, "Images will be read before the main model request.", target)
            : new(ImageInputRoute.OnDemand, "The main model can request image inspection; pre-read is also available in settings.", target);
    }

    internal static bool IsImageAssistanceEndpointUsable(string endpoint) =>
        Uri.TryCreate(endpoint, UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https" &&
        string.IsNullOrEmpty(uri.UserInfo) && string.IsNullOrEmpty(uri.Fragment) && string.IsNullOrEmpty(uri.Query);

    private ImageInputAvailability ResolveImageAssistance(
        ImageAssistanceConfiguration? configuration, out FrozenVisionTarget? binding)
    {
        binding = null;
        var availability = DescribeImageAssistance(configuration?.User);
        if (availability.McpTarget is not null)
        {
            if (_mcpTools is null || _permissions is null) return new(ImageInputRoute.Unavailable, "No MCP provider is configured.");
            if (ImageDispatchBlock() is { } reason) return new(ImageInputRoute.Unavailable, reason);
            if (availability.Route == ImageInputRoute.OnDemand &&
                _tools.Keys.Contains(InspectMediaTool.Name, StringComparer.OrdinalIgnoreCase))
                return new(ImageInputRoute.Unavailable, "A tool already uses the name inspect_media.");
            return availability;
        }
        if (availability.Target is not { } target) return availability;
        if (availability.Route == ImageInputRoute.OnDemand && _tools.Keys.Contains(InspectMediaTool.Name, StringComparer.OrdinalIgnoreCase))
            return new(ImageInputRoute.Unavailable,
                       "On-demand image assistance is unavailable because a tool already uses the name inspect_media. Select pre-read to use the auxiliary model.",
                       target);
        if (ImageDispatchBlock() is { } blocked) return new(ImageInputRoute.Unavailable, blocked, target);
        if (configuration!.Confirm is null)
            return new(ImageInputRoute.Unavailable, "This host cannot confirm image disclosure.", target);
        var (profile, model) = ModelCatalogLookup.FindByName(configuration.User.Profiles, target.Profile, target.Id)!.Value;
        try
        {
            var key = ApiKeyReader.Read(profile.ApiKeyEnvironmentVariable, profile.ApiKeyCredentialTarget,
                                       configuration.Credentials, profile.Name);
            if (key is null)
                return new(ImageInputRoute.Unavailable, "The auxiliary vision model credential is missing. Check its provider settings.", target);
            var settings = configuration.User.Settings;
            var route = NetworkRouteResolver.Resolve(settings?.Network, profile.Network);
            binding = new FrozenVisionTarget(profile, model, key, route, settings?.ModelTimeouts, configuration.Credentials,
                                             configuration.Confirm, configuration.RegisterSecret);
            return availability;
        }
        catch (ConfigException)
        {
            return new(ImageInputRoute.Unavailable, "The auxiliary vision model credential is unavailable. Check its provider settings.", target);
        }
    }

    private string? ImageDispatchBlock()
    {
        if (Session.PermissionMigrationPending) return PermissionMigrationBlockNote;
        if (InspectionPending || _permissions?.NonReadOnlyBlockReason is not null)
            return "Image disclosure is blocked pending session inspection.";
        if (_permissions?.DeniesNonReadOnlyCapabilities == true)
            return "Image disclosure is blocked by workspace permissions.";
        return CheckCompositionGuard() ?? GetRunPersistenceFailure();
    }

    private RunImageObservation? CreateImageObservation(
        FrozenVisionTarget? binding, ImageInputAvailability availability,
        SessionRun run, SessionRunControl control, RunBudget budget, RunEventCorrelator? events,
        Func<string, bool>? containsRelatedCredential)
    {
        if (binding is null || _sessionWriter is not (SessionStoreWriter or IIncrementalSessionStoreWriter))
            return null;

        var (profile, model, key, route, timeouts, credentials, confirm, registerScopedSecret) = binding;
        return new RunImageObservation(run.Id, profile, model, availability.Route, budget, _context,
                                       CreateClient, confirm, ReadImageAsync, SaveAsync,
                                       () => ImageDispatchBlock() ?? (availability.Route == ImageInputRoute.OnDemand &&
                                             control.HasAmendments ? "A user amendment invalidated the pending observation." : null),
                                       value => value.Contains(key, StringComparison.Ordinal) ||
                                                _eventRedactor?.ContainsKnownSecret(value) == true ||
                                                containsRelatedCredential?.Invoke(value) == true,
                                       () => CurrentImageUser(run), NetworkRouteResolver.BindingIdentity(route),
                                       (commit, token) => control.TryCommitImageObservationAsync(
                                           availability.Route == ImageInputRoute.OnDemand, commit,
                                           state => events?.PublishAsync(new HostEvent { Kind = HostEventKind.RunControlChanged,
                                               Payload = state }, token) ?? ValueTask.CompletedTask, token),
                                       () => registerScopedSecret?.Invoke(key),
                                       _sessionWriter is IIncrementalSessionStoreWriter visionWriter
                                           ? (visionReq, token) => visionWriter.CommitVisionModelRequestAsync(visionReq, token)
                                           : null);

        IChatCompletionClient CreateClient() =>
            CreateImageClientForTests?.Invoke(profile, model) ??
            ModelClientFactory.CreateCore(model.Id, profile.Endpoint, key, profile.ChatApi,
                                          route, credentials, timeouts, disableRetries: true);

        async Task<byte[]> ReadImageAsync(UserImageAttachment image, CancellationToken token)
        {
            if (BeforeImageReadForTests is { } beforeRead) await beforeRead(image, token).ConfigureAwait(false);
            return _sessionWriter switch
            {
                SessionStoreWriter legacyWriter => await legacyWriter.ReadImageAsync(image, token).ConfigureAwait(false),
                IIncrementalSessionStoreWriter incWriter => await incWriter.ReadImageAsync(image, token).ConfigureAwait(false),
                _ => throw new InvalidOperationException("Image input requires a persistent session.")
            };
        }

        async Task SaveAsync(SessionImageObservation observation, bool notify, CancellationToken token)
        {
            if (_sessionWriter is SessionStoreWriter legacyWriter)
            {
                await legacyWriter.CommitControlAsync(Session, CompleteContextSnapshot(), [observation.ToRecord()], token)
                                  .ConfigureAwait(false);
            }
            // 派发前已持久化 Unknown。超时或取消时只更新上下文并通知，避免重复提交同一状态。
            else if (_sessionWriter is IIncrementalSessionStoreWriter incWriter &&
                     !(notify && observation.Status == ImageObservationStatus.Unknown))
            {
                await incWriter.CommitHostMcpObservationAsync(
                    run.Id, RunMcpImageObservation.ToContentObservationFact(observation), token)
                    .ConfigureAwait(false);
            }

            _context.SetImageObservation(observation);
            if (events is null || !notify) return;
            await PublishObservationAsync(observation, events).ConfigureAwait(false);
        }
    }

    private RunMcpImageObservation BindMcpImages(
        SessionRun run, UserConfig user, ImageAssistanceMcp target, ImageInputRoute route,
        McpRunToolSet? tools, RunEventCorrelator? events)
    {
        var settings = user.Settings!.Media!.Image!;
        var serverIdentity = McpToolProvider.ConfigIdentity(user.Settings.McpServers!.Servers[target.ServerId]);
        var binding = new RunMcpImageObservation(run.Id, target, route,
            () => CurrentImageUser(run),
            text => tools?.ContainsCredential(text) == true || _eventRedactor?.ContainsKnownSecret(text) == true,
            ReadAsync, IsCurrentAsync, () => Matches(Volatile.Read(ref _imageAssistance)?.User), SaveAsync,
            ApplyConfirmedContextAsync);
        binding.Bind(tools, user.Settings.McpServers.Servers[target.ServerId]);
        return binding;

        async Task<byte[]> ReadAsync(McpImageSelection selected, CancellationToken token)
        {
            if (BeforeImageReadForTests is { } beforeRead) await beforeRead(selected.Attachment, token).ConfigureAwait(false);
            return _sessionWriter switch
            {
                SessionStoreWriter legacyWriter => await legacyWriter.ReadImageAsync(selected.Attachment, token).ConfigureAwait(false),
                IIncrementalSessionStoreWriter incWriter => await incWriter.ReadImageAsync(selected.Attachment, token).ConfigureAwait(false),
                _ => throw new InvalidOperationException("Image input requires a persistent session.")
            };
        }

        bool Matches(UserConfig? current) =>
            current?.Settings?.Media?.Image is { Backend: ImageAssistanceBackend.Mcp, ConfigurationError: null } image &&
            image.Mcp == target && image.Timing == settings.Timing && image.Model is null &&
            current.Settings.McpServers?.Servers.TryGetValue(target.ServerId, out var server) == true &&
            server.Enabled && McpToolProvider.ConfigIdentity(server) == serverIdentity;

        async Task<bool> IsCurrentAsync(CancellationToken token)
        {
            if (user.ImageSettingsSourcePath is { } path)
            {
                try
                {
                    var current = await UserConfigStore.LoadAsync(path, token, strictFileAccess: true).ConfigureAwait(false);
                    if (!Matches(current)) return false;
                }
                catch (ConfigException)
                {
                    return false;
                }
            }
            return ImageDispatchBlock() is null && Matches(Volatile.Read(ref _imageAssistance)?.User);
        }

        async Task SaveAsync(SessionImageObservation observation, bool notify, CancellationToken token)
        {
            // 工具状态由执行检查点和终态日志维护，此处只追加观察，避免回写旧快照。
            if (_sessionWriter is SessionStoreWriter legacyWriter)
            {
                await legacyWriter.AppendRecordsAsync([observation.ToRecord()], token).ConfigureAwait(false);
            }
            else if (_sessionWriter is IIncrementalSessionStoreWriter incWriter)
            {
                await incWriter.CommitHostMcpObservationAsync(
                    run.Id, RunMcpImageObservation.ToContentObservationFact(observation), token)
                    .ConfigureAwait(false);
            }

            await ApplyConfirmedContextAsync(observation, notify, token).ConfigureAwait(false);
        }

        async Task ApplyConfirmedContextAsync(SessionImageObservation observation, bool notify, CancellationToken token)
        {
            _context.SetImageObservation(observation);
            if (events is null || !notify) return;
            await PublishObservationAsync(observation, events).ConfigureAwait(false);
        }
    }

    private ChatMessage CurrentImageUser(SessionRun run)
    {
        if (Session.Amendments.LastOrDefault(amendment =>
                amendment.RunId == run.Id && amendment.CanonicalMessageIndex.HasValue)?.CanonicalMessageIndex is { } index)
            return _context.Messages[index];
        var turn = Session.Turns.Last(candidate => candidate.Id == run.TurnId);
        return ChatMessage.User(turn.UserInput) with { ImageInput = turn.ImageInput };
    }

    private async Task PublishObservationAsync(SessionImageObservation observation, RunEventCorrelator events)
    {
        foreach (var update in ObservationUpdates(observation))
        {
            try
            {
                await events.PublishAsync(new HostEvent { Kind = HostEventKind.ImageObservationChanged, Payload = update },
                                          CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                DisplayWarning = $"Image observation display failed: {_eventRedactor?.Redact(ex.Message) ?? ex.Message}";
            }
        }
    }

    private static IEnumerable<ImageObservationUpdate> ObservationUpdates(SessionImageObservation observation) =>
        observation.Images.GroupBy(image => image.InputId).Select(group => new ImageObservationUpdate(
            group.Key, observation.Status, $"Image observation: {observation.Status} ({observation.Profile}/{observation.Model}).",
            group.Select(image => image.ImageId).ToArray()));

    private sealed record ImageAssistanceConfiguration(
        UserConfig User, Func<ImageObservationApproval, CancellationToken, Task<bool>>? Confirm,
        ICredentialStore Credentials, Func<string, IDisposable>? RegisterSecret);

    private sealed record FrozenVisionTarget(
        UserProfile Profile, UserProfileModel Model, string Key, ResolvedNetworkRoute Route, ModelTimeouts? Timeouts,
        ICredentialStore Credentials, Func<ImageObservationApproval, CancellationToken, Task<bool>> Confirm,
        Func<string, IDisposable>? RegisterSecret);
}
