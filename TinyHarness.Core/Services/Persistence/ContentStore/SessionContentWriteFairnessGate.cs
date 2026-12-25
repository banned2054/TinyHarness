using System.Data;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Data.Sqlite;

namespace TinyHarness.Core.Services.Persistence.ContentStore;

/// <summary>
///     <para>
///         隔离 v3 业务库的跨进程写锁公平性协调门禁：在 Windows 上按规范化数据库路径派生 <c>Local\</c> 命名内核
///         <see cref="Mutex" />（作用域限于同一 Windows 登录会话），使协作写进程在进入 <c>BEGIN IMMEDIATE</c>
///         前有序串行化，避免 SQLite 默认 <c>busy_timeout</c> 退避轮询导致的写者垄断与长尾饥饿（Windows <c>Mutex</c>
///         不提供严格的内核 FIFO 保证，实测中观察到高频交替与有界尾延迟）。
///         连接关闭时确定性释放句柄；持锁进程异常终止时内核立即释放并触发 <see cref="AbandonedMutexException" />
///         自愈，不产生陈旧锁死锁；等待超时按 <see cref="SessionContentErrorCategory.LockConflictOrBusy" /> 返回且不毒化写通道。
///     </para>
///     <para>
///         Cross-process write-lock coordination gate for isolated v3 databases: derives a per-database <c>Local\</c>
///         named kernel <see cref="Mutex" /> on Windows (scoped to the same Windows logon session) to serialize
///         cooperating writers before <c>BEGIN IMMEDIATE</c> and avoid SQLite default busy-handler backoff starvation
///         (Windows <c>Mutex</c> does not guarantee strict FIFO; high alternation and bounded tails were observed in
///         benchmarks). Handles are disposed deterministically on connection close, crashed holders recover via
///         <see cref="AbandonedMutexException" />, and wait timeouts map to
///         <see cref="SessionContentErrorCategory.LockConflictOrBusy" /> without poisoning.
///     </para>
/// </summary>
internal static class SessionContentWriteFairnessGate
{
    private const string MutexPrefix = "Local\\TinyHarness.ContentStore.Write.";

    private static readonly ConditionalWeakTable<SqliteConnection, ConnectionMutexHolder> ConnectionMutexes = new();

    internal struct Lease : IDisposable
    {
        private Mutex? _mutex;
        private bool   _released;

        internal Lease(Mutex? mutex)
        {
            _mutex    = mutex;
            _released = mutex is null;
        }

        internal void Release()
        {
            if (_released) return;
            _released = true;
            var m = _mutex;
            _mutex = null;
            m?.ReleaseMutex();
        }

        public void Dispose() => Release();
    }

    internal static string ComputeMutexName(string databasePath)
    {
        var canonical = Path.GetFullPath(databasePath);
        if (OperatingSystem.IsWindows())
            canonical = canonical.ToUpperInvariant();
        var hash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(canonical)));
        return MutexPrefix + hash[..32];
    }

    internal static Lease Acquire(
        SqliteConnection connection, string databasePath, int timeoutMs, CancellationToken cancellationToken)
    {
        if (cancellationToken.IsCancellationRequested)
            throw new SessionContentStoreException(
                SessionContentErrorCategory.CancelledBeforeExecution,
                $"Write transaction on '{databasePath}' was cancelled before acquiring write gate.");

        if (!OperatingSystem.IsWindows())
            return default;

        var mutex = TryGetOrOpenMutex(connection, databasePath);
        if (mutex is null)
            return default;

        if (cancellationToken.CanBeCanceled)
        {
            var handles = new WaitHandle[] { mutex, cancellationToken.WaitHandle };
            int signaled;
            try
            {
                signaled = WaitHandle.WaitAny(handles, timeoutMs);
            }
            catch (AbandonedMutexException)
            {
                // 前一持锁进程异常退出：内核已将所有权移交给当前线程；若同时已取消则立即释放并报告取消。
                if (cancellationToken.IsCancellationRequested)
                {
                    mutex.ReleaseMutex();
                    throw new SessionContentStoreException(
                        SessionContentErrorCategory.CancelledBeforeExecution,
                        $"Write transaction on '{databasePath}' was cancelled while acquiring abandoned cross-process write gate.");
                }
                return new Lease(mutex);
            }

            if (signaled == 0)
            {
                // WaitAny 在同时就绪时优先返回最小下标 0：拿到锁后仍复核取消标志，避免已取消请求继续进入事务。
                if (cancellationToken.IsCancellationRequested)
                {
                    mutex.ReleaseMutex();
                    throw new SessionContentStoreException(
                        SessionContentErrorCategory.CancelledBeforeExecution,
                        $"Write transaction on '{databasePath}' was cancelled concurrently with acquiring cross-process write gate.");
                }
                return new Lease(mutex);
            }

            if (signaled == 1)
                throw new SessionContentStoreException(
                    SessionContentErrorCategory.CancelledBeforeExecution,
                    $"Write transaction on '{databasePath}' was cancelled while waiting for cross-process write gate.");

            throw new SessionContentStoreException(
                SessionContentErrorCategory.LockConflictOrBusy,
                $"Timed out after {timeoutMs}ms waiting for cross-process write gate on '{databasePath}' (SQLITE_BUSY equivalent).");
        }

        bool acquired;
        try
        {
            acquired = mutex.WaitOne(timeoutMs);
        }
        catch (AbandonedMutexException)
        {
            return new Lease(mutex);
        }

        if (acquired)
            return new Lease(mutex);

        throw new SessionContentStoreException(
            SessionContentErrorCategory.LockConflictOrBusy,
            $"Timed out after {timeoutMs}ms waiting for cross-process write gate on '{databasePath}' (SQLITE_BUSY equivalent).");
    }

    private static Mutex? TryGetOrOpenMutex(SqliteConnection connection, string databasePath)
    {
        var holder = ConnectionMutexes.GetValue(connection, c => new ConnectionMutexHolder(c));
        return holder.GetOrOpen(databasePath);
    }

    private sealed class ConnectionMutexHolder
    {
        private readonly SqliteConnection _connection;
        private readonly Lock             _lock = new();
        private          Mutex?           _mutex;
        private          string?          _mutexName;
        private          bool             _subscribed;

        public ConnectionMutexHolder(SqliteConnection connection) => _connection = connection;

        public Mutex? GetOrOpen(string databasePath)
        {
            var name = ComputeMutexName(databasePath);
            lock (_lock)
            {
                if (_mutex is not null && string.Equals(_mutexName, name, StringComparison.Ordinal))
                    return _mutex;

                if (!_subscribed)
                {
                    _connection.StateChange += OnConnectionStateChange;
                    _subscribed = true;
                }

                try
                {
                    var created = new Mutex(initiallyOwned : false, name);
                    _mutex?.Dispose();
                    _mutex     = created;
                    _mutexName = name;
                    return created;
                }
                catch (Exception ex) when (ex is UnauthorizedAccessException or IOException or PlatformNotSupportedException)
                {
                    // 受限环境或非预期权限下回退至 SQLite 原生 busy_timeout，不阻断正常写入。
                    return null;
                }
            }
        }

        private void OnConnectionStateChange(object? sender, StateChangeEventArgs e)
        {
            if (e.CurrentState != ConnectionState.Closed) return;

            Mutex? toDispose;
            lock (_lock)
            {
                if (_subscribed)
                {
                    _connection.StateChange -= OnConnectionStateChange;
                    _subscribed = false;
                }

                toDispose  = _mutex;
                _mutex     = null;
                _mutexName = null;
            }

            toDispose?.Dispose();
            if (ConnectionMutexes.TryGetValue(_connection, out var current) && ReferenceEquals(current, this))
                ConnectionMutexes.Remove(_connection);
        }
    }
}

/// <summary>
///     <para>
///         携带跨进程写锁协调门禁租约的 SQLite 写事务包装器：提交或回滚后立即释放内核门禁，
///         并在 <see cref="Dispose" /> 中确保先释放 SQLite 事务再释放门禁。
///     </para>
///     <para>
///         SQLite write-transaction wrapper carrying the cross-process gate lease: releases the kernel gate
///         immediately after Commit/Rollback, and ensures SQLite transaction disposal precedes gate release in
///         <see cref="Dispose" />.
///     </para>
/// </summary>
internal sealed class SessionContentWriteTransaction : IDisposable
{
    private SessionContentWriteFairnessGate.Lease _gateLease;

    internal SessionContentWriteTransaction(
        SqliteTransaction transaction, SessionContentWriteFairnessGate.Lease gateLease)
    {
        Transaction = transaction;
        _gateLease  = gateLease;
    }

    internal SqliteTransaction Transaction { get; }

    public static implicit operator SqliteTransaction(SessionContentWriteTransaction wrapper) => wrapper.Transaction;

    internal void Commit()
    {
        Transaction.Commit();
        _gateLease.Release();
    }

    internal void Rollback()
    {
        try
        {
            Transaction.Rollback();
        }
        finally
        {
            _gateLease.Release();
        }
    }

    public void Dispose()
    {
        try
        {
            Transaction.Dispose();
        }
        finally
        {
            _gateLease.Release();
        }
    }
}
