using System.Data;
using System.Runtime.CompilerServices;
using Microsoft.Data.Sqlite;

namespace TinyHarness.Core.Services.Persistence.ContentStore;

/// <summary>
///     <para>
///         按连接缓存单语句固定 SQL 模板的 <see cref="SqliteCommand" /> 与其已编译语句（<c>Microsoft.Data.Sqlite</c> 在命令未释放且
///         <c>CommandText</c> 未变时会复用已 prepare 的 <c>sqlite3_stmt</c>），消除每次提交重复 prepare/UTF-8 编码开销。
///         每次执行后立即释放参数值引用（大正文不滞留到下次同 SQL 或关连接）；连接关闭时解绑状态订阅并释放全部缓存命令；执行异常时驱逐并释放对应命令。
///     </para>
///     <para>
///         Per-connection cache of <see cref="SqliteCommand" /> instances for single-statement SQL templates, reusing
///         compiled <c>sqlite3_stmt</c> handles. Parameter value references are released immediately after each
///         execution (avoiding retention of large bodies), the StateChange subscription is unbound on close/dispose, and faulted commands are evicted and disposed.
///     </para>
/// </summary>
internal static class SessionContentCommandCache
{
    private static readonly ConditionalWeakTable<SqliteConnection, ConnectionCommandCache> Caches = new();

    /// <summary>
    ///     <para>
    ///         租用一个缓存命令并绑定到指定事务。<b>调用方不得释放（Dispose）返回的命令对象</b>；SQL 必须为单条语句。
    ///         执行前必须按参数下标设置全部参数值（索引器将 <c>null</c> 自动转为 <see cref="DBNull.Value" />）；
    ///         相同 SQL 的参数名及顺序必须与首次租用时完全一致，否则在执行前抛 <see cref="ArgumentException" /> 且不影响原缓存项。
    ///         <see cref="SessionContentCachedCommand.ExecuteReader" /> 返回的 reader 必须由调用方用 <c>using</c> 及时释放。
    ///     </para>
    ///     <para>
    ///         Rents a cached command bound to the given transaction. Callers must NOT dispose the returned command; SQL must
    ///         be a single statement. Every parameter slot must be set before execution, and parameter names and their order
    ///         for the same SQL must match the first rental (mismatch throws ArgumentException before rebinding without
    ///         disturbing the cached entry). Callers must promptly dispose any returned SqliteDataReader.
    ///     </para>
    /// </summary>
    public static SessionContentCachedCommand Rent(
        SqliteConnection connection, SqliteTransaction? tx, string sql, params string[] parameterNames)
    {
        ArgumentNullException.ThrowIfNull(connection);
        ArgumentException.ThrowIfNullOrWhiteSpace(sql);
        ArgumentNullException.ThrowIfNull(parameterNames);

        var holder = Caches.GetValue(connection, static c => new ConnectionCommandCache(c));
        holder.EnsureSubscribed();
        return holder.Rent(tx, sql, parameterNames);
    }

    private sealed class ConnectionCommandCache
    {
        private readonly SqliteConnection _connection;
        private readonly Dictionary<string, SessionContentCachedCommand> _commands = new(StringComparer.Ordinal);
        private bool _subscribed;
        private bool _disposed;

        public ConnectionCommandCache(SqliteConnection connection)
        {
            _connection = connection;
        }

        public void EnsureSubscribed()
        {
            lock (_commands)
            {
                if (_disposed)
                    throw new ObjectDisposedException(nameof(ConnectionCommandCache));
                if (_subscribed) return;

                _connection.StateChange += OnConnectionStateChange;
                _subscribed = true;
            }
        }

        private void OnConnectionStateChange(object? sender, StateChangeEventArgs e)
        {
            if (e.CurrentState != ConnectionState.Closed) return;

            DisposeAll();
            if (Caches.TryGetValue(_connection, out var current) && ReferenceEquals(current, this))
                Caches.Remove(_connection);
        }

        public SessionContentCachedCommand Rent(SqliteTransaction? tx, string sql, string[] parameterNames)
        {
            lock (_commands)
            {
                if (_disposed)
                    throw new ObjectDisposedException(nameof(ConnectionCommandCache));

                if (_commands.TryGetValue(sql, out var existing))
                {
                    if (!existing.MatchesParameterNames(parameterNames))
                        throw new ArgumentException(
                            "Cached command parameter names or order do not match the first rental for the same SQL.",
                            nameof(parameterNames));
                    existing.Rebind(_connection, tx);
                    return existing;
                }

                var created = SessionContentCachedCommand.Create(
                    _connection, tx, sql, parameterNames, key => RemoveEvicted(key));
                _commands[sql] = created;
                return created;
            }
        }

        private void RemoveEvicted(string sql)
        {
            SessionContentCachedCommand? toDispose = null;
            lock (_commands)
            {
                if (_commands.TryGetValue(sql, out var cmd))
                {
                    _commands.Remove(sql);
                    toDispose = cmd;
                }
            }
            toDispose?.DisposeCommandOnly();
        }

        public void DisposeAll()
        {
            List<SessionContentCachedCommand> snapshot;
            lock (_commands)
            {
                if (_subscribed)
                {
                    _connection.StateChange -= OnConnectionStateChange;
                    _subscribed = false;
                }
                _disposed = true;

                snapshot = _commands.Values.ToList();
                _commands.Clear();
            }

            foreach (var cmd in snapshot)
                cmd.DisposeCommandOnly();
        }
    }

    /// <summary>
    ///     <para>由 <see cref="SessionContentCommandCache" /> 持有的可复用命令包装；生命周期归连接缓存所有。</para>
    ///     <para>Reusable command wrapper owned by a SessionContentCommandCache connection cache.</para>
    /// </summary>
    internal sealed class SessionContentCachedCommand
    {
        private readonly SqliteCommand _command;
        private readonly SqliteParameter[] _parameters;
        private readonly string[] _parameterNames;
        private readonly string _sql;
        private readonly Action<string> _onEvict;
        private bool _disposed;

        private SessionContentCachedCommand(
            SqliteCommand command, SqliteParameter[] parameters, string[] parameterNames,
            string sql, Action<string> onEvict)
        {
            _command         = command;
            _parameters      = parameters;
            _parameterNames  = parameterNames;
            _sql             = sql;
            _onEvict         = onEvict;
        }

        public object? this[int index]
        {
            set => _parameters[index].Value = value ?? DBNull.Value;
        }

        public bool MatchesParameterNames(string[] parameterNames)
        {
            if (_parameterNames.Length != parameterNames.Length) return false;
            for (var i = 0; i < _parameterNames.Length; i++)
            {
                if (!string.Equals(_parameterNames[i], parameterNames[i], StringComparison.Ordinal))
                    return false;
            }
            return true;
        }

        internal static SessionContentCachedCommand Create(
            SqliteConnection connection, SqliteTransaction? tx, string sql, string[] parameterNames, Action<string> onEvict)
        {
            var command = connection.CreateCommand();
            command.Transaction = tx;
            command.CommandText = sql;

            var parameters = new SqliteParameter[parameterNames.Length];
            for (var i = 0; i < parameterNames.Length; i++)
            {
                parameters[i] = new SqliteParameter(parameterNames[i], DBNull.Value);
                command.Parameters.Add(parameters[i]);
            }

            return new SessionContentCachedCommand(command, parameters, (string[])parameterNames.Clone(), sql, onEvict);
        }

        public void Rebind(SqliteConnection connection, SqliteTransaction? tx)
        {
            if (_disposed) throw new ObjectDisposedException(nameof(SessionContentCachedCommand));
            if (!ReferenceEquals(_command.Connection, connection))
                _command.Connection = connection;
            _command.Transaction = tx;
        }

        public int ExecuteNonQuery()
        {
            var failed = false;
            try
            {
                return _command.ExecuteNonQuery();
            }
            catch
            {
                failed = true;
                throw;
            }
            finally
            {
                // 先释放上次参数与事务引用，再在异常路径驱逐命令，避免大正文或已释放事务滞留到下次同 SQL 执行。
                ReleaseParameterReferences();
                if (failed) _onEvict(_sql);
            }
        }

        public object? ExecuteScalar()
        {
            var failed = false;
            try
            {
                return _command.ExecuteScalar();
            }
            catch
            {
                failed = true;
                throw;
            }
            finally
            {
                ReleaseParameterReferences();
                if (failed) _onEvict(_sql);
            }
        }

        public SqliteDataReader ExecuteReader()
        {
            var failed = false;
            try
            {
                // Microsoft.Data.Sqlite 在 ExecuteReader 返回前已完成首语句参数绑定与初始 NextResult；
                // 缓存仅限单语句 SQL，返回前释放 C# 侧参数引用不会丢失已绑定的原生绑定值。
                return _command.ExecuteReader();
            }
            catch
            {
                failed = true;
                throw;
            }
            finally
            {
                ReleaseParameterReferences();
                if (failed) _onEvict(_sql);
            }
        }

        private void ReleaseParameterReferences()
        {
            // 保留 _command.Transaction 以维持活动本地事务内命令不变量（每次 Rent/Rebind 都会重设为当前事务）；
            // 这里只清空可能引用大正文的参数值，避免跨执行滞留。
            for (var i = 0; i < _parameters.Length; i++)
                _parameters[i].Value = DBNull.Value;
        }

        internal void DisposeCommandOnly()
        {
            if (_disposed) return;
            _disposed = true;
            ReleaseParameterReferences();
            _command.Dispose();
        }
    }
}
