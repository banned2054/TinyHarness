using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using TinyHarness.Core.Models.Configuration;
using TinyHarness.Core.Services.ChatCompletions;
using TinyHarness.Core.Services.Runtime;

namespace TinyHarness.Desktop.Services;

/// <summary>
///     <para>
///         用户主动触发的发布检查状态：不自动下载或安装，不发送模型凭据，优先访问固定的更新清单服务并在不可用时回退 GitHub Releases API。
///     </para>
///     <para>
///         User-initiated release check state: never downloads or installs automatically, never sends model credentials,
///         queries the fixed update manifest service first, and falls back to the GitHub Releases API when unavailable.
///     </para>
/// </summary>
public enum UpdateCheckStatus
{
    Idle,
    Checking,
    UpToDate,
    UpdateAvailable,
    NoReleases,
    Failed
}

/// <summary>
///     <para>更新源标识：用于按来源隔离限流冷却与缓存策略。</para>
///     <para>Update source identifier used to isolate rate-limit cooldown and caching policy per origin.</para>
/// </summary>
internal enum UpdateSource
{
    BannedApi,
    GitHub
}

/// <summary>
///     <para>更新渠道选择策略；当前默认 Auto，预留未来用户可选渠道扩展点。</para>
///     <para>Update channel selection policy; defaults to Auto and reserves extensibility for future user selection.</para>
/// </summary>
internal enum UpdateChannel
{
    Auto,
    Stable,
    Prerelease
}

/// <summary>
///     <para>一次发布检查的不可变结果；失败保留可重试的错误文本，限流时携带预计恢复时间。</para>
///     <para>
///         Immutable outcome of one release check; failures keep a retryable error message and rate limits carry the
///         expected recovery timestamp.
///     </para>
/// </summary>
public sealed record UpdateCheckResult(
    UpdateCheckStatus Status, ReleaseVersion? LocalVersion, ReleaseVersion? RemoteVersion, string Message,
    string? ReleasePageUrl, string? ReleaseName, DateTimeOffset? RetryAfterUtc = null, bool IsRateLimited = false)
{
    internal bool CanOpenRelease => Status == UpdateCheckStatus.UpdateAvailable && ReleasePageUrl is not null;

    internal bool CanRetry => Status is UpdateCheckStatus.Failed or UpdateCheckStatus.NoReleases;

    internal static UpdateCheckResult Failed(string message) =>
        new(UpdateCheckStatus.Failed, null, null, message, null, null);

    internal static UpdateCheckResult RateLimited(string message, DateTimeOffset retryAfterUtc) =>
        new(UpdateCheckStatus.Failed, null, null, message, null, null, retryAfterUtc, IsRateLimited: true);
}

/// <summary>
///     <para>
///         检查更新服务：支持进程级 10 分钟成功缓存、ETag/304 协商、按 Key 管理的在途请求合并与取消、
///         Banned.API 清单优先与 GitHub REST API 回退，以及分来源限流冷却保护。
///     </para>
///     <para>
///         Update-check service: provides a 10-minute process-level success cache, ETag/304 revalidation, keyed
///         in-flight request coalescing and cancellation, Banned.API manifest lookup with GitHub REST API fallback,
///         and per-source rate-limit cooldown.
///     </para>
/// </summary>
internal static class GitHubReleaseUpdateChecker
{
    internal const string Owner      = "banned2054";
    internal const string Repo       = "TinyHarness";
    internal const string WorkerHost = "api.banned.top";
    internal const string WorkerPath = "/v1/tinyharness/versions";

    internal static readonly Uri WorkerManifestUri = new($"https://{WorkerHost}{WorkerPath}");

    private const string ApiHost          = "api.github.com";
    private const int    MaxResponseBytes = 2 * 1024 * 1024;
    // 单页 100 条可显著降低匿名 GitHub API 请求次数；按常规 Release 体积估算仍远低于 2 MiB 响应上限。
    internal const int   ReleasesPerPage  = 100;
    internal const int   MaxReleasePages  = 5;

    // 服务端每 6 小时执行一次补偿同步；允许最多漏掉两次同步（18 小时）后再回退 GitHub。
    internal static readonly TimeSpan ManifestSyncInterval   = TimeSpan.FromHours(6);
    internal static readonly TimeSpan ManifestMaxAge         = TimeSpan.FromHours(18);
    // 容忍客户端与服务端之间的小幅时钟偏差，但拒绝明显异常的未来时间。
    internal static readonly TimeSpan ManifestMaxFutureSkew  = TimeSpan.FromMinutes(10);
    internal static readonly TimeSpan DefaultCacheTtl        = TimeSpan.FromMinutes(10);
    internal static readonly TimeSpan DefaultRateLimitBackoff = TimeSpan.FromMinutes(5);

    private static readonly object LockObj = new();

    private static readonly Dictionary<string, CachedCheck>                  ResultCaches     = new(StringComparer.Ordinal);
    private static readonly Dictionary<string, ManifestCacheEntry>           ManifestEntities = new(StringComparer.Ordinal);
    private static readonly Dictionary<(UpdateSource, string), DateTimeOffset> Cooldowns      = new();
    private static readonly Dictionary<string, InFlightOperation>            InFlight         = new(StringComparer.Ordinal);
    private static          long                                             _sequence;

    private sealed record CachedCheck(UpdateCheckResult Result, DateTimeOffset ExpiresAtUtc, long Sequence);

    private sealed record ValidatedManifest(
        ReleaseCandidate? Stable, ReleaseCandidate? Prerelease, DateTimeOffset CheckedAtUtc);

    private sealed record ManifestCacheEntry(string RouteKey, string? ETag, ValidatedManifest Manifest, long Sequence);

    private sealed class InFlightOperation(string key, long startSequence)
    {
        public string                                 Key             { get; } = key;
        public long                                   StartSequence   { get; } = startSequence;
        public CancellationTokenSource                Cts             { get; } = new();
        public TaskCompletionSource<UpdateCheckResult> Completion     { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int                                    Waiters         { get; set; }
        public bool                                   CancelRequested { get; set; }
        public bool                                   Completed       { get; set; }
    }

    /// <summary>
    ///     <para>返回指定来源与网络路由当前的冷却截止时间（UTC）；未处于冷却期时返回 null。</para>
    ///     <para>Returns the active cooldown end time in UTC for the given source and route, or null when inactive.</para>
    /// </summary>
    internal static DateTimeOffset? GetCooldownUntilUtc(
        UpdateSource source, NetworkSettings? networkSettings = null, DateTimeOffset? now = null)
    {
        var routeKey = BuildRouteKey(networkSettings ?? new NetworkSettings());
        var current  = now ?? DateTimeOffset.UtcNow;
        lock (LockObj)
        {
            return GetActiveCooldownLocked(source, routeKey, current);
        }
    }

    /// <summary>
    ///     <para>清空所有进程级缓存、ETag 实体、冷却状态与在途登记（仅用于测试隔离）。</para>
    ///     <para>Clears all process-level caches, ETag entities, cooldowns, and in-flight entries (tests only).</para>
    /// </summary>
    internal static void ResetCacheForTests()
    {
        lock (LockObj)
        {
            ResultCaches.Clear();
            ManifestEntities.Clear();
            Cooldowns.Clear();
            InFlight.Clear();
            _sequence = 0;
        }
    }

    /// <summary>
    ///     <para>使用给定本地版本与网络设置执行一次受控检查；支持缓存、ETag/304、并发合并与分来源限流冷却。</para>
    ///     <para>
    ///         Runs one bounded check with the given local version and network settings, honoring caching, ETag/304,
    ///         in-flight coalescing, and per-source rate-limit cooldown.
    ///     </para>
    /// </summary>
    internal static Task<UpdateCheckResult> CheckAsync(
        string localVersionText, NetworkSettings? networkSettings, ICredentialStore? credentials,
        CancellationToken cancellationToken, bool forceRefresh = false,
        Func<NetworkSettings, ICredentialStore?, HttpClient>? clientFactory = null,
        TimeProvider? timeProvider = null,
        UpdateChannel channel = UpdateChannel.Auto)
    {
        var local = ReleaseVersion.TryParse(localVersionText);
        if (local is null)
            return Task.FromResult(
                UpdateCheckResult.Failed($"无法确定本地版本“{localVersionText}”，请检查应用安装是否完整。"));

        if (cancellationToken.IsCancellationRequested)
            return Task.FromCanceled<UpdateCheckResult>(cancellationToken);

        var settings = networkSettings ?? new NetworkSettings();
        var clock    = timeProvider ?? TimeProvider.System;
        var now      = clock.GetUtcNow();
        var routeKey = BuildRouteKey(settings);
        var cacheKey = BuildCacheKey(local, channel, routeKey);

        InFlightOperation   op;
        bool                isOwner = false;
        DateTimeOffset?     bannedCooldown;
        DateTimeOffset?     githubCooldown;
        ManifestCacheEntry? manifestEntity;

        lock (LockObj)
        {
            bannedCooldown = GetActiveCooldownLocked(UpdateSource.BannedApi, routeKey, now);
            githubCooldown = GetActiveCooldownLocked(UpdateSource.GitHub, routeKey, now);

            // 有效成功缓存优先返回，不受备用来源限流冷却影响；主动刷新会绕过普通成功缓存。
            if (!forceRefresh &&
                ResultCaches.TryGetValue(cacheKey, out var cached) &&
                cached.ExpiresAtUtc > now)
                return Task.FromResult(cached.Result);

            // 同 Key 在途请求始终复用，无论是否 forceRefresh。
            if (InFlight.TryGetValue(cacheKey, out var existing))
            {
                existing.Waiters++;
                op = existing;
            }
            else if (bannedCooldown is { } bc && githubCooldown is { } gc)
            {
                // 两个来源均处于冷却期：主动刷新也不得绕过限流。
                return Task.FromResult(CreateCombinedCooldownResult(bc, gc));
            }
            else
            {
                op = new InFlightOperation(cacheKey, ++_sequence) { Waiters = 1 };
                InFlight[cacheKey] = op;
                isOwner            = true;
            }

            ManifestEntities.TryGetValue(routeKey, out manifestEntity);
        }

        if (isOwner)
        {
            var factory = clientFactory ?? CreateClient;
            _ = RunInFlightAsync(op, local, channel, settings, credentials, routeKey,
                                 bannedCooldown, githubCooldown, manifestEntity, factory, clock);
        }

        return WaitForOperationAsync(op, cancellationToken);
    }

    private static async Task RunInFlightAsync(
        InFlightOperation op, ReleaseVersion local, UpdateChannel channel, NetworkSettings settings,
        ICredentialStore? credentials, string routeKey,
        DateTimeOffset? initialBannedCooldown, DateTimeOffset? initialGitHubCooldown,
        ManifestCacheEntry? manifestEntity,
        Func<NetworkSettings, ICredentialStore?, HttpClient> clientFactory, TimeProvider clock)
    {
        try
        {
            using var client = clientFactory(settings, credentials);
            var       result = await ExecuteWithSourcesAsync(
                op, local, channel, client, routeKey,
                initialBannedCooldown, initialGitHubCooldown, manifestEntity, clock).ConfigureAwait(false);
            op.Completion.TrySetResult(result);
        }
        catch (OperationCanceledException) when (op.Cts.IsCancellationRequested)
        {
            op.Completion.TrySetCanceled(op.Cts.Token);
        }
        catch (Exception exception)
        {
            op.Completion.TrySetResult(UpdateCheckResult.Failed($"检查更新失败：{exception.Message}"));
        }
        finally
        {
            lock (LockObj)
            {
                op.Completed = true;
                if (InFlight.TryGetValue(op.Key, out var current) && ReferenceEquals(current, op))
                    InFlight.Remove(op.Key);
            }

            op.Cts.Dispose();
        }
    }

    private static async Task<UpdateCheckResult> WaitForOperationAsync(
        InFlightOperation op, CancellationToken cancellationToken)
    {
        var released = 0;

        void ReleaseWaiter()
        {
            if (Interlocked.Exchange(ref released, 1) != 0) return;
            CancellationTokenSource? toCancel = null;
            lock (LockObj)
            {
                if (op.Waiters > 0) op.Waiters--;
                if (op.Waiters == 0 && !op.Completed && !op.CancelRequested)
                {
                    op.CancelRequested = true;
                    toCancel           = op.Cts;
                }
            }

            if (toCancel is null) return;
            try
            {
                toCancel.Cancel();
            }
            catch (ObjectDisposedException)
            {
                // 与 RunInFlightAsync 的收尾释放并发：任务已完成，可安全忽略。
            }
        }

        if (cancellationToken.IsCancellationRequested)
        {
            ReleaseWaiter();
            throw new OperationCanceledException(cancellationToken);
        }

        using var registration = cancellationToken.Register(ReleaseWaiter);
        try
        {
            return await op.Completion.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            ReleaseWaiter();
        }
    }

    private static async Task<UpdateCheckResult> ExecuteWithSourcesAsync(
        InFlightOperation op, ReleaseVersion local, UpdateChannel channel, HttpClient client, string routeKey,
        DateTimeOffset? bannedCooldown, DateTimeOffset? githubCooldown,
        ManifestCacheEntry? manifestEntity, TimeProvider clock)
    {
        var cancellationToken = op.Cts.Token;
        var currentBannedCooldown = bannedCooldown;

        if (currentBannedCooldown is null)
        {
            var manifestResult = await TryQueryBannedApiAsync(
                local, channel, client, routeKey, manifestEntity, op.StartSequence, clock, cancellationToken)
                .ConfigureAwait(false);
            if (manifestResult.Result is { } authoritative)
            {
                StoreResultCache(op.Key, authoritative, clock.GetUtcNow(), op.StartSequence);
                return authoritative;
            }

            if (manifestResult.RateLimitedUntilUtc is { } retryUntil)
            {
                currentBannedCooldown = RecordCooldown(UpdateSource.BannedApi, routeKey, retryUntil);
            }
        }

        // 发起备用请求前再次核对 GitHub 冷却，避免其他并发请求刚触发限流后仍继续打 GitHub。
        var activeGitHubCooldown = githubCooldown ?? GetActiveCooldown(UpdateSource.GitHub, routeKey, clock.GetUtcNow());
        if (activeGitHubCooldown is { } ghUntil)
        {
            return currentBannedCooldown is { } baUntil
                ? CreateCombinedCooldownResult(baUntil, ghUntil)
                : CreateCooldownResult(ghUntil, UpdateSource.GitHub);
        }

        var githubResult = await CheckWithClientAsync(
            local, client, cancellationToken, clock.GetUtcNow(), channel).ConfigureAwait(false);
        if (githubResult.IsRateLimited && githubResult.RetryAfterUtc is { } ghRetryUntil)
        {
            var effectiveGhUntil = RecordCooldown(UpdateSource.GitHub, routeKey, ghRetryUntil);
            return currentBannedCooldown is { } baUntil
                ? CreateCombinedCooldownResult(baUntil, effectiveGhUntil)
                : CreateCooldownResult(effectiveGhUntil, UpdateSource.GitHub);
        }

        if (IsCacheableSuccess(githubResult))
            StoreResultCache(op.Key, githubResult, clock.GetUtcNow(), op.StartSequence);

        return githubResult;
    }

    private static bool IsCacheableSuccess(UpdateCheckResult result) =>
        result.Status is UpdateCheckStatus.UpToDate or UpdateCheckStatus.UpdateAvailable or UpdateCheckStatus.NoReleases;

    private static void StoreResultCache(string cacheKey, UpdateCheckResult result, DateTimeOffset now, long sequence)
    {
        if (!IsCacheableSuccess(result)) return;
        lock (LockObj)
        {
            if (ResultCaches.TryGetValue(cacheKey, out var existing) && sequence < existing.Sequence)
                return;
            ResultCaches[cacheKey] = new CachedCheck(result, now.Add(DefaultCacheTtl), sequence);
        }
    }

    private static void StoreManifestEntity(string routeKey, ManifestCacheEntry entry)
    {
        lock (LockObj)
        {
            if (ManifestEntities.TryGetValue(routeKey, out var existing))
            {
                if (entry.Manifest.CheckedAtUtc < existing.Manifest.CheckedAtUtc) return;
                if (entry.Manifest.CheckedAtUtc == existing.Manifest.CheckedAtUtc && entry.Sequence < existing.Sequence)
                    return;
            }

            ManifestEntities[routeKey] = entry;
        }
    }

    private static DateTimeOffset RecordCooldown(UpdateSource source, string routeKey, DateTimeOffset retryUntilUtc)
    {
        lock (LockObj)
        {
            var key = (source, routeKey);
            if (Cooldowns.TryGetValue(key, out var existing) && existing > retryUntilUtc)
                return existing;
            Cooldowns[key] = retryUntilUtc;
            return retryUntilUtc;
        }
    }

    private static DateTimeOffset? GetActiveCooldown(UpdateSource source, string routeKey, DateTimeOffset now)
    {
        lock (LockObj)
        {
            return GetActiveCooldownLocked(source, routeKey, now);
        }
    }

    private static DateTimeOffset? GetActiveCooldownLocked(UpdateSource source, string routeKey, DateTimeOffset now)
    {
        var key = (source, routeKey);
        if (!Cooldowns.TryGetValue(key, out var until)) return null;
        if (until > now) return until;
        Cooldowns.Remove(key);
        return null;
    }

    private static string BuildRouteKey(NetworkSettings settings)
    {
        var route = settings.DefaultRoute;
        var proxy = route.ProxyId is { Length: > 0 } id
            ? settings.Proxies.FirstOrDefault(item => string.Equals(item.Id, id, StringComparison.Ordinal))
            : null;
        // 仅使用代理配置标识与凭据引用名，不将任何凭据明文写入缓存 Key。
        return proxy is null
            ? $"{route.Mode}|{route.ProxyId}"
            : $"{route.Mode}|{proxy.Id}|{proxy.Protocol}|{proxy.Host}|{proxy.Port}|{proxy.CredentialTarget}";
    }

    private static string BuildCacheKey(ReleaseVersion local, UpdateChannel channel, string routeKey) =>
        $"{local}|{channel}|{routeKey}";

    private readonly record struct BannedApiOutcome(UpdateCheckResult? Result, DateTimeOffset? RateLimitedUntilUtc);

    private static async Task<BannedApiOutcome> TryQueryBannedApiAsync(
        ReleaseVersion local, UpdateChannel channel, HttpClient client, string routeKey,
        ManifestCacheEntry? cachedEntity, long sequence, TimeProvider clock, CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(10));
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, WorkerManifestUri);
            request.Headers.Accept.ParseAdd("application/json");
            request.Headers.UserAgent.ParseAdd("TinyHarness-Desktop");
            EntityTagHeaderValue? sentValidator = null;
            if (cachedEntity is not null &&
                string.Equals(cachedEntity.RouteKey, routeKey, StringComparison.Ordinal) &&
                TryParseValidator(cachedEntity.ETag, out var cachedValidator))
            {
                request.Headers.IfNoneMatch.Add(cachedValidator!);
                sentValidator = cachedValidator;
            }

            using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token)
                                             .ConfigureAwait(false);
            if (!IsAllowedResponseForHost(response, WorkerHost)) return default;

            var now = clock.GetUtcNow();
            if (response.StatusCode == HttpStatusCode.TooManyRequests)
                return new BannedApiOutcome(null, ParseRetryAfterUtc(response, now));

            if (response.StatusCode == HttpStatusCode.NotModified)
            {
                if (sentValidator is null || cachedEntity is null) return default;
                if (!string.Equals(cachedEntity.RouteKey, routeKey, StringComparison.Ordinal)) return default;
                if (!IsManifestTimestampFresh(cachedEntity.Manifest.CheckedAtUtc, now)) return default;
                if (!TryGetSingleResponseValidator(response, out var hasResponseEtag, out var responseValidator))
                    return default;
                if (hasResponseEtag && !WeakEntityTagEquals(sentValidator, responseValidator!))
                    return default;
                return new BannedApiOutcome(EvaluateManifest(local, cachedEntity.Manifest, channel), null);
            }

            if (!response.IsSuccessStatusCode) return default;

            var body     = await ReadBoundedBodyAsync(response, timeout.Token).ConfigureAwait(false);
            var manifest = ParseAndValidateManifest(body, now);
            if (manifest is null) return default;

            var storedEtag = TryGetSingleResponseValidator(response, out var hasEtag, out var responseTag) && hasEtag
                ? responseTag!.ToString()
                : null;
            StoreManifestEntity(routeKey, new ManifestCacheEntry(routeKey, storedEtag, manifest, sequence));
            return new BannedApiOutcome(EvaluateManifest(local, manifest, channel), null);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception)
        {
            return default;
        }
    }

    private static bool TryParseValidator(string? raw, out EntityTagHeaderValue? validator)
    {
        validator = null;
        if (string.IsNullOrWhiteSpace(raw)) return false;
        if (!EntityTagHeaderValue.TryParse(raw.Trim(), out var parsed)) return false;
        if (parsed.Equals(EntityTagHeaderValue.Any)) return false;
        validator = parsed;
        return true;
    }

    private static bool TryGetSingleResponseValidator(
        HttpResponseMessage response, out bool hasHeader, out EntityTagHeaderValue? validator)
    {
        hasHeader = false;
        validator = null;
        if (!response.Headers.TryGetValues("ETag", out var rawValues)) return true;

        hasHeader = true;
        string? single = null;
        foreach (var value in rawValues)
        {
            if (single is not null) return false;
            single = value;
        }

        return TryParseValidator(single, out validator);
    }

    private static bool WeakEntityTagEquals(EntityTagHeaderValue left, EntityTagHeaderValue right) =>
        !left.Equals(EntityTagHeaderValue.Any) &&
        !right.Equals(EntityTagHeaderValue.Any) &&
        string.Equals(left.Tag, right.Tag, StringComparison.Ordinal);

    /// <summary>
    ///     <para>解析并严格校验新版 Banned.API 清单 JSON；缺失必需字段、非法 UTC 时间、过期清单或 URL 异常时返回 null 以便回退。</para>
    ///     <para>
    ///         Parses and strictly validates the Banned.API manifest JSON; missing required fields, invalid UTC
    ///         timestamps, stale manifests, or untrusted URLs return null so the caller can fall back.
    ///     </para>
    /// </summary>
    internal static UpdateCheckResult? EvaluateWorkerManifest(
        ReleaseVersion local, byte[] body, DateTimeOffset? now = null, UpdateChannel channel = UpdateChannel.Auto)
    {
        var manifest = ParseAndValidateManifest(body, now ?? DateTimeOffset.UtcNow);
        return manifest is null ? null : EvaluateManifest(local, manifest, channel);
    }

    private static ValidatedManifest? ParseAndValidateManifest(byte[] body, DateTimeOffset now)
    {
        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(body);
        }
        catch (JsonException)
        {
            return null;
        }

        using (document)
        {
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return null;

            if (!root.TryGetProperty("stable", out var stableElement)) return null;
            if (!root.TryGetProperty("prerelease", out var prereleaseElement)) return null;
            if (!root.TryGetProperty("checkedAt", out var checkedAtElement)) return null;

            if (!TryParseStrictUtcTimestamp(checkedAtElement, out var checkedAtUtc)) return null;
            if (!IsManifestTimestampFresh(checkedAtUtc, now)) return null;

            var stable = ParseManifestEntry(stableElement, expectPrerelease: false, now);
            if (stableElement.ValueKind != JsonValueKind.Null && stable is null) return null;

            var prerelease = ParseManifestEntry(prereleaseElement, expectPrerelease: true, now);
            if (prereleaseElement.ValueKind != JsonValueKind.Null && prerelease is null) return null;

            return new ValidatedManifest(stable, prerelease, checkedAtUtc);
        }
    }

    private static ReleaseCandidate? ParseManifestEntry(
        JsonElement element, bool expectPrerelease, DateTimeOffset now)
    {
        if (element.ValueKind == JsonValueKind.Null) return null;
        if (element.ValueKind != JsonValueKind.Object) return null;

        if (!element.TryGetProperty("version", out var versionElement) ||
            versionElement.ValueKind != JsonValueKind.String)
            return null;
        var rawVersion = versionElement.GetString();
        if (string.IsNullOrEmpty(rawVersion) || rawVersion[0] is 'v' or 'V') return null;
        var version = ReleaseVersion.TryParse(rawVersion);
        if (version is null || version.BuildMetadata is not null || version.IsPrerelease != expectPrerelease)
            return null;

        if (!element.TryGetProperty("publishedAt", out var publishedAtElement) ||
            !TryParseStrictUtcTimestamp(publishedAtElement, out var publishedAtUtc))
            return null;
        if (publishedAtUtc > now.Add(ManifestMaxFutureSkew)) return null;

        if (!element.TryGetProperty("releaseUrl", out var releaseUrlElement) ||
            releaseUrlElement.ValueKind != JsonValueKind.String)
            return null;
        var releaseUrl = releaseUrlElement.GetString();
        if (!IsTrustedReleaseUrlForVersion(releaseUrl, version)) return null;

        var trustedUrl = BuildTrustedReleaseUrlForVersion(version);
        var tag        = $"v{version}";
        return new ReleaseCandidate(version, Draft: false, expectPrerelease, trustedUrl, tag, publishedAtUtc);
    }

    private static bool IsManifestTimestampFresh(DateTimeOffset checkedAtUtc, DateTimeOffset now)
    {
        if (checkedAtUtc > now.Add(ManifestMaxFutureSkew)) return false;
        if (now - checkedAtUtc > ManifestMaxAge) return false;
        return true;
    }

    private static readonly string[] UtcTimestampFormats =
    [
        "yyyy-MM-dd'T'HH:mm:ss'Z'",
        "yyyy-MM-dd'T'HH:mm:ss.f'Z'",
        "yyyy-MM-dd'T'HH:mm:ss.ff'Z'",
        "yyyy-MM-dd'T'HH:mm:ss.fff'Z'",
        "yyyy-MM-dd'T'HH:mm:ss.ffff'Z'",
        "yyyy-MM-dd'T'HH:mm:ss.fffff'Z'",
        "yyyy-MM-dd'T'HH:mm:ss.ffffff'Z'",
        "yyyy-MM-dd'T'HH:mm:ss.fffffff'Z'"
    ];

    private static bool TryParseStrictUtcTimestamp(JsonElement element, out DateTimeOffset timestampUtc)
    {
        timestampUtc = default;
        if (element.ValueKind != JsonValueKind.String) return false;
        var raw = element.GetString();
        if (string.IsNullOrEmpty(raw)) return false;
        // 协议要求 ISO 8601 UTC 并以 Z 结尾（允许最多 7 位小数秒）。
        if (!DateTimeOffset.TryParseExact(raw, UtcTimestampFormats, CultureInfo.InvariantCulture,
                                          DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal,
                                          out var parsed))
            return false;
        timestampUtc = parsed.ToUniversalTime();
        return true;
    }

    private static UpdateCheckResult EvaluateManifest(
        ReleaseVersion local, ValidatedManifest manifest, UpdateChannel channel)
    {
        var candidates = new List<ReleaseCandidate>(2);
        if (manifest.Stable is not null) candidates.Add(manifest.Stable);
        if (manifest.Prerelease is not null) candidates.Add(manifest.Prerelease);
        return Evaluate(local, candidates, channel);
    }

    /// <summary>
    ///     <para>基于固定仓库与已验证版本构造可信 GitHub Releases 页面地址，不直接使用服务端任意 URL。</para>
    ///     <para>
    ///         Builds a trusted GitHub release page URL from the fixed repository and validated version instead of
    ///         trusting an arbitrary server-supplied URL.
    ///     </para>
    /// </summary>
    internal static string BuildTrustedReleaseUrlForVersion(ReleaseVersion version) =>
        $"https://github.com/{Owner}/{Repo}/releases/tag/v{version}";

    /// <summary>
    ///     <para>严格校验 Release URL 是否为固定仓库下与目标版本完全匹配的 Release 页面地址。</para>
    ///     <para>
    ///         Strictly validates that a release URL points to the exact release page matching the expected version
    ///         under the fixed repository.
    ///     </para>
    /// </summary>
    internal static bool IsTrustedReleaseUrlForVersion(string? url, ReleaseVersion expectedVersion)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri)) return false;
        if (uri.Scheme != Uri.UriSchemeHttps ||
            !string.IsNullOrEmpty(uri.UserInfo) ||
            !uri.IsDefaultPort ||
            !string.IsNullOrEmpty(uri.Query) ||
            !string.IsNullOrEmpty(uri.Fragment))
            return false;
        if (!string.Equals(uri.Host, "github.com", StringComparison.OrdinalIgnoreCase)) return false;

        var prefix = $"/{Owner}/{Repo}/releases/tag/";
        if (!uri.AbsolutePath.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) return false;

        var tag = uri.AbsolutePath[prefix.Length..];
        var expectedTag = $"v{expectedVersion}";
        return string.Equals(tag, expectedTag, StringComparison.Ordinal);
    }

    /// <summary>
    ///     <para>以提供的 HTTP 客户端执行 GitHub Releases 检查，供测试注入模拟响应；目标地址始终固定为 GitHub API。</para>
    ///     <para>
    ///         Runs the GitHub Releases check with the supplied HTTP client for tests; the target address is always
    ///         the fixed GitHub API.
    ///     </para>
    /// </summary>
    internal static async Task<UpdateCheckResult> CheckWithClientAsync(
        ReleaseVersion local, HttpClient client, CancellationToken cancellationToken, DateTimeOffset? now = null,
        UpdateChannel channel = UpdateChannel.Auto)
    {
        var currentNow = now ?? DateTimeOffset.UtcNow;
        // 正式版与预发布版统一查询受控列表，确保最新 Release 附件未上传完成时仍可发现此前完整版本。
        var nextUri    = new Uri($"https://{ApiHost}/repos/{Owner}/{Repo}/releases?per_page={ReleasesPerPage}");
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(20));
        try
        {
            var collected   = new List<ReleaseCandidate>();
            var visitedUris = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var pageCount   = 0;
            while (nextUri is not null)
            {
                if (!IsAllowedReleasesPageUri(nextUri))
                    return UpdateCheckResult.Failed("检查更新失败：分页请求地址未通过安全校验。");
                if (!visitedUris.Add(nextUri.AbsoluteUri))
                    return UpdateCheckResult.Failed("检查更新失败：检测到循环分页链接。");

                pageCount++;
                using var request = new HttpRequestMessage(HttpMethod.Get, nextUri);
                request.Headers.Accept.ParseAdd("application/vnd.github+json");
                request.Headers.UserAgent.ParseAdd("TinyHarness-Desktop");
                using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token)
                                                 .ConfigureAwait(false);
                if (!IsAllowedApiResponse(response))
                    return UpdateCheckResult.Failed("检查更新失败：响应来自非预期地址。");

                if (response.StatusCode is HttpStatusCode.NotFound)
                    return UpdateCheckResult.Failed("检查更新失败：仓库或发布资源不可访问（HTTP 404）。请稍后重试。");

                if (IsRateLimited(response))
                {
                    var retryUntil = ParseRetryAfterUtc(response, currentNow);
                    return CreateCooldownResult(retryUntil, UpdateSource.GitHub);
                }

                if (!response.IsSuccessStatusCode)
                    return UpdateCheckResult.Failed(
                        $"检查更新失败（HTTP {(int)response.StatusCode}）。请稍后重试。");

                var body = await ReadBoundedBodyAsync(response, timeout.Token).ConfigureAwait(false);
                collected.AddRange(Deserialize(body));

                var candidateNext = ParseNextPageUri(response);
                if (candidateNext is not null && pageCount >= MaxReleasePages)
                    return UpdateCheckResult.Failed(
                        $"检查更新失败：发布列表超出分页上限（{MaxReleasePages} 页），结果不完整。请前往 GitHub Releases 查看。");
                nextUri = candidateNext;
            }

            return Evaluate(local, collected, channel);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException)
        {
            return UpdateCheckResult.Failed("检查更新超时。请稍后重试。");
        }
        catch (Exception exception) when (exception is HttpRequestException or IOException or InvalidDataException
                                              or JsonException)
        {
            return UpdateCheckResult.Failed($"检查更新失败：{exception.Message}");
        }
    }

    internal static UpdateCheckResult CreateCooldownResult(DateTimeOffset retryAfterUtc, UpdateSource source)
    {
        var sourceName = source == UpdateSource.BannedApi ? "更新服务" : "GitHub API";
        var localTime  = retryAfterUtc.ToLocalTime().ToString("HH:mm:ss", CultureInfo.InvariantCulture);
        return UpdateCheckResult.RateLimited(
            $"{sourceName} 请求频率受限，预计于 {localTime} 后恢复，请稍后重试或前往 GitHub Releases 查看。",
            retryAfterUtc);
    }

    internal static UpdateCheckResult CreateCombinedCooldownResult(
        DateTimeOffset bannedApiUntilUtc, DateTimeOffset gitHubUntilUtc)
    {
        var earliest  = bannedApiUntilUtc <= gitHubUntilUtc ? bannedApiUntilUtc : gitHubUntilUtc;
        var baTime    = bannedApiUntilUtc.ToLocalTime().ToString("HH:mm:ss", CultureInfo.InvariantCulture);
        var ghTime    = gitHubUntilUtc.ToLocalTime().ToString("HH:mm:ss", CultureInfo.InvariantCulture);
        return UpdateCheckResult.RateLimited(
            $"更新服务与 GitHub API 均处于限流冷却期（更新服务预计 {baTime} 恢复，GitHub API 预计 {ghTime} 恢复），请稍后重试或前往 GitHub Releases 查看。",
            earliest);
    }

    internal static bool IsRateLimited(HttpResponseMessage response)
    {
        if (response.StatusCode == HttpStatusCode.TooManyRequests) return true;
        if (response.StatusCode != HttpStatusCode.Forbidden) return false;
        if (response.Headers.TryGetValues("Retry-After", out _)) return true;
        return response.Headers.TryGetValues("X-RateLimit-Remaining", out var values) &&
               values.Any(value => string.Equals(value.Trim(), "0", StringComparison.Ordinal));
    }

    internal static DateTimeOffset ParseRetryAfterUtc(HttpResponseMessage response, DateTimeOffset now)
    {
        if (response.Headers.RetryAfter is { } retryAfter)
        {
            if (retryAfter.Delta is { } delta && delta > TimeSpan.Zero)
                return now.Add(delta);
            if (retryAfter.Date is { } date && date > now)
                return date.ToUniversalTime();
        }

        if (response.Headers.TryGetValues("X-RateLimit-Reset", out var resetValues))
        {
            foreach (var raw in resetValues)
            {
                if (long.TryParse(raw.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var epoch))
                {
                    var resetTime = DateTimeOffset.FromUnixTimeSeconds(epoch);
                    if (resetTime > now) return resetTime;
                }
            }
        }

        return now.Add(DefaultRateLimitBackoff);
    }

    private static bool ShouldIncludePrerelease(ReleaseVersion local, UpdateChannel channel) => channel switch
    {
        UpdateChannel.Stable     => false,
        UpdateChannel.Prerelease => true,
        _                        => local.IsPrerelease
    };

    private static Uri? ParseNextPageUri(HttpResponseMessage response)
    {
        if (!response.Headers.TryGetValues("Link", out var headers)) return null;
        foreach (var header in headers)
        {
            foreach (var part in header.Split(','))
            {
                if (!IsNextLinkRelation(part)) continue;
                var start = part.IndexOf('<');
                var end   = part.IndexOf('>');
                if (start < 0 || end <= start + 1)
                    throw new InvalidDataException("GitHub API 返回了无效的分页链接。");

                var raw = part[(start + 1)..end].Trim();
                if (!Uri.TryCreate(raw, UriKind.Absolute, out var uri) || !IsAllowedReleasesPageUri(uri))
                    throw new InvalidDataException("GitHub API 返回了无效或非预期的分页链接。");

                return uri;
            }
        }

        return null;
    }

    private static bool IsNextLinkRelation(string linkPart)
    {
        var segments = linkPart.Split(';');
        for (var i = 1; i < segments.Length; i++)
        {
            var segment = segments[i].Trim();
            var eqIndex = segment.IndexOf('=');
            if (eqIndex <= 0) continue;
            var name = segment[..eqIndex].Trim();
            if (!string.Equals(name, "rel", StringComparison.OrdinalIgnoreCase)) continue;
            var value = segment[(eqIndex + 1)..].Trim();
            if (value.Length >= 2 && value[0] == '"' && value[^1] == '"')
                value = value[1..^1].Trim();
            foreach (var token in value.Split(' ', StringSplitOptions.RemoveEmptyEntries))
            {
                if (string.Equals(token, "next", StringComparison.OrdinalIgnoreCase))
                    return true;
            }
        }

        return false;
    }

    internal static bool IsAllowedReleasesPageUri(Uri? uri)
    {
        if (!IsAllowedApiUri(uri)) return false;
        if (!string.IsNullOrEmpty(uri!.Fragment)) return false;

        var expectedPath = $"/repos/{Owner}/{Repo}/releases";
        if (!uri.AbsolutePath.Equals(expectedPath, StringComparison.OrdinalIgnoreCase)) return false;

        var query = uri.Query;
        if (string.IsNullOrEmpty(query) || query == "?") return true;
        foreach (var pair in query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var eqIndex = pair.IndexOf('=');
            if (eqIndex <= 0 || eqIndex == pair.Length - 1) return false;
            var key   = pair[..eqIndex];
            var value = pair[(eqIndex + 1)..];
            if (key is not ("per_page" or "page")) return false;
            if (!value.All(char.IsAsciiDigit)) return false;
            if (!int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var parsed) || parsed < 1)
                return false;
            if (key == "per_page" && parsed > 100) return false;
        }

        return true;
    }

    internal static bool IsAllowedApiResponse(HttpResponseMessage response) =>
        IsAllowedResponseForHost(response, ApiHost);

    private static bool IsAllowedResponseForHost(HttpResponseMessage response, string expectedHost)
    {
        if (response.RequestMessage?.RequestUri is { } finalUri && !IsAllowedUriForHost(finalUri, expectedHost))
            return false;
        if ((int)response.StatusCode is >= 300 and < 400 && response.StatusCode != HttpStatusCode.NotModified)
        {
            if (response.Headers.Location is not { } location) return false;
            var resolved = location.IsAbsoluteUri ? location : new Uri(new Uri($"https://{expectedHost}"), location);
            return IsAllowedUriForHost(resolved, expectedHost);
        }

        return true;
    }

    internal static bool IsAllowedApiUri(Uri? uri) => IsAllowedUriForHost(uri, ApiHost);

    private static bool IsAllowedUriForHost(Uri? uri, string expectedHost) =>
        uri is { Scheme: "https", IsDefaultPort: true } &&
        string.Equals(uri.Host, expectedHost, StringComparison.OrdinalIgnoreCase) &&
        string.IsNullOrEmpty(uri.UserInfo);

    private static async Task<byte[]> ReadBoundedBodyAsync(
        HttpResponseMessage response, CancellationToken cancellationToken)
    {
        if (response.Content.Headers.ContentLength is > MaxResponseBytes)
            throw new InvalidDataException("发布信息响应过大，已停止解析。");

        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        using var       buffer = new MemoryStream();
        var             chunk  = new byte[8192];
        int             count;
        while ((count = await stream.ReadAsync(chunk, cancellationToken).ConfigureAwait(false)) > 0)
        {
            if (buffer.Length + count > MaxResponseBytes)
                throw new InvalidDataException("发布信息响应过大，已停止解析。");
            buffer.Write(chunk, 0, count);
        }

        if (buffer.Length == 0) throw new InvalidDataException("发布信息响应为空。");
        return buffer.ToArray();
    }

    internal static IReadOnlyList<ReleaseCandidate> Deserialize(byte[] body)
    {
        using var document = JsonDocument.Parse(body);
        var       root     = document.RootElement;
        if (root.ValueKind != JsonValueKind.Array)
            throw new InvalidDataException("发布信息响应不是 JSON 数组。");

        var list = new List<ReleaseCandidate>(root.GetArrayLength());
        foreach (var item in root.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object)
                throw new InvalidDataException("发布信息响应包含无效的发布条目。");

            if (!item.TryGetProperty("tag_name", out var tagElement) ||
                tagElement.ValueKind != JsonValueKind.String)
                throw new InvalidDataException("发布信息响应缺少有效的 tag_name。");
            var rawTag = tagElement.GetString();
            if (string.IsNullOrWhiteSpace(rawTag))
                throw new InvalidDataException("发布信息响应缺少有效的 tag_name。");

            if (!item.TryGetProperty("draft", out var draftElement) ||
                draftElement.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                throw new InvalidDataException("发布信息响应缺少有效的 draft 标记。");
            var draft = draftElement.GetBoolean();

            if (!item.TryGetProperty("prerelease", out var prereleaseElement) ||
                prereleaseElement.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                throw new InvalidDataException("发布信息响应缺少有效的 prerelease 标记。");
            var prerelease = prereleaseElement.GetBoolean();

            if (draft)
            {
                // Draft 允许缺失或为 null 的 published_at / assets；一旦提供则仍须满足结构和类型校验。
                if (item.TryGetProperty("published_at", out var draftPublished) &&
                    draftPublished.ValueKind != JsonValueKind.Null &&
                    !TryParseStrictUtcTimestamp(draftPublished, out _))
                    throw new InvalidDataException("发布信息响应包含非法的 draft published_at。");

                if (item.TryGetProperty("assets", out var draftAssets) &&
                    draftAssets.ValueKind != JsonValueKind.Null)
                    _ = ParseAndValidateAssets(draftAssets);

                continue;
            }

            if (!item.TryGetProperty("published_at", out var publishedElement) ||
                !TryParseStrictUtcTimestamp(publishedElement, out var publishedAtUtc))
                throw new InvalidDataException("发布信息响应缺少有效的 UTC published_at。");

            if (!item.TryGetProperty("assets", out var assetsElement) ||
                assetsElement.ValueKind != JsonValueKind.Array)
                throw new InvalidDataException("发布信息响应缺少有效的 assets 数组。");

            var assets  = ParseAndValidateAssets(assetsElement);
            var htmlUrl = ReadOptionalString(item, "html_url");
            var name    = ReadOptionalString(item, "name");

            var candidate = ToCandidate(rawTag, prerelease, htmlUrl, name, publishedAtUtc, assets);
            if (candidate is not null) list.Add(candidate);
        }

        return list;
    }

    private static string? ReadOptionalString(JsonElement element, string propertyName)
    {
        if (!element.TryGetProperty(propertyName, out var value) || value.ValueKind == JsonValueKind.Null)
            return null;
        return value.ValueKind == JsonValueKind.String ? value.GetString() : null;
    }

    private static ReleaseAsset[] ParseAndValidateAssets(JsonElement assetsElement)
    {
        if (assetsElement.ValueKind != JsonValueKind.Array)
            throw new InvalidDataException("发布信息响应的 assets 不是数组。");

        var assets = new ReleaseAsset[assetsElement.GetArrayLength()];
        var index  = 0;
        foreach (var asset in assetsElement.EnumerateArray())
        {
            if (asset.ValueKind != JsonValueKind.Object)
                throw new InvalidDataException("发布信息响应包含无效的附件条目。");

            if (!asset.TryGetProperty("name", out var nameElement) ||
                nameElement.ValueKind != JsonValueKind.String)
                throw new InvalidDataException("发布信息附件缺少有效的 name。");
            var name = nameElement.GetString();
            if (string.IsNullOrWhiteSpace(name))
                throw new InvalidDataException("发布信息附件缺少有效的 name。");

            if (!asset.TryGetProperty("state", out var stateElement) ||
                stateElement.ValueKind != JsonValueKind.String)
                throw new InvalidDataException("发布信息附件缺少有效的 state。");
            var state = stateElement.GetString();
            if (string.IsNullOrWhiteSpace(state))
                throw new InvalidDataException("发布信息附件缺少有效的 state。");

            if (!asset.TryGetProperty("size", out var sizeElement) ||
                sizeElement.ValueKind != JsonValueKind.Number ||
                !sizeElement.TryGetDouble(out var size) ||
                !double.IsFinite(size) ||
                size < 0)
                throw new InvalidDataException("发布信息附件缺少有效的非负 size。");

            assets[index++] = new ReleaseAsset(name, state, size);
        }

        return assets;
    }

    private static ReleaseCandidate? ToCandidate(
        string rawTag, bool prerelease, string? htmlUrl, string? name, DateTimeOffset publishedAtUtc,
        IReadOnlyList<ReleaseAsset> assets)
    {
        var trimmedTag = rawTag.Trim();
        var version    = ReleaseVersion.TryParse(trimmedTag);
        if (version is null) return null;

        // 与 release.yml 和 banned-api 规则一致：仅接受无构建元数据且带小写 v 前缀的规范 Tag。
        if (version.BuildMetadata is not null ||
            !string.Equals(trimmedTag, $"v{version}", StringComparison.Ordinal))
            return null;

        if (!HasCompleteReleaseAssets(assets, version)) return null;

        return new ReleaseCandidate(version, Draft: false, prerelease, htmlUrl, name, publishedAtUtc);
    }

    internal static bool HasCompleteReleaseAssets(IReadOnlyList<ReleaseAsset> assets, ReleaseVersion version)
    {
        if (assets.Count == 0) return false;

        var expectedCli       = $"TinyHarness-CLI-{version}-win-x64.zip";
        var expectedDesktop   = $"TinyHarness-Desktop-{version}-win-x64.zip";
        const string expectedChecksums = "SHA256SUMS.txt";

        var hasCli       = false;
        var hasDesktop   = false;
        var hasChecksums = false;

        foreach (var asset in assets)
        {
            if (string.IsNullOrEmpty(asset.Name)) continue;
            if (!string.Equals(asset.State, "uploaded", StringComparison.Ordinal)) continue;
            if (asset.Size <= 0) continue;

            if (string.Equals(asset.Name, expectedCli, StringComparison.Ordinal))
                hasCli = true;
            else if (string.Equals(asset.Name, expectedDesktop, StringComparison.Ordinal))
                hasDesktop = true;
            else if (string.Equals(asset.Name, expectedChecksums, StringComparison.Ordinal))
                hasChecksums = true;
        }

        return hasCli && hasDesktop && hasChecksums;
    }

    private static bool IsEligibleCandidate(ReleaseCandidate release, bool includePrerelease)
    {
        if (release.Draft) return false;
        if (release.Version.IsPrerelease) return includePrerelease;
        // SemVer 为正式版但 GitHub 标记为 prerelease 时直接排除，与 banned-api 保持一致。
        if (release.Prerelease) return false;
        return true;
    }

    internal static UpdateCheckResult Evaluate(
        ReleaseVersion local, IReadOnlyList<ReleaseCandidate> releases, UpdateChannel channel = UpdateChannel.Auto)
    {
        var includePrerelease = ShouldIncludePrerelease(local, channel);
        var candidates = releases.Where(release => IsEligibleCandidate(release, includePrerelease)).ToArray();
        if (candidates.Length == 0)
            return new UpdateCheckResult(UpdateCheckStatus.NoReleases, local, null,
                includePrerelease
                    ? "仓库中没有可用的发布版本。"
                    : "仓库中没有可用的正式发布版本。",
                null, null);

        var newest = candidates.OrderByDescending(release => release.Version)
                               .ThenByDescending(release => release.PublishedAt)
                               .First();
        if (newest.Version.CompareTo(local) <= 0)
            return new UpdateCheckResult(UpdateCheckStatus.UpToDate, local, newest.Version,
                includePrerelease
                    ? $"当前已是最新的预发布版本（{local}）。"
                    : $"当前已是最新版本（{local}）。",
                null, null);

        var trusted = IsTrustedReleaseUrlForVersion(newest.HtmlUrl, newest.Version)
            ? BuildTrustedReleaseUrlForVersion(newest.Version)
            : null;
        var message = includePrerelease
            ? $"发现较新的版本：{newest.Version}（当前 {local}）。"
            : $"发现新版本：{newest.Version}（当前 {local}）。";
        return new UpdateCheckResult(UpdateCheckStatus.UpdateAvailable, local, newest.Version, message, trusted,
                                     newest.Name);
    }

    internal static bool IsTrustedReleasePageUrl(string? url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri)) return false;
        if (uri.Scheme != Uri.UriSchemeHttps ||
            !string.IsNullOrEmpty(uri.UserInfo) ||
            !uri.IsDefaultPort ||
            !string.IsNullOrEmpty(uri.Query) ||
            !string.IsNullOrEmpty(uri.Fragment))
            return false;
        if (!string.Equals(uri.Host, "github.com", StringComparison.OrdinalIgnoreCase)) return false;
        var path   = uri.AbsolutePath;
        var prefix = $"/{Owner}/{Repo}/releases";
        return path.Equals(prefix, StringComparison.OrdinalIgnoreCase) ||
               path.StartsWith(prefix + "/tag/", StringComparison.OrdinalIgnoreCase);
    }

    private static HttpClient CreateClient(NetworkSettings? networkSettings, ICredentialStore? credentials)
    {
        var settings = networkSettings ?? new NetworkSettings();
        return ProviderTransportFactory.CreateHttpClientWithoutRedirects(settings, credentials);
    }
}

internal sealed record ReleaseAsset(string Name, string State, double Size);

internal sealed record ReleaseCandidate(
    ReleaseVersion Version, bool Draft, bool Prerelease, string? HtmlUrl, string? Name,
    DateTimeOffset? PublishedAt);
