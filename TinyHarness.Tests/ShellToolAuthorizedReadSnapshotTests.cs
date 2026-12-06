using System.Text.Json;
using System.Text.Json.Nodes;
using TinyHarness.Core.Models.ChatCompletions;
using TinyHarness.Core.Models.Permissions;
using TinyHarness.Core.Models.Runtime;
using TinyHarness.Core.Models.Runtime.WindowsSandbox;
using TinyHarness.Core.Models.Tools;
using TinyHarness.Core.Services.Permissions;
using TinyHarness.Core.Services.Runtime;
using TinyHarness.Core.Services.Runtime.WindowsSandbox;
using TinyHarness.Core.Services.Tools;

namespace TinyHarness.Tests;

/// <summary>
///     <para>
///         C2 授权读快照的离线接力：已登记的 additional-path-read Turn 授权经
///         <see cref="GrantRegistry.Snapshot" /> 聚合进活动快照，ShellTool 在 Prepare 期把该读根冻结进
///         <see cref="PreparedProcessExecution.GrantScope" />；读根落在策略 deny-read 集内时，按
///         <see cref="SandboxAuthorizedReads.Split" /> 分流为 authorized 集并进入策略身份与 v7 payload。
///         全程不启动真实沙箱、不触碰 ACL 或账户。
///     </para>
///     <para>
///         The offline relay of a C2 approved-read snapshot: a registered additional-path-read Turn grant
///         is aggregated by <see cref="GrantRegistry.Snapshot" /> into the active snapshot, and ShellTool
///         freezes that read root into <see cref="PreparedProcessExecution.GrantScope" /> at Prepare; when
///         the root falls inside the policy deny-read set, <see cref="SandboxAuthorizedReads.Split" /> routes
///         it to the authorized set, the policy identity and the v7 payload. Nothing here starts a real
///         sandbox or touches ACLs or accounts.
///     </para>
/// </summary>
public class ShellToolAuthorizedReadSnapshotTests
{
    [Test]
    public void Prepare_RegisteredTurnReadGrantInsideDenySet_FreezesAuthorizedReadIdentityAndPayload()
    {
        using var home      = new SandboxTestHome();
        using var grants    = new TestTempDir();
        var       denyRoot  = grants.CreateDirectory("sensitive");
        var       grantRoot = grants.CreateDirectory(Path.Combine("sensitive", "approved"));
        var policy = SandboxPolicyResolver.Resolve(SandboxPolicyKind.WorkspaceWrite,
                                                   home.WorkspaceRoot,
                                                   new Dictionary<string, string>
                                                   {
                                                       ["TEMP"] = home.WorkspaceRoot
                                                   },
                                                   baselineDenyReadPaths : [denyRoot],
                                                   sandboxHome           : home.Components.SandboxHome);
        var registry = new GrantRegistry();
        registry.Add(GrantScope.Turn, ReadPreparation(grantRoot), "additional-path-read");
        var tool = new ShellTool(new Workspace(home.WorkspaceRoot),
                                 processBackend : new FakeProcessExecutionBackend(),
                                 executionPolicy : SandboxPolicy(),
                                 activeCapabilities : registry,
                                 grantContext : new SandboxGrantContext(policy, home.Components));

        Assert.That(registry.Snapshot().AdditionalReadRoots, Does.Contain(Path.GetFullPath(grantRoot)),
                    "Turn 读授权必须聚合进活动快照。");

        var preparation = tool.Prepare(Call("shell", new { mode = "direct", executable = "cmd.exe" }));
        var plan        = TestAssert.TypeOf<PreparedProcessExecution>(preparation.ExecutionPlan);
        Assert.That(plan.GrantScope, Is.Not.Null, "活动快照来源的计划恒存冻结范围。");

        // split 的确定性输入：授权根等于或落入 deny 条目才进入授权通道。
        var split = SandboxAuthorizedReads.Split(policy.DenyReadPaths, [Path.GetFullPath(grantRoot)]);
        Assert.That(split.AuthorizedReadRoots, Is.EqualTo([Path.GetFullPath(grantRoot)]),
                    "读根落入 deny 集必须分流为 authorized。");
        Assert.That(plan.GrantScope!.ReadRoots, Does.Contain(Path.GetFullPath(grantRoot)),
                    "Prepare 冻结的 grant 范围必须携带获批读根。");
        Assert.Multiple(() =>
        {
            Assert.That(preparation.ExecutionPolicy, Does.Contain("grantReadRoots="));
            Assert.That(preparation.ExecutionPolicy, Does.Contain("authorizedReadPaths="),
                        "读根分流为 authorized 后策略身份必须携带授权读段。");
            Assert.That(preparation.ExecutionPolicy,
                        Does.Contain(SandboxCapabilitySidStore.CanonicalRootKey(grantRoot)));
            Assert.That(preparation.SessionGrantConstraint, Does.Contain("authorizedReadPaths="));
        });

        // 同一冻结范围进入每命令 payload：v7 且 authorized_read_paths 恰为该根。
        var payload = policy.CreateSetupPayload(home.Components, home.WorkspaceRoot, "test-user", false,
                                                plan.GrantScope);
        Assert.Multiple(() =>
        {
            Assert.That(payload.Version, Is.EqualTo(WindowsSandboxComponents.AuthorizedSetupVersion));
            Assert.That(payload.AuthorizedReadPaths, Is.EqualTo([Path.GetFullPath(grantRoot)]));
            Assert.That(payload.DenyReadPaths, Is.EqualTo([Path.GetFullPath(denyRoot)]),
                        "deny 集保持组合期冻结不动。");
            Assert.That(payload.ReadRoots, Does.Not.Contain(Path.GetFullPath(grantRoot)),
                        "authorized 根不得并入组读通道。");
        });

        var json = JsonSerializer.Serialize(payload, WindowsSandboxJsonContext.Default.SandboxSetupPayload);
        TestAssert.Contains("\"version\":7", json, StringComparison.Ordinal);
        TestAssert.Contains("\"authorized_read_paths\"", json, StringComparison.Ordinal);
    }

    [Test]
    public void Split_GrantRootCoveringDenyEntry_StaysOnGroupChannelAndPrepareOmitsAuthorizedSection()
    {
        using var home      = new SandboxTestHome();
        using var grants    = new TestTempDir();
        var       denyRoot  = grants.CreateDirectory("sensitive");
        // 父根仅覆盖 deny 条目：组通道本可读，不进入授权通道。
        var policy = SandboxPolicyResolver.Resolve(SandboxPolicyKind.WorkspaceWrite,
                                                   home.WorkspaceRoot,
                                                   new Dictionary<string, string>
                                                   {
                                                       ["TEMP"] = home.WorkspaceRoot
                                                   },
                                                   baselineDenyReadPaths : [denyRoot],
                                                   sandboxHome           : home.Components.SandboxHome);
        var registry = new GrantRegistry();
        registry.Add(GrantScope.Turn, ReadPreparation(grants.Root), "additional-path-read");
        var tool = new ShellTool(new Workspace(home.WorkspaceRoot),
                                 processBackend : new FakeProcessExecutionBackend(),
                                 executionPolicy : SandboxPolicy(),
                                 activeCapabilities : registry,
                                 grantContext : new SandboxGrantContext(policy, home.Components));

        var preparation = tool.Prepare(Call("shell", new { mode = "direct", executable = "cmd.exe" }));
        var plan        = TestAssert.TypeOf<PreparedProcessExecution>(preparation.ExecutionPlan);
        Assert.That(plan.GrantScope, Is.Not.Null);

        var split = SandboxAuthorizedReads.Split(policy.DenyReadPaths, [Path.GetFullPath(grants.Root)]);
        Assert.Multiple(() =>
        {
            Assert.That(split.HasAuthorizedReads, Is.False, "父根仅覆盖 deny 条目，维持组通道。");
            Assert.That(preparation.ExecutionPolicy, Does.Contain("grantReadRoots="));
            Assert.That(preparation.ExecutionPolicy, Does.Not.Contain("authorizedReadPaths="),
                        "未命中 deny 的获批读维持组通道身份。");
            Assert.That(plan.GrantScope!.ReadRoots, Does.Contain(Path.GetFullPath(grants.Root)),
                        "冻结范围如实携带组通道读根。");
        });
    }

    /// <summary>
    ///     <para>构造一条读授权用的冻结计划：能力 filesystem.read，目标即获批根。</para>
    ///     <para>Builds a frozen plan for a read grant: filesystem.read targeting the approved root.</para>
    /// </summary>
    private static ToolPreparation ReadPreparation(string target) => new()
    {
        ToolName    = "read_file",
        CallId      = "seed-read",
        Arguments   = new JsonObject(),
        Capability  = "filesystem.read",
        Summary     = $"read {target}",
        TargetPaths = [Path.GetFullPath(target)]
    };

    /// <summary>
    ///     <para>构造带沙箱身份的执行策略。</para>
    ///     <para>Builds an execution policy carrying the sandbox identity.</para>
    /// </summary>
    private static ProcessExecutionPolicy SandboxPolicy() => new()
    {
        Backend        = ProcessExecutionBackendKind.WindowsSandbox,
        DisplayName    = "windows-sandbox: workspace-write",
        PolicyIdentity = "backend=windows-sandbox\npolicyVersion=9\nkind=workspace-write"
    };

    /// <summary>
    ///     <para>以匿名对象序列化构造工具调用参数。</para>
    ///     <para>Builds tool-call arguments from an anonymous object.</para>
    /// </summary>
    private static ChatToolCall Call(string functionName, object arguments) =>
        new(Guid.NewGuid().ToString("N"), functionName, JsonSerializer.Serialize(arguments));
}
