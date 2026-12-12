namespace TinyHarness.Desktop.ViewModels;

/// <summary>
///     <para>跟踪设置保存任务链、修订号与互斥锁；调用方决定何时检查修订。</para>
///     <para>Tracks pending saves, revisions and the write lock. Callers choose when to check their revision.</para>
/// </summary>
internal class SettingsSaveQueue
{
    protected readonly SemaphoreSlim Gate = new(1, 1);
    private Task _pending = Task.CompletedTask;
    internal long Revision { get; private set; }

    /// <summary>
    ///     <para>将前项任务和新修订交给保存流程，并登记其完成任务。</para>
    ///     <para>Passes the previous task and new revision to the save routine and tracks its completion.</para>
    /// </summary>
    internal void Enqueue(Func<Task, long, Task> saveQueued) => _pending = saveQueued(_pending, ++Revision);

    /// <summary>
    ///     <para>等待当前已排队的保存完成。</para>
    ///     <para>Waits for the currently queued saves.</para>
    /// </summary>
    internal Task WaitAsync() => _pending;

    /// <summary>
    ///     <para>在排队保存之后串行执行加载或其他显式操作。</para>
    ///     <para>Serializes loading and other explicit operations after queued saves.</para>
    /// </summary>
    internal Task ExecuteAsync(Func<Task> operation) => ExecuteAfterAsync(_pending, operation);

    /// <summary>
    ///     <para>直接等待写锁，供已完成前项等待的操作使用。</para>
    ///     <para>Waits directly for the write lock once the caller has awaited its predecessor.</para>
    /// </summary>
    internal Task RunSerializedAsync(Func<Task> operation) => ExecuteAfterAsync(Task.CompletedTask, operation);

    private async Task ExecuteAfterAsync(Task previous, Func<Task> operation)
    {
        await previous;
        await Gate.WaitAsync();
        try
        {
            await operation();
        }
        finally
        {
            Gate.Release();
        }
    }
}

/// <summary>
///     <para>合并设置编辑，在取得写锁后仅保存最新修订并记录成功的版本。</para>
///     <para>Coalesces settings edits, saves only the latest revision under the lock and tracks successful writes.</para>
/// </summary>
internal sealed class SettingsAutoSaveQueue(Func<Task<bool>> save, Action<Exception> failed, TimeSpan delay = default)
    : SettingsSaveQueue
{
    private long _savedRevision;

    internal bool HasChanges => Revision != _savedRevision;
    internal void Request() => Enqueue(SaveQueuedAsync);

    /// <summary>
    ///     <para>标记已加载的设置为基线，不触发写入。</para>
    ///     <para>Marks loaded settings as the baseline without writing.</para>
    /// </summary>
    internal void Reset() => _savedRevision = Revision;

    /// <summary>
    ///     <para>显式提交当前编辑内容；失败交由调用方报告。</para>
    ///     <para>Explicitly commits current edits and lets the caller report failures.</para>
    /// </summary>
    internal Task SaveAsync() => ExecuteAsync(async () =>
    {
        var revision                     = Revision;
        if (await save()) _savedRevision = revision;
    });

    private async Task SaveQueuedAsync(Task previous, long revision)
    {
        await Task.Yield();
        await previous;
        if (revision != Revision) return;
        if (delay > TimeSpan.Zero) await Task.Delay(delay);
        if (revision != Revision) return;
        await Gate.WaitAsync();
        try
        {
            if (revision != Revision) return;
            if (await save()) _savedRevision = revision;
        }
        catch (Exception exception)
        {
            failed(exception);
        }
        finally
        {
            Gate.Release();
        }
    }
}
