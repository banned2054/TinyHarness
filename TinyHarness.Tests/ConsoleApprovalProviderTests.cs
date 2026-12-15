using System.Text.Json.Nodes;
using TinyHarness.Cli.Services;
using TinyHarness.Core.Models.ChatCompletions;
using TinyHarness.Core.Models.Tools;
using TinyHarness.Core.Models.Permissions;
using TinyHarness.Core.Services.Session;
using TinyHarness.Core.Services.Tools;

namespace TinyHarness.Tests;

public class ConsoleApprovalProviderTests
{
    [TestCase("yes", true, ApprovalResolutionKind.Granted)]
    [TestCase("allow once", true, ApprovalResolutionKind.Denied)]
    [TestCase("yes", false, ApprovalResolutionKind.Unavailable)]
    public async Task McpStdioLaunchUsesDedicatedSingleOperationPrompt(string answer, bool interactive,
                                                                      ApprovalResolutionKind expected)
    {
        var path = Path.GetFullPath("test-mcp.exe");
        var request = new McpStdioLaunchApprovalRequest("stdio", path, ["contains\nnew-line", "sample"],
                                                      Path.GetDirectoryName(path)!, ["SystemRoot"], "fixture-identity",
                                                      "HostProcess", "none").CreatePrompt(null)!;
        using var output = new StringWriter();
        using var reader = new ExclusiveInputReader(new InspectingReader(answer, () => Assert.Fail("Used the normal run reader.")),
                                                    new StringReader(answer));
        var resolution = await new ConsoleApprovalProvider(reader, output, interactive : interactive)
                              .PromptAsync(request, CancellationToken.None);

        Assert.That(resolution.Kind, Is.EqualTo(expected));
        Assert.That(resolution.Scope, Is.EqualTo(expected == ApprovalResolutionKind.Granted ? GrantScope.SingleOperation : null));
        if (!interactive) return;

        var display = output.ToString();
        Assert.That(display, Does.Contain("Start a local MCP stdio server"));
        Assert.That(display, Does.Contain("fixture-identity").And.Contain("SystemRoot").And.Contain("OS isolation"));
        Assert.That(display, Does.Contain("contains\\nnew-line").And.Not.Contain("contains\nnew-line"));
        Assert.That(display, Does.Contain("Tool calls require separate approval").And.Not.Contain("[t]urn"));
    }

    [Test]
    public async Task McpStdioLaunchWithAnUnreviewableArgumentOrPathDoesNotShowAnApproval()
    {
        var path = Path.GetFullPath(Path.Combine("example-secret", "test-mcp.exe"));
        var launch = new McpStdioLaunchApprovalRequest("stdio", path, [], Path.GetFullPath("."), [], "identity",
                                                     "HostProcess", "none");
        Assert.That(launch.CreatePrompt(text => text.Contains("example-secret", StringComparison.Ordinal)), Is.Null);
        Assert.That((launch with { Arguments = ["--password=fixture-value"] }).CreatePrompt(null), Is.Null);
        Assert.That((launch with { Arguments = ["\uD800"] }).CreatePrompt(null), Is.Null);

        using var output = new StringWriter();
        using var input = new InspectingReader("yes", () => Assert.Fail("A hidden path must not be approved."));
        var approver = new ConsoleApprovalProvider(input, output, new Dictionary<string, string> { ["TEST"] = "example-secret" },
                                                  interactive : true);
        var resolution = await approver.PromptAsync(launch.CreatePrompt(null)!, CancellationToken.None);
        Assert.That(resolution.Kind, Is.EqualTo(ApprovalResolutionKind.Unavailable));
        Assert.That(output.ToString(), Does.Not.Contain("example-secret"));
    }

    private static ToolPreparation PatchPreparation(TestTempDir dir, string patch) =>
        new ApplyPatchTool(dir.Workspace).Prepare(new ChatToolCall("p", "apply_patch",
                                                                   new JsonObject { ["patch"] = patch }.ToJsonString()));

    private static async Task<ApprovalResolution> PromptAsync(ToolPreparation preparation, string answer,
                                                              StringWriter output, Action? onRead = null)
    {
        TextReader input = onRead is null ? new StringReader(answer) : new InspectingReader(answer, onRead);
        var request = new ApprovalRequest(preparation, PermissionLevel.Level2,
                                          [GrantScope.SingleOperation, GrantScope.Turn, GrantScope.Session],
                                          null, null);
        return await new ConsoleApprovalProvider(input, output, interactive : true)
                    .PromptAsync(request, CancellationToken.None);
    }

    [TestCase("a", "allow")]
    [TestCase("y", "allow")]
    [TestCase("t", "turn")]
    [TestCase("s", "session")]
    [TestCase("d", "deny")]
    [TestCase("", "deny")]
    [TestCase("unknown", "deny")]
    public async Task Prompt_MapsAnswersToResolutionsByAllowedScopes(string answer, string expected)
    {
        using var dir   = new TestTempDir();
        var       patch = "--- a/file.txt\n+++ b/file.txt\n@@ -1 +1 @@\n-old\n+new\n";
        var       preparation = PatchPreparation(dir, patch);
        using var output = new StringWriter();

        var result = await PromptAsync(preparation, answer, output);

        Assert.That(Describe(result), Is.EqualTo(expected));
    }

    [Test]
    public async Task Prompt_ShowsDiffScopeAndLevelBeforeReadingDecision()
    {
        using var dir   = new TestTempDir();
        var       patch = "--- a/file.txt\n+++ b/file.txt\n@@ -1 +1 @@\n-old\n+new\n";
        var       preparation = PatchPreparation(dir, patch);
        using var output = new StringWriter();

        await PromptAsync(preparation, "d", output, () =>
        {
            var shown = output.ToString();
            Assert.That(shown, Does.Contain(patch));
            Assert.That(shown, Does.Contain(Path.Combine(dir.Root, "file.txt")));
            Assert.That(shown, Does.Contain("[a]llow once"));
            Assert.That(shown, Does.Contain("[t]urn"));
            Assert.That(shown, Does.Contain("[s]ession"));
        });
    }

    [Test]
    public async Task Prompt_EscapesTerminalControlSequencesInPatch()
    {
        using var dir   = new TestTempDir();
        var       patch = "--- /dev/null\n+++ b/file.txt\n@@ -0,0 +1 @@\n+\u001b[2Jhidden\n";
        var preparation = PatchPreparation(dir, patch);
        using var output = new StringWriter();

        await PromptAsync(preparation, "d", output);

        TestAssert.DoesNotContain("\u001b", output.ToString(), StringComparison.Ordinal);
        Assert.That(output.ToString(), Does.Contain("+\\u001B[2Jhidden"));
    }

    [Test]
    public async Task Prompt_StatesRunScopedMeaningAndRestartBoundary()
    {
        using var dir   = new TestTempDir();
        var       patch = "--- a/file.txt\n+++ b/file.txt\n@@ -1 +1 @@\n-old\n+new\n";
        var       preparation = PatchPreparation(dir, patch);
        using var output = new StringWriter();

        await PromptAsync(preparation, "d", output, () =>
        {
            var shown = output.ToString();
            Assert.That(shown, Does.Contain("never survive a restart"));
        });
    }

    [Test]
    public async Task Prompt_NonInteractiveInput_IsUnavailable_NotDenial()
    {
        using var dir   = new TestTempDir();
        var       patch = "--- a/file.txt\n+++ b/file.txt\n@@ -1 +1 @@\n-old\n+new\n";
        var       preparation = PatchPreparation(dir, patch);
        using var output = new StringWriter();
        var request = new ApprovalRequest(preparation, PermissionLevel.Level2,
                                          [GrantScope.SingleOperation], null, null);

        var result = await new ConsoleApprovalProvider(new EofReader(), output, interactive : true)
            .PromptAsync(request, CancellationToken.None);

        Assert.Multiple(() =>
        {
            Assert.That(result.Kind, Is.EqualTo(ApprovalResolutionKind.Unavailable));
            Assert.That(result.Reason, Does.Contain("not executed"));
        });
    }

    [TestCase("a")]
    [TestCase("t")]
    [TestCase("s")]
    [TestCase("yes")]
    public async Task Prompt_NonInteractiveInputContainingAnApprovalWord_NeverGrants(string answer)
    {
        using var dir   = new TestTempDir();
        var       patch = "--- a/file.txt\n+++ b/file.txt\n@@ -1 +1 @@\n-old\n+new\n";
        var       preparation = PatchPreparation(dir, patch);
        using var output = new StringWriter();
        var request = new ApprovalRequest(preparation, PermissionLevel.Level2,
                                          [GrantScope.SingleOperation, GrantScope.Turn, GrantScope.Session],
                                          null, null);

        var result = await new ConsoleApprovalProvider(new StringReader(answer), output)
            .PromptAsync(request, CancellationToken.None);

        Assert.Multiple(() =>
        {
            Assert.That(result.Kind, Is.EqualTo(ApprovalResolutionKind.Unavailable),
                        "Redirected input is not a human approval channel.");
            Assert.That(result.Reason, Does.Contain("not executed"));
        });
    }

    [Test]
    public async Task Prompt_NonInteractiveInput_DoesNotReadTheReader()
    {
        using var dir   = new TestTempDir();
        var       patch = "--- a/file.txt\n+++ b/file.txt\n@@ -1 +1 @@\n-old\n+new\n";
        var       preparation = PatchPreparation(dir, patch);
        using var output = new StringWriter();
        var request = new ApprovalRequest(preparation, PermissionLevel.Level2,
                                          [GrantScope.SingleOperation], null, null);
        var reader = new InspectingReader("a", () => Assert.Fail("Non-interactive approval must not read input."));

        var result = await new ConsoleApprovalProvider(reader, output, interactive : false)
            .PromptAsync(request, CancellationToken.None);

        Assert.That(result.Kind, Is.EqualTo(ApprovalResolutionKind.Unavailable));
    }

    [Test]
    public async Task Prompt_ShowsReviewerNoteForEscalatedRequests()
    {
        using var dir   = new TestTempDir();
        var       patch = "--- a/file.txt\n+++ b/file.txt\n@@ -1 +1 @@\n-old\n+new\n";
        var       preparation = PatchPreparation(dir, patch);
        using var output = new StringWriter();
        var request = new ApprovalRequest(preparation, PermissionLevel.Level2,
                                          [GrantScope.SingleOperation], "AI 无法判断授权范围", null);

        await new ConsoleApprovalProvider(new StringReader("d"), output, interactive : true)
            .PromptAsync(request, CancellationToken.None);

        Assert.That(output.ToString(), Does.Contain("AI 无法判断授权范围"));
    }

    [Test]
    public async Task Prompt_ShowsEditFilePreviewAndMode()
    {
        using var dir = new TestTempDir();
        var preparation = new EditFileTool(dir.Workspace).Prepare(new ChatToolCall("e", "edit_file",
            new JsonObject
            {
                ["path"]        = "src/Program.cs",
                ["target"]      = "oldLine\u001b[2J",
                ["replacement"] = "newLine",
                ["replaceAll"]  = true
            }.ToJsonString()));
        using var output = new StringWriter();

        await PromptAsync(preparation, "d", output, () =>
        {
            var shown = output.ToString();
            Assert.That(shown, Does.Contain("replace all occurrences"));
            Assert.That(shown, Does.Contain("Proposed edit"));
            Assert.That(shown, Does.Contain("oldLine\\u001B[2J"));
            Assert.That(shown, Does.Contain("newLine"));
            TestAssert.DoesNotContain("\u001b", shown, StringComparison.Ordinal);
        });
    }

    [Test]
    public async Task Prompt_ShowsWriteFilePreviewAndOverwriteMode()
    {
        using var dir = new TestTempDir();
        var preparation = new WriteFileTool(dir.Workspace).Prepare(new ChatToolCall("w", "write_file",
            new JsonObject
            {
                ["path"]      = "src/Program.cs",
                ["content"]   = "Console.WriteLine(\"hi\");\u001b[31m",
                ["overwrite"] = true
            }.ToJsonString()));
        using var output = new StringWriter();

        await PromptAsync(preparation, "d", output, () =>
        {
            var shown = output.ToString();
            Assert.That(shown, Does.Contain("create or overwrite existing file"));
            Assert.That(shown, Does.Contain("Proposed content"));
            Assert.That(shown, Does.Contain("Console.WriteLine(\"hi\");\\u001B[31m"));
            TestAssert.DoesNotContain("\u001b", shown, StringComparison.Ordinal);
        });
    }

    private static string Describe(ApprovalResolution resolution) => resolution.Kind switch
    {
        ApprovalResolutionKind.Granted when resolution.Scope == GrantScope.Turn  => "turn",
        ApprovalResolutionKind.Granted when resolution.Scope == GrantScope.Session => "session",
        ApprovalResolutionKind.Granted => "allow",
        _                              => "deny"
    };

    /// <summary>首次读取时执行断言的输入；断言看到的是读取前的完整输出。</summary>
    private sealed class InspectingReader(string answer, Action onRead) : TextReader
    {
        private bool _inspected;

        public override ValueTask<string?> ReadLineAsync(CancellationToken cancellationToken)
        {
            if (!_inspected)
            {
                _inspected = true;
                onRead();
            }

            return ValueTask.FromResult<string?>(answer);
        }

        public override int Peek() => -1;

        public override int Read() => -1;
    }

    /// <summary>读取到 EOF 的输入。</summary>
    private sealed class EofReader : TextReader
    {
        public override int Peek() => -1;

        public override int Read() => -1;

        public override ValueTask<string?> ReadLineAsync(CancellationToken cancellationToken) =>
            ValueTask.FromResult<string?>(null);
    }
}
