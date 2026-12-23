using System.Text;

namespace TinyHarness.Tests.SessionStorage.Contracts;

/// <summary>
///     <para>时间线稳定首次展示坐标，由提交批次序号与批内事件位置联合构成（不依赖物理字节偏移）。</para>
///     <para>Stable first-display timeline position composed of commit position and in-batch event index (independent of physical byte offsets).</para>
/// </summary>
public readonly record struct TimelinePosition(long CommitPosition, int EventIndex) : IComparable<TimelinePosition>
{
    public int CompareTo(TimelinePosition other)
    {
        var cmp = CommitPosition.CompareTo(other.CommitPosition);
        return cmp != 0 ? cmp : EventIndex.CompareTo(other.EventIndex);
    }

    public static bool operator <(TimelinePosition left, TimelinePosition right) => left.CompareTo(right) < 0;
    public static bool operator >(TimelinePosition left, TimelinePosition right) => left.CompareTo(right) > 0;
    public static bool operator <=(TimelinePosition left, TimelinePosition right) => left.CompareTo(right) <= 0;
    public static bool operator >=(TimelinePosition left, TimelinePosition right) => left.CompareTo(right) >= 0;
}

/// <summary>
///     <para>窗口作用域：主时间线或单个长 Run 内部独立窗口。</para>
///     <para>Window scope: either the main session timeline or an independent window inside a single long run.</para>
/// </summary>
public sealed record TimelineWindowScope(bool IsRunInternal, string? RunId = null)
{
    public static readonly TimelineWindowScope Main = new(false, null);

    public static TimelineWindowScope ForRun(string runId) => new(true, runId);
}

/// <summary>
///     <para>
///         R1-B 冻结查询游标：绑定 StoreIdentity、SessionId、SelectionGeneration、StoreEpoch、
///         已提交快照上界、作用域、锚定首次坐标、锚定稳定 ID 与锚定行结算版本。
///     </para>
///     <para>
///         Frozen R1-B query cursor binding StoreIdentity, SessionId, SelectionGeneration, StoreEpoch,
///         snapshot upper commit position, scope, anchor position, anchor display ID, and anchor row version.
///     </para>
/// </summary>
public sealed record TimelineCursor(
    string              StoreIdentity,
    string              SessionId,
    long                SelectionGeneration,
    long                StoreEpoch,
    long                SnapshotUpperCommitPosition,
    TimelineWindowScope Scope,
    TimelinePosition    AnchorPosition,
    string              AnchorDisplayEntryId,
    long                AnchorRowVersion);

/// <summary>
///     <para>时间线展示行记录：首次展示位置与 DisplayEntryId 不可变，原地结算仅推进 LastSettledCommitPosition 与 RowVersion。</para>
///     <para>Timeline display entry: first position and DisplayEntryId are immutable; in-place settlement advances LastSettledCommitPosition and RowVersion.</para>
/// </summary>
public sealed record TimelineEntryRecord(
    string           DisplayEntryId,
    TimelinePosition FirstPosition,
    long             LastSettledCommitPosition,
    long             RowVersion,
    string           TurnId,
    string?          RunId,
    string?          InvocationId,
    string           Kind,
    string           Summary,
    string?          BodyText,
    string?          ReasoningText            = null,
    ToolOutcomeState ToolOutcome              = ToolOutcomeState.Pending,
    bool             IsBodyOmittedDueToBudget = false);

/// <summary>
///     <para>单条超过页正文预算时的结构化报告项。</para>
///     <para>Structured report entry for a single item exceeding the body byte budget.</para>
/// </summary>
public sealed record OversizedBodyItem(string DisplayEntryId, int ActualUtf8Bytes, int BudgetBytes);

/// <summary>
///     <para>尚未落盘的内存回复段，供整轮复制按稳定 DisplayEntryId 去重合并。</para>
///     <para>An unflushed in-memory reply segment merged into turn copy with stable DisplayEntryId deduplication.</para>
/// </summary>
public sealed record UnflushedReplySegment(
    string           DisplayEntryId,
    TimelinePosition Position,
    string           TurnId,
    string?          RunId,
    string           Kind,
    string           BodyText);

/// <summary>
///     <para>长 Run 轻量分段索引项，用于快速跳转到指定逻辑位置而不逐页扫描。</para>
///     <para>Lightweight run-segment descriptor enabling fast jump positioning without page-by-page scanning.</para>
/// </summary>
public sealed record RunSegmentDescriptor(
    int              SegmentIndex,
    int              StartOrdinal,
    int              Count,
    TimelinePosition FirstPosition,
    TimelinePosition LastPosition);

/// <summary>
///     <para>有界时间线窗口结果：条目始终正序，附带两端游标、超限正文项及快照后发生原地结算的变更通知。</para>
///     <para>Bounded timeline window result: always forward-ordered, with boundary cursors, oversized body items, and post-snapshot mutation notices.</para>
/// </summary>
public sealed record TimelineWindowResult(
    IReadOnlyList<TimelineEntryRecord> Items,
    bool                               HasEarlier,
    bool                               HasLater,
    TimelineCursor?                    EarlierCursor,
    TimelineCursor?                    LaterCursor,
    long                               SnapshotUpperCommitPosition,
    bool                               ContainsPostSnapshotSettlements,
    IReadOnlyList<string>              PostSnapshotSettledEntryIds,
    IReadOnlyList<OversizedBodyItem>   OversizedItems);

/// <summary>
///     <para>批量正文详情读取结果：允许同批其余项正常返回，超限单项单独报告并支持受限切片读取。</para>
///     <para>Batch body read result: returns valid sibling items while isolating oversized items for bounded sliced reading.</para>
/// </summary>
public sealed record BatchBodyReadResult(
    IReadOnlyDictionary<string, string?> Bodies,
    IReadOnlyList<OversizedBodyItem>     OversizedItems);

/// <summary>
///     <para>
///         R1-B 冻结查询窗口与游标契约参考模型：供 R1-C JSONL 参考适配器与 R2 SQLite 查询后端共同遵守，
///         覆盖尾窗、双向翻页、围绕键定位、长 Run 独立窗口与分段定位、统一 UTF-8 正文预算与超大项可前进占位、
///         工具终态单调性与原地结算行版本一致性、游标作用域校验、批量正文、整轮复制及旧游标拒绝。
///     </para>
///     <para>
///         R1-B frozen query-window and cursor reference contract shared by future R1-C JSONL and R2 SQLite backends,
///         covering tail reads, bidirectional paging, around-key seeking, independent long-run windows and segments,
///         uniform UTF-8 body budgeting with forward-progress oversized placeholders, tool terminal monotonicity and
///         in-place settlement row versions, cursor scope checks, batch bodies, turn copy, and stale cursor rejection.
///     </para>
/// </summary>
public sealed class TimelineWindowContractStore
{
    public const int MaxTurnCopyBytes = 8 * 1024 * 1024;

    private readonly string _storeIdentity;
    private readonly string _sessionId;
    private readonly List<TimelineEntryRecord> _entries = [];
    private readonly Dictionary<string, int> _indexById = new(StringComparer.Ordinal);
    private long _currentCommitPosition;
    private long _storeEpoch = 1;
    private long _activeSelectionGeneration = 1;
    private bool _isDeleted;

    public TimelineWindowContractStore(string storeIdentity, string sessionId)
    {
        _storeIdentity = storeIdentity;
        _sessionId     = sessionId;
    }

    public long CurrentCommitPosition => _currentCommitPosition;
    public long StoreEpoch => _storeEpoch;
    public long ActiveSelectionGeneration => _activeSelectionGeneration;

    /// <summary>
    ///     <para>追加一条新的时间线展示项，推进当前已提交位置。</para>
    ///     <para>Appends a new timeline entry and advances the current committed position.</para>
    /// </summary>
    public TimelineEntryRecord AppendEntry(
        long             commitPosition,
        int              eventIndex,
        string           displayEntryId,
        string           turnId,
        string?          runId,
        string?          invocationId,
        string           kind,
        string           summary,
        string?          bodyText,
        string?          reasoningText = null,
        ToolOutcomeState outcome       = ToolOutcomeState.Pending)
    {
        var pos = new TimelinePosition(commitPosition, eventIndex);
        if (_entries.Count > 0 && pos <= _entries[^1].FirstPosition)
            throw new ContractViolationException(ContractErrorKind.IllegalStateTransition,
                                                 "Timeline entries must be appended in strictly increasing FirstPosition order.");
        if (_indexById.ContainsKey(displayEntryId))
            throw new ContractViolationException(ContractErrorKind.DuplicateInvocation,
                                                 $"Duplicate DisplayEntryId '{displayEntryId}'.");
        if (kind == "tool" && (string.IsNullOrWhiteSpace(runId) || string.IsNullOrWhiteSpace(invocationId)))
            throw new ContractViolationException(ContractErrorKind.ConflictingToolIdentity,
                                                 "Tool timeline entries require both RunId and InvocationId.");
        if (kind != "tool" && invocationId is not null)
            throw new ContractViolationException(ContractErrorKind.ConflictingToolIdentity,
                                                 $"Non-tool timeline entry '{kind}' cannot carry an InvocationId.");

        var entry = new TimelineEntryRecord(displayEntryId, pos, commitPosition, 1, turnId, runId,
                                            invocationId, kind, summary, bodyText, reasoningText, outcome);
        _indexById.Add(displayEntryId, _entries.Count);
        _entries.Add(entry);
        if (commitPosition > _currentCommitPosition) _currentCommitPosition = commitPosition;
        return entry;
    }

    /// <summary>
    ///     <para>
    ///         原地结算工具展示项：仅允许 tool 行调用，严格遵守 R1-A 终态单调性（已达 ConfirmedResult 或
    ///         KnownNotStarted 后禁止降级或改写终态）；同位置同内容幂等返回不递增 RowVersion，同位置不同内容拒绝冲突。
    ///     </para>
    ///     <para>
    ///         Settles a tool timeline entry in place: restricted to tool rows, strictly enforcing R1-A terminal
    ///         monotonicity (ConfirmedResult/KnownNotStarted cannot downgrade or flip); identical same-position replay
    ///         does not increment RowVersion, while conflicting same-position content is rejected.
    ///     </para>
    /// </summary>
    public TimelineEntryRecord SettleEntryInPlace(
        string           displayEntryId,
        long             settledCommitPosition,
        string           updatedSummary,
        string?          updatedBodyText,
        ToolOutcomeState newOutcome)
    {
        if (!_indexById.TryGetValue(displayEntryId, out var idx))
            throw new ContractViolationException(ContractErrorKind.UnknownInvocation,
                                                 $"Timeline entry '{displayEntryId}' does not exist.");

        var current = _entries[idx];
        if (current.Kind != "tool")
            throw new ContractViolationException(ContractErrorKind.IllegalStateTransition,
                                                 $"Non-tool timeline entry '{displayEntryId}' (kind='{current.Kind}') cannot be settled via tool settlement.");
        if (settledCommitPosition < current.LastSettledCommitPosition)
            throw new ContractViolationException(ContractErrorKind.IllegalStateTransition,
                                                 "Settlement commit position cannot move backwards.");

        // 同位置重放检查：完全一致幂等不递增 RowVersion；内容冲突拒绝。
        if (settledCommitPosition == current.LastSettledCommitPosition)
        {
            if (current.ToolOutcome == newOutcome &&
                current.Summary == updatedSummary &&
                current.BodyText == updatedBodyText)
                return current;

            throw new ContractViolationException(
                ContractErrorKind.TerminalStateConflict,
                $"Conflicting settlement at same CommitPosition {settledCommitPosition} for '{displayEntryId}'.");
        }

        // 遵守 R1-A 终态单调性：ConfirmedResult / KnownNotStarted 不可被 Pending / UnknownResult 或另一终态覆盖。
        if (current.ToolOutcome is ToolOutcomeState.ConfirmedResult or ToolOutcomeState.KnownNotStarted)
            throw new ContractViolationException(
                ContractErrorKind.TerminalStateConflict,
                $"Settled tool entry '{displayEntryId}' ({current.ToolOutcome}) cannot transition to '{newOutcome}'.");
        if (newOutcome == ToolOutcomeState.Pending)
            throw new ContractViolationException(
                ContractErrorKind.TerminalStateConflict,
                $"Tool entry '{displayEntryId}' cannot revert to Pending during settlement.");

        var updated = current with
        {
            LastSettledCommitPosition = settledCommitPosition,
            RowVersion                = current.RowVersion + 1,
            Summary                   = updatedSummary,
            BodyText                  = updatedBodyText,
            ToolOutcome               = newOutcome
        };
        _entries[idx] = updated;
        if (settledCommitPosition > _currentCommitPosition) _currentCommitPosition = settledCommitPosition;
        return updated;
    }

    public void AdvanceStoreEpoch() => _storeEpoch++;

    public long AdvanceSelectionGeneration() => ++_activeSelectionGeneration;

    public void MarkSessionDeleted() => _isDeleted = true;

    /// <summary>
    ///     <para>打开会话并读取尾部窗口，绑定当前 StoreEpoch、SelectionGeneration 与快照上界。</para>
    ///     <para>Selects the session tail window bound to the current StoreEpoch, SelectionGeneration, and snapshot upper bound.</para>
    /// </summary>
    public TimelineWindowResult SelectTail(
        TimelineWindowScope scope, int maxItems, int maxBodyBytes, long? selectionGeneration = null)
    {
        ValidateBudgetArgs(maxItems, maxBodyBytes);
        ValidateScope(scope);
        EnsureNotDeleted();
        var gen = selectionGeneration ?? _activeSelectionGeneration;
        if (gen != _activeSelectionGeneration)
            throw new StorageContractException(StorageErrorCategory.StaleOrInvalidCursor,
                                               "SelectionGeneration is stale.");

        var upper    = _currentCommitPosition;
        var filtered = FilterScope(scope, upper);
        var (selected, oversized) = TakeFromTailWithBudget(filtered, maxItems, maxBodyBytes);
        var hasEarlier = selected.Count > 0 && filtered.Count > selected.Count;
        return BuildResult(selected, hasEarlier, false, scope, upper, gen, oversized);
    }

    /// <summary>
    ///     <para>按游标向更早方向读取（严格排除游标锚点），结果始终正序。</para>
    ///     <para>Reads earlier than the cursor anchor (strictly excluding the anchor), always returning forward order.</para>
    /// </summary>
    public TimelineWindowResult ReadEarlier(
        TimelineCursor cursor, int maxItems, int maxBodyBytes, bool requireStrictRowVersion = false)
    {
        ValidateBudgetArgs(maxItems, maxBodyBytes);
        ValidateCursor(cursor, requireStrictRowVersion);
        var filtered              = FilterScope(cursor.Scope, cursor.SnapshotUpperCommitPosition);
        var earlier               = filtered.Where(e => e.FirstPosition < cursor.AnchorPosition).ToList();
        var (selected, oversized) = TakeFromTailWithBudget(earlier, maxItems, maxBodyBytes);
        var hasEarlier            = selected.Count > 0 && earlier.Count > selected.Count;
        var hasLater              = filtered.Any(e => e.FirstPosition >= cursor.AnchorPosition);
        return BuildResult(selected, hasEarlier, hasLater, cursor.Scope,
                           cursor.SnapshotUpperCommitPosition, cursor.SelectionGeneration, oversized);
    }

    /// <summary>
    ///     <para>按游标向更晚方向读取（严格排除游标锚点且不超过快照上界），结果始终正序。</para>
    ///     <para>Reads later than the cursor anchor (strictly excluding the anchor up to snapshot upper bound), always in forward order.</para>
    /// </summary>
    public TimelineWindowResult ReadLater(
        TimelineCursor cursor, int maxItems, int maxBodyBytes, bool requireStrictRowVersion = false)
    {
        ValidateBudgetArgs(maxItems, maxBodyBytes);
        ValidateCursor(cursor, requireStrictRowVersion);
        var filtered              = FilterScope(cursor.Scope, cursor.SnapshotUpperCommitPosition);
        var later                 = filtered.Where(e => e.FirstPosition > cursor.AnchorPosition).ToList();
        var (selected, oversized) = TakeFromHeadWithBudget(later, maxItems, maxBodyBytes);
        var hasEarlier            = filtered.Any(e => e.FirstPosition <= cursor.AnchorPosition);
        var hasLater              = selected.Count > 0 && later.Count > selected.Count;
        return BuildResult(selected, hasEarlier, hasLater, cursor.Scope,
                           cursor.SnapshotUpperCommitPosition, cursor.SelectionGeneration, oversized);
    }

    /// <summary>
    ///     <para>围绕指定 DisplayEntryId 读取包含该键在内的正序窗口，并遵守统一的 UTF-8 正文预算。</para>
    ///     <para>Reads a forward-ordered window centered around and including the specified DisplayEntryId under uniform UTF-8 body budgeting.</para>
    /// </summary>
    public TimelineWindowResult ReadAroundKey(
        TimelineWindowScope scope, string displayEntryId, int beforeCount, int afterCount,
        int maxBodyBytes = int.MaxValue, long? snapshotUpper = null, long? selectionGeneration = null)
    {
        if (beforeCount < 0 || afterCount < 0)
            throw new ArgumentOutOfRangeException(nameof(beforeCount), "beforeCount and afterCount must be non-negative.");
        if (maxBodyBytes <= 0)
            throw new ArgumentOutOfRangeException(nameof(maxBodyBytes), "maxBodyBytes must be positive.");
        ValidateScope(scope);
        EnsureNotDeleted();
        var gen = selectionGeneration ?? _activeSelectionGeneration;
        if (gen != _activeSelectionGeneration)
            throw new StorageContractException(StorageErrorCategory.StaleOrInvalidCursor,
                                               "SelectionGeneration is stale.");
        var upper = snapshotUpper ?? _currentCommitPosition;
        if (upper < 0 || upper > _currentCommitPosition)
            throw new StorageContractException(StorageErrorCategory.StaleOrInvalidCursor,
                                               "SnapshotUpperCommitPosition is out of bounds.");

        var filtered = FilterScope(scope, upper);
        var target   = filtered.FindIndex(e => e.DisplayEntryId == displayEntryId);
        if (target < 0)
            throw new StorageContractException(StorageErrorCategory.StaleOrInvalidCursor,
                                               $"Target display entry '{displayEntryId}' was not found in scope.");

        // 使用 long 运算防止 target + afterCount / target - beforeCount 整数溢出。
        var minIdx = (int)Math.Max(0L, (long)target - beforeCount);
        var maxIdx = (int)Math.Min(filtered.Count - 1L, (long)target + afterCount);

        // 以目标行为中心严格连续向两侧扩展：绝不突破总正文预算，也绝不跳过中间普通行制造窗口内部缺口。
        var oversized  = new List<OversizedBodyItem>();
        long usedBytes = 0;

        TimelineEntryRecord MaterializeOrOmit(TimelineEntryRecord candidate, out bool fits)
        {
            var size = GetBodyUtf8Bytes(candidate);
            if (size > maxBodyBytes)
            {
                oversized.Add(new OversizedBodyItem(candidate.DisplayEntryId, size, maxBodyBytes));
                fits = true;
                return OmitBodyForBudget(candidate);
            }
            if (usedBytes + size <= maxBodyBytes)
            {
                usedBytes += size;
                fits = true;
                return candidate;
            }
            fits = false;
            return candidate;
        }

        var leftItems  = new List<TimelineEntryRecord>();
        var rightItems = new List<TimelineEntryRecord>();
        var targetRow  = MaterializeOrOmit(filtered[target], out _);

        var leftIdx  = target;
        var rightIdx = target;
        var canLeft  = target > minIdx;
        var canRight = target < maxIdx;

        while (canLeft || canRight)
        {
            if (canLeft)
            {
                var nextLeft = MaterializeOrOmit(filtered[leftIdx - 1], out var fits);
                if (fits)
                {
                    leftIdx--;
                    leftItems.Add(nextLeft);
                    canLeft = leftIdx > minIdx;
                }
                else
                {
                    canLeft = false;
                }
            }

            if (canRight)
            {
                var nextRight = MaterializeOrOmit(filtered[rightIdx + 1], out var fits);
                if (fits)
                {
                    rightIdx++;
                    rightItems.Add(nextRight);
                    canRight = rightIdx < maxIdx;
                }
                else
                {
                    canRight = false;
                }
            }
        }

        leftItems.Reverse();
        var selected = new List<TimelineEntryRecord>(leftItems.Count + 1 + rightItems.Count);
        selected.AddRange(leftItems);
        selected.Add(targetRow);
        selected.AddRange(rightItems);

        oversized.Sort((a, b) =>
            filtered.FindIndex(e => e.DisplayEntryId == a.DisplayEntryId)
                    .CompareTo(filtered.FindIndex(e => e.DisplayEntryId == b.DisplayEntryId)));

        return BuildResult(selected, leftIdx > 0, rightIdx < filtered.Count - 1,
                           scope, upper, gen, oversized);
    }

    /// <summary>
    ///     <para>返回指定长 Run 的轻量分段描述，用于直接定位中段或任意偏移，无需从第一页逐页扫描。</para>
    ///     <para>Returns lightweight segment descriptors for a long run to support direct seeking without sequential paging.</para>
    /// </summary>
    public IReadOnlyList<RunSegmentDescriptor> DescribeRunSegments(string runId, int segmentSize = 100)
    {
        EnsureNotDeleted();
        ArgumentException.ThrowIfNullOrWhiteSpace(runId);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(segmentSize);
        var runEntries = FilterScope(TimelineWindowScope.ForRun(runId), _currentCommitPosition);
        var segments   = new List<RunSegmentDescriptor>();
        for (var i = 0; i < runEntries.Count; i += segmentSize)
        {
            var count = Math.Min(segmentSize, runEntries.Count - i);
            segments.Add(new RunSegmentDescriptor(segments.Count, i, count,
                                                  runEntries[i].FirstPosition,
                                                  runEntries[i + count - 1].FirstPosition));
        }
        return segments;
    }

    /// <summary>
    ///     <para>批量读取选定条目的正文；超出单项预算的条目单独报告在 OversizedItems 中，不阻断同批其余条目。</para>
    ///     <para>Batch-reads bodies for selected entries; oversized items are isolated in OversizedItems without blocking siblings.</para>
    /// </summary>
    public BatchBodyReadResult ReadBodiesBatch(IReadOnlyList<string> displayEntryIds, int maxSingleItemBytes)
    {
        if (maxSingleItemBytes <= 0)
            throw new ArgumentOutOfRangeException(nameof(maxSingleItemBytes), "maxSingleItemBytes must be positive.");
        EnsureNotDeleted();
        var bodies    = new Dictionary<string, string?>(StringComparer.Ordinal);
        var oversized = new List<OversizedBodyItem>();
        foreach (var id in displayEntryIds)
        {
            if (!_indexById.TryGetValue(id, out var idx))
                throw new StorageContractException(StorageErrorCategory.StaleOrInvalidCursor,
                                                   $"Display entry '{id}' no longer exists.");
            var text = _entries[idx].BodyText;
            if (text is not null)
            {
                var bytes = Encoding.UTF8.GetByteCount(text);
                if (bytes > maxSingleItemBytes)
                {
                    oversized.Add(new OversizedBodyItem(id, bytes, maxSingleItemBytes));
                    continue;
                }
            }
            bodies[id] = text;
        }
        return new BatchBodyReadResult(bodies, oversized);
    }

    /// <summary>
    ///     <para>对超限单项提供受限分段切片读取，并保证不从 UTF-16 代理对中间切断 Unicode 字符。</para>
    ///     <para>Reads a bounded slice of an oversized item without ever splitting a UTF-16 surrogate pair.</para>
    /// </summary>
    public string ReadItemBodySlice(string displayEntryId, int charOffset, int maxChars)
    {
        EnsureNotDeleted();
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxChars);
        if (!_indexById.TryGetValue(displayEntryId, out var idx))
            throw new StorageContractException(StorageErrorCategory.StaleOrInvalidCursor,
                                               $"Display entry '{displayEntryId}' does not exist.");
        var text = _entries[idx].BodyText ?? string.Empty;
        if (charOffset < 0 || charOffset > text.Length)
            throw new ArgumentOutOfRangeException(nameof(charOffset));
        if (charOffset < text.Length && char.IsLowSurrogate(text[charOffset]))
            throw new ArgumentException("charOffset cannot start in the middle of a UTF-16 surrogate pair.", nameof(charOffset));

        var len = Math.Min(maxChars, text.Length - charOffset);
        if (len > 0 &&
            charOffset + len < text.Length &&
            char.IsHighSurrogate(text[charOffset + len - 1]) &&
            char.IsLowSurrogate(text[charOffset + len]))
        {
            len--;
            if (len == 0)
                throw new ArgumentOutOfRangeException(
                    nameof(maxChars),
                    "maxChars must be at least 2 when slicing at a UTF-16 surrogate pair to guarantee forward progress.");
        }
        return text.Substring(charOffset, len);
    }

    /// <summary>
    ///     <para>
    ///         整轮复制参考契约（对齐 Desktop <c>SessionViewModel.GetTurnCopyTextAsync</c> 语义）：
    ///         按目标 Run（缺失时回退 Turn）筛选 <c>FirstPosition &lt;= throughPosition</c> 的可见 process/final 正文，
    ///         按稳定 DisplayEntryId 去重合并未落盘回复段，排除纯思考（空白正文）与工具，取消返回 null，
    ///         超过预算抛出明确 <see cref="StorageErrorCategory.BudgetExceeded" />。
    ///         剪贴板保持不变由上层 UI 调用方负责，不属于本纯数据契约函数验证范围。
    ///     </para>
    ///     <para>
    ///         Turn-copy reference contract aligned with Desktop <c>SessionViewModel.GetTurnCopyTextAsync</c>:
    ///         scopes to the target Run (falling back to Turn when null), filters visible process/final bodies up to
    ///         throughPosition, deduplicates persisted and unflushed segments by DisplayEntryId, excludes reasoning-only
    ///         and tool entries, returns null on cancellation, and throws <see cref="StorageErrorCategory.BudgetExceeded" />
    ///         on overflow. Preserving clipboard contents remains the caller's UI responsibility.
    ///     </para>
    /// </summary>
    public string? ReadTurnCopy(
        string                                turnId,
        string?                               runId,
        TimelinePosition                      throughPosition,
        IReadOnlyList<UnflushedReplySegment>? unflushedReplies  = null,
        int                                   maxBytes          = MaxTurnCopyBytes,
        CancellationToken                     cancellationToken = default)
    {
        if (maxBytes <= 0)
            throw new ArgumentOutOfRangeException(nameof(maxBytes), "maxBytes must be positive.");
        if (cancellationToken.IsCancellationRequested) return null;
        EnsureNotDeleted();

        var seenIds  = new HashSet<string>(StringComparer.Ordinal);
        var segments = new List<(TimelinePosition Pos, string Text)>();
        long totalBytes = 0;

        void TryAddSegment(string id, TimelinePosition pos, string kind, string? text)
        {
            if (kind is not ("process" or "final")) return;
            // 与 Desktop GetTurnCopyTextAsync 一致：纯思考 process 项无可见正文，排除。
            if (kind == "process" && string.IsNullOrWhiteSpace(text)) return;
            if (string.IsNullOrEmpty(text)) return;
            if (!seenIds.Add(id)) return;

            var delta = Encoding.UTF8.GetByteCount(text) + (segments.Count == 0 ? 0L : 2L);
            if (totalBytes + delta > maxBytes)
                throw new StorageContractException(
                    StorageErrorCategory.BudgetExceeded,
                    $"Turn copy text exceeds the {maxBytes:N0}-byte budget.");
            totalBytes += delta;
            segments.Add((pos, text));
        }

        foreach (var entry in _entries)
        {
            if (cancellationToken.IsCancellationRequested) return null;
            if (entry.TurnId != turnId) continue;
            if (runId is not null && entry.RunId != runId) continue;
            if (entry.FirstPosition > throughPosition) break;
            TryAddSegment(entry.DisplayEntryId, entry.FirstPosition, entry.Kind, entry.BodyText);
        }

        if (unflushedReplies is not null)
        {
            foreach (var extra in unflushedReplies)
            {
                if (cancellationToken.IsCancellationRequested) return null;
                if (extra.TurnId != turnId) continue;
                if (runId is not null && extra.RunId != runId) continue;
                if (extra.Position > throughPosition) continue;
                TryAddSegment(extra.DisplayEntryId, extra.Position, extra.Kind, extra.BodyText);
            }
        }

        if (cancellationToken.IsCancellationRequested) return null;
        return string.Join("\n\n", segments.OrderBy(s => s.Pos).Select(s => s.Text));
    }

    /// <summary>
    ///     <para>
    ///         历史补读与实时增量的版本安全合并规则（假定外层已绑定同一 Store/Session）：
    ///         校验完整不可变归属（DisplayEntryId、FirstPosition、Kind、TurnId、RunId、InvocationId），
    ///         拒绝 RowVersion 与 LastSettledCommitPosition 方向矛盾的记录，禁止更高版本降级已确认终态；
    ///         同版本下区分“预算省略正文（IsBodyOmittedDueToBudget）”与“真实缺失（null）”并双向保留已加载正文，
    ///         绝不用旧版本正文回填新版本行。
    ///     </para>
    ///     <para>
    ///         Version-safe reconciliation between historical backfill and live delta (assuming outer Store/Session binding):
    ///         validates full immutable ownership (DisplayEntryId, FirstPosition, Kind, TurnId, RunId, InvocationId),
    ///         rejects contradictory RowVersion vs LastSettledCommitPosition pairs, forbids downgrading terminal outcomes,
    ///         merges loaded vs budget-omitted bodies bidirectionally at the same version, and never backfills a newer
    ///         version from an older version's body.
    ///     </para>
    /// </summary>
    public static TimelineEntryRecord ReconcileEntry(TimelineEntryRecord existing, TimelineEntryRecord incoming)
    {
        if (existing.DisplayEntryId != incoming.DisplayEntryId ||
            existing.FirstPosition  != incoming.FirstPosition  ||
            existing.Kind           != incoming.Kind           ||
            existing.TurnId         != incoming.TurnId         ||
            existing.RunId          != incoming.RunId          ||
            existing.InvocationId   != incoming.InvocationId)
            throw new ContractViolationException(
                ContractErrorKind.ConflictingToolIdentity,
                "Cannot reconcile timeline entries with different identity, first position, kind, or Turn/Run/Invocation ownership.");

        // 校验 RowVersion 与 LastSettledCommitPosition 单调一致性：禁止高版本配低位置、同版本配不同位置或同位置配不同版本。
        if ((incoming.RowVersion > existing.RowVersion && incoming.LastSettledCommitPosition <= existing.LastSettledCommitPosition) ||
            (incoming.RowVersion < existing.RowVersion && incoming.LastSettledCommitPosition >= existing.LastSettledCommitPosition) ||
            (incoming.RowVersion == existing.RowVersion && incoming.LastSettledCommitPosition != existing.LastSettledCommitPosition))
            throw new ContractViolationException(
                ContractErrorKind.TerminalStateConflict,
                $"Contradictory version/position pair: existing (v{existing.RowVersion}@{existing.LastSettledCommitPosition}) vs incoming (v{incoming.RowVersion}@{incoming.LastSettledCommitPosition}).");

        if (incoming.RowVersion > existing.RowVersion)
        {
            if (existing.Kind == "tool")
            {
                var existingTerminal = existing.ToolOutcome is ToolOutcomeState.ConfirmedResult or ToolOutcomeState.KnownNotStarted;
                if (existingTerminal && incoming.ToolOutcome != existing.ToolOutcome)
                    throw new ContractViolationException(
                        ContractErrorKind.TerminalStateConflict,
                        $"Higher RowVersion {incoming.RowVersion} cannot downgrade or flip terminal outcome '{existing.ToolOutcome}' to '{incoming.ToolOutcome}'.");
            }
            // 新版本即使因预算省略正文，也绝不用旧版本正文回填。
            return incoming;
        }

        if (incoming.RowVersion < existing.RowVersion)
        {
            if (incoming.Kind == "tool")
            {
                var incomingTerminal = incoming.ToolOutcome is ToolOutcomeState.ConfirmedResult or ToolOutcomeState.KnownNotStarted;
                if (incomingTerminal && existing.ToolOutcome != incoming.ToolOutcome)
                    throw new ContractViolationException(
                        ContractErrorKind.TerminalStateConflict,
                        $"Existing higher RowVersion {existing.RowVersion} contradicts terminal outcome '{incoming.ToolOutcome}' of earlier version.");
            }
            return existing;
        }

        // 同 RowVersion 且同 LastSettledCommitPosition：校验非正文状态一致，区分预算省略与真实正文。
        if (incoming.ToolOutcome != existing.ToolOutcome || incoming.Summary != existing.Summary)
            throw new ContractViolationException(
                ContractErrorKind.TerminalStateConflict,
                $"Conflicting timeline status or summary at identical RowVersion {existing.RowVersion} and CommitPosition {existing.LastSettledCommitPosition}.");

        if (existing.IsBodyOmittedDueToBudget && !incoming.IsBodyOmittedDueToBudget) return incoming;
        if (!existing.IsBodyOmittedDueToBudget && incoming.IsBodyOmittedDueToBudget) return existing;
        if (existing.IsBodyOmittedDueToBudget && incoming.IsBodyOmittedDueToBudget) return existing;

        if (incoming.BodyText != existing.BodyText)
            throw new ContractViolationException(
                ContractErrorKind.TerminalStateConflict,
                $"Conflicting loaded body text at identical RowVersion {existing.RowVersion} and CommitPosition {existing.LastSettledCommitPosition}.");

        return existing;
    }

    private void ValidateCursor(TimelineCursor cursor, bool requireStrictRowVersion)
    {
        EnsureNotDeleted();
        ValidateScope(cursor.Scope);
        if (cursor.StoreIdentity != _storeIdentity)
            throw new StorageContractException(StorageErrorCategory.StaleOrInvalidCursor,
                                               "Cursor StoreIdentity does not match current store.");
        if (cursor.SessionId != _sessionId)
            throw new StorageContractException(StorageErrorCategory.StaleOrInvalidCursor,
                                               "Cursor SessionId does not match target session.");
        if (cursor.StoreEpoch != _storeEpoch)
            throw new StorageContractException(StorageErrorCategory.StaleOrInvalidCursor,
                                               "Cursor StoreEpoch is stale after migration, restore, or rebuild.");
        if (cursor.SelectionGeneration != _activeSelectionGeneration)
            throw new StorageContractException(StorageErrorCategory.StaleOrInvalidCursor,
                                               "Cursor SelectionGeneration is stale.");
        if (cursor.SnapshotUpperCommitPosition < 0 || cursor.SnapshotUpperCommitPosition > _currentCommitPosition)
            throw new StorageContractException(StorageErrorCategory.StaleOrInvalidCursor,
                                               "Cursor SnapshotUpperCommitPosition is out of bounds.");
        if (cursor.AnchorPosition.CommitPosition > cursor.SnapshotUpperCommitPosition)
            throw new StorageContractException(StorageErrorCategory.StaleOrInvalidCursor,
                                               "Cursor anchor position exceeds SnapshotUpperCommitPosition.");
        if (cursor.AnchorRowVersion < 1)
            throw new StorageContractException(StorageErrorCategory.StaleOrInvalidCursor,
                                               "Cursor AnchorRowVersion must be >= 1.");
        if (!_indexById.TryGetValue(cursor.AnchorDisplayEntryId, out var idx))
            throw new StorageContractException(StorageErrorCategory.StaleOrInvalidCursor,
                                               $"Cursor anchor '{cursor.AnchorDisplayEntryId}' no longer exists.");

        var anchor = _entries[idx];
        if (anchor.FirstPosition != cursor.AnchorPosition)
            throw new StorageContractException(StorageErrorCategory.StaleOrInvalidCursor,
                                               "Cursor anchor position mismatch.");
        if (cursor.Scope.IsRunInternal && anchor.RunId != cursor.Scope.RunId)
            throw new StorageContractException(StorageErrorCategory.StaleOrInvalidCursor,
                                               $"Cursor anchor '{cursor.AnchorDisplayEntryId}' belongs to run '{anchor.RunId ?? "(none)"}', not scoped run '{cursor.Scope.RunId}'.");
        if (requireStrictRowVersion && anchor.RowVersion != cursor.AnchorRowVersion)
            throw new StorageContractException(
                StorageErrorCategory.StaleOrInvalidCursor,
                $"Anchor '{cursor.AnchorDisplayEntryId}' mutated from RowVersion {cursor.AnchorRowVersion} to {anchor.RowVersion}; relocate via ReadAroundKey.");
    }

    private static void ValidateBudgetArgs(int maxItems, int maxBodyBytes)
    {
        if (maxItems <= 0)
            throw new ArgumentOutOfRangeException(nameof(maxItems), "maxItems must be positive.");
        if (maxBodyBytes <= 0)
            throw new ArgumentOutOfRangeException(nameof(maxBodyBytes), "maxBodyBytes must be positive.");
    }

    private static void ValidateScope(TimelineWindowScope scope)
    {
        ArgumentNullException.ThrowIfNull(scope);
        if (scope.IsRunInternal && string.IsNullOrWhiteSpace(scope.RunId))
            throw new StorageContractException(StorageErrorCategory.StaleOrInvalidCursor,
                                               "Run-internal window scope requires a non-empty RunId.");
        if (!scope.IsRunInternal && scope.RunId is not null)
            throw new StorageContractException(StorageErrorCategory.StaleOrInvalidCursor,
                                               "Main timeline scope must not carry a RunId.");
    }

    private void EnsureNotDeleted()
    {
        if (_isDeleted)
            throw new StorageContractException(StorageErrorCategory.StaleOrInvalidCursor,
                                               $"Session '{_sessionId}' has been deleted (tombstoned).");
    }

    private List<TimelineEntryRecord> FilterScope(TimelineWindowScope scope, long upperCommitPosition)
    {
        var list = new List<TimelineEntryRecord>();
        foreach (var entry in _entries)
        {
            if (entry.FirstPosition.CommitPosition > upperCommitPosition) break;
            if (scope.IsRunInternal && entry.RunId != scope.RunId) continue;
            list.Add(entry);
        }
        return list;
    }

    private TimelineWindowResult BuildResult(
        List<TimelineEntryRecord> selected, bool hasEarlier, bool hasLater,
        TimelineWindowScope scope, long upper, long gen,
        List<OversizedBodyItem> oversized)
    {
        var postSettled = selected.Where(e => e.LastSettledCommitPosition > upper)
                                  .Select(e => e.DisplayEntryId).ToArray();
        TimelineCursor? earlierCursor = selected.Count > 0
            ? new TimelineCursor(_storeIdentity, _sessionId, gen, _storeEpoch, upper, scope,
                                 selected[0].FirstPosition, selected[0].DisplayEntryId, selected[0].RowVersion)
            : null;
        TimelineCursor? laterCursor = selected.Count > 0
            ? new TimelineCursor(_storeIdentity, _sessionId, gen, _storeEpoch, upper, scope,
                                 selected[^1].FirstPosition, selected[^1].DisplayEntryId, selected[^1].RowVersion)
            : null;

        return new TimelineWindowResult(selected, hasEarlier, hasLater, earlierCursor, laterCursor, upper,
                                        postSettled.Length > 0, postSettled, oversized);
    }

    private static (List<TimelineEntryRecord> Items, List<OversizedBodyItem> Oversized) TakeFromTailWithBudget(
        List<TimelineEntryRecord> source, int maxItems, int maxBodyBytes)
    {
        var result    = new List<TimelineEntryRecord>();
        var oversized = new List<OversizedBodyItem>();
        long bytes    = 0;

        for (var i = source.Count - 1; i >= 0 && result.Count < maxItems; i--)
        {
            var entry = source[i];
            var size  = GetBodyUtf8Bytes(entry);
            if (size > maxBodyBytes)
            {
                // 超大单项不突破页预算：保留可定位行（BodyText=null + 标记）并记入 OversizedItems，使游标可继续前进。
                oversized.Add(new OversizedBodyItem(entry.DisplayEntryId, size, maxBodyBytes));
                result.Add(OmitBodyForBudget(entry));
                continue;
            }

            if (result.Count > 0 && bytes + size > maxBodyBytes) break;
            bytes += size;
            result.Add(entry);
        }

        result.Reverse();
        oversized.Reverse();
        return (result, oversized);
    }

    private static (List<TimelineEntryRecord> Items, List<OversizedBodyItem> Oversized) TakeFromHeadWithBudget(
        List<TimelineEntryRecord> source, int maxItems, int maxBodyBytes)
    {
        var result    = new List<TimelineEntryRecord>();
        var oversized = new List<OversizedBodyItem>();
        long bytes    = 0;

        for (var i = 0; i < source.Count && result.Count < maxItems; i++)
        {
            var entry = source[i];
            var size  = GetBodyUtf8Bytes(entry);
            if (size > maxBodyBytes)
            {
                oversized.Add(new OversizedBodyItem(entry.DisplayEntryId, size, maxBodyBytes));
                result.Add(OmitBodyForBudget(entry));
                continue;
            }

            if (result.Count > 0 && bytes + size > maxBodyBytes) break;
            bytes += size;
            result.Add(entry);
        }

        return (result, oversized);
    }

    private static int GetBodyUtf8Bytes(TimelineEntryRecord entry) =>
        entry.BodyText is { } text ? Encoding.UTF8.GetByteCount(text) : 0;

    private static TimelineEntryRecord OmitBodyForBudget(TimelineEntryRecord entry) =>
        entry with { BodyText = null, IsBodyOmittedDueToBudget = true };
}
