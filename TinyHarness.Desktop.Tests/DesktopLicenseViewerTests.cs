using NUnit.Framework;
using TinyHarness.Desktop.Services;
using TinyHarness.Desktop.ViewModels;
using TinyHarness.Tests;

namespace TinyHarness.Desktop.Tests;

/// <summary>
///     <para>
///         第三方许可文档加载、查找与查看器模型：覆盖文件缺失提示、全文匹配导航、复制与打开本地文件，
///         以及关于模型的版本与运行环境文本。
///     </para>
///     <para>
///         Third-party license loading, searching, and the viewer model: covers missing-file messages, full-text match
///         navigation, copy and local-file open, plus the About model's version and runtime text.
///     </para>
/// </summary>
[TestFixture]
public sealed class DesktopLicenseViewerTests
{
    [Test]
    public async Task LoaderReturnsAllThreeDocumentsInFixedOrder()
    {
        using var directory = new TestTempDir();
        directory.WriteFile("THIRD-PARTY-LICENSES.txt", "third");
        directory.WriteFile("NOTICE", "notice");
        directory.WriteFile("LICENSE", "license");

        var result = await LicenseDocumentLoader.LoadAsync(directory.Root, CancellationToken.None);

        Assert.That(result.Succeeded, Is.True);
        Assert.That(result.Documents.Select(document => document.FileName),
                    Is.EqualTo(new[] { "THIRD-PARTY-LICENSES.txt", "NOTICE", "LICENSE" }));
        Assert.That(result.Documents.Select(document => document.Content), Is.EqualTo(new[] { "third", "notice", "license" }));
    }

    [Test]
    public async Task LoaderReportsMissingFileNameInsteadOfPartialSet()
    {
        using var directory = new TestTempDir();
        directory.WriteFile("THIRD-PARTY-LICENSES.txt", "third");
        directory.WriteFile("NOTICE", "notice");

        var result = await LicenseDocumentLoader.LoadAsync(directory.Root, CancellationToken.None);

        Assert.That(result.Succeeded, Is.False);
        Assert.That(result.Error, Does.Contain("LICENSE"));
        Assert.That(result.Documents, Is.Empty);
    }

    [Test]
    public void SearchFindsCaseInsensitiveMatchesAndNavigates()
    {
        var search = new LicenseSearch();
        search.Search("Alpha beta ALPHA gamma alpha", "alpha");

        Assert.That(search.Count, Is.EqualTo(3));
        Assert.That(search.CurrentNumber, Is.EqualTo(1));
        Assert.That(search.CurrentOffset, Is.EqualTo(0));
        Assert.That(search.MoveNext(), Is.EqualTo(11));
        Assert.That(search.MoveNext(), Is.EqualTo(23));
        Assert.That(search.MoveNext(), Is.EqualTo(0), "循环回到首个匹配。");
        Assert.That(search.MovePrevious(), Is.EqualTo(23), "反向循环回到末尾匹配。");
        Assert.That(search.CurrentLength, Is.EqualTo(5));
    }

    [Test]
    public void SearchClearsOnBlankQueryAndKeepsContext()
    {
        var search = new LicenseSearch();
        search.Search("line one\nmatch here\nline three", "match");
        Assert.That(search.Count, Is.EqualTo(1));
        Assert.That(search.CurrentOffset, Is.EqualTo(9));

        search.Search("line one\nmatch here\nline three", "   ");
        Assert.That(search.Count, Is.Zero);
        Assert.That(search.CurrentOffset, Is.Null);
        Assert.That(search.CurrentNumber, Is.Zero);
    }

    [Test]
    public async Task ViewerModelLoadsStatusAndAggregatesQuery()
    {
        var copied = string.Empty;
        var model = new LicenseViewerViewModel(
            _ => Task.FromResult("/tmp/file"),
            text =>
            {
                copied = text;
                return Task.CompletedTask;
            },
            _ => Task.FromResult(LicenseLoadResult.Success([
                new LicenseDocument(LicenseDocumentKind.ThirdPartyNotices, "第三方开源声明", "THIRD-PARTY-LICENSES.txt",
                                    "One two TWO"),
                new LicenseDocument(LicenseDocumentKind.Notice, "NOTICE", "NOTICE", "notice"),
                new LicenseDocument(LicenseDocumentKind.License, "许可证", "LICENSE", "license")
            ])));

        await model.LoadAsync();
        Assert.That(model.IsLoading, Is.False);
        Assert.That(model.HasError, Is.False);
        Assert.That(model.Documents, Has.Count.EqualTo(3));
        Assert.That(model.CurrentTitle, Is.EqualTo("第三方开源声明"));
        Assert.That(model.CurrentFileName, Is.EqualTo("THIRD-PARTY-LICENSES.txt"));

        model.Query = "two";
        Assert.That(model.MatchCount, Is.EqualTo(2));
        Assert.That(model.MatchNumber, Is.EqualTo(1));
        Assert.That(model.MatchSummary, Is.EqualTo("1 / 2"));
        Assert.That(model.SelectionStart, Is.EqualTo(4));
        Assert.That(model.SelectionEnd, Is.EqualTo(7));

        model.NextMatchCommand.Execute(null);
        Assert.That(model.MatchNumber, Is.EqualTo(2));
        Assert.That(model.SelectionStart, Is.EqualTo(8));

        model.CopyAllCommand.Execute(null);
        await WaitUntilAsync(() => copied.Length > 0);
        Assert.That(copied, Is.EqualTo("One two TWO"));
    }

    [Test]
    public async Task ViewerModelReportsLoadFailureAndRetry()
    {
        var attempt = 0;
        var model = new LicenseViewerViewModel(
            _ => Task.FromResult(string.Empty), _ => Task.CompletedTask, _ =>
            {
                attempt++;
                return Task.FromResult(attempt == 1
                    ? LicenseLoadResult.Failed("找不到许可文件：“LICENSE”。")
                    : LicenseLoadResult.Success([
                        new LicenseDocument(LicenseDocumentKind.License, "许可证", "LICENSE", "terms")
                    ]));
            });

        await model.LoadAsync();
        Assert.That(model.HasError, Is.True);
        Assert.That(model.Error, Does.Contain("LICENSE"));

        await model.LoadAsync();
        Assert.That(model.HasError, Is.False);
        Assert.That(model.Documents, Has.Count.EqualTo(1));
    }

    [Test]
    public void AboutModelExposesVersionRuntimeAndCopyableText()
    {
        var model = new AboutViewModel();

        Assert.That(model.AppName, Is.EqualTo("TinyHarness"));
        Assert.That(model.Version, Is.Not.Empty);
        Assert.That(model.Runtime, Is.Not.Empty);
        Assert.That(model.OperatingSystem, Is.Not.Empty);
        Assert.That(model.Architecture, Is.Not.Empty);
        Assert.That(model.LicenseName, Is.EqualTo("Apache-2.0"));
        Assert.That(model.VersionText, Does.Contain("TinyHarness").And.Contain(".NET:").And.Contain("Apache-2.0"));
    }

    [Test]
    public void ExternalLinkLauncherAcceptsOnlyTrustedRepositoryTargets()
    {
        Assert.That(ExternalLinkLauncher.IsTrustedRepositoryUrl(ExternalLinkLauncher.RepositoryUrl), Is.True);
        Assert.That(ExternalLinkLauncher.IsTrustedRepositoryUrl("https://example.com"), Is.False);
        Assert.That(ExternalLinkLauncher.IsTrustedRepositoryUrl("http://github.com/banned2054/TinyHarness"), Is.False);
        Assert.That(ExternalLinkLauncher.IsTrustedRepositoryUrl("https://github.com/banned2054/TinyHarness/tree/main"),
                    Is.True);
        Assert.Throws<InvalidOperationException>(() => ExternalLinkLauncher.Open("https://example.com"));
    }

    [Test]
    public async Task ViewerModelIgnoresLateLoadResultAfterRetry()
    {
        var first  = new TaskCompletionSource<LicenseLoadResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var second = new TaskCompletionSource<LicenseLoadResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var call   = 0;
        var model  = new LicenseViewerViewModel(
            _ => Task.FromResult(string.Empty), _ => Task.CompletedTask, _ =>
            {
                call++;
                return call == 1 ? first.Task : second.Task;
            });

        var firstLoad  = model.LoadAsync();
        var secondLoad = model.LoadAsync();
        second.SetResult(LicenseLoadResult.Success([
            new LicenseDocument(LicenseDocumentKind.License, "许可证", "LICENSE", "fresh")
        ]));
        await secondLoad;
        first.SetResult(LicenseLoadResult.Success([
            new LicenseDocument(LicenseDocumentKind.License, "许可证", "LICENSE", "stale")
        ]));
        await firstLoad;

        Assert.That(model.CurrentContent, Is.EqualTo("fresh"));
    }

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        for (var index = 0; index < 200 && !condition(); index++) await Task.Delay(10);
    }
}
