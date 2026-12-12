using TinyHarness.Core.Models.Agent;
using TinyHarness.Core.Models.Context;
using TinyHarness.Core.Models.Session;
using TinyHarness.Core.Services.ChatCompletions;
using TinyHarness.Core.Services.Context;
using TinyHarness.Core.Services.Persistence;
using TinyHarness.Core.Services.Session;
using TinyHarness.Core.Services.Tools;

namespace TinyHarness.Desktop.Tests;

/// <summary>
///     <para>通过真实宿主和日志写入器准备可重开的测试历史。</para>
///     <para>Seeds reopenable test histories through the session host and log writer.</para>
/// </summary>
internal static class DesktopSessionHistory
{
    internal static async Task SubmitAsync(string store, ChatSession session, IChatCompletionClient client,
                                           string prompt, string input, CancellationToken cancellationToken)
    {
        using var writer = new SessionStoreWriter(store, session.Id);
        using var host = CreateHost(session, writer, client, prompt);
        await host.SubmitTurnAsync(input, cancellationToken);
    }

    internal static ChatSessionHost CreateHost(
        ChatSession session, SessionStoreWriter writer, IChatCompletionClient client, string prompt) =>
        new(session, new ConversationContext(new ContextOptions()),
            new AgentOptions { Model = "offline", MaxAgentSteps = 10, DefaultToolTimeoutSeconds = 30 },
            client, new ToolRegistry([]), prompt, sessionWriter: writer);
}
