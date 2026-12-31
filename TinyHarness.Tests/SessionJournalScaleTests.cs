using System.Diagnostics;
using TinyHarness.Core.Models.Agent;
using TinyHarness.Core.Models.ChatCompletions;
using TinyHarness.Core.Models.Configuration;
using TinyHarness.Core.Models.Session;
using TinyHarness.Core.Services.Context;
using TinyHarness.Core.Services.Persistence;
using TinyHarness.Core.Services.Session;

namespace TinyHarness.Tests;

/// <summary>
///     <para>保留读取链路的 10,000 消息规模恢复性能预算回归（仅测量读取与恢复，不含造数阶段）。</para>
///     <para>Recovery scale budget regression for the retained read path at 10,000 messages (measuring read and restore only, excluding fixture seeding).</para>
/// </summary>
public class SessionJournalScaleTests
{
    private const int    MessageLength           = 256;
    private const int    RecoveryScale           = 10_000;
    private const double RecoveryLimitMs         = 5_000;
    private const long   RecoveryAllocationLimit = 256L * 1024 * 1024;

    private static readonly DateTimeOffset FixedTime = new(2026, 10, 17, 0, 0, 0, TimeSpan.Zero);

    [Test]
    public async Task Recovery_AtTenThousandMessages_MeetsLockedScaleBudgets()
    {
        // 先跑 1 条消息热身，避免冷启动 JIT / 类型初始化污染 10,000 条恢复测量。
        _ = await MeasureRecoveryAsync(1);
        var result = await MeasureRecoveryAsync(RecoveryScale);

        Assert.That(result.RecoveredMessageCount, Is.EqualTo(RecoveryScale));
        Assert.That(result.RecoveryMilliseconds, Is.LessThanOrEqualTo(RecoveryLimitMs),
                    "10000-message recovery exceeded 5 seconds");
        Assert.That(result.RecoveryAllocatedBytes, Is.LessThanOrEqualTo(RecoveryAllocationLimit),
                    "10000-message recovery allocation exceeded 256 MiB");
    }

    private static async Task<RecoveryScaleResult> MeasureRecoveryAsync(int scale)
    {
        using var dir          = new TestTempDir();
        var       store        = Path.Combine(dir.Root, "sessions");
        var       sessionId    = Guid.NewGuid().ToString("N");
        var       model        = new SessionModelIdentity("scale-model", "https://example.invalid/v1", ChatApiKind.ChatCompletions);
        var       session      = new ChatSession(sessionId, dir.Root, model, FixedTime);
        var       context      = new ConversationContext();
        var       systemPrompt = Message();

        using (var writer = new LegacyJsonlFixture(store, sessionId))
        {
            context.Append(ChatMessage.System(systemPrompt));
            await writer.CommitAsync(session, context, CancellationToken.None);

            for (var i = 1; i < scale; i++)
                await AppendTurnAsync(session, context, writer, i);
        }

        var beforeRecoveryAllocated = GC.GetTotalAllocatedBytes(true);
        var recoveryStarted         = Stopwatch.GetTimestamp();
        var snapshot                = await SessionStoreReader.ReadAsync(store, sessionId, CancellationToken.None);
        var restoration             = SessionResume.Restore(snapshot!, dir.Root, model, systemPrompt);
        var recoveryMilliseconds =
            Stopwatch.GetElapsedTime(recoveryStarted, Stopwatch.GetTimestamp()).TotalMilliseconds;
        var recoveryAllocated = GC.GetTotalAllocatedBytes(true) - beforeRecoveryAllocated;

        return new RecoveryScaleResult(recoveryMilliseconds,
                                       recoveryAllocated,
                                       restoration.Context.Messages.Count);
    }

    private static async Task AppendTurnAsync(
        ChatSession session, ConversationContext context, LegacyJsonlFixture writer, int index)
    {
        var turn = new SessionTurn($"turn-{index:D10}", Message(), FixedTime);
        var run  = new SessionRun($"run-{index:D10}", session.Id, turn.Id, FixedTime);
        session.AddTurn(turn);
        turn.AddRun(run);
        run.Finish(new AgentResult { Status = AgentStatus.Completed }, FixedTime);
        context.Append(ChatMessage.User(Message()));
        await writer.CommitAsync(session, context, CancellationToken.None);
    }

    private static string Message() => new('x', MessageLength);

    private sealed record RecoveryScaleResult(
        double RecoveryMilliseconds,
        long   RecoveryAllocatedBytes,
        int    RecoveredMessageCount);
}
