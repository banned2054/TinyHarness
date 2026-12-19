using System.Security.Cryptography;
using System.Text;
using TinyHarness.Core.Models.ProjectInstructions;
using TinyHarness.Core.Services.ProjectInstructions;

namespace TinyHarness.Tests;

public class ProjectInstructionLoaderTests
{
    [TestCase("documents", "64-document")]
    [TestCase("probes", "2,048")]
    public async Task FixedBudgetsRejectTheWholeCandidate(string budget, string expectedReason)
    {
        using var dir = new TestTempDir();
        var scopes = new List<InstructionScope>();
        var count = budget == "documents" ? 65 : 2_048;
        for (var index = 0; index < count; index++)
        {
            var directory = "scope" + index;
            scopes.Add(new InstructionScope(directory, InstructionScopeKind.Directory));
            if (budget != "probes")
                dir.WriteFile(directory + "/AGENTS.md", "rule");
        }

        var error = await TestAssert.ThrowsAsync<InvalidDataException>(() =>
                                                                           new ProjectInstructionLoader(dir.Workspace)
                                                                              .LoadAsync(null, scopes,
                                                                                        CancellationToken.None));
        Assert.That(error.Message, Does.Contain(expectedReason));
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task RootReadPreservesUtf8BytesAndWhitespace(bool bom)
    {
        using var dir = new TestTempDir();
        const string content = "  规则\n\n";
        var bytes = Encoding.UTF8.GetBytes(content);
        if (bom) bytes = [0xEF, 0xBB, 0xBF, .. bytes];
        dir.WriteBytes("AGENTS.md", bytes);
        var snapshot = await new ProjectInstructionLoader(dir.Workspace).LoadAsync(null, [], CancellationToken.None);
        var document = snapshot.Documents.Single();
        Assert.That(document.Content, Is.EqualTo(content));
        Assert.That(document.HasUtf8Bom, Is.EqualTo(bom));
        Assert.That(document.ByteCount, Is.EqualTo(bytes.Length));
        Assert.That(document.ContentHash, Is.EqualTo(Convert.ToHexString(SHA256.HashData(bytes))));
    }

    [Test]
    public async Task FileScopesMergeAncestorChainsAndKeepSiblingScopesSeparate()
    {
        using var dir = new TestTempDir();
        dir.WriteFile("AGENTS.md", "root");
        dir.WriteFile("src/AGENTS.md", "src");
        dir.WriteFile("src/a/AGENTS.md", "a");
        dir.WriteFile("src/b/AGENTS.md", "b");
        var snapshot = await new ProjectInstructionLoader(dir.Workspace).LoadAsync(null,
                 [
                     new InstructionScope("src/b/new/file.cs", InstructionScopeKind.File),
                     new InstructionScope("src/a/file.cs", InstructionScopeKind.File)
                 ],
                 CancellationToken.None);
        Assert.That(snapshot.Documents.Select(document => document.ScopeDirectory),
                    Is.EqualTo([".", "src", "src/a", "src/b"]));
        Assert.That(snapshot.ProbedDirectories, Does.Contain("src/b/new"));
        Assert.That(ProjectInstructionRenderer.Render(snapshot),
                    Does.Contain("Scope: src/a").And.Contain("Scope: src/b"));
    }

    [Test]
    public async Task NewToolScopesRetainDiscoveredRulesAndDropEmptyProbedDirectories()
    {
        using var dir = new TestTempDir();
        dir.WriteFile("AGENTS.md", "root");
        dir.WriteFile("a/AGENTS.md", "a rule");
        dir.WriteFile("b/AGENTS.md", "b rule");
        var loader = new ProjectInstructionLoader(dir.Workspace);
        var first = await loader.LoadAsync(null, [new InstructionScope("a/empty/file.cs", InstructionScopeKind.File)],
                                           CancellationToken.None);
        Assert.That(first.Documents.Select(document => document.ScopeDirectory), Is.EqualTo([".", "a"]));
        Assert.That(first.ProbedDirectories, Does.Contain("a/empty"));

        var second = await loader.LoadAsync(first, [new InstructionScope("b/file.cs", InstructionScopeKind.File)],
                                            CancellationToken.None);
        Assert.That(second.Documents.Select(document => document.ScopeDirectory), Is.EqualTo([".", "a", "b"]));
        Assert.That(second.ProbedDirectories, Does.Contain("a").And.Contain("b").And.Not.Contain("a/empty"));

        File.Delete(Path.Combine(dir.Root, "a", "AGENTS.md"));
        dir.WriteFile("b/AGENTS.md", "updated b rule");
        var refreshed = await loader.LoadAsync(second, [], CancellationToken.None);
        Assert.That(refreshed.Documents.Select(document => document.ScopeDirectory), Is.EqualTo([".", "b"]));
        Assert.That(refreshed.Documents.Last().Content, Is.EqualTo("updated b rule"));

        var afterDeleteScope = await loader.LoadAsync(refreshed,
                                                      [new InstructionScope("b/file.cs", InstructionScopeKind.File)],
                                                      CancellationToken.None);
        Assert.That(afterDeleteScope.ProbedDirectories, Is.EqualTo([".", "b"]));
    }

    [Test]
    public async Task MissingPositionsAreTrackedAndLaterCreationAndRemovalRefreshTheWholeSet()
    {
        using var dir = new TestTempDir();
        var loader = new ProjectInstructionLoader(dir.Workspace);
        var root = await loader.LoadAsync(null, [], CancellationToken.None);
        var probed = await loader.LoadAsync(root, [new InstructionScope("new/file.cs", InstructionScopeKind.File)],
                                            CancellationToken.None);
        Assert.That(probed.Revision, Is.EqualTo(root.Revision));
        Assert.That(probed.DiscoveryFingerprint, Is.Not.EqualTo(root.DiscoveryFingerprint));
        dir.WriteFile("new/AGENTS.md", "new rule");
        var created = await loader.LoadAsync(probed, [], CancellationToken.None);
        Assert.That(created.Documents.Single().ScopeDirectory, Is.EqualTo("new"));
        File.Delete(Path.Combine(dir.Root, "new", "AGENTS.md"));
        var removed = await loader.LoadAsync(created, [], CancellationToken.None);
        Assert.That(removed.Documents, Is.Empty);
        Assert.That(removed.Revision, Is.EqualTo(root.Revision));
        Assert.That(removed.ProbedDirectories, Does.Contain("new"));
    }

    [Test]
    public async Task RecursiveScopesOnlyProbeTheExplicitTargetsAncestorChain()
    {
        using var dir = new TestTempDir();
        dir.WriteFile("src/AGENTS.md", "src rule");
        dir.WriteFile("src/deep/AGENTS.md", "deep rule");
        dir.WriteFile("bin/AGENTS.md", "excluded");
        var loader = new ProjectInstructionLoader(dir.Workspace);
        var shallow =
            await loader.LoadAsync(null, [new InstructionScope(".", InstructionScopeKind.RecursiveDirectory, 1)],
                                   CancellationToken.None);
        Assert.That(shallow.Documents, Is.Empty);
        Assert.That(shallow.ProbedDirectories, Is.EqualTo(["."]));
        var deep = await loader.LoadAsync(null, [new InstructionScope("src", InstructionScopeKind.RecursiveDirectory)],
                                          CancellationToken.None);
        Assert.That(deep.Documents.Select(document => document.ScopeDirectory),
                    Is.EqualTo(["src"]));
        Assert.That(deep.ProbedDirectories, Does.Not.Contain("src/deep"));
        Assert.That(deep.ProbedDirectories, Does.Not.Contain("bin"));
    }

    [Test]
    public async Task EmptyFilesAndMissingRootAreValidEmptyRuleSets()
    {
        using var dir = new TestTempDir();
        var loader = new ProjectInstructionLoader(dir.Workspace);
        var missing = await loader.LoadAsync(null, [], CancellationToken.None);
        dir.WriteBytes("AGENTS.md", [0xEF, 0xBB, 0xBF]);
        var empty = await loader.LoadAsync(missing, [], CancellationToken.None);
        Assert.That(empty.Documents, Is.Empty);
        Assert.That(empty.Revision, Is.EqualTo(missing.Revision));
    }

    [Test]
    public async Task InvalidEncodingAndLockedSourcesStillFailClosed()
    {
        using var dir = new TestTempDir();
        var loader = new ProjectInstructionLoader(dir.Workspace);
        var path = dir.WriteBytes("AGENTS.md", [0xC3, 0x28]);
        await TestAssert.ThrowsAsync<InvalidDataException>(async () =>
                                                               await loader
                                                                  .LoadAsync(null, [], CancellationToken.None));
        dir.WriteFile("AGENTS.md", "rule");
        using var locked = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        await TestAssert.ThrowsAsync<IOException>(async () => await loader.LoadAsync(null, [], CancellationToken.None));
    }

    [Test]
    public async Task LargeSourceIsPreservedWhileOnlyTheRenderedProjectionIsTruncated()
    {
        using var dir = new TestTempDir();
        var content = new string('x', 100_000) + "TAIL_NOT_IN_MODEL";
        dir.WriteFile("AGENTS.md", content);
        var loader = new ProjectInstructionLoader(dir.Workspace);
        var snapshot = await loader.LoadAsync(null, [], CancellationToken.None);
        Assert.That(snapshot.Documents.Single().Content, Is.EqualTo(content));
        Assert.That(ProjectInstructionRenderer.Render(snapshot),
                    Does.Contain("truncated AGENTS.md").And.Not.Contain("TAIL_NOT_IN_MODEL"));
        dir.WriteFile("AGENTS.md", content[..^1] + "X");
        var changed = await loader.LoadAsync(snapshot, [], CancellationToken.None);
        Assert.That(changed.Revision, Is.Not.EqualTo(snapshot.Revision));
    }

    [Test]
    public async Task OversizeSourceIsOmittedAndReconsideredOnRefresh()
    {
        using var dir = new TestTempDir();
        dir.WriteBytes("AGENTS.md", new byte[ProjectInstructionLimits.MaxDocumentBytes + 1]);
        var loader = new ProjectInstructionLoader(dir.Workspace);
        var snapshot = await loader.LoadAsync(null, [], CancellationToken.None);
        Assert.That(snapshot.Documents, Is.Empty);
        Assert.That(snapshot.Omissions.Single().Reason, Is.EqualTo("source-byte-limit"));
        Assert.That(ProjectInstructionRenderer.Render(snapshot), Does.Contain("omitted AGENTS.md"));
        dir.WriteFile("AGENTS.md", "now fits");
        var refreshed = await loader.LoadAsync(snapshot, [], CancellationToken.None);
        Assert.That(refreshed.Documents.Single().Content, Is.EqualTo("now fits"));
        Assert.That(refreshed.Omissions, Is.Empty);
        Assert.That(refreshed.Revision, Is.Not.EqualTo(snapshot.Revision));
    }

    [Test]
    public async Task AggregateReadBudgetPrefersSpecificRulesAndRecordsBroaderOmissions()
    {
        using var dir = new TestTempDir();
        dir.WriteFile("AGENTS.md", new string('r', 600_000));
        dir.WriteFile("src/AGENTS.md", new string('s', 600_000));
        var snapshot = await new ProjectInstructionLoader(dir.Workspace).LoadAsync(null,
                 [new InstructionScope("src/file.cs", InstructionScopeKind.File)], CancellationToken.None);
        Assert.That(snapshot.Documents.Single().ScopeDirectory, Is.EqualTo("src"));
        Assert.That(snapshot.Omissions.Single().SourcePath, Is.EqualTo("AGENTS.md"));
        Assert.That(snapshot.Omissions.Single().Reason, Is.EqualTo("total-byte-limit"));
        Assert.That(ProjectInstructionRenderer.Render(snapshot),
                    Does.Contain("omitted AGENTS.md").And.Contain("truncated src/AGENTS.md"));
    }

    [Test]
    public async Task CancellationAndLexicalEscapesAreRejectedBeforeReading()
    {
        using var dir = new TestTempDir();
        var loader = new ProjectInstructionLoader(dir.Workspace);
        await TestAssert.ThrowsAsync<OperationCanceledException>(async () =>
                                                                     await loader.LoadAsync(null, [],
                                                                              new CancellationToken(true)));
        await TestAssert.ThrowsAsync<InvalidDataException>(async () => await loader.LoadAsync(null,
        [
            new InstructionScope("../outside/file.cs", InstructionScopeKind.File)
        ], CancellationToken.None));
    }

    [Test]
    public async Task RuleLinksAndDirectoryJunctionsAreRejected()
    {
        using var dir = new TestTempDir();
        using var outside = new TestTempDir();
        outside.WriteFile("AGENTS.md", "outside rule");
        try
        {
            File.CreateSymbolicLink(Path.Combine(dir.Root, "AGENTS.md"), Path.Combine(outside.Root, "AGENTS.md"));
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException)
        {
            Assert.Ignore("Symbolic-link creation is unavailable: " + ex.GetType().Name);
        }

        var loader = new ProjectInstructionLoader(dir.Workspace);
        await TestAssert.ThrowsAsync<InvalidDataException>(async () =>
                                                               await loader
                                                                  .LoadAsync(null, [], CancellationToken.None));
        File.Delete(Path.Combine(dir.Root, "AGENTS.md"));
        Directory.CreateSymbolicLink(Path.Combine(dir.Root, "linked"), outside.Root);
        await TestAssert.ThrowsAsync<InvalidDataException>(async () => await loader.LoadAsync(null,
        [
            new InstructionScope("linked/file.cs", InstructionScopeKind.File)
        ], CancellationToken.None));
        await Task.CompletedTask;
    }

    [Test]
    public async Task HistoricalTrialReadsRespectOneMiBActualReadBudget()
    {
        using var dir = new TestTempDir();
        dir.WriteFile("AGENTS.md", new string('r', 1024));
        dir.WriteFile("small/AGENTS.md", new string('s', 4 * 1024));
        dir.WriteFile("small/file.cs", "ok");

        // 场景 1：历史快照携带多份 600 KiB 省略项，切到小目录时不得逐个读盘突破 1 MiB。
        var bigScopes = new List<InstructionScope>();
        for (var index = 0; index < 4; index++)
        {
            var name = $"big_{index}";
            dir.WriteFile($"{name}/AGENTS.md", new string('b', 600 * 1024));
            dir.WriteFile($"{name}/file.cs", "ok");
            bigScopes.Add(new InstructionScope($"{name}/file.cs", InstructionScopeKind.File));
        }

        var loader = new ProjectInstructionLoader(dir.Workspace);
        var bigInitial = await loader.LoadAsync(null, bigScopes, CancellationToken.None);
        Assert.That(bigInitial.Omissions.Count, Is.GreaterThanOrEqualTo(3));

        var smallResult = await loader.LoadForToolScopeAsync(
            bigInitial, [new InstructionScope("small/file.cs", InstructionScopeKind.File)], CancellationToken.None);

        // 场景 2：历史快照携带大量单份 <= 32 KiB 但总和 > 1 MiB 的候选（44 * 25 KiB = 1100 KiB），
        // 切到 20 KiB 新目录后即使全部试读被渲染预算淘汰，单次实际读盘字节数也绝不超过 1 MiB。
        using var manyDir = new TestTempDir();
        manyDir.WriteFile("AGENTS.md", new string('r', 1024));
        manyDir.WriteFile("target/AGENTS.md", new string('t', 20 * 1024));
        manyDir.WriteFile("target/file.cs", "ok");
        var manyScopes = new List<InstructionScope>();
        for (var index = 0; index < 44; index++)
        {
            var name = $"m{index:D2}";
            manyDir.WriteFile($"{name}/AGENTS.md", new string('m', 25 * 1024));
            manyDir.WriteFile($"{name}/file.cs", "ok");
            manyScopes.Add(new InstructionScope($"{name}/file.cs", InstructionScopeKind.File));
        }

        var manyLoader = new ProjectInstructionLoader(manyDir.Workspace);
        var manyInitial = await manyLoader.LoadAsync(null, manyScopes, CancellationToken.None);
        var manyResult = await manyLoader.LoadForToolScopeAsync(
            manyInitial, [new InstructionScope("target/file.cs", InstructionScopeKind.File)], CancellationToken.None);

        Assert.Multiple(() =>
        {
            Assert.That(smallResult.ActualReadBytes, Is.EqualTo(5 * 1024));
            Assert.That(smallResult.Snapshot.Documents.Select(document => document.ScopeDirectory),
                        Is.EqualTo([".", "small"]));
            Assert.That(manyResult.ActualReadBytes, Is.LessThanOrEqualTo(ProjectInstructionLimits.MaxTotalBytes));
            Assert.That(manyResult.Snapshot.Documents.Select(document => document.ScopeDirectory),
                        Is.EqualTo([".", "target"]));
        });
    }
}
