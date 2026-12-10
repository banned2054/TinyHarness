using TinyHarness.Core.Models.ChatCompletions;
using TinyHarness.Core.Models.Runtime;
using TinyHarness.Core.Services.Permissions;
using TinyHarness.Core.Services.Runtime;
using TinyHarness.Core.Services.Tools;

namespace TinyHarness.RuntimeTempSlotTestHost;

/// <summary>
///     <para>用真实权限引擎求值测试工作区中的 Shell 调用，输出判定但不执行命令。</para>
///     <para>Evaluates a shell call in a test workspace with the real permission engine without executing it.</para>
/// </summary>
public static class PersistentCommandRuleTestCommand
{
    public const string Name = "evaluate-command-rule";

    internal const string Usage = Name + " <configPath> <workspaceRoot> <shellArgumentsJson>";

    /// <summary>
    ///     <para>从指定测试配置同步求值，输出决定、权限等级和命中的确认 ID。</para>
    ///     <para>
    ///         Evaluates synchronously using the specified test config and prints the decision, level, and matched confirmation ID.
    ///     </para>
    /// </summary>
    internal static int Run(string[] args)
    {
        if (args is not [var configPath, var workspaceRoot, var shellArgumentsJson])
        {
            Console.Error.WriteLine($"Usage: {Usage}");
            return 2;
        }

        try
        {
            var (shell, engine) = CreateShellAndEngine(workspaceRoot, new PersistentCommandRuleService(configPath));
            var call = new ChatToolCall("permission-probe", "shell", shellArgumentsJson);
            var result = engine.Evaluate(shell.Prepare(call));
            Console.WriteLine($"decision={result.Decision} level={result.Level} confirmation={result.MatchedConfirmationId}");
            return 0;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine(ex);
            return 1;
        }
    }

    /// <summary>
    ///     <para>组装离线规则测试共用的 Shell 路由和权限引擎。</para>
    ///     <para>Builds the shell router and permission engine shared by the offline command-rule tests.</para>
    /// </summary>
    public static (PermissionShellTool Shell, PermissionEngine Engine) CreateShellAndEngine(
        string workspaceRoot, PersistentCommandRuleService ruleService)
    {
        var workspace = new Workspace(workspaceRoot, true);
        var restricted = new ShellTool(workspace, executionPolicy: new ProcessExecutionPolicy
        {
            Backend        = ProcessExecutionBackendKind.WindowsSandbox,
            DisplayName    = "sandbox",
            PolicyIdentity = "sandbox-policy"
        });
        var host   = new ShellTool(workspace, executionPolicy: ProcessExecutionPolicy.Host());
        var shell  = new PermissionShellTool(restricted, host);
        var engine = new PermissionEngine(workspaceRoot, commandRules: ruleService);
        return (shell, engine);
    }
}
