using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using System.Text.Json.Nodes;
using TinyHarness.Core.Models.Agent;
using TinyHarness.Core.Models.ChatCompletions;
using TinyHarness.Core.Models.Tools;
using TinyHarness.Core.Services.Agent;
using TinyHarness.Core.Services.Permissions;
using TinyHarness.Core.Services.Runtime;
using TinyHarness.Core.Services.Tools;

namespace TinyHarness.Tests;

/// <summary>
///     <para>验证 edit_file 与 write_file 的精确替换、新建/覆写、换行保留及权限策略边界。</para>
///     <para>Verifies edit_file and write_file exact replacement, create/overwrite, newline preservation, and policy checks.</para>
/// </summary>
public class EditAndWriteFileToolTests
{
    [TestCase("aaa", "aa")]
    [TestCase("ababa", "aba")]
    [TestCase("a\r\nb\nb", "\nb")]
    [TestCase("a\r\nb\nc", "\nb\nc")]
    public async Task EditFile_RejectsAmbiguousOrPartialMatches(string original, string target)
    {
        using var dir = new TestTempDir();
        var path = dir.WriteFile("match.txt", original);
        var before = await File.ReadAllBytesAsync(path);
        var tool = new EditFileTool(dir.Workspace);
        var prep = tool.Prepare(Call("edit_file", new JsonObject
        {
            ["path"] = "match.txt", ["target"] = target, ["replacement"] = "X"
        }));
        var result = await tool.ExecuteAsync(prep, CancellationToken.None);
        Assert.That(result.Succeeded, Is.False);
        Assert.That(result.PatchChanges, Is.Null);
        Assert.That(await File.ReadAllBytesAsync(path), Is.EqualTo(before));
    }

    [TestCase("aaa", "aa", true, "Xa", 1)]
    [TestCase("a\r\nb", "\nb", false, "aX", 1)]
    [TestCase("a\nb", "\nb", false, "aX", 1)]
    [TestCase("中\r\n🚀\r\n🚀", "\n🚀", true, "中XX", 2)]
    [TestCase("a\r\nb\r\n", "\n", true, "aXbX", 2)]
    [TestCase("a\r\nb\nc", "a\n", false, "Xb\nc", 1)]
    [TestCase("a\r\nb\nc", "\nc", false, "a\r\nbX", 1)]
    public async Task EditFile_UsesWholeLineEndingsAndNonOverlappingReplacements(
        string original, string target, bool all, string expected, int count)
    {
        using var dir = new TestTempDir();
        var path = dir.WriteFile("match.txt", original);
        var tool = new EditFileTool(dir.Workspace);
        var prep = tool.Prepare(Call("edit_file", new JsonObject
        {
            ["path"] = "match.txt", ["target"] = target, ["replacement"] = "X", ["replaceAll"] = all
        }));
        var result = await tool.ExecuteAsync(prep, CancellationToken.None);
        Assert.That(result.Succeeded, Is.True, result.Content);
        Assert.That(result.Content, Does.Contain($"({count} replacement(s))"));
        Assert.That(await File.ReadAllTextAsync(path), Is.EqualTo(expected));
    }

    [TestCase(false)]
    [TestCase(true)]
    [Platform("Linux,MacOsX")]
    public async Task UnixOverwriteRejectsReadOnlyOrHardLinkedFiles(bool hardLink)
    {
        if (OperatingSystem.IsWindows()) Assert.Ignore("Unix only.");
        using var dir = new TestTempDir();
        var path = dir.WriteFile("original.txt", "keep");
        if (hardLink) File.CreateHardLink(Path.Combine(dir.Root, "other.txt"), path);
        else File.SetUnixFileMode(path, UnixFileMode.UserRead);
        var tool = new WriteFileTool(dir.Workspace);
        var prep = tool.Prepare(Call("write_file", new JsonObject
        {
            ["path"] = "original.txt", ["content"] = "changed", ["overwrite"] = true
        }));
        var result = await tool.ExecuteAsync(prep, CancellationToken.None);
        Assert.That(result.Succeeded, Is.False);
        Assert.That(await File.ReadAllTextAsync(path), Is.EqualTo("keep"));
        Assert.That(Directory.GetFiles(dir.Root, ".tinyharness-write-*"), Is.Empty);
    }

    [Test]
    public async Task EditFile_ReplacesUniqueTargetAndPreservesCrlf()
    {
        using var dir  = new TestTempDir();
        var       path = dir.WriteFile("src/sample.cs", "line1\r\nline2\r\nline3\r\n");
        var       tool = new EditFileTool(dir.Workspace);

        var prep = tool.Prepare(Call("edit_file", new JsonObject
        {
            ["path"]        = "src/sample.cs",
            ["target"]      = "line1\nline2",
            ["replacement"] = "line1\nupdated"
        }));
        var result = await tool.ExecuteAsync(prep, CancellationToken.None);

        Assert.That(result.Succeeded, Is.True, result.Content);
        Assert.That(await File.ReadAllTextAsync(path), Is.EqualTo("line1\r\nupdated\r\nline3\r\n"));
        Assert.That(result.PatchChanges, Has.Length.EqualTo(1));
        Assert.That(result.PatchChanges![0].Operation, Is.EqualTo(PatchChange.ModifyOperation));
        Assert.That(result.PatchChanges![0].State, Is.EqualTo(PatchChange.ConfirmedState));
    }

    [Test]
    public async Task EditFile_RejectsAmbiguousTargetUnlessReplaceAllIsTrue()
    {
        using var dir  = new TestTempDir();
        var       path = dir.WriteFile("dup.txt", "foo\nbar\nfoo\n");
        var       tool = new EditFileTool(dir.Workspace);

        var singlePrep = tool.Prepare(Call("edit_file", new JsonObject
        {
            ["path"]        = "dup.txt",
            ["target"]      = "foo",
            ["replacement"] = "baz"
        }));
        var singleResult = await tool.ExecuteAsync(singlePrep, CancellationToken.None);

        Assert.That(singleResult.Succeeded, Is.False);
        Assert.That(singleResult.Content, Does.Contain("matched 2 times"));

        var allPrep = tool.Prepare(Call("edit_file", new JsonObject
        {
            ["path"]        = "dup.txt",
            ["target"]      = "foo",
            ["replacement"] = "baz",
            ["replaceAll"]  = true
        }));
        var allResult = await tool.ExecuteAsync(allPrep, CancellationToken.None);

        Assert.That(allResult.Succeeded, Is.True, allResult.Content);
        Assert.That(await File.ReadAllTextAsync(path), Is.EqualTo("baz\nbar\nbaz\n"));
    }

    [Test]
    public async Task WriteFile_CreatesNewFileAndGuardsOverwrite()
    {
        using var dir  = new TestTempDir();
        var       tool = new WriteFileTool(dir.Workspace);

        var createPrep = tool.Prepare(Call("write_file", new JsonObject
        {
            ["path"]    = "nested/new.txt",
            ["content"] = "hello\n"
        }));
        var createResult = await tool.ExecuteAsync(createPrep, CancellationToken.None);

        Assert.That(createResult.Succeeded, Is.True, createResult.Content);
        Assert.That(await File.ReadAllTextAsync(Path.Combine(dir.Root, "nested", "new.txt")), Is.EqualTo("hello\n"));
        Assert.That(createResult.PatchChanges![0].Operation, Is.EqualTo(PatchChange.CreateOperation));

        var rejectPrep = tool.Prepare(Call("write_file", new JsonObject
        {
            ["path"]    = "nested/new.txt",
            ["content"] = "replaced\n"
        }));
        var rejectResult = await tool.ExecuteAsync(rejectPrep, CancellationToken.None);
        Assert.That(rejectResult.Succeeded, Is.False);
        Assert.That(rejectResult.Content, Does.Contain("already exists"));

        var overwritePrep = tool.Prepare(Call("write_file", new JsonObject
        {
            ["path"]      = "nested/new.txt",
            ["content"]   = "replaced\n",
            ["overwrite"] = true
        }));
        var overwriteResult = await tool.ExecuteAsync(overwritePrep, CancellationToken.None);
        Assert.That(overwriteResult.Succeeded, Is.True, overwriteResult.Content);
        Assert.That(await File.ReadAllTextAsync(Path.Combine(dir.Root, "nested", "new.txt")), Is.EqualTo("replaced\n"));
        Assert.That(overwriteResult.PatchChanges![0].Operation, Is.EqualTo(PatchChange.ModifyOperation));
    }

    [Test]
    public void EditAndWriteFile_RejectPermissionProtectedPaths()
    {
        using var dir    = new TestTempDir();
        var policy = new ResourceAccessPolicy(dir.Root,
                                              permissionSystemRoots : [Path.Combine(dir.Root, ".tinyharness")]);
        var       edit   = new EditFileTool(dir.Workspace, policy);
        var       write  = new WriteFileTool(dir.Workspace, policy);

        Assert.Throws<InvalidDataException>(() => edit.Prepare(Call("edit_file", new JsonObject
        {
            ["path"]        = ".tinyharness/permissions.json",
            ["target"]      = "a",
            ["replacement"] = "b"
        })));

        Assert.Throws<InvalidDataException>(() => write.Prepare(Call("write_file", new JsonObject
        {
            ["path"]    = ".tinyharness/permissions.json",
            ["content"] = "{}"
        })));
    }

    [Test]
    public async Task EditFile_RejectsReplaceAllExceedingFileLimitWithoutAllocatingOutput()
    {
        using var dir      = new TestTempDir();
        var       original = new string('a', 4 * 1024 * 1024);
        var       path     = dir.WriteFile("huge.txt", original);
        var       tool     = new EditFileTool(dir.Workspace);

        var prep = tool.Prepare(Call("edit_file", new JsonObject
        {
            ["path"]        = "huge.txt",
            ["target"]      = "a",
            ["replacement"] = new string('b', 256 * 1024),
            ["replaceAll"]  = true
        }));
        var result = await tool.ExecuteAsync(prep, CancellationToken.None);

        Assert.That(result.Succeeded, Is.False);
        Assert.That(result.Content, Does.Contain("exceeds the 4 MiB file limit"));
        Assert.That(new FileInfo(path).Length, Is.EqualTo(4 * 1024 * 1024));
    }

    [Test]
    public async Task EditFile_SingleLineTargetWithMultilineReplacementPreservesCrlf()
    {
        using var dir  = new TestTempDir();
        var       path = dir.WriteFile("crlf.txt", "foo\r\nbar\r\n");
        var       tool = new EditFileTool(dir.Workspace);

        var prep = tool.Prepare(Call("edit_file", new JsonObject
        {
            ["path"]        = "crlf.txt",
            ["target"]      = "foo",
            ["replacement"] = "foo\nbaz"
        }));
        var result = await tool.ExecuteAsync(prep, CancellationToken.None);

        Assert.That(result.Succeeded, Is.True, result.Content);
        Assert.That(await File.ReadAllTextAsync(path), Is.EqualTo("foo\r\nbaz\r\nbar\r\n"));
    }

    [Test]
    public async Task EditFile_PreservesUtf8BomAndUtf16LeBom()
    {
        using var dir  = new TestTempDir();
        var       tool = new EditFileTool(dir.Workspace);

        var utf8BomPath = Path.Combine(dir.Root, "utf8bom.txt");
        await File.WriteAllBytesAsync(utf8BomPath,
                                      [0xEF, 0xBB, 0xBF, .. Encoding.UTF8.GetBytes("hello\r\nworld\r\n")]);
        var utf8Prep = tool.Prepare(Call("edit_file", new JsonObject
        {
            ["path"]        = "utf8bom.txt",
            ["target"]      = "world",
            ["replacement"] = "世界"
        }));
        var utf8Result = await tool.ExecuteAsync(utf8Prep, CancellationToken.None);
        Assert.That(utf8Result.Succeeded, Is.True, utf8Result.Content);
        var utf8Bytes = await File.ReadAllBytesAsync(utf8BomPath);
        Assert.That(utf8Bytes[..3], Is.EqualTo(new byte[] { 0xEF, 0xBB, 0xBF }));
        Assert.That(Encoding.UTF8.GetString(utf8Bytes[3..]), Is.EqualTo("hello\r\n世界\r\n"));

        var utf16Path = Path.Combine(dir.Root, "utf16.txt");
        await File.WriteAllBytesAsync(utf16Path,
                                      [0xFF, 0xFE, .. Encoding.Unicode.GetBytes("alpha\r\nbeta\r\n")]);
        var utf16Prep = tool.Prepare(Call("edit_file", new JsonObject
        {
            ["path"]        = "utf16.txt",
            ["target"]      = "beta",
            ["replacement"] = "测试"
        }));
        var utf16Result = await tool.ExecuteAsync(utf16Prep, CancellationToken.None);
        Assert.That(utf16Result.Succeeded, Is.True, utf16Result.Content);
        var utf16Bytes = await File.ReadAllBytesAsync(utf16Path);
        Assert.That(utf16Bytes[..2], Is.EqualTo(new byte[] { 0xFF, 0xFE }));
        Assert.That(Encoding.Unicode.GetString(utf16Bytes[2..]), Is.EqualTo("alpha\r\n测试\r\n"));
    }

    [Test]
    public async Task EditFile_RejectsUndecodableNonUtf8FileWithoutModifyingIt()
    {
        using var dir      = new TestTempDir();
        var       path     = Path.Combine(dir.Root, "gbk.ps1");
        byte[]    gbkBytes = [0x23, 0x20, 0xD6, 0xD0, 0xCE, 0xC4, 0x0D, 0x0A, 0x61, 0x3D, 0x31];
        await File.WriteAllBytesAsync(path, gbkBytes);
        var tool = new EditFileTool(dir.Workspace);

        var prep = tool.Prepare(Call("edit_file", new JsonObject
        {
            ["path"]        = "gbk.ps1",
            ["target"]      = "a=1",
            ["replacement"] = "a=2"
        }));
        var result = await tool.ExecuteAsync(prep, CancellationToken.None);

        Assert.That(result.Succeeded, Is.False);
        Assert.That(result.Content, Does.Contain("cannot be decoded reliably"));
        Assert.That(await File.ReadAllBytesAsync(path), Is.EqualTo(gbkBytes));
    }

    [Test]
    public async Task WriteTextFile_CancellationPreservesExistingFileAndCleansTempFile()
    {
        using var dir  = new TestTempDir();
        var       path = dir.WriteFile("existing.txt", "keep-original-content");
        using var cts  = new CancellationTokenSource();
        cts.Cancel();

        await Assert.CatchAsync<OperationCanceledException>(() =>
            ApplyPatchTool.WriteTextFileAsync(path, "new-content", new UTF8Encoding(false), false, cts.Token));

        Assert.That(await File.ReadAllTextAsync(path), Is.EqualTo("keep-original-content"));
        Assert.That(Directory.GetFiles(dir.Root, ".tinyharness-write-*"), Is.Empty);
    }

    [Test]
    public async Task WriteTextFile_MidWriteCancellationBeforeReplacePreservesOriginalFile()
    {
        using var dir  = new TestTempDir();
        var       path = dir.WriteFile("mid-cancel.txt", "original-intact");
        using var cts  = new CancellationTokenSource();

        try
        {
            ApplyPatchTool.BeforeReplaceHookForTesting = _ => cts.Cancel();
            await Assert.CatchAsync<OperationCanceledException>(() =>
                ApplyPatchTool.WriteTextFileAsync(path, "new-content", new UTF8Encoding(false), false, cts.Token));
        }
        finally
        {
            ApplyPatchTool.BeforeReplaceHookForTesting = null;
        }

        Assert.That(await File.ReadAllTextAsync(path), Is.EqualTo("original-intact"));
        Assert.That(Directory.GetFiles(dir.Root, ".tinyharness-write-*"), Is.Empty);
    }

    [Test]
    public async Task WriteTextFile_ReplaceFailureAndTempCleanupFailureSurfacesBothDiagnostics()
    {
        if (!OperatingSystem.IsWindows()) return;

        using var dir  = new TestTempDir();
        var       path = dir.WriteFile("readonly.txt", "keep-me");
        File.SetAttributes(path, FileAttributes.ReadOnly);
        string? capturedTemp = null;

        try
        {
            ApplyPatchTool.DeleteTempFileHookForTesting = temp =>
            {
                capturedTemp = temp;
                throw new IOException("injected cleanup failure");
            };

            var ex = await Assert.ThrowsAsync<IOException>(() =>
                ApplyPatchTool.WriteTextFileAsync(path, "new-content", new UTF8Encoding(false), false,
                                                  CancellationToken.None));

            Assert.That(ex!.Message, Does.Contain("failed to delete temporary file"));
            Assert.That(ex.Message, Does.Contain("injected cleanup failure"));
            Assert.That(await File.ReadAllTextAsync(path), Is.EqualTo("keep-me"));
        }
        finally
        {
            ApplyPatchTool.DeleteTempFileHookForTesting = null;
            File.SetAttributes(path, FileAttributes.Normal);
            if (capturedTemp is not null && File.Exists(capturedTemp)) File.Delete(capturedTemp);
        }
    }

    [Test]
    public async Task EditFile_PreservesSymlinkTargetAndLink()
    {
        using var dir    = new TestTempDir();
        var       actual = dir.WriteFile("actual.txt", "hello world\n");
        var       alias  = Path.Combine(dir.Root, "alias.txt");
        try
        {
            File.CreateSymbolicLink(alias, actual);
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException or PlatformNotSupportedException)
        {
            Assert.Ignore($"Symbolic link creation is unavailable in this environment: {ex.Message}");
            return;
        }

        var tool = new EditFileTool(dir.Workspace);
        var prep = tool.Prepare(Call("edit_file", new JsonObject
        {
            ["path"]        = "alias.txt",
            ["target"]      = "world",
            ["replacement"] = "symlink"
        }));
        var result = await tool.ExecuteAsync(prep, CancellationToken.None);

        Assert.That(result.Succeeded, Is.True, result.Content);
        Assert.That(new FileInfo(alias).LinkTarget, Is.Not.Null);
        Assert.That(await File.ReadAllTextAsync(actual), Is.EqualTo("hello symlink\n"));
    }

    [Test]
    public async Task EditFile_PreservesUnixFileMode()
    {
        if (OperatingSystem.IsWindows()) return;

        using var dir  = new TestTempDir();
        var       path = dir.WriteFile("build.sh", "#!/bin/sh\necho old\n");
        var       mode = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;
        File.SetUnixFileMode(path, mode);

        var tool = new EditFileTool(dir.Workspace);
        var prep = tool.Prepare(Call("edit_file", new JsonObject
        {
            ["path"]        = "build.sh",
            ["target"]      = "old",
            ["replacement"] = "new"
        }));
        var result = await tool.ExecuteAsync(prep, CancellationToken.None);

        Assert.That(result.Succeeded, Is.True, result.Content);
        Assert.That(File.GetUnixFileMode(path), Is.EqualTo(mode));
    }

    [Test]
    [Explicit("Requires explicit Windows ACL opt-in (TINYHARNESS_RUN_WINDOWS_ACL_TESTS=1).")]
    public async Task EditFile_PreservesWindowsExplicitAcl()
    {
        if (!OperatingSystem.IsWindows() ||
            !string.Equals(Environment.GetEnvironmentVariable("TINYHARNESS_RUN_WINDOWS_ACL_TESTS"), "1",
                           StringComparison.Ordinal))
        {
            Assert.Ignore("Set TINYHARNESS_RUN_WINDOWS_ACL_TESTS=1 on Windows to run real ACL preservation tests.");
            return;
        }

        using var dir      = new TestTempDir();
        var       path     = dir.WriteFile("acl.txt", "secret=old\n");
        var       info     = new FileInfo(path);
        var       security = info.GetAccessControl();
        var       user     = WindowsIdentity.GetCurrent().User!;
        var       rule     = new FileSystemAccessRule(user, FileSystemRights.ReadData, AccessControlType.Allow);
        security.AddAccessRule(rule);
        info.SetAccessControl(security);

        var preEditRules = new FileInfo(path).GetAccessControl()
                                             .GetAccessRules(true, false, typeof(SecurityIdentifier))
                                             .Cast<FileSystemAccessRule>();
        Assert.That(preEditRules.Any(r => r.IdentityReference.Equals(user) &&
                                          r.FileSystemRights.HasFlag(FileSystemRights.ReadData) &&
                                          r.AccessControlType == AccessControlType.Allow),
                    Is.True, "Explicit ACL rule did not take effect before edit_file.");

        var tool = new EditFileTool(dir.Workspace);
        var prep = tool.Prepare(Call("edit_file", new JsonObject
        {
            ["path"]        = "acl.txt",
            ["target"]      = "old",
            ["replacement"] = "new"
        }));
        var result = await tool.ExecuteAsync(prep, CancellationToken.None);

        Assert.That(result.Succeeded, Is.True, result.Content);
        var postEditRules = new FileInfo(path).GetAccessControl()
                                              .GetAccessRules(true, false, typeof(SecurityIdentifier))
                                              .Cast<FileSystemAccessRule>();
        Assert.That(postEditRules.Any(r => r.IdentityReference.Equals(user) &&
                                           r.FileSystemRights.HasFlag(FileSystemRights.ReadData) &&
                                           r.AccessControlType == AccessControlType.Allow),
                    Is.True);
    }

    [TestCase(unchecked((int)0x80070020))] // ERROR_SHARING_VIOLATION (32)
    [TestCase(unchecked((int)0x80070021))] // ERROR_LOCK_VIOLATION (33)
    [TestCase(unchecked((int)0x80070497))] // ERROR_UNABLE_TO_REMOVE_REPLACED (1175)
    public async Task EditFile_TransientWindowsReplaceConflict_RetriesAndSucceeds(int hresult)
    {
        if (!OperatingSystem.IsWindows()) return;

        using var dir      = new TestTempDir();
        var       path     = dir.WriteFile("retry.cs", "private bool _summaryPublishPending;\n");
        var       attempts = 0;

        try
        {
            ApplyPatchTool.ReplaceRetryTimeoutMsForTesting = 1000;
            ApplyPatchTool.ReplaceRetryDelayMsForTesting   = 5;
            ApplyPatchTool.ReplaceFileHookForTesting = (temp, dest) =>
            {
                if (++attempts < 3)
                    throw new IOException("无法删除要被替换的文件。", hresult);

                File.Replace(temp, dest, destinationBackupFileName : null, ignoreMetadataErrors : false);
            };

            var tool = new EditFileTool(dir.Workspace);
            var prep = tool.Prepare(Call("edit_file", new JsonObject
            {
                ["path"]        = "retry.cs",
                ["target"]      = "_summaryPublishPending",
                ["replacement"] = "_summaryBatchDepth"
            }));
            var result = await tool.ExecuteAsync(prep, CancellationToken.None);

            Assert.That(result.Succeeded, Is.True, result.Content);
            Assert.That(result.ExecutionIncomplete, Is.False);
            Assert.That(attempts, Is.EqualTo(3));
            Assert.That(result.PatchChanges, Is.Not.Null);
            Assert.That(result.PatchChanges![0].State, Is.EqualTo(PatchChange.ConfirmedState));
            Assert.That(await File.ReadAllTextAsync(path), Is.EqualTo("private bool _summaryBatchDepth;\n"));
            Assert.That(Directory.GetFiles(dir.Root, ".tinyharness-write-*"), Is.Empty);
        }
        finally
        {
            ResetReplaceHooks();
        }
    }

    [Test]
    public async Task EditFile_ExhaustedUnableToRemoveReplaced_ReturnsNormalFailureWithoutUnknownResult()
    {
        if (!OperatingSystem.IsWindows()) return;

        using var dir      = new TestTempDir();
        var       path     = dir.WriteFile("locked.cs", "private bool _summaryPublishPending;\n");
        var       attempts = 0;

        try
        {
            ApplyPatchTool.ReplaceRetryTimeoutMsForTesting = 60;
            ApplyPatchTool.ReplaceRetryDelayMsForTesting   = 10;
            ApplyPatchTool.ReplaceFileHookForTesting = (_, _) =>
            {
                attempts++;
                throw new IOException("无法删除要被替换的文件。", unchecked((int)0x80070497));
            };

            var tool = new EditFileTool(dir.Workspace);
            var prep = tool.Prepare(Call("edit_file", new JsonObject
            {
                ["path"]        = "locked.cs",
                ["target"]      = "_summaryPublishPending",
                ["replacement"] = "_summaryBatchDepth"
            }));
            var result = await tool.ExecuteAsync(prep, CancellationToken.None);

            Assert.That(result.Succeeded, Is.False);
            Assert.That(result.ExecutionIncomplete, Is.False);
            Assert.That(result.PatchChanges, Is.Null);
            Assert.That(attempts, Is.GreaterThanOrEqualTo(2));
            Assert.That(result.Content, Does.Contain("stage 'replace'"));
            Assert.That(result.Content, Does.Contain("IOException"));
            Assert.That(result.Content, Does.Contain("0x80070497"));
            Assert.That(result.Content, Does.Contain($"retries: {attempts - 1}"));
            Assert.That(await File.ReadAllTextAsync(path), Is.EqualTo("private bool _summaryPublishPending;\n"));
            Assert.That(Directory.GetFiles(dir.Root, ".tinyharness-write-*"), Is.Empty);
        }
        finally
        {
            ResetReplaceHooks();
        }
    }

    [Test]
    public async Task WriteFile_ExhaustedUnableToRemoveReplaced_ReturnsNormalFailureWithoutUnknownResult()
    {
        if (!OperatingSystem.IsWindows()) return;

        using var dir  = new TestTempDir();
        var       path = dir.WriteFile("overwrite.txt", "original-content");

        try
        {
            ApplyPatchTool.ReplaceRetryTimeoutMsForTesting = 40;
            ApplyPatchTool.ReplaceRetryDelayMsForTesting   = 10;
            ApplyPatchTool.ReplaceFileHookForTesting = (_, _) =>
                throw new IOException("无法删除要被替换的文件。", unchecked((int)0x80070497));

            var tool = new WriteFileTool(dir.Workspace);
            var prep = tool.Prepare(Call("write_file", new JsonObject
            {
                ["path"]      = "overwrite.txt",
                ["content"]   = "new-content",
                ["overwrite"] = true
            }));
            var result = await tool.ExecuteAsync(prep, CancellationToken.None);

            Assert.That(result.Succeeded, Is.False);
            Assert.That(result.ExecutionIncomplete, Is.False);
            Assert.That(result.PatchChanges, Is.Null);
            Assert.That(result.Content, Does.Contain("stage 'replace'"));
            Assert.That(result.Content, Does.Contain("0x80070497"));
            Assert.That(await File.ReadAllTextAsync(path), Is.EqualTo("original-content"));
        }
        finally
        {
            ResetReplaceHooks();
        }
    }

    [Test]
    public async Task EditFile_NonRetryableReplaceFailure1176_RemainsExecutionIncomplete()
    {
        if (!OperatingSystem.IsWindows()) return;

        using var dir      = new TestTempDir();
        var       path     = dir.WriteFile("unknown.cs", "before\n");
        var       attempts = 0;

        try
        {
            ApplyPatchTool.ReplaceRetryTimeoutMsForTesting = 1000;
            ApplyPatchTool.ReplaceRetryDelayMsForTesting   = 5;
            ApplyPatchTool.ReplaceFileHookForTesting = (_, _) =>
            {
                attempts++;
                throw new IOException("unable to move replacement", unchecked((int)0x80070498));
            };

            var tool = new EditFileTool(dir.Workspace);
            var prep = tool.Prepare(Call("edit_file", new JsonObject
            {
                ["path"]        = "unknown.cs",
                ["target"]      = "before",
                ["replacement"] = "after"
            }));
            var result = await tool.ExecuteAsync(prep, CancellationToken.None);

            Assert.That(attempts, Is.EqualTo(1));
            Assert.That(result.Succeeded, Is.False);
            Assert.That(result.ExecutionIncomplete, Is.True);
            Assert.That(result.PatchChanges, Is.Not.Null);
            Assert.That(result.PatchChanges![0].State, Is.EqualTo(PatchChange.UnknownState));
            Assert.That(result.Content, Does.Contain("stage 'replace'"));
            Assert.That(result.Content, Does.Contain("0x80070498"));
            Assert.That(result.Content, Does.Contain("retries: 0"));
            Assert.That(await File.ReadAllTextAsync(path), Is.EqualTo("before\n"));
        }
        finally
        {
            ResetReplaceHooks();
        }
    }

    [Test]
    public async Task ApplyPatch_PartialMultiFileFailure_ReportsSucceededFailedAndRemainingFiles()
    {
        if (!OperatingSystem.IsWindows()) return;

        using var dir    = new TestTempDir();
        var       first  = dir.WriteFile("first.txt", "a\n");
        var       second = dir.WriteFile("second.txt", "b\n");
        var       third  = dir.WriteFile("third.txt", "c\n");
        var       calls  = 0;

        try
        {
            ApplyPatchTool.ReplaceRetryTimeoutMsForTesting = 40;
            ApplyPatchTool.ReplaceRetryDelayMsForTesting   = 10;
            ApplyPatchTool.ReplaceFileHookForTesting = (temp, dest) =>
            {
                calls++;
                if (dest.EndsWith("second.txt", StringComparison.OrdinalIgnoreCase))
                    throw new IOException("无法删除要被替换的文件。", unchecked((int)0x80070497));

                File.Replace(temp, dest, destinationBackupFileName : null, ignoreMetadataErrors : false);
            };

            var tool = new ApplyPatchTool(dir.Workspace);
            var prep = tool.Prepare(Call("apply_patch", new JsonObject
            {
                ["patch"] = """
                            --- a/first.txt
                            +++ b/first.txt
                            @@ -1 +1 @@
                            -a
                            +A
                            --- a/second.txt
                            +++ b/second.txt
                            @@ -1 +1 @@
                            -b
                            +B
                            --- a/third.txt
                            +++ b/third.txt
                            @@ -1 +1 @@
                            -c
                            +C
                            """
            }));
            var result = await tool.ExecuteAsync(prep, CancellationToken.None);

            Assert.That(calls, Is.GreaterThanOrEqualTo(2));
            Assert.That(result.Succeeded, Is.False);
            Assert.That(result.ExecutionIncomplete, Is.False);
            Assert.That(result.PatchChanges, Is.Not.Null);
            Assert.That(result.PatchChanges!, Has.Length.EqualTo(1));
            Assert.That(result.PatchChanges![0].Path, Is.EqualTo("first.txt"));
            Assert.That(result.PatchChanges[0].State, Is.EqualTo(PatchChange.ConfirmedState));
            Assert.That(result.Content, Does.Contain("succeeded=[first.txt]"));
            Assert.That(result.Content, Does.Contain("failed=[second.txt]"));
            Assert.That(result.Content, Does.Contain("not_started=[third.txt]"));
            Assert.That(await File.ReadAllTextAsync(first), Is.EqualTo("A\n"));
            Assert.That(await File.ReadAllTextAsync(second), Is.EqualTo("b\n"));
            Assert.That(await File.ReadAllTextAsync(third), Is.EqualTo("c\n"));
        }
        finally
        {
            ResetReplaceHooks();
        }
    }

    [Test]
    public async Task EditFile_ConcurrentModificationDuring1175Retry_AbortsWithoutOverwriting()
    {
        if (!OperatingSystem.IsWindows()) return;

        using var dir      = new TestTempDir();
        var       path     = dir.WriteFile("concurrent.cs", "value = A;\n");
        var       attempts = 0;

        try
        {
            ApplyPatchTool.ReplaceRetryTimeoutMsForTesting = 1000;
            ApplyPatchTool.ReplaceRetryDelayMsForTesting   = 5;
            ApplyPatchTool.ReplaceFileHookForTesting = (_, dest) =>
            {
                attempts++;
                File.WriteAllText(dest, "value = C;\n");
                throw new IOException("无法删除要被替换的文件。", unchecked((int)0x80070497));
            };

            var tool = new EditFileTool(dir.Workspace);
            var prep = tool.Prepare(Call("edit_file", new JsonObject
            {
                ["path"]        = "concurrent.cs",
                ["target"]      = "value = A;",
                ["replacement"] = "value = B;"
            }));
            var result = await tool.ExecuteAsync(prep, CancellationToken.None);

            Assert.That(attempts, Is.EqualTo(1));
            Assert.That(result.Succeeded, Is.False);
            Assert.That(result.ExecutionIncomplete, Is.False);
            Assert.That(result.PatchChanges, Is.Null);
            Assert.That(result.Content, Does.Contain("modified concurrently"));
            Assert.That(await File.ReadAllTextAsync(path), Is.EqualTo("value = C;\n"));
        }
        finally
        {
            ResetReplaceHooks();
        }
    }

    [Test]
    public async Task EditFile_Exhausted1175AndTempCleanupFailure_RemainsBlockedWithOriginalHResult()
    {
        if (!OperatingSystem.IsWindows()) return;

        using var dir          = new TestTempDir();
        var       path         = dir.WriteFile("double-fail.cs", "before\n");
        string?   capturedTemp = null;

        try
        {
            ApplyPatchTool.ReplaceRetryTimeoutMsForTesting = 40;
            ApplyPatchTool.ReplaceRetryDelayMsForTesting   = 10;
            ApplyPatchTool.ReplaceFileHookForTesting = (_, _) =>
                throw new IOException("无法删除要被替换的文件。", unchecked((int)0x80070497));
            ApplyPatchTool.DeleteTempFileHookForTesting = temp =>
            {
                capturedTemp = temp;
                throw new IOException("injected cleanup failure");
            };

            var tool = new EditFileTool(dir.Workspace);
            var prep = tool.Prepare(Call("edit_file", new JsonObject
            {
                ["path"]        = "double-fail.cs",
                ["target"]      = "before",
                ["replacement"] = "after"
            }));
            var result = await tool.ExecuteAsync(prep, CancellationToken.None);

            Assert.That(result.Succeeded, Is.False);
            Assert.That(result.ExecutionIncomplete, Is.True);
            Assert.That(result.PatchChanges, Is.Not.Null);
            Assert.That(result.PatchChanges![0].State, Is.EqualTo(PatchChange.UnknownState));
            Assert.That(result.Content, Does.Contain("0x80070497"));
            Assert.That(result.Content, Does.Contain("injected cleanup failure"));
            Assert.That(await File.ReadAllTextAsync(path), Is.EqualTo("before\n"));
        }
        finally
        {
            ApplyPatchTool.DeleteTempFileHookForTesting = null;
            ResetReplaceHooks();
            if (capturedTemp is not null && File.Exists(capturedTemp)) File.Delete(capturedTemp);
        }
    }

    [Test]
    public async Task ApplyPatch_SecondFileDirectoryCreationFails_RemainsNonBlockingWithPartialSummary()
    {
        using var dir   = new TestTempDir();
        var       first = dir.WriteFile("first.txt", "a\n");
        dir.WriteFile("blocked", "not a directory");

        var tool = new ApplyPatchTool(dir.Workspace);
        var prep = tool.Prepare(Call("apply_patch", new JsonObject
        {
            ["patch"] = """
                        --- a/first.txt
                        +++ b/first.txt
                        @@ -1 +1 @@
                        -a
                        +A
                        --- /dev/null
                        +++ b/blocked/second.txt
                        @@ -0,0 +1 @@
                        +B
                        """
        }));
        var result = await tool.ExecuteAsync(prep, CancellationToken.None);

        Assert.That(result.Succeeded, Is.False);
        Assert.That(result.ExecutionIncomplete, Is.False);
        Assert.That(result.PatchChanges, Is.Not.Null);
        Assert.That(result.PatchChanges!, Has.Length.EqualTo(1));
        Assert.That(result.PatchChanges![0].Path, Is.EqualTo("first.txt"));
        Assert.That(result.PatchChanges[0].State, Is.EqualTo(PatchChange.ConfirmedState));
        Assert.That(result.Content, Does.Contain("succeeded=[first.txt]"));
        Assert.That(result.Content, Does.Contain("failed=[blocked/second.txt]"));
        Assert.That(await File.ReadAllTextAsync(first), Is.EqualTo("A\n"));
    }

    [Test]
    public async Task EditFile_PreCancelledBeforeWrite_ReturnsConfirmedNotDispatched()
    {
        using var dir  = new TestTempDir();
        var       path = dir.WriteFile("note.cs", "before\n");
        using var cts  = new CancellationTokenSource();
        cts.Cancel();

        var tool = new EditFileTool(dir.Workspace);
        var prep = tool.Prepare(Call("edit_file", new JsonObject
        {
            ["path"]        = "note.cs",
            ["target"]      = "before",
            ["replacement"] = "after"
        }));
        var result = await tool.ExecuteAsync(prep, cts.Token);

        Assert.That(result.Succeeded, Is.False);
        Assert.That(result.ExecutionIncomplete, Is.False);
        Assert.That(result.ConfirmedNotDispatched, Is.True);
        Assert.That(result.CanceledWithKnownOutcome, Is.True);
        Assert.That(result.PatchChanges, Is.Null);
        Assert.That(await File.ReadAllTextAsync(path), Is.EqualTo("before\n"));
    }

    [Test]
    [NonParallelizable]
    public async Task EditFile_CancelledBeforeReplaceWithCleanTempCleanup_RemainsNonBlocking()
    {
        using var dir  = new TestTempDir();
        var       path = dir.WriteFile("note.cs", "before\n");
        using var cts  = new CancellationTokenSource();

        try
        {
            ApplyPatchTool.BeforeReplaceHookForTesting = _ => cts.Cancel();
            var tool = new EditFileTool(dir.Workspace);
            var prep = tool.Prepare(Call("edit_file", new JsonObject
            {
                ["path"]        = "note.cs",
                ["target"]      = "before",
                ["replacement"] = "after"
            }));
            var result = await tool.ExecuteAsync(prep, cts.Token);

            Assert.That(result.Succeeded, Is.False);
            Assert.That(result.ExecutionIncomplete, Is.False);
            Assert.That(result.CanceledWithKnownOutcome, Is.True);
            Assert.That(result.PatchChanges, Is.Null);
            Assert.That(result.Content, Does.Contain("no files were modified"));
            Assert.That(await File.ReadAllTextAsync(path), Is.EqualTo("before\n"));
            Assert.That(Directory.GetFiles(dir.Root, ".tinyharness-write-*"), Is.Empty);
        }
        finally
        {
            ApplyPatchTool.BeforeReplaceHookForTesting = null;
        }
    }

    [Test]
    [NonParallelizable]
    public async Task EditFile_CancelledBeforeReplaceAndTempCleanupFails_RemainsBlocked()
    {
        using var dir          = new TestTempDir();
        var       path         = dir.WriteFile("note.cs", "before\n");
        using var cts          = new CancellationTokenSource();
        string?   capturedTemp = null;

        try
        {
            ApplyPatchTool.BeforeReplaceHookForTesting = _ => cts.Cancel();
            ApplyPatchTool.DeleteTempFileHookForTesting = temp =>
            {
                capturedTemp = temp;
                throw new IOException("injected cleanup failure");
            };

            var tool = new EditFileTool(dir.Workspace);
            var prep = tool.Prepare(Call("edit_file", new JsonObject
            {
                ["path"]        = "note.cs",
                ["target"]      = "before",
                ["replacement"] = "after"
            }));

            var ex = await TestAssert.ThrowsAsync<ToolExecutionCanceledException>(
                () => tool.ExecuteAsync(prep, cts.Token));
            Assert.That(ex.Result.ExecutionIncomplete, Is.True);
            Assert.That(ex.Result.PatchChanges, Is.Not.Null);
            Assert.That(ex.Result.PatchChanges![0].State, Is.EqualTo(PatchChange.UnknownState));
            Assert.That(ex.Result.Content, Does.Contain("injected cleanup failure"));
            Assert.That(await File.ReadAllTextAsync(path), Is.EqualTo("before\n"));
        }
        finally
        {
            ApplyPatchTool.BeforeReplaceHookForTesting  = null;
            ApplyPatchTool.DeleteTempFileHookForTesting = null;
            if (capturedTemp is not null && File.Exists(capturedTemp)) File.Delete(capturedTemp);
        }
    }

    [Test]
    [NonParallelizable]
    public async Task WriteFile_CancelledBeforeReplaceWithCleanTempCleanup_RemainsNonBlocking()
    {
        using var dir  = new TestTempDir();
        var       path = dir.WriteFile("target.txt", "before\n");
        using var cts  = new CancellationTokenSource();

        try
        {
            ApplyPatchTool.BeforeReplaceHookForTesting = _ => cts.Cancel();
            var tool = new WriteFileTool(dir.Workspace);
            var prep = tool.Prepare(Call("write_file", new JsonObject
            {
                ["path"]      = "target.txt",
                ["content"]   = "after\n",
                ["overwrite"] = true
            }));
            var result = await tool.ExecuteAsync(prep, cts.Token);

            Assert.That(result.Succeeded, Is.False);
            Assert.That(result.ExecutionIncomplete, Is.False);
            Assert.That(result.CanceledWithKnownOutcome, Is.True);
            Assert.That(result.PatchChanges, Is.Null);
            Assert.That(result.Content, Does.Contain("no files were modified"));
            Assert.That(await File.ReadAllTextAsync(path), Is.EqualTo("before\n"));
            Assert.That(Directory.GetFiles(dir.Root, ".tinyharness-write-*"), Is.Empty);
        }
        finally
        {
            ApplyPatchTool.BeforeReplaceHookForTesting = null;
        }
    }

    [Test]
    [NonParallelizable]
    public async Task EditFile_CancelledDuring1175RetryWait_RemainsNonBlockingAndPreservesOriginal()
    {
        if (!OperatingSystem.IsWindows()) return;

        using var dir      = new TestTempDir();
        var       path     = dir.WriteFile("retry-cancel.cs", "before\n");
        using var cts      = new CancellationTokenSource();
        var       attempts = 0;

        try
        {
            ApplyPatchTool.ReplaceRetryTimeoutMsForTesting = 5000;
            ApplyPatchTool.ReplaceRetryDelayMsForTesting   = 500;
            ApplyPatchTool.ReplaceFileHookForTesting = (_, _) =>
            {
                attempts++;
                cts.Cancel();
                throw new IOException("无法删除要被替换的文件。", unchecked((int)0x80070497));
            };

            var tool = new EditFileTool(dir.Workspace);
            var prep = tool.Prepare(Call("edit_file", new JsonObject
            {
                ["path"]        = "retry-cancel.cs",
                ["target"]      = "before",
                ["replacement"] = "after"
            }));
            var result = await tool.ExecuteAsync(prep, cts.Token);

            Assert.That(attempts, Is.EqualTo(1));
            Assert.That(result.Succeeded, Is.False);
            Assert.That(result.ExecutionIncomplete, Is.False);
            Assert.That(result.CanceledWithKnownOutcome, Is.True);
            Assert.That(result.PatchChanges, Is.Null);
            Assert.That(result.Content, Does.Contain("no files were modified"));
            Assert.That(await File.ReadAllTextAsync(path), Is.EqualTo("before\n"));
            Assert.That(Directory.GetFiles(dir.Root, ".tinyharness-write-*"), Is.Empty);
        }
        finally
        {
            ResetReplaceHooks();
        }
    }

    [Test]
    [NonParallelizable]
    public async Task EditFile_CancelledDuring1175RetryWaitAndTempCleanupFails_RemainsBlocked()
    {
        if (!OperatingSystem.IsWindows()) return;

        using var dir          = new TestTempDir();
        var       path         = dir.WriteFile("retry-cancel-cleanup.cs", "before\n");
        using var cts          = new CancellationTokenSource();
        string?   capturedTemp = null;

        try
        {
            ApplyPatchTool.ReplaceRetryTimeoutMsForTesting = 5000;
            ApplyPatchTool.ReplaceRetryDelayMsForTesting   = 500;
            ApplyPatchTool.ReplaceFileHookForTesting = (_, _) =>
            {
                cts.Cancel();
                throw new IOException("无法删除要被替换的文件。", unchecked((int)0x80070497));
            };
            ApplyPatchTool.DeleteTempFileHookForTesting = temp =>
            {
                capturedTemp = temp;
                throw new IOException("injected cleanup failure");
            };

            var tool = new EditFileTool(dir.Workspace);
            var prep = tool.Prepare(Call("edit_file", new JsonObject
            {
                ["path"]        = "retry-cancel-cleanup.cs",
                ["target"]      = "before",
                ["replacement"] = "after"
            }));
            var ex = await TestAssert.ThrowsAsync<ToolExecutionCanceledException>(
                () => tool.ExecuteAsync(prep, cts.Token));

            Assert.That(ex.Result.ExecutionIncomplete, Is.True);
            Assert.That(ex.Result.PatchChanges, Is.Not.Null);
            Assert.That(ex.Result.PatchChanges![0].State, Is.EqualTo(PatchChange.UnknownState));
            Assert.That(ex.Result.Content, Does.Contain("injected cleanup failure"));
            Assert.That(await File.ReadAllTextAsync(path), Is.EqualTo("before\n"));
        }
        finally
        {
            ApplyPatchTool.DeleteTempFileHookForTesting = null;
            ResetReplaceHooks();
            if (capturedTemp is not null && File.Exists(capturedTemp)) File.Delete(capturedTemp);
        }
    }

    private static void ResetReplaceHooks()
    {
        ApplyPatchTool.ReplaceFileHookForTesting      = null;
        ApplyPatchTool.ReplaceRetryTimeoutMsForTesting = null;
        ApplyPatchTool.ReplaceRetryDelayMsForTesting   = null;
    }

    private static ChatToolCall Call(string name, JsonObject args) => new("call_1", name, args.ToJsonString());
}
