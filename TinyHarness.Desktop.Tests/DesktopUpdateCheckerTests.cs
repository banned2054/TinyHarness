using System.Net;
using System.Net.Http.Headers;
using System.Text;
using NUnit.Framework;
using TinyHarness.Core.Models.Configuration;
using TinyHarness.Desktop.Services;
using TinyHarness.Desktop.ViewModels;

namespace TinyHarness.Desktop.Tests;

/// <summary>
///     <para>
///         版本解析、Banned.API /v1/ 更新清单、GitHub 回退、缓存、ETag/304、分来源冷却、并发合并与取消、
///         以及冷却到期 UI 自动恢复的离线测试。
///     </para>
///     <para>
///         Offline tests for version parsing, Banned.API /v1/ update manifest, GitHub fallback, caching, ETag/304,
///         per-source cooldown, concurrent coalescing and cancellation, and UI cooldown auto-recovery.
///     </para>
/// </summary>
[TestFixture]
[NonParallelizable]
public sealed class DesktopUpdateCheckerTests
{
    private static readonly DateTimeOffset BaseNow = new(2026, 12, 22, 10, 0, 0, TimeSpan.Zero);

    [SetUp]
    public void SetUp() => GitHubReleaseUpdateChecker.ResetCacheForTests();

    [TestCase("1.2.3", "1.2.3")]
    [TestCase("v1.2.3", "1.2.3")]
    [TestCase("V1.2.3", "1.2.3")]
    [TestCase("1.2.3-alpha.1", "1.2.3-alpha.1")]
    [TestCase("v1.2.3-rc.2+build.5", "1.2.3-rc.2")]
    [TestCase("1.2.3+abcd1234", "1.2.3")]
    public void ParsesSemVerWithOptionalVPrefixAndBuildMetadata(string input, string canonical)
    {
        var parsed = ReleaseVersion.TryParse(input);
        Assert.That(parsed, Is.Not.Null);
        Assert.That(parsed!.ToString(), Is.EqualTo(canonical));
    }

    [TestCase("")]
    [TestCase("abc")]
    [TestCase("1.2")]
    [TestCase("1.2.3.4")]
    [TestCase("1.2.x")]
    [TestCase("1.2.3-")]
    [TestCase("1.2.3-01")]
    [TestCase("-1.2.3")]
    public void RejectsInvalidVersionText(string input)
    {
        Assert.That(ReleaseVersion.TryParse(input), Is.Null);
    }

    [Test]
    public void OrdersVersionsBySemVerPrecedenceRules()
    {
        var ordered = new[]
        {
            "1.0.0-alpha", "1.0.0-alpha.1", "1.0.0-alpha.beta", "1.0.0-beta", "1.0.0-beta.2", "1.0.0-beta.11",
            "1.0.0-rc.1", "1.0.0", "1.0.0+build.9", "1.0.1", "1.1.0", "2.0.0"
        }.Select(text => ReleaseVersion.TryParse(text)!).ToArray();
        var sorted = ordered.OrderBy(version => version).Select(version => version.ToString()).ToArray();
        Assert.That(sorted, Is.EqualTo(ordered.Select(version => version.ToString()).ToArray()));
        Assert.That(ReleaseVersion.TryParse("1.0.0+build.1")!.CompareTo(ReleaseVersion.TryParse("1.0.0+build.2")),
                    Is.Zero, "构建元数据不参与优先级比较。");
        Assert.That(ReleaseVersion.TryParse("1.0.0")!.CompareTo(ReleaseVersion.TryParse("1.0.0-rc.1")), Is.GreaterThan(0));
    }

    [Test]
    public void StableChannelSelectsHighestStableReleaseAndIgnoresPrereleaseAndDraft()
    {
        var local = ReleaseVersion.TryParse("0.1.0")!;
        var releases = new[]
        {
            new ReleaseCandidate(ReleaseVersion.TryParse("0.2.0")!, false, false, "https://github.com/banned2054/TinyHarness/releases/tag/v0.2.0", null, null),
            new ReleaseCandidate(ReleaseVersion.TryParse("0.3.0-beta.1")!, false, true, "https://github.com/banned2054/TinyHarness/releases/tag/v0.3.0-beta.1", null, null),
            new ReleaseCandidate(ReleaseVersion.TryParse("0.4.0")!, true, false, "https://github.com/banned2054/TinyHarness/releases/tag/v0.4.0", null, null)
        };

        var result = GitHubReleaseUpdateChecker.Evaluate(local, releases);

        Assert.That(result.Status, Is.EqualTo(UpdateCheckStatus.UpdateAvailable));
        Assert.That(result.RemoteVersion!.ToString(), Is.EqualTo("0.2.0"));
        Assert.That(result.ReleasePageUrl, Is.EqualTo("https://github.com/banned2054/TinyHarness/releases/tag/v0.2.0"));
    }

    [Test]
    public void PrereleaseChannelCanDiscoverNewerPrereleaseAndStableReleases()
    {
        var local = ReleaseVersion.TryParse("0.1.0-alpha.1")!;
        var releases = new[]
        {
            new ReleaseCandidate(ReleaseVersion.TryParse("0.1.0-rc.1")!, false, true, "https://github.com/banned2054/TinyHarness/releases/tag/v0.1.0-rc.1", null, null),
            new ReleaseCandidate(ReleaseVersion.TryParse("0.1.0")!, false, false, "https://github.com/banned2054/TinyHarness/releases/tag/v0.1.0", null, null)
        };

        var result = GitHubReleaseUpdateChecker.Evaluate(local, releases);

        Assert.That(result.Status, Is.EqualTo(UpdateCheckStatus.UpdateAvailable));
        Assert.That(result.RemoteVersion!.ToString(), Is.EqualTo("0.1.0"));
    }

    [Test]
    public void UpToDateWhenNoCandidateIsNewer()
    {
        var local = ReleaseVersion.TryParse("1.2.0")!;
        var releases = new[]
        {
            new ReleaseCandidate(ReleaseVersion.TryParse("1.1.0")!, false, false, "https://github.com/banned2054/TinyHarness/releases/tag/v1.1.0", null, null),
            new ReleaseCandidate(ReleaseVersion.TryParse("1.2.0")!, false, false, "https://github.com/banned2054/TinyHarness/releases/tag/v1.2.0", null, null)
        };

        var result = GitHubReleaseUpdateChecker.Evaluate(local, releases);

        Assert.That(result.Status, Is.EqualTo(UpdateCheckStatus.UpToDate));
        Assert.That(result.CanOpenRelease, Is.False);
    }

    [Test]
    public void NoReleasesWhenOnlyPrereleaseCandidatesExistForStableChannel()
    {
        var local = ReleaseVersion.TryParse("1.0.0")!;
        var releases = new[]
        {
            new ReleaseCandidate(ReleaseVersion.TryParse("1.1.0-beta.1")!, false, true, "https://github.com/banned2054/TinyHarness/releases/tag/v1.1.0-beta.1", null, null)
        };

        var result = GitHubReleaseUpdateChecker.Evaluate(local, releases);

        Assert.That(result.Status, Is.EqualTo(UpdateCheckStatus.NoReleases));
    }

    [Test]
    public void UntrustedReleasePageUrlIsRejectedForUpdate()
    {
        var local = ReleaseVersion.TryParse("1.0.0")!;
        var releases = new[]
        {
            new ReleaseCandidate(ReleaseVersion.TryParse("1.1.0")!, false, false, "http://evil.example/release", null, null)
        };

        var result = GitHubReleaseUpdateChecker.Evaluate(local, releases);

        Assert.That(result.Status, Is.EqualTo(UpdateCheckStatus.UpdateAvailable));
        Assert.That(result.ReleasePageUrl, Is.Null);
        Assert.That(result.CanOpenRelease, Is.False);
    }

    [TestCase("https://github.com/banned2054/TinyHarness/releases/tag/v1.0.0", "1.0.0", true)]
    [TestCase("https://github.com/BANNED2054/tinyharness/releases/tag/v1.0.0", "1.0.0", true)]
    [TestCase("https://github.com/banned2054/TinyHarness/releases/tag/v1.0.1", "1.0.0", false)]
    [TestCase("https://github.com/banned2054/TinyHarness/releases/tag/1.0.0", "1.0.0", false)]
    [TestCase("https://github.com:8443/banned2054/TinyHarness/releases/tag/v1.0.0", "1.0.0", false)]
    [TestCase("https://github.com/banned2054/TinyHarness/releases/tag/v1.0.0?foo=bar", "1.0.0", false)]
    [TestCase("https://github.com/banned2054/TinyHarness/releases/tag/v1.0.0#top", "1.0.0", false)]
    [TestCase("http://github.com/banned2054/TinyHarness/releases/tag/v1.0.0", "1.0.0", false)]
    [TestCase("https://github.com/other/repo/releases/tag/v1.0.0", "1.0.0", false)]
    [TestCase("https://user@github.com/banned2054/TinyHarness/releases/tag/v1.0.0", "1.0.0", false)]
    public void StrictlyValidatesReleaseUrlForVersion(string url, string version, bool expected)
    {
        Assert.That(
            GitHubReleaseUpdateChecker.IsTrustedReleaseUrlForVersion(url, ReleaseVersion.TryParse(version)!),
            Is.EqualTo(expected));
    }

    [Test]
    public async Task NewV1ManifestParsesWithoutSchemaVersionOrTagAndIgnoresUnknownFields()
    {
        var clock    = new FakeTimeProvider(BaseNow);
        var requests = new List<Uri>();
        var handler  = new DelegateHandler((request, _) =>
        {
            requests.Add(request.RequestUri!);
            return Task.FromResult(Json("""
                {
                  "stable": null,
                  "prerelease": {
                    "version": "0.1.0-alpha.2",
                    "publishedAt": "2026-12-22T08:00:00.123Z",
                    "releaseUrl": "https://github.com/banned2054/TinyHarness/releases/tag/v0.1.0-alpha.2",
                    "extraField": "ignored"
                  },
                  "checkedAt": "2026-12-22T09:50:00.5Z",
                  "futureExtension": { "nested": true }
                }
                """));
        });

        var result = await GitHubReleaseUpdateChecker.CheckAsync(
            "0.1.0-alpha.1", null, null, CancellationToken.None,
            clientFactory: (_, _) => new HttpClient(handler), timeProvider: clock);

        Assert.That(requests.Single().AbsoluteUri, Is.EqualTo("https://api.banned.top/v1/tinyharness/versions"));
        Assert.That(result.Status, Is.EqualTo(UpdateCheckStatus.UpdateAvailable));
        Assert.That(result.RemoteVersion!.ToString(), Is.EqualTo("0.1.0-alpha.2"));
        Assert.That(result.ReleasePageUrl, Is.EqualTo("https://github.com/banned2054/TinyHarness/releases/tag/v0.1.0-alpha.2"));
    }

    [TestCase("""{"prerelease":null,"checkedAt":"2026-12-22T09:50:00Z"}""")]
    [TestCase("""{"stable":null,"checkedAt":"2026-12-22T09:50:00Z"}""")]
    [TestCase("""{"stable":null,"prerelease":null}""")]
    [TestCase("""{"stable":null,"prerelease":null,"checkedAt":"2026-12-22T17:50:00+08:00"}""")]
    [TestCase("""{"stable":null,"prerelease":null,"checkedAt":"not-a-dateZ"}""")]
    [TestCase("""{"stable":null,"prerelease":null,"checkedAt":"2026-12-21T15:59:59Z"}""")]
    [TestCase("""{"stable":null,"prerelease":null,"checkedAt":"2026-12-22T10:11:00Z"}""")]
    [TestCase("""{"stable":{"version":"v1.1.0","publishedAt":"2026-12-22T09:00:00Z","releaseUrl":"https://github.com/banned2054/TinyHarness/releases/tag/v1.1.0"},"prerelease":null,"checkedAt":"2026-12-22T09:50:00Z"}""")]
    [TestCase("""{"stable":{"version":"1.1.0-alpha.1","publishedAt":"2026-12-22T09:00:00Z","releaseUrl":"https://github.com/banned2054/TinyHarness/releases/tag/v1.1.0-alpha.1"},"prerelease":null,"checkedAt":"2026-12-22T09:50:00Z"}""")]
    [TestCase("""{"stable":null,"prerelease":{"version":"1.1.0","publishedAt":"2026-12-22T09:00:00Z","releaseUrl":"https://github.com/banned2054/TinyHarness/releases/tag/v1.1.0"},"checkedAt":"2026-12-22T09:50:00Z"}""")]
    [TestCase("""{"stable":{"version":"1.1.0","publishedAt":"2026-12-22T09:00:00Z","releaseUrl":"https://github.com/banned2054/TinyHarness/releases/tag/v9.9.9"},"prerelease":null,"checkedAt":"2026-12-22T09:50:00Z"}""")]
    [TestCase("""{"stable":{"version":"1.1.0","publishedAt":"2026-12-22T10:15:00Z","releaseUrl":"https://github.com/banned2054/TinyHarness/releases/tag/v1.1.0"},"prerelease":null,"checkedAt":"2026-12-22T09:50:00Z"}""")]
    public void RejectsInvalidMissingStaleOrFutureManifest(string json)
    {
        var result = GitHubReleaseUpdateChecker.EvaluateWorkerManifest(
            ReleaseVersion.TryParse("1.0.0")!, Encoding.UTF8.GetBytes(json), BaseNow);
        Assert.That(result, Is.Null);
    }

    [Test]
    public async Task EmptyValidManifestReturnsNoReleasesWithoutGitHubFallback()
    {
        var clock    = new FakeTimeProvider(BaseNow);
        var requests = new List<Uri>();
        var handler  = new DelegateHandler((request, _) =>
        {
            requests.Add(request.RequestUri!);
            return Task.FromResult(Json("""{"stable":null,"prerelease":null,"checkedAt":"2026-12-22T09:50:00Z"}"""));
        });

        var result = await GitHubReleaseUpdateChecker.CheckAsync(
            "0.1.0-alpha.1", null, null, CancellationToken.None,
            clientFactory: (_, _) => new HttpClient(handler), timeProvider: clock);

        Assert.That(requests, Has.Count.EqualTo(1));
        Assert.That(requests[0].Host, Is.EqualTo("api.banned.top"));
        Assert.That(result.Status, Is.EqualTo(UpdateCheckStatus.NoReleases));
    }

    [Test]
    public async Task GitHubRateLimitDoesNotBlockBannedApiOrValidCache()
    {
        var clock    = new FakeTimeProvider(BaseNow);
        var requests = new List<string>();
        var call     = 0;
        var handler  = new DelegateHandler((request, _) =>
        {
            requests.Add(request.RequestUri!.Host);
            call++;
            if (call == 1)
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable));
            if (call == 2)
            {
                var limited = new HttpResponseMessage(HttpStatusCode.TooManyRequests);
                limited.Headers.RetryAfter = new RetryConditionHeaderValue(TimeSpan.FromMinutes(10));
                return Task.FromResult(limited);
            }

            return Task.FromResult(Json("""
                {"stable":{"version":"1.2.0","publishedAt":"2026-12-22T09:00:00Z","releaseUrl":"https://github.com/banned2054/TinyHarness/releases/tag/v1.2.0"},"prerelease":null,"checkedAt":"2026-12-22T09:55:00Z"}
                """));
        });

        // 第一次：Banned.API 503 -> GitHub 429，记录 GitHub 独立冷却。
        var first = await GitHubReleaseUpdateChecker.CheckAsync(
            "1.0.0", null, null, CancellationToken.None,
            clientFactory: (_, _) => new HttpClient(handler), timeProvider: clock);
        Assert.That(first.IsRateLimited, Is.True);
        Assert.That(GitHubReleaseUpdateChecker.GetCooldownUntilUtc(UpdateSource.GitHub, null, BaseNow), Is.Not.Null);
        Assert.That(GitHubReleaseUpdateChecker.GetCooldownUntilUtc(UpdateSource.BannedApi, null, BaseNow), Is.Null);

        // 第二次：GitHub 仍在冷却期，但 Banned.API 不受阻断，成功返回并写入缓存。
        var second = await GitHubReleaseUpdateChecker.CheckAsync(
            "1.0.0", null, null, CancellationToken.None,
            clientFactory: (_, _) => new HttpClient(handler), timeProvider: clock);
        Assert.That(second.Status, Is.EqualTo(UpdateCheckStatus.UpdateAvailable));
        Assert.That(second.RemoteVersion!.ToString(), Is.EqualTo("1.2.0"));
        Assert.That(requests, Has.Count.EqualTo(3));

        // 第三次：有效成功缓存直接返回，不因 GitHub 冷却而失败，也不再发网络请求。
        var third = await GitHubReleaseUpdateChecker.CheckAsync(
            "1.0.0", null, null, CancellationToken.None,
            clientFactory: (_, _) => new HttpClient(handler), timeProvider: clock);
        Assert.That(third.Status, Is.EqualTo(UpdateCheckStatus.UpdateAvailable));
        Assert.That(requests, Has.Count.EqualTo(3));
    }

    [Test]
    public async Task BannedApiRateLimitFallsBackToGitHubAndBothLimitedStopsRequests()
    {
        var clock    = new FakeTimeProvider(BaseNow);
        var requests = new List<string>();
        var handler  = new DelegateHandler((request, _) =>
        {
            requests.Add(request.RequestUri!.Host);
            if (request.RequestUri.Host == "api.banned.top")
            {
                var limited = new HttpResponseMessage(HttpStatusCode.TooManyRequests);
                limited.Headers.RetryAfter = new RetryConditionHeaderValue(TimeSpan.FromMinutes(8));
                return Task.FromResult(limited);
            }

            if (requests.Count == 2)
            {
                return Task.FromResult(Json($"[{ReleaseJson("1.1.0")}]"));
            }

            var ghLimited = new HttpResponseMessage(HttpStatusCode.TooManyRequests);
            ghLimited.Headers.RetryAfter = new RetryConditionHeaderValue(TimeSpan.FromMinutes(4));
            return Task.FromResult(ghLimited);
        });

        // Banned.API 429 -> 回退 GitHub 成功。
        var first = await GitHubReleaseUpdateChecker.CheckAsync(
            "1.0.0", null, null, CancellationToken.None,
            clientFactory: (_, _) => new HttpClient(handler), timeProvider: clock);
        Assert.That(first.Status, Is.EqualTo(UpdateCheckStatus.UpdateAvailable));
        Assert.That(requests, Is.EqualTo(new[] { "api.banned.top", "api.github.com" }));

        // 主动刷新：绕过普通成功缓存，跳过冷却中的 Banned.API，直接尝试 GitHub 并收到 429。
        var second = await GitHubReleaseUpdateChecker.CheckAsync(
            "1.0.0", null, null, CancellationToken.None, forceRefresh: true,
            clientFactory: (_, _) => new HttpClient(handler), timeProvider: clock);
        Assert.That(second.IsRateLimited, Is.True);
        Assert.That(second.Message, Does.Contain("更新服务"));
        Assert.That(second.Message, Does.Contain("GitHub API"));
        Assert.That(requests, Is.EqualTo(new[] { "api.banned.top", "api.github.com", "api.github.com" }));

        // 两个来源均冷却：即使 forceRefresh 也禁止发起请求。
        var third = await GitHubReleaseUpdateChecker.CheckAsync(
            "1.0.0", null, null, CancellationToken.None, forceRefresh: true,
            clientFactory: (_, _) => new HttpClient(handler), timeProvider: clock);
        Assert.That(third.IsRateLimited, Is.True);
        Assert.That(requests, Has.Count.EqualTo(3));
    }

    [Test]
    public async Task ETag304ReusesFreshEntityAndFallsBackWhenMissingOrStale()
    {
        var clock   = new FakeTimeProvider(BaseNow);
        var ifMatch = new List<string?>();
        var hosts   = new List<string>();
        var step    = 0;
        var handler = new DelegateHandler((request, _) =>
        {
            hosts.Add(request.RequestUri!.Host);
            ifMatch.Add(request.Headers.IfNoneMatch.FirstOrDefault()?.Tag);
            step++;
            if (step == 1)
            {
                var response = Json("""
                    {"stable":{"version":"1.2.0","publishedAt":"2026-12-22T09:00:00Z","releaseUrl":"https://github.com/banned2054/TinyHarness/releases/tag/v1.2.0"},"prerelease":null,"checkedAt":"2026-12-22T09:50:00Z"}
                    """);
                response.Headers.ETag = new EntityTagHeaderValue("\"v1-abc\"");
                return Task.FromResult(response);
            }

            if (request.RequestUri.Host == "api.banned.top")
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotModified));

            return Task.FromResult(Json($"[{ReleaseJson("1.3.0")}]"));
        });

        var first = await GitHubReleaseUpdateChecker.CheckAsync(
            "1.0.0", null, null, CancellationToken.None,
            clientFactory: (_, _) => new HttpClient(handler), timeProvider: clock);
        Assert.That(first.RemoteVersion!.ToString(), Is.EqualTo("1.2.0"));
        Assert.That(ifMatch[0], Is.Null);

        // 主动刷新：携带 If-None-Match 并收到 304 -> 复用新鲜实体。
        var second = await GitHubReleaseUpdateChecker.CheckAsync(
            "1.0.0", null, null, CancellationToken.None, forceRefresh: true,
            clientFactory: (_, _) => new HttpClient(handler), timeProvider: clock);
        Assert.That(ifMatch[1], Is.EqualTo("\"v1-abc\""));
        Assert.That(second.RemoteVersion!.ToString(), Is.EqualTo("1.2.0"));
        Assert.That(hosts, Is.EqualTo(new[] { "api.banned.top", "api.banned.top" }));

        // 时间推进 19 小时，缓存实体已过期 -> 304 必须回退 GitHub。
        clock.Advance(TimeSpan.FromHours(19));
        var third = await GitHubReleaseUpdateChecker.CheckAsync(
            "1.0.0", null, null, CancellationToken.None, forceRefresh: true,
            clientFactory: (_, _) => new HttpClient(handler), timeProvider: clock);
        Assert.That(third.RemoteVersion!.ToString(), Is.EqualTo("1.3.0"));
        Assert.That(hosts.Skip(2), Is.EqualTo(new[] { "api.banned.top", "api.github.com" }));

        // 无缓存实体却收到 304 -> 必须回退 GitHub。
        GitHubReleaseUpdateChecker.ResetCacheForTests();
        var noEntityHandler = new DelegateHandler((request, _) =>
            Task.FromResult(request.RequestUri!.Host == "api.banned.top"
                ? new HttpResponseMessage(HttpStatusCode.NotModified)
                : Json($"[{ReleaseJson("1.4.0")}]")));
        var fourth = await GitHubReleaseUpdateChecker.CheckAsync(
            "1.0.0", null, null, CancellationToken.None,
            clientFactory: (_, _) => new HttpClient(noEntityHandler), timeProvider: clock);
        Assert.That(fourth.RemoteVersion!.ToString(), Is.EqualTo("1.4.0"));
    }

    [Test]
    public async Task SameKeyCoalescesAndDifferentNetworkConfigIsolates()
    {
        var clock     = new FakeTimeProvider(BaseNow);
        var callCount = 0;
        var gate      = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var handler   = new DelegateHandler(async (request, ct) =>
        {
            var current = Interlocked.Increment(ref callCount);
            if (current == 1) await gate.Task.WaitAsync(ct);
            return Json("""{"stable":null,"prerelease":null,"checkedAt":"2026-12-22T09:50:00Z"}""");
        });

        var t1 = GitHubReleaseUpdateChecker.CheckAsync(
            "1.0.0", new NetworkSettings(), null, CancellationToken.None,
            clientFactory: (_, _) => new HttpClient(handler), timeProvider: clock);
        var t2 = GitHubReleaseUpdateChecker.CheckAsync(
            "1.0.0", new NetworkSettings(), null, CancellationToken.None, forceRefresh: true,
            clientFactory: (_, _) => new HttpClient(handler), timeProvider: clock);

        var proxySettings = new NetworkSettings
        {
            Proxies = [new ProxyDefinition { Id = "p1", Protocol = ProxyProtocol.Http, Host = "proxy.local", Port = 8080 }],
            DefaultRoute = new NetworkRoute { Mode = NetworkMode.Proxy, ProxyId = "p1" }
        };
        var t3 = GitHubReleaseUpdateChecker.CheckAsync(
            "1.0.0", proxySettings, null, CancellationToken.None,
            clientFactory: (_, _) => new HttpClient(handler), timeProvider: clock);

        gate.SetResult();
        var results = await Task.WhenAll(t1, t2, t3);

        Assert.That(results.All(r => r.Status == UpdateCheckStatus.NoReleases), Is.True);
        Assert.That(callCount, Is.EqualTo(2), "同 Key（含 forceRefresh）应合并，不同网络路由应隔离。");
    }

    [Test]
    public async Task SingleWaiterCancelDoesNotCancelOthersAndLastWaiterCancelsUnderlyingRequest()
    {
        var clock             = new FakeTimeProvider(BaseNow);
        var underlyingCancel  = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var started           = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var gate              = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var handlerCalls      = 0;
        var handler           = new DelegateHandler(async (_, ct) =>
        {
            Interlocked.Increment(ref handlerCalls);
            started.TrySetResult();
            try
            {
                await gate.Task.WaitAsync(ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                underlyingCancel.TrySetResult();
                throw;
            }

            return Json("""{"stable":null,"prerelease":null,"checkedAt":"2026-12-22T09:50:00Z"}""");
        });

        using var cts1 = new CancellationTokenSource();
        using var cts2 = new CancellationTokenSource();
        var w1 = GitHubReleaseUpdateChecker.CheckAsync(
            "1.0.0", null, null, cts1.Token, clientFactory: (_, _) => new HttpClient(handler), timeProvider: clock);
        await started.Task;
        var w2 = GitHubReleaseUpdateChecker.CheckAsync(
            "1.0.0", null, null, cts2.Token, clientFactory: (_, _) => new HttpClient(handler), timeProvider: clock);

        // 单个等待者取消不得取消底层请求。
        cts1.Cancel();
        try
        {
            await w1;
            Assert.Fail("单个等待者取消时自身任务应取消。");
        }
        catch (OperationCanceledException)
        {
        }

        Assert.That(underlyingCancel.Task.IsCompleted, Is.False);
        Assert.That(handlerCalls, Is.EqualTo(1), "w2 必须复用 w1 的在途请求。");

        // 最后一个等待者取消必须取消底层请求。
        cts2.Cancel();
        try
        {
            await w2;
            Assert.Fail("最后一个等待者取消时自身任务应取消。");
        }
        catch (OperationCanceledException)
        {
        }

        await underlyingCancel.Task.WaitAsync(TimeSpan.FromSeconds(2));
    }

    [Test]
    public async Task SynchronousCompletionCleansUpInFlightProperly()
    {
        var clock   = new FakeTimeProvider(BaseNow);
        var calls   = 0;
        var handler = new DelegateHandler((_, _) =>
        {
            calls++;
            return Task.FromResult(Json("""{"stable":null,"prerelease":null,"checkedAt":"2026-12-22T09:50:00Z"}"""));
        });

        var r1 = await GitHubReleaseUpdateChecker.CheckAsync(
            "1.0.0", null, null, CancellationToken.None,
            clientFactory: (_, _) => new HttpClient(handler), timeProvider: clock);
        var r2 = await GitHubReleaseUpdateChecker.CheckAsync(
            "1.0.0", null, null, CancellationToken.None, forceRefresh: true,
            clientFactory: (_, _) => new HttpClient(handler), timeProvider: clock);

        Assert.That(r1.Status, Is.EqualTo(UpdateCheckStatus.NoReleases));
        Assert.That(r2.Status, Is.EqualTo(UpdateCheckStatus.NoReleases));
        Assert.That(calls, Is.EqualTo(2));
    }

    [Test]
    public async Task UpdateDialogCooldownExpiryAutoRestoresWithoutNetworkCall()
    {
        var clock     = new FakeTimeProvider(BaseNow);
        var checkRuns = 0;
        var changed   = new List<string>();
        using var model = new UpdateDialogViewModel(
            (_, _) =>
            {
                checkRuns++;
                return Task.FromResult(UpdateCheckResult.RateLimited("频率受限", BaseNow.AddMinutes(5)));
            },
            _ => { },
            timeProvider: clock,
            dispatch: action => action());
        model.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName is not null) changed.Add(e.PropertyName);
        };

        await model.CheckAsync();
        Assert.That(checkRuns, Is.EqualTo(1));
        Assert.That(model.IsInCooldown, Is.True);
        Assert.That(model.CanTriggerCheck, Is.False);
        Assert.That(model.HasCooldownNotice, Is.True);

        changed.Clear();
        clock.Advance(TimeSpan.FromMinutes(5));

        Assert.That(model.IsInCooldown, Is.False);
        Assert.That(model.CanTriggerCheck, Is.True);
        Assert.That(model.HasCooldownNotice, Is.False);
        Assert.That(changed, Does.Contain(nameof(UpdateDialogViewModel.CanTriggerCheck)));
        Assert.That(checkRuns, Is.EqualTo(1), "冷却到期不得自动发起网络请求。");
    }

    [Test]
    public async Task UpdateDialogCancelsInFlightAndIgnoresLateResults()
    {
        var gate   = new TaskCompletionSource<UpdateCheckResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var opened = new List<string>();
        var model  = new UpdateDialogViewModel(_ => gate.Task, opened.Add);

        var running = model.CheckAsync();
        Assert.That(model.Status, Is.EqualTo(UpdateCheckStatus.Checking));
        model.Dispose();
        gate.SetResult(new UpdateCheckResult(UpdateCheckStatus.UpdateAvailable, null, null, "发现新版本", null, null));
        await running;

        Assert.That(model.Status, Is.EqualTo(UpdateCheckStatus.Checking));
    }

    [Test]
    public async Task UpdateDialogOpensOnlyTrustedReleasePage()
    {
        var opened = new List<string>();
        var model = new UpdateDialogViewModel(_ => Task.FromResult(new UpdateCheckResult(
            UpdateCheckStatus.UpdateAvailable, ReleaseVersion.TryParse("1.0.0"), ReleaseVersion.TryParse("1.1.0"),
            "发现新版本", "https://github.com/banned2054/TinyHarness/releases/tag/v1.1.0", null)), opened.Add);
        await model.CheckAsync();
        model.OpenPageCommand.Execute(null);
        Assert.That(opened, Is.EqualTo(new[] { "https://github.com/banned2054/TinyHarness/releases/tag/v1.1.0" }));
    }

    [Test]
    public async Task GitHubFallbackHandlesPaginationRateLimitAndOffHostRedirect()
    {
        var requests = new List<Uri>();
        var page1 = Json($"[{ReleaseJson("1.0.0-alpha.2", prerelease: true)}]");
        page1.Headers.TryAddWithoutValidation("Link", "<https://api.github.com/repos/banned2054/TinyHarness/releases?per_page=100&page=2>; rel=\"next\"");
        var page2 = Json($"[{ReleaseJson("1.0.0-rc.1", prerelease: true)}]");
        page2.Headers.TryAddWithoutValidation("Link", "<https://evil.example/repos/banned2054/TinyHarness/releases?page=3>; rel=\"next\"");

        var invalidNext = await GitHubReleaseUpdateChecker.CheckWithClientAsync(
            ReleaseVersion.TryParse("1.0.0-alpha.1")!,
            new HttpClient(new SequenceHandler([page1, page2], requests)), CancellationToken.None);
        Assert.That(requests, Has.Count.EqualTo(2));
        Assert.That(requests[0].PathAndQuery, Is.EqualTo("/repos/banned2054/TinyHarness/releases?per_page=100"));
        Assert.That(invalidNext.Status, Is.EqualTo(UpdateCheckStatus.Failed));

        var redirect = new HttpResponseMessage(HttpStatusCode.PermanentRedirect);
        redirect.Headers.Location = new Uri("https://evil.example/releases/latest");
        var redirected = await GitHubReleaseUpdateChecker.CheckWithClientAsync(
            ReleaseVersion.TryParse("1.0.0")!,
            new HttpClient(new DelegateHandler((_, _) => Task.FromResult(redirect))), CancellationToken.None);
        Assert.That(redirected.Status, Is.EqualTo(UpdateCheckStatus.Failed));
    }

    [TestCase("complete")]
    [TestCase("complete-with-extra")]
    [TestCase("missing-cli")]
    [TestCase("missing-desktop")]
    [TestCase("missing-checksums")]
    [TestCase("uploading-state")]
    [TestCase("zero-size")]
    [TestCase("wrong-asset-version")]
    [TestCase("empty-assets")]
    public void GitHubReleaseAssetCompletenessMatchesBannedApiRules(string scenario)
    {
        const string version = "0.2.0";
        var assets = scenario switch
        {
            "complete"            => CompleteAssetsJson(version),
            "complete-with-extra" => $"{CompleteAssetsJson(version)[..^1]},{{\"name\":\"RELEASE_NOTES.md\",\"state\":\"uploaded\",\"size\":1024}}]",
            "missing-cli"         => $$"""[{"name":"TinyHarness-Desktop-{{version}}-win-x64.zip","state":"uploaded","size":200},{"name":"SHA256SUMS.txt","state":"uploaded","size":128}]""",
            "missing-desktop"     => $$"""[{"name":"TinyHarness-CLI-{{version}}-win-x64.zip","state":"uploaded","size":100},{"name":"SHA256SUMS.txt","state":"uploaded","size":128}]""",
            "missing-checksums"   => $$"""[{"name":"TinyHarness-CLI-{{version}}-win-x64.zip","state":"uploaded","size":100},{"name":"TinyHarness-Desktop-{{version}}-win-x64.zip","state":"uploaded","size":200}]""",
            "uploading-state"     => $$"""[{"name":"TinyHarness-CLI-{{version}}-win-x64.zip","state":"uploaded","size":100},{"name":"TinyHarness-Desktop-{{version}}-win-x64.zip","state":"uploaded","size":200},{"name":"SHA256SUMS.txt","state":"starter","size":128}]""",
            "zero-size"           => $$"""[{"name":"TinyHarness-CLI-{{version}}-win-x64.zip","state":"uploaded","size":100},{"name":"TinyHarness-Desktop-{{version}}-win-x64.zip","state":"uploaded","size":200},{"name":"SHA256SUMS.txt","state":"uploaded","size":0}]""",
            "wrong-asset-version" => CompleteAssetsJson("0.1.0"),
            "empty-assets"        => "[]",
            _                     => throw new ArgumentOutOfRangeException(nameof(scenario))
        };

        var body       = Encoding.UTF8.GetBytes($"[{ReleaseJson(version, assetsJson: assets)}]");
        var candidates = GitHubReleaseUpdateChecker.Deserialize(body);
        var expected   = scenario is "complete" or "complete-with-extra" ? 1 : 0;

        Assert.That(candidates, Has.Count.EqualTo(expected), $"scenario={scenario}");
    }

    [Test]
    public async Task StableFallbackQueriesReleaseListAndSelectsOlderCompleteRelease()
    {
        var requests = new List<Uri>();
        var body = $"[{ReleaseJson("0.3.0", assetsJson: "[]")},{ReleaseJson("0.2.0")}]";
        var handler = new DelegateHandler((request, _) =>
        {
            requests.Add(request.RequestUri!);
            return Task.FromResult(request.RequestUri!.Host == "api.banned.top"
                ? new HttpResponseMessage(HttpStatusCode.ServiceUnavailable)
                : Json(body));
        });

        var result = await GitHubReleaseUpdateChecker.CheckAsync(
            "0.1.0", null, null, CancellationToken.None,
            clientFactory: (_, _) => new HttpClient(handler), timeProvider: new FakeTimeProvider(BaseNow));

        Assert.That(requests.Select(u => u.Host), Is.EqualTo(new[] { "api.banned.top", "api.github.com" }));
        Assert.That(requests[1].PathAndQuery, Is.EqualTo("/repos/banned2054/TinyHarness/releases?per_page=100"));
        Assert.That(result.Status, Is.EqualTo(UpdateCheckStatus.UpdateAvailable));
        Assert.That(result.RemoteVersion!.ToString(), Is.EqualTo("0.2.0"));
    }

    [Test]
    public async Task AllIncompleteReleasesReturnNoReleasesWhileMalformedUpstreamReturnsFailed()
    {
        var incomplete = await GitHubReleaseUpdateChecker.CheckWithClientAsync(
            ReleaseVersion.TryParse("0.1.0")!,
            new HttpClient(new DelegateHandler((_, _) =>
                Task.FromResult(Json($"[{ReleaseJson("0.2.0", assetsJson: "[]")}]")))),
            CancellationToken.None);
        Assert.That(incomplete.Status, Is.EqualTo(UpdateCheckStatus.NoReleases));

        var emptyList = await GitHubReleaseUpdateChecker.CheckWithClientAsync(
            ReleaseVersion.TryParse("0.1.0")!,
            new HttpClient(new DelegateHandler((_, _) => Task.FromResult(Json("[]")))),
            CancellationToken.None);
        Assert.That(emptyList.Status, Is.EqualTo(UpdateCheckStatus.NoReleases));

        string[] malformedPayloads =
        [
            "{}",
            "null",
            "[null]",
            // tag_name / draft / prerelease 结构异常
            """[{"tag_name":"","draft":false,"prerelease":false,"published_at":"2026-12-22T09:00:00Z","assets":[]}]""",
            """[{"tag_name":"v0.2.0","prerelease":false,"published_at":"2026-12-22T09:00:00Z","assets":[]}]""",
            """[{"tag_name":"v0.2.0","draft":false,"published_at":"2026-12-22T09:00:00Z","assets":[]}]""",
            """[{"tag_name":"v0.2.0","draft":"false","prerelease":false,"published_at":"2026-12-22T09:00:00Z","assets":[]}]""",
            // published_at 缺失、null 或非 UTC
            """[{"tag_name":"v0.2.0","draft":false,"prerelease":false,"assets":[]}]""",
            """[{"tag_name":"v0.2.0","draft":false,"prerelease":false,"published_at":null,"assets":[]}]""",
            """[{"tag_name":"v0.2.0","draft":false,"prerelease":false,"published_at":"2026-12-22T17:00:00+08:00","assets":[]}]""",
            """[{"tag_name":"v0.2.0","draft":false,"prerelease":false,"published_at":"invalid","assets":[]}]""",
            // assets 缺失、null 或类型错误
            """[{"tag_name":"v0.2.0","draft":false,"prerelease":false,"published_at":"2026-12-22T09:00:00Z"}]""",
            """[{"tag_name":"v0.2.0","draft":false,"prerelease":false,"published_at":"2026-12-22T09:00:00Z","assets":null}]""",
            """[{"tag_name":"v0.2.0","draft":false,"prerelease":false,"published_at":"2026-12-22T09:00:00Z","assets":{}}]""",
            """[{"tag_name":"v0.2.0","draft":false,"prerelease":false,"published_at":"2026-12-22T09:00:00Z","assets":[null]}]""",
            // 附件缺少 name / state / size 或类型错误 / 负数
            """[{"tag_name":"v0.2.0","draft":false,"prerelease":false,"published_at":"2026-12-22T09:00:00Z","assets":[{"state":"uploaded","size":123}]}]""",
            """[{"tag_name":"v0.2.0","draft":false,"prerelease":false,"published_at":"2026-12-22T09:00:00Z","assets":[{"name":"SHA256SUMS.txt","size":123}]}]""",
            """[{"tag_name":"v0.2.0","draft":false,"prerelease":false,"published_at":"2026-12-22T09:00:00Z","assets":[{"name":"SHA256SUMS.txt","state":"uploaded"}]}]""",
            """[{"tag_name":"v0.2.0","draft":false,"prerelease":false,"published_at":"2026-12-22T09:00:00Z","assets":[{"name":"SHA256SUMS.txt","state":"uploaded","size":"123"}]}]""",
            """[{"tag_name":"v0.2.0","draft":false,"prerelease":false,"published_at":"2026-12-22T09:00:00Z","assets":[{"name":"SHA256SUMS.txt","state":"uploaded","size":-1}]}]""",
            """[{"tag_name":"v0.2.0","draft":false,"prerelease":false,"published_at":"2026-12-22T09:00:00Z","assets":[{"name":123,"state":"uploaded","size":10}]}]""",
            """[{"tag_name":"v0.2.0","draft":false,"prerelease":false,"published_at":"2026-12-22T09:00:00Z","assets":[{"name":"SHA256SUMS.txt","state":true,"size":10}]}]""",
            // Draft 如果提供了字段但结构异常，也必须拒绝
            """[{"tag_name":"v0.2.0","draft":true,"prerelease":false,"published_at":"bad-date"}]""",
            """[{"tag_name":"v0.2.0","draft":true,"prerelease":false,"assets":{}}]""",
            // 合法条目中混入异常条目，整批应失败而非返回部分成功结论
            $"[{ReleaseJson("0.2.0")}," + """{"tag_name":"v0.3.0","draft":false,"prerelease":false,"assets":[]}]"""
        ];
        foreach (var payload in malformedPayloads)
        {
            var result = await GitHubReleaseUpdateChecker.CheckWithClientAsync(
                ReleaseVersion.TryParse("0.1.0")!,
                new HttpClient(new DelegateHandler((_, _) => Task.FromResult(Json(payload)))),
                CancellationToken.None);
            Assert.That(result.Status, Is.EqualTo(UpdateCheckStatus.Failed), $"payload={payload}");
        }
    }

    [Test]
    public async Task ValidDraftWithIncompleteFieldsIsAllowedAndMalformedUpstreamIsNotCached()
    {
        var clock = new FakeTimeProvider(BaseNow);
        var call  = 0;
        var handler = new DelegateHandler((request, _) =>
        {
            if (request.RequestUri!.Host == "api.banned.top")
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable));

            call++;
            if (call == 1)
                return Task.FromResult(Json("""[{"tag_name":"v0.2.0","draft":false,"prerelease":false,"published_at":"2026-12-22T09:00:00Z"}]"""));
            if (call == 2)
                return Task.FromResult(Json("""[{"tag_name":"v0.9.0-draft","draft":true,"prerelease":false,"published_at":null,"assets":null},{"tag_name":"v0.8.0-draft","draft":true,"prerelease":false}]"""));

            return Task.FromResult(Json($"[{ReleaseJson("0.2.0")}]"));
        });

        // 第一次：上游缺少 assets -> Failed，不得缓存。
        var first = await GitHubReleaseUpdateChecker.CheckAsync(
            "0.1.0", null, null, CancellationToken.None,
            clientFactory: (_, _) => new HttpClient(handler), timeProvider: clock);
        Assert.That(first.Status, Is.EqualTo(UpdateCheckStatus.Failed));

        // 第二次：不命中缓存，合法 draft 返回 NoReleases。
        var second = await GitHubReleaseUpdateChecker.CheckAsync(
            "0.1.0", null, null, CancellationToken.None,
            clientFactory: (_, _) => new HttpClient(handler), timeProvider: clock);
        Assert.That(second.Status, Is.EqualTo(UpdateCheckStatus.NoReleases));
        Assert.That(call, Is.EqualTo(2));

        // 主动刷新后可恢复出完整版本。
        var third = await GitHubReleaseUpdateChecker.CheckAsync(
            "0.1.0", null, null, CancellationToken.None, forceRefresh: true,
            clientFactory: (_, _) => new HttpClient(handler), timeProvider: clock);
        Assert.That(third.Status, Is.EqualTo(UpdateCheckStatus.UpdateAvailable));
        Assert.That(third.RemoteVersion!.ToString(), Is.EqualTo("0.2.0"));
    }

    [Test]
    public async Task StablePaginationMixesCompleteAndIncompleteReleasesAcrossPages()
    {
        var requests = new List<Uri>();
        var page1 = Json($"[{ReleaseJson("0.4.0", assetsJson: "[]")},{ReleaseJson("0.3.0-rc.1", prerelease: true)}]");
        page1.Headers.TryAddWithoutValidation("Link", "<https://api.github.com/repos/banned2054/TinyHarness/releases?per_page=100&page=2>; rel=\"next\"");
        var page2 = Json($"[{ReleaseJson("0.2.0")}]");

        var result = await GitHubReleaseUpdateChecker.CheckWithClientAsync(
            ReleaseVersion.TryParse("0.1.0")!,
            new HttpClient(new SequenceHandler([page1, page2], requests)),
            CancellationToken.None);

        Assert.That(requests, Has.Count.EqualTo(2));
        Assert.That(result.Status, Is.EqualTo(UpdateCheckStatus.UpdateAvailable));
        Assert.That(result.RemoteVersion!.ToString(), Is.EqualTo("0.2.0"));
    }

    [Test]
    public async Task PaginationLimitSucceedsWithoutNextLinkAndFailsWhenMorePagesExist()
    {
        var exactRequests = new List<Uri>();
        var exactPages    = new HttpResponseMessage[GitHubReleaseUpdateChecker.MaxReleasePages];
        for (var i = 0; i < exactPages.Length; i++)
        {
            var body = i == exactPages.Length - 1 ? $"[{ReleaseJson("0.2.0")}]" : "[]";
            var page = Json(body);
            if (i < exactPages.Length - 1)
                page.Headers.TryAddWithoutValidation(
                    "Link",
                    $"<https://api.github.com/repos/banned2054/TinyHarness/releases?per_page=100&page={i + 2}>; rel=\"next\"");
            exactPages[i] = page;
        }

        var exactResult = await GitHubReleaseUpdateChecker.CheckWithClientAsync(
            ReleaseVersion.TryParse("0.1.0")!,
            new HttpClient(new SequenceHandler(exactPages, exactRequests)),
            CancellationToken.None);
        Assert.That(exactRequests, Has.Count.EqualTo(GitHubReleaseUpdateChecker.MaxReleasePages));
        Assert.That(exactResult.Status, Is.EqualTo(UpdateCheckStatus.UpdateAvailable));
        Assert.That(exactResult.RemoteVersion!.ToString(), Is.EqualTo("0.2.0"));

        var truncatedRequests = new List<Uri>();
        var truncatedPages    = new HttpResponseMessage[GitHubReleaseUpdateChecker.MaxReleasePages];
        for (var i = 0; i < truncatedPages.Length; i++)
        {
            var page = Json("[]");
            page.Headers.TryAddWithoutValidation(
                "Link",
                $"<https://api.github.com/repos/banned2054/TinyHarness/releases?per_page=100&page={i + 2}>; rel=\"next\"");
            truncatedPages[i] = page;
        }

        var truncatedResult = await GitHubReleaseUpdateChecker.CheckWithClientAsync(
            ReleaseVersion.TryParse("0.1.0")!,
            new HttpClient(new SequenceHandler(truncatedPages, truncatedRequests)),
            CancellationToken.None);
        Assert.That(truncatedRequests, Has.Count.EqualTo(GitHubReleaseUpdateChecker.MaxReleasePages));
        Assert.That(truncatedResult.Status, Is.EqualTo(UpdateCheckStatus.Failed));
        Assert.That(truncatedResult.Message, Does.Contain("分页上限"));
    }

    [TestCase(HttpStatusCode.NotFound)]
    [TestCase(HttpStatusCode.InternalServerError)]
    public async Task SubsequentPageErrorReturnsFailedWithoutPartialSuccess(HttpStatusCode secondPageStatus)
    {
        var clock    = new FakeTimeProvider(BaseNow);
        var requests = new List<Uri>();
        var handler = new DelegateHandler((request, _) =>
        {
            requests.Add(request.RequestUri!);
            if (request.RequestUri!.Host == "api.banned.top")
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable));
            if (request.RequestUri.Query.Contains("page=2", StringComparison.Ordinal))
                return Task.FromResult(new HttpResponseMessage(secondPageStatus));
            var page1 = Json($"[{ReleaseJson("0.2.0")}]");
            page1.Headers.TryAddWithoutValidation(
                "Link",
                "<https://api.github.com/repos/banned2054/TinyHarness/releases?per_page=100&page=2>; rel=\"next\"");
            return Task.FromResult(page1);
        });

        var result = await GitHubReleaseUpdateChecker.CheckAsync(
            "0.1.0", null, null, CancellationToken.None,
            clientFactory: (_, _) => new HttpClient(handler), timeProvider: clock);
        Assert.That(result.Status, Is.EqualTo(UpdateCheckStatus.Failed));

        // 失败结果不得进入成功缓存：再次调用必须重新发起请求。
        var second = await GitHubReleaseUpdateChecker.CheckAsync(
            "0.1.0", null, null, CancellationToken.None,
            clientFactory: (_, _) => new HttpClient(handler), timeProvider: clock);
        Assert.That(second.Status, Is.EqualTo(UpdateCheckStatus.Failed));
        Assert.That(requests.Count(u => u.Host == "api.github.com"), Is.EqualTo(4));
    }

    [Test]
    public async Task FirstPage404ReturnsFailedInsteadOfNoReleases()
    {
        var result = await GitHubReleaseUpdateChecker.CheckWithClientAsync(
            ReleaseVersion.TryParse("0.1.0")!,
            new HttpClient(new DelegateHandler((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound)))),
            CancellationToken.None);
        Assert.That(result.Status, Is.EqualTo(UpdateCheckStatus.Failed));
        Assert.That(result.Message, Does.Contain("404"));
    }

    [TestCase("<https://api.github.com/repos/other/repo/releases?per_page=100&page=2>; rel=\"next\"")]
    [TestCase("<https://evil.example/repos/banned2054/TinyHarness/releases?per_page=100&page=2>; rel=\"next\"")]
    [TestCase("<https://api.github.com/repos/banned2054/TinyHarness/issues?page=2>; rel=\"next\"")]
    [TestCase("<https://api.github.com/repos/banned2054/TinyHarness/releases?per_page=101&page=2>; rel=\"next\"")]
    [TestCase("<https://api.github.com/repos/banned2054/TinyHarness/releases?foo=bar&page=2>; rel=\"next\"")]
    [TestCase("<not-a-uri>; rel=\"next\"")]
    [TestCase("broken-next-link; rel=\"next\"")]
    [TestCase("<https://api.github.com/repos/banned2054/TinyHarness/releases?per_page=100>; rel=\"next\"")]
    public async Task InvalidOrCircularPaginationLinksReturnFailed(string linkHeader)
    {
        var requests = new List<Uri>();
        var page1    = Json($"[{ReleaseJson("0.2.0")}]");
        page1.Headers.TryAddWithoutValidation("Link", linkHeader);

        var result = await GitHubReleaseUpdateChecker.CheckWithClientAsync(
            ReleaseVersion.TryParse("0.1.0")!,
            new HttpClient(new DelegateHandler((request, _) =>
            {
                requests.Add(request.RequestUri!);
                return Task.FromResult(page1);
            })),
            CancellationToken.None);

        Assert.That(requests, Has.Count.EqualTo(1));
        Assert.That(result.Status, Is.EqualTo(UpdateCheckStatus.Failed));
    }

    [Test]
    public async Task SubsequentPageMalformedJsonAndCancellationBehaveCorrectly()
    {
        var page1 = Json($"[{ReleaseJson("0.2.0")}]");
        page1.Headers.TryAddWithoutValidation(
            "Link",
            "<https://api.github.com/repos/banned2054/TinyHarness/releases?per_page=100&page=2>; rel=\"next\"");
        var badPage2 = Json("{invalid-json");

        var malformedResult = await GitHubReleaseUpdateChecker.CheckWithClientAsync(
            ReleaseVersion.TryParse("0.1.0")!,
            new HttpClient(new SequenceHandler([page1, badPage2], [])),
            CancellationToken.None);
        Assert.That(malformedResult.Status, Is.EqualTo(UpdateCheckStatus.Failed));

        using var cts = new CancellationTokenSource();
        var cancelPage1 = Json($"[{ReleaseJson("0.2.0")}]");
        cancelPage1.Headers.TryAddWithoutValidation(
            "Link",
            "<https://api.github.com/repos/banned2054/TinyHarness/releases?per_page=100&page=2>; rel=\"next\"");
        var handler = new DelegateHandler((request, ct) =>
        {
            if (request.RequestUri!.Query.Contains("page=2", StringComparison.Ordinal))
            {
                cts.Cancel();
                ct.ThrowIfCancellationRequested();
            }

            return Task.FromResult(cancelPage1);
        });

        try
        {
            await GitHubReleaseUpdateChecker.CheckWithClientAsync(
                ReleaseVersion.TryParse("0.1.0")!, new HttpClient(handler), cts.Token);
            Assert.Fail("分页中途取消应抛出 OperationCanceledException。");
        }
        catch (OperationCanceledException)
        {
        }
    }

    [Test]
    public void ChannelFilteringAndCanonicalTagRulesMatchBannedApi()
    {
        var payload = string.Join(",",
        [
            ReleaseJson("1.0.0", draft: true),
            ReleaseJson("2.0.0", tag: "V2.0.0"),
            ReleaseJson("3.0.0", tag: "3.0.0"),
            ReleaseJson("4.0.0", tag: "v4.0.0+build.1"),
            ReleaseJson("5.0.0", tag: "release-5"),
            ReleaseJson("0.9.0", prerelease: true),
            ReleaseJson("0.2.0-beta.1", prerelease: true, publishedAt: "2026-12-22T09:00:00Z"),
            ReleaseJson("0.2.0-alpha.2", prerelease: false, publishedAt: "2026-12-22T10:00:00Z"),
            ReleaseJson("0.1.0", prerelease: false, publishedAt: "2026-12-22T11:00:00Z"),
            ReleaseJson("0.1.1", prerelease: false, publishedAt: "2026-12-20T01:00:00Z")
        ]);

        var candidates = GitHubReleaseUpdateChecker.Deserialize(Encoding.UTF8.GetBytes($"[{payload}]"));
        Assert.That(candidates.Select(c => c.Version.ToString()),
                    Is.EquivalentTo(new[] { "0.9.0", "0.2.0-beta.1", "0.2.0-alpha.2", "0.1.0", "0.1.1" }));
        Assert.That(candidates.Single(c => c.Version.ToString() == "0.9.0").Prerelease, Is.True);

        var stableResult = GitHubReleaseUpdateChecker.Evaluate(ReleaseVersion.TryParse("0.1.0")!, candidates);
        Assert.That(stableResult.Status, Is.EqualTo(UpdateCheckStatus.UpdateAvailable));
        Assert.That(stableResult.RemoteVersion!.ToString(), Is.EqualTo("0.1.1"));

        var preResult = GitHubReleaseUpdateChecker.Evaluate(ReleaseVersion.TryParse("0.1.0-alpha.1")!, candidates);
        Assert.That(preResult.Status, Is.EqualTo(UpdateCheckStatus.UpdateAvailable));
        Assert.That(preResult.RemoteVersion!.ToString(), Is.EqualTo("0.2.0-beta.1"));

        // Banned.API manifest 也应拒绝带 Build Metadata 的版本。
        const string buildMetaManifest = """{"stable":{"version":"1.2.0+build.1","publishedAt":"2026-12-22T09:00:00Z","releaseUrl":"https://github.com/banned2054/TinyHarness/releases/tag/v1.2.0"},"prerelease":null,"checkedAt":"2026-12-22T09:50:00Z"}""";
        Assert.That(GitHubReleaseUpdateChecker.EvaluateWorkerManifest(
            ReleaseVersion.TryParse("1.0.0")!, Encoding.UTF8.GetBytes(buildMetaManifest), BaseNow), Is.Null);
    }

    [Test]
    public void StableSemVerMarkedAsGitHubPrereleaseIsExcludedForBothChannels()
    {
        var payload    = $"[{ReleaseJson("1.0.0", prerelease: true)}]";
        var candidates = GitHubReleaseUpdateChecker.Deserialize(Encoding.UTF8.GetBytes(payload));

        var stableResult = GitHubReleaseUpdateChecker.Evaluate(ReleaseVersion.TryParse("0.1.0")!, candidates);
        var preResult    = GitHubReleaseUpdateChecker.Evaluate(ReleaseVersion.TryParse("0.1.0-alpha.1")!, candidates);

        Assert.That(stableResult.Status, Is.EqualTo(UpdateCheckStatus.NoReleases));
        Assert.That(preResult.Status, Is.EqualTo(UpdateCheckStatus.NoReleases));
    }

    [TestCase("\"v1-abc\"", "\"v1-abc\"", true)]
    [TestCase("\"v1-abc\"", "W/\"v1-abc\"", true)]
    [TestCase("W/\"v1-abc\"", "\"v1-abc\"", true)]
    [TestCase("\"v1-abc\"", "\"v1-def\"", false)]
    [TestCase("\"v1-abc\"", "\"v1-ABC\"", false)]
    [TestCase("\"v1-abc\"", null, true)]
    public async Task ETag304ValidatesWeakStrongComparisonAndDoesNotPolluteCache(
        string initialEtag, string? response304Etag, bool expectReuse)
    {
        var clock     = new FakeTimeProvider(BaseNow);
        var ifMatches = new List<string?>();
        var hosts     = new List<string>();
        var call      = 0;

        var handler = new DelegateHandler((request, _) =>
        {
            hosts.Add(request.RequestUri!.Host);
            ifMatches.Add(request.Headers.IfNoneMatch.FirstOrDefault()?.ToString());
            call++;

            if (call == 1)
            {
                var response = Json("""
                    {"stable":{"version":"1.2.0","publishedAt":"2026-12-22T09:00:00Z","releaseUrl":"https://github.com/banned2054/TinyHarness/releases/tag/v1.2.0"},"prerelease":null,"checkedAt":"2026-12-22T09:50:00Z"}
                    """);
                response.Headers.ETag = EntityTagHeaderValue.Parse(initialEtag);
                return Task.FromResult(response);
            }

            if (request.RequestUri.Host == "api.banned.top")
            {
                var notModified = new HttpResponseMessage(HttpStatusCode.NotModified);
                if (response304Etag is not null)
                    notModified.Headers.ETag = EntityTagHeaderValue.Parse(response304Etag);
                return Task.FromResult(notModified);
            }

            return Task.FromResult(Json($"[{ReleaseJson("1.5.0")}]"));
        });

        var first = await GitHubReleaseUpdateChecker.CheckAsync(
            "1.0.0", null, null, CancellationToken.None,
            clientFactory: (_, _) => new HttpClient(handler), timeProvider: clock);
        Assert.That(first.RemoteVersion!.ToString(), Is.EqualTo("1.2.0"));

        var second = await GitHubReleaseUpdateChecker.CheckAsync(
            "1.0.0", null, null, CancellationToken.None, forceRefresh: true,
            clientFactory: (_, _) => new HttpClient(handler), timeProvider: clock);
        Assert.That(ifMatches[1], Is.EqualTo(initialEtag));

        if (expectReuse)
        {
            Assert.That(second.RemoteVersion!.ToString(), Is.EqualTo("1.2.0"));
            Assert.That(hosts, Is.EqualTo(new[] { "api.banned.top", "api.banned.top" }));
        }
        else
        {
            Assert.That(second.RemoteVersion!.ToString(), Is.EqualTo("1.5.0"));
            Assert.That(hosts, Is.EqualTo(new[] { "api.banned.top", "api.banned.top", "api.github.com" }));

            // 验证不匹配的 304 响应 ETag 没有覆盖原缓存中的验证器。
            var third = await GitHubReleaseUpdateChecker.CheckAsync(
                "1.0.0", null, null, CancellationToken.None, forceRefresh: true,
                clientFactory: (_, _) => new HttpClient(handler), timeProvider: clock);
            Assert.That(third.RemoteVersion!.ToString(), Is.EqualTo("1.5.0"));
            Assert.That(ifMatches[3], Is.EqualTo(initialEtag));
        }
    }

    [Test]
    public async Task ETag304WithoutSentConditionalHeaderFallsBackWithoutLoop()
    {
        var clock = new FakeTimeProvider(BaseNow);
        var hosts = new List<string>();
        var call  = 0;

        var handler = new DelegateHandler((request, _) =>
        {
            hosts.Add(request.RequestUri!.Host);
            call++;

            if (call == 1)
            {
                // 首次 200 未携带 ETag。
                return Task.FromResult(Json("""
                    {"stable":{"version":"1.2.0","publishedAt":"2026-12-22T09:00:00Z","releaseUrl":"https://github.com/banned2054/TinyHarness/releases/tag/v1.2.0"},"prerelease":null,"checkedAt":"2026-12-22T09:50:00Z"}
                    """));
            }

            if (request.RequestUri.Host == "api.banned.top")
            {
                Assert.That(request.Headers.IfNoneMatch, Is.Empty);
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotModified));
            }

            return Task.FromResult(Json($"[{ReleaseJson("1.6.0")}]"));
        });

        var first = await GitHubReleaseUpdateChecker.CheckAsync(
            "1.0.0", null, null, CancellationToken.None,
            clientFactory: (_, _) => new HttpClient(handler), timeProvider: clock);
        Assert.That(first.RemoteVersion!.ToString(), Is.EqualTo("1.2.0"));

        var second = await GitHubReleaseUpdateChecker.CheckAsync(
            "1.0.0", null, null, CancellationToken.None, forceRefresh: true,
            clientFactory: (_, _) => new HttpClient(handler), timeProvider: clock);
        Assert.That(second.RemoteVersion!.ToString(), Is.EqualTo("1.6.0"));
        Assert.That(hosts, Is.EqualTo(new[] { "api.banned.top", "api.banned.top", "api.github.com" }));
    }

    [Test]
    public async Task ETag304WithMalformedResponseValidatorDoesNotPolluteCacheOrLoop()
    {
        var clock     = new FakeTimeProvider(BaseNow);
        var ifMatches = new List<string?>();
        var hosts     = new List<string>();
        var call      = 0;

        var handler = new DelegateHandler((request, _) =>
        {
            hosts.Add(request.RequestUri!.Host);
            ifMatches.Add(request.Headers.IfNoneMatch.FirstOrDefault()?.ToString());
            call++;

            if (call == 1)
            {
                var response = Json("""
                    {"stable":{"version":"1.2.0","publishedAt":"2026-12-22T09:00:00Z","releaseUrl":"https://github.com/banned2054/TinyHarness/releases/tag/v1.2.0"},"prerelease":null,"checkedAt":"2026-12-22T09:50:00Z"}
                    """);
                response.Headers.ETag = new EntityTagHeaderValue("\"v1-abc\"");
                return Task.FromResult(response);
            }

            if (request.RequestUri.Host == "api.banned.top")
            {
                var notModified = new HttpResponseMessage(HttpStatusCode.NotModified);
                notModified.Headers.TryAddWithoutValidation("ETag", "not-a-valid-etag");
                return Task.FromResult(notModified);
            }

            return Task.FromResult(Json($"[{ReleaseJson("1.7.0")}]"));
        });

        var first = await GitHubReleaseUpdateChecker.CheckAsync(
            "1.0.0", null, null, CancellationToken.None,
            clientFactory: (_, _) => new HttpClient(handler), timeProvider: clock);
        Assert.That(first.RemoteVersion!.ToString(), Is.EqualTo("1.2.0"));

        var second = await GitHubReleaseUpdateChecker.CheckAsync(
            "1.0.0", null, null, CancellationToken.None, forceRefresh: true,
            clientFactory: (_, _) => new HttpClient(handler), timeProvider: clock);
        Assert.That(second.RemoteVersion!.ToString(), Is.EqualTo("1.7.0"));
        Assert.That(hosts, Is.EqualTo(new[] { "api.banned.top", "api.banned.top", "api.github.com" }));

        var third = await GitHubReleaseUpdateChecker.CheckAsync(
            "1.0.0", null, null, CancellationToken.None, forceRefresh: true,
            clientFactory: (_, _) => new HttpClient(handler), timeProvider: clock);
        Assert.That(third.RemoteVersion!.ToString(), Is.EqualTo("1.7.0"));
        Assert.That(ifMatches[3], Is.EqualTo("\"v1-abc\""));
    }

    private static string CompleteAssetsJson(string version) =>
        $$"""[{"name":"TinyHarness-CLI-{{version}}-win-x64.zip","state":"uploaded","size":1024},{"name":"TinyHarness-Desktop-{{version}}-win-x64.zip","state":"uploaded","size":2048},{"name":"SHA256SUMS.txt","state":"uploaded","size":256}]""";

    private static string ReleaseJson(
        string version, bool draft = false, bool prerelease = false, string? tag = null,
        string? assetsJson = null, string publishedAt = "2026-12-22T09:00:00Z")
    {
        var effectiveTag = tag ?? $"v{version}";
        var assets       = assetsJson ?? CompleteAssetsJson(version);
        var draftText    = draft ? "true" : "false";
        var preText      = prerelease ? "true" : "false";
        return $$"""{"tag_name":"{{effectiveTag}}","draft":{{draftText}},"prerelease":{{preText}},"published_at":"{{publishedAt}}","html_url":"https://github.com/banned2054/TinyHarness/releases/tag/{{effectiveTag}}","assets":{{assets}}}""";
    }

    [Test]
    public void RateLimitParsingHandlesRetryAfterResetAndIgnoresGeneric403()
    {
        var generic403 = new HttpResponseMessage(HttpStatusCode.Forbidden);
        Assert.That(GitHubReleaseUpdateChecker.IsRateLimited(generic403), Is.False);

        var retryAfter429 = new HttpResponseMessage(HttpStatusCode.TooManyRequests);
        retryAfter429.Headers.RetryAfter = new RetryConditionHeaderValue(TimeSpan.FromSeconds(120));
        Assert.That(GitHubReleaseUpdateChecker.IsRateLimited(retryAfter429), Is.True);
        Assert.That(GitHubReleaseUpdateChecker.ParseRetryAfterUtc(retryAfter429, BaseNow), Is.EqualTo(BaseNow.AddSeconds(120)));

        var resetEpoch = BaseNow.AddMinutes(10).ToUnixTimeSeconds();
        var reset403 = new HttpResponseMessage(HttpStatusCode.Forbidden);
        reset403.Headers.TryAddWithoutValidation("X-RateLimit-Remaining", "0");
        reset403.Headers.TryAddWithoutValidation("X-RateLimit-Reset", resetEpoch.ToString());
        Assert.That(GitHubReleaseUpdateChecker.IsRateLimited(reset403), Is.True);
        Assert.That(GitHubReleaseUpdateChecker.ParseRetryAfterUtc(reset403, BaseNow),
                    Is.EqualTo(DateTimeOffset.FromUnixTimeSeconds(resetEpoch)));
    }

    private static HttpResponseMessage Json(string body) => new(HttpStatusCode.OK)
    {
        Content = new StringContent(body, Encoding.UTF8, "application/json")
    };

    private sealed class DelegateHandler(
        Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> handler) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            handler(request, cancellationToken);
    }

    private sealed class SequenceHandler(HttpResponseMessage[] responses, List<Uri> requests) : HttpMessageHandler
    {
        private int _index;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            requests.Add(request.RequestUri!);
            var response = responses[Math.Min(_index, responses.Length - 1)];
            _index++;
            return Task.FromResult(response);
        }
    }

    private sealed class FakeTimeProvider(DateTimeOffset start) : TimeProvider
    {
        private readonly object          _gate   = new();
        private readonly List<FakeTimer> _timers = [];
        private          DateTimeOffset  _now    = start;

        public override DateTimeOffset GetUtcNow()
        {
            lock (_gate) return _now;
        }

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            lock (_gate)
            {
                var timer = new FakeTimer(this, callback, state, dueTime == Timeout.InfiniteTimeSpan ? null : _now + dueTime);
                _timers.Add(timer);
                return timer;
            }
        }

        public void Advance(TimeSpan delta)
        {
            List<(TimerCallback Callback, object? State)> due = [];
            lock (_gate)
            {
                _now += delta;
                foreach (var timer in _timers.ToArray())
                {
                    if (timer.Disposed || timer.DueAt is not { } dueAt || dueAt > _now) continue;
                    timer.DueAt = null;
                    due.Add((timer.Callback, timer.State));
                }
            }

            foreach (var item in due) item.Callback(item.State);
        }

        private sealed class FakeTimer(FakeTimeProvider owner, TimerCallback callback, object? state, DateTimeOffset? dueAt) : ITimer
        {
            public TimerCallback   Callback { get; } = callback;
            public object?         State    { get; } = state;
            public DateTimeOffset? DueAt    { get; set; } = dueAt;
            public bool            Disposed { get; private set; }

            public bool Change(TimeSpan dueTime, TimeSpan period)
            {
                lock (owner._gate)
                {
                    if (Disposed) return false;
                    DueAt = dueTime == Timeout.InfiniteTimeSpan ? null : owner._now + dueTime;
                    return true;
                }
            }

            public void Dispose()
            {
                lock (owner._gate) Disposed = true;
            }

            public ValueTask DisposeAsync()
            {
                Dispose();
                return ValueTask.CompletedTask;
            }
        }
    }
}
