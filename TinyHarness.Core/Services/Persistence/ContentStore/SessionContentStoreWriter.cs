using Microsoft.Data.Sqlite;
using System.Globalization;
using TinyHarness.Core.Exceptions;
using TinyHarness.Core.Models.Agent;
using TinyHarness.Core.Models.ChatCompletions;
using TinyHarness.Core.Models.Persistence;
using TinyHarness.Core.Models.Session;
using TinyHarness.Core.Services.Context;

namespace TinyHarness.Core.Services.Persistence.ContentStore;

/// <summary>
///     <para>
///         隔离 SQLite v3 写入接缝标记接口：当前仅用于无副作用增量写入路径，
///         副作用执行意图提交一律硬阻断。
///     </para>
///     <para>
///         Internal isolated SQLite v3 writer seam: currently serves side-effect-free incremental writes only,
///         hard-blocking side-effect execution intent commits.
///     </para>
/// </summary>
internal interface IIncrementalSessionStoreWriter : ISessionStoreWriter
{
    Task CommitExecutionIntentDeltaAsync(
        ChatSession        session,
        SessionRun         run,
        ToolExecutionDelta delta,
        int                completeProtocolBoundary,
        string             pendingInspectionReason,
        CancellationToken  cancellationToken);
}

/// <summary>
///     <para>单次已确认增量批次的只读观测记录（含真实规范载荷字节数），仅在显式挂载观察钩子时传递。</para>
///     <para>Read-only observation of one confirmed incremental batch (including canonical payload bytes), emitted only when an observer is attached.</para>
/// </summary>
internal sealed record SessionContentCommittedBatchObservation(
    long CommitPosition,
    int  FactCount,
    int  CanonicalPayloadBytes);

/// <summary>
///     <para>
///         基于隔离 SQLite v3 <see cref="SessionContentIncrementalStore" /> 的 Core 运行时写入适配层。
///         仅用于显式隔离无副作用接入（生产默认仍走旧 JSONL），硬阻断一切真实副作用派发（含事务 A 与 MCP 预读），
///         全部游标与内存投影仅在 SQLite 事务确认后推进。
///     </para>
///     <para>
///         Core runtime writer adapter backed by the isolated SQLite v3
///         <see cref="SessionContentIncrementalStore" />. Used strictly via explicit isolated side-effect-free wiring
///         (leaving production JSONL defaults untouched); hard-blocks all real side-effect dispatch (including TxA and
///         MCP pre-read) and advances cursors and projections strictly after SQLite commit confirmation.
///     </para>
/// </summary>
internal static class SessionContentStoreWriter
{
    internal const string SideEffectBlockedMessage =
        "Side-effect tool execution is hard-blocked on the isolated incremental store seam.";
}
