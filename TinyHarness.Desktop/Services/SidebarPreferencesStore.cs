using System.Text.Json;
using System.Text.Json.Serialization;
using TinyHarness.Core.Services.Persistence;
using TinyHarness.Desktop.Models;

namespace TinyHarness.Desktop.Services;

/// <summary>
///     <para>读取并原子保存桌面侧栏偏好设置，使用源生成 JSON 元数据以支持 NativeAOT。</para>
///     <para>Loads and atomically saves desktop sidebar preferences using source-generated JSON metadata for NativeAOT.</para>
/// </summary>
internal static class SidebarPreferencesStore
{
    /// <summary>
    ///     <para>侧栏偏好文件名。</para>
    ///     <para>The sidebar-preferences file name.</para>
    /// </summary>
    private const string FileName = "desktop-sidebar.json";

    /// <summary>
    ///     <para>跨进程保存锁的文件名后缀。</para>
    ///     <para>The file-name suffix for the cross-process save lock.</para>
    /// </summary>
    private const string SaveLockSuffix = ".lock";

    /// <summary>
    ///     <para>偏好文件的最大字节数。</para>
    ///     <para>The maximum sidebar-preferences file size in bytes.</para>
    /// </summary>
    private const int MaxFileBytes = SidebarPreferencesFormat.MaxFileBytes;

    /// <summary>
    ///     <para>每个存储目录的手动会话顺序条目上限。</para>
    ///     <para>The manual-session-order entry limit per store directory.</para>
    /// </summary>
    internal const int MaxSessionOrderEntries = SidebarPreferencesFormat.MaxSessionOrderEntries;

    /// <summary>
    ///     <para>固定侧栏分类折叠键的上限。</para>
    ///     <para>The maximum number of collapsed fixed-sidebar category keys.</para>
    /// </summary>
    private const int MaxCollapsedCategoryKeys = 100;

    /// <summary>
    ///     <para>返回与用户配置文件同目录的侧栏偏好文件绝对路径。</para>
    ///     <para>Returns the absolute sidebar-preferences path beside the user configuration file.</para>
    /// </summary>
    /// <param name="userConfigPath">
    ///     <para>用户配置文件路径。</para>
    ///     <para>The user configuration file path.</para>
    /// </param>
    /// <returns>
    ///     <para>侧栏偏好文件的绝对路径。</para>
    ///     <para>The absolute path to the sidebar-preferences file.</para>
    /// </returns>
    public static string FilePathForUserConfig(string userConfigPath)
    {
        var fullConfigPath = NormalizeFilePath(userConfigPath, nameof(userConfigPath));
        var directory = Path.GetDirectoryName(fullConfigPath);
        if (string.IsNullOrEmpty(directory))
            throw new ArgumentException($"User configuration path '{userConfigPath}' has no parent directory.",
                                        nameof(userConfigPath));

        return Path.Combine(directory, FileName);
    }

    /// <summary>
    ///     <para>读取并校验侧栏偏好；空列表显式为 null 时修复为空列表并保存，其他损坏文件保留并报错。</para>
    ///     <para>
    ///         Loads and validates sidebar preferences; repairs and saves null lists as empty, while preserving other
    ///         damaged or oversized files.
    ///     </para>
    /// </summary>
    /// <param name="filePath">
    ///     <para>侧栏偏好文件路径。</para>
    ///     <para>The sidebar-preferences file path.</para>
    /// </param>
    /// <param name="cancellationToken">
    ///     <para>取消读取。</para>
    ///     <para>Cancels the read.</para>
    /// </param>
    /// <returns>
    ///     <para>已校验的侧栏偏好设置。</para>
    ///     <para>The validated sidebar preferences.</para>
    /// </returns>
    public static async Task<SidebarPreferences> LoadAsync(string filePath, CancellationToken cancellationToken)
    {
        var fullPath = NormalizeFilePath(filePath, nameof(filePath));
        cancellationToken.ThrowIfCancellationRequested();

        if (TryGetAttributes(fullPath) is null) return new SidebarPreferences();

        // 读取与可能的修复写回必须和所有保存共享同一把跨进程锁。
        await using var loadSaveLock = await OpenSaveLockAsync(fullPath, cancellationToken).ConfigureAwait(false);

        var format = FormatFor(fullPath);
        byte[] bytes;
        try
        {
            if (TryGetAttributes(fullPath) is null) return new SidebarPreferences();

            EnsureRegularLeaf(fullPath, "Sidebar preferences");
            await using var stream = new FileStream(fullPath, FileMode.Open, FileAccess.Read,
                                                    FileShare.Read | FileShare.Delete, 4096,
                                                    FileOptions.Asynchronous);
            bytes = await format.ReadBoundedAsync(stream, cancellationToken).ConfigureAwait(false);
        }
        catch (FileNotFoundException)
        {
            return new SidebarPreferences();
        }
        catch (DirectoryNotFoundException)
        {
            return new SidebarPreferences();
        }
        catch (IOException ex)
        {
            throw new IOException($"Could not load sidebar preferences '{fullPath}': {ex.Message}", ex);
        }
        catch (UnauthorizedAccessException ex)
        {
            throw new UnauthorizedAccessException($"Could not load sidebar preferences '{fullPath}': {ex.Message}", ex);
        }

        var preferences = format.Deserialize(bytes, SidebarPreferencesJsonContext.Default.SidebarPreferences);

        var (normalized, repaired) = NormalizeNullLists(preferences);
        ValidatePreferences(normalized, fullPath);
        if (repaired)
        {
            var repairedBytes = SerializePreferences(normalized, fullPath);
            await WriteAtomicallyAsync(fullPath, repairedBytes, cancellationToken).ConfigureAwait(false);
        }

        return normalized;
    }

    /// <summary>
    ///     <para>校验设置与大小预算，在同目录临时文件中写入并 flush 后原子替换目标文件。</para>
    ///     <para>
    ///         Validates preferences and size limits, then flushes a same-directory temporary file before atomically
    ///         replacing the target.
    ///     </para>
    /// </summary>
    /// <param name="filePath">
    ///     <para>侧栏偏好文件路径。</para>
    ///     <para>The sidebar-preferences file path.</para>
    /// </param>
    /// <param name="preferences">
    ///     <para>待保存的偏好设置。</para>
    ///     <para>The preferences to save.</para>
    /// </param>
    /// <param name="cancellationToken">
    ///     <para>取消锁等待与文件写入。</para>
    ///     <para>Cancels lock waiting and file writes.</para>
    /// </param>
    public static async Task SaveAsync(
        string filePath, SidebarPreferences preferences, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(preferences);
        var fullPath = NormalizeFilePath(filePath, nameof(filePath));
        var bytes = SerializePreferences(preferences, fullPath);

        var directory = Path.GetDirectoryName(fullPath)!;
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            Directory.CreateDirectory(directory);

            await using var saveLock = await OpenSaveLockAsync(fullPath, cancellationToken).ConfigureAwait(false);
            await WriteAtomicallyAsync(fullPath, bytes, cancellationToken).ConfigureAwait(false);
        }
        catch (IOException ex)
        {
            throw new IOException($"Could not save sidebar preferences '{fullPath}': {ex.Message}", ex);
        }
        catch (UnauthorizedAccessException ex)
        {
            throw new UnauthorizedAccessException($"Could not save sidebar preferences '{fullPath}': {ex.Message}", ex);
        }
        catch (NotSupportedException ex)
        {
            throw new NotSupportedException($"Could not save sidebar preferences '{fullPath}': {ex.Message}", ex);
        }
    }

    /// <summary>
    ///     <para>校验并序列化偏好，同时执行文件大小预算检查。</para>
    ///     <para>Validates and serializes preferences while enforcing the file-size budget.</para>
    /// </summary>
    private static byte[] SerializePreferences(SidebarPreferences preferences, string filePath)
    {
        ValidatePreferences(preferences, filePath);

        var bytes = JsonSerializer.SerializeToUtf8Bytes(preferences,
                                                        SidebarPreferencesJsonContext.Default.SidebarPreferences);
        if (bytes.Length > MaxFileBytes)
            throw InvalidPreferences(filePath,
                                     $"Serialized preferences exceed the budget of {MaxFileBytes} bytes; reduce stored sidebar entries.");

        return bytes;
    }

    /// <summary>
    ///     <para>在调用方持有保存锁时原子写入偏好文件。</para>
    ///     <para>Atomically writes the preferences file while the caller holds its save lock.</para>
    /// </summary>
    private static async Task WriteAtomicallyAsync(
        string filePath, byte[] bytes, CancellationToken cancellationToken)
    {
        EnsureRegularLeaf(filePath, "Sidebar preferences");

        var tempPath = AtomicFileReplacement.CreateTempPath(filePath);
        void ValidateTarget() => EnsureRegularLeaf(filePath, "Sidebar preferences");

        await AtomicFileReplacement.WriteAsync(tempPath, filePath, bytes, cancellationToken,
                                               beforeAttempt : ValidateTarget).ConfigureAwait(false);
    }

    /// <summary>
    ///     <para>校验 schema、存储目录、列表内容、重复项和条目预算。</para>
    ///     <para>Validates the schema, store directories, list contents, duplicates, and entry budgets.</para>
    /// </summary>
    private static void ValidatePreferences(SidebarPreferences preferences, string filePath)
    {
        var format = FormatFor(filePath);
        format.ValidateSchema(preferences.Schema);

        if (preferences.Stores is null)
            throw InvalidPreferences(filePath, "Field 'stores' must not be null.");

        if (preferences.Stores.Count > SidebarPreferencesFormat.MaxStores)
            throw InvalidPreferences(filePath, $"The file exceeds its budget of {SidebarPreferencesFormat.MaxStores} stores.");

        if (preferences.PreferredSidebarWidth is { } width &&
            (double.IsNaN(width) || double.IsInfinity(width) || width <= 0))
            throw InvalidPreferences(filePath,
                                     "Field 'preferredSidebarWidth' must be a positive finite number when present.");

        var storeDirectories = new HashSet<string>(SidebarPreferencesFormat.DirectoryComparer);
        var totalEntries = format.ValidateIds(preferences.CollapsedCategoryKeys, MaxCollapsedCategoryKeys,
                                              "collapsedCategoryKeys");
        for (var i = 0; i < preferences.Stores.Count; i++)
        {
            var store = preferences.Stores[i];
            if (store is null)
                throw InvalidPreferences(filePath, $"Field 'stores[{i}]' must not be null.");

            totalEntries = format.ValidateStore(i, storeDirectories, totalEntries, store.StoreDirectory,
                                                store.ManualProjectOrder, store.ManualSessionOrder,
                                                store.CollapsedGroupKeys, store.LegacyPinnedProjectOrder,
                                                store.LegacyPinnedSessionIds);
        }
    }

    private static SidebarPreferencesFormat FormatFor(string filePath) =>
        new((message, inner) => InvalidPreferences(filePath, message, inner));

    /// <summary>
    ///     <para>将可恢复的 null 列表归一化为空列表，并报告是否需要回写文件。</para>
    ///     <para>Normalizes recoverable null lists to empty lists and reports whether the file needs to be rewritten.</para>
    /// </summary>
    private static (SidebarPreferences Preferences, bool Repaired) NormalizeNullLists(
        SidebarPreferences preferences)
    {
        if (preferences.Stores is null) return (preferences, false);

        var repaired = preferences.CollapsedCategoryKeys is null;
        var stores = new SidebarStorePreferences[preferences.Stores.Count];
        for (var index = 0; index < stores.Length; index++)
        {
            var store = preferences.Stores[index];
            if (store is null)
            {
                stores[index] = store!;
                continue;
            }

            var repairStore = store.ManualProjectOrder is null ||
                              store.ManualSessionOrder is null ||
                              store.CollapsedGroupKeys is null ||
                              store.LegacyPinnedProjectOrder is null ||
                              store.LegacyPinnedSessionIds is null;
            repaired |= repairStore;
            stores[index] = repairStore
                ? store with
                {
                    ManualProjectOrder = store.ManualProjectOrder ?? [],
                    ManualSessionOrder = store.ManualSessionOrder ?? [],
                    CollapsedGroupKeys = store.CollapsedGroupKeys ?? [],
                    LegacyPinnedProjectOrder = store.LegacyPinnedProjectOrder ?? [],
                    LegacyPinnedSessionIds = store.LegacyPinnedSessionIds ?? []
                }
                : store;
        }

        if (!repaired) return (preferences, false);

        return (preferences with
        {
            CollapsedCategoryKeys = preferences.CollapsedCategoryKeys ?? [],
            Stores = stores
        }, true);
    }

    /// <summary>
    ///     <para>获取侧栏偏好文件的跨进程独占锁；有限等待期间响应取消。</para>
    ///     <para>Acquires the sidebar-preferences cross-process exclusive lock with bounded, cancellable waiting.</para>
    /// </summary>
    private static Task<FileStream> OpenSaveLockAsync(string filePath, CancellationToken cancellationToken)
    {
        var lockPath = filePath + SaveLockSuffix;
        return StateFileSaveLock.AcquireAsync(() => StateFileSaveLock.OpenAsyncHandle(lockPath),
                                              Timeout, cancellationToken,
                                              () => EnsureRegularLeaf(lockPath, "Sidebar preferences save lock"));

        Exception Timeout(IOException ex) =>
            new IOException($"Could not acquire sidebar-preferences save lock '{lockPath}' within " +
                            $"{StateFileSaveLock.TimeoutMs} ms; another process may be saving preferences.", ex);
    }

    /// <summary>
    ///     <para>校验文件路径并返回绝对路径；路径必须指向文件而非根目录。</para>
    ///     <para>
    ///         Validates a file path and returns its absolute form; the path must identify a file rather than a root
    ///         directory.
    ///     </para>
    /// </summary>
    private static string NormalizeFilePath(string filePath, string parameterName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(filePath, parameterName);
        try
        {
            var fullPath = Path.GetFullPath(filePath);
            if (string.IsNullOrEmpty(Path.GetFileName(fullPath)))
                throw new ArgumentException($"File path '{filePath}' must identify a file.", parameterName);

            return fullPath;
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            throw new ArgumentException($"File path '{filePath}' is invalid: {ex.Message}", parameterName, ex);
        }
    }

    /// <summary>
    ///     <para>拒绝文件、锁或临时目标为符号链接、reparse point 或目录占位。</para>
    ///     <para>Rejects symbolic links, reparse points, and directory placeholders for files, locks, and temporary targets.</para>
    /// </summary>
    private static void EnsureRegularLeaf(string path, string description)
    {
        var attributes = TryGetAttributes(path);
        if (attributes is null) return;

        if ((attributes.Value & FileAttributes.ReparsePoint) != 0)
            throw InvalidPreferences(path, $"{description} must not be a link or reparse point.");

        if ((attributes.Value & FileAttributes.Directory) != 0)
            throw InvalidPreferences(path, $"{description} must be a file, not a directory.");
    }

    /// <summary>
    ///     <para>按名字读取文件属性；文件或父目录缺失时返回 null，其他错误继续传播。</para>
    ///     <para>
    ///         Reads file attributes by name; returns null when the file or parent directory is missing and propagates other
    ///         errors.
    ///     </para>
    /// </summary>
    private static FileAttributes? TryGetAttributes(string path)
    {
        try
        {
            return File.GetAttributes(path);
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return null;
        }
    }

    /// <summary>
    ///     <para>创建包含文件路径的无效偏好数据异常。</para>
    ///     <para>Creates an invalid-preferences exception that includes the file path.</para>
    /// </summary>
    private static InvalidDataException InvalidPreferences(string filePath, string message,
                                                           Exception? innerException = null) =>
        new($"Sidebar preferences '{filePath}' are invalid: {message}", innerException);
}

/// <summary>
///     <para>为侧栏偏好类型生成 NativeAOT 可用的 JSON 元数据。</para>
///     <para>Generates NativeAOT-compatible JSON metadata for sidebar-preference types.</para>
/// </summary>
[JsonSerializable(typeof(SidebarPreferences))]
[JsonSerializable(typeof(SidebarStorePreferences))]
[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
                             UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
                             AllowDuplicateProperties = false,
                             WriteIndented = true,
                             GenerationMode = JsonSourceGenerationMode.Metadata |
                                              JsonSourceGenerationMode.Serialization)]
internal sealed partial class SidebarPreferencesJsonContext : JsonSerializerContext;
