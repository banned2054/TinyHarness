using System.Text.Json.Serialization;

namespace TinyHarness.Desktop.Models;

/// <summary>
///     <para>桌面界面偏好设置，保存侧栏展示和删除提示；置顶状态由 Core 持久化。</para>
///     <para>Desktop UI preferences for sidebar presentation and deletion confirmation; Core persists pin state.</para>
/// </summary>
internal sealed record SidebarPreferences
{
    /// <summary>
    ///     <para>侧栏偏好设置的 schema 版本。</para>
    ///     <para>The schema version of the sidebar preferences.</para>
    /// </summary>
    public string Schema { get; init; } = "tinyharness.desktop-sidebar/1";

    /// <summary>
    ///     <para>是否按项目显示会话；false 表示纯会话列表。</para>
    ///     <para>Whether sessions are grouped by project; false selects the flat session list.</para>
    /// </summary>
    public bool IsProjectMode { get; init; } = true;

    /// <summary>
    ///     <para>是否按最近活动时间排列项目。</para>
    ///     <para>Whether projects are ordered by recent activity.</para>
    /// </summary>
    public bool SortProjectsByActivity { get; init; } = false;

    /// <summary>
    ///     <para>删除项目时是否先显示确认面板。</para>
    ///     <para>Whether to show a confirmation panel before deleting a project.</para>
    /// </summary>
    public bool ShowProjectDeletionPrompt { get; init; } = true;

    /// <summary>
    ///     <para>删除归档会话时是否先显示确认面板。</para>
    ///     <para>Whether to show a confirmation panel before deleting an archived session.</para>
    /// </summary>
    public bool ShowArchivedSessionDeletionPrompt { get; init; } = true;

    /// <summary>
    ///     <para>输入区模型选择器弹层样式；缺省或未知值回退到紧凑滑块。</para>
    ///     <para>Composer model picker popup style; missing or unknown values fall back to compact slider.</para>
    /// </summary>
    public string ModelPickerStyle { get; init; } = ModelPickerStyleCodec.CompactSliderValue;

    /// <summary>
    ///     <para>已折叠的固定侧栏分类键；未列出的分类默认展开。</para>
    ///     <para>Collapsed fixed sidebar category keys; categories not listed are expanded by default.</para>
    /// </summary>
    public IReadOnlyList<string> CollapsedCategoryKeys { get; init; } = [];

    /// <summary>
    ///     <para>侧栏是否处于折叠状态；缺省为展开。</para>
    ///     <para>Whether the sidebar is collapsed; expanded by default.</para>
    /// </summary>
    public bool IsSidebarCollapsed { get; init; } = false;

    /// <summary>
    ///     <para>用户主动选择的侧栏偏好宽度（DIP）；null 表示尚未调整过，采用默认宽度 280。</para>
    ///     <para>
    ///         The user-selected preferred sidebar width in DIPs; null means not yet adjusted and the default
    ///         width of 280 applies.
    /// </para>
    /// </summary>
    public double? PreferredSidebarWidth { get; init; }

    /// <summary>
    ///     <para>按会话存储目录区分的侧栏状态。</para>
    ///     <para>Sidebar state keyed by session-store directory.</para>
    /// </summary>
    public IReadOnlyList<SidebarStorePreferences> Stores { get; init; } = [];
}

/// <summary>
///     <para>单个会话存储目录对应的排序与分组展开状态，以及供迁移使用的旧置顶值。</para>
///     <para>Ordering and group expansion state for one session store, plus legacy pin values used during migration.</para>
/// </summary>
internal sealed record SidebarStorePreferences
{
    /// <summary>
    ///     <para>此偏好设置所对应的会话存储目录绝对路径。</para>
    ///     <para>The absolute session-store directory path for these preferences.</para>
    /// </summary>
    public string StoreDirectory { get; init; } = "";

    /// <summary>
    ///     <para>项目在普通分类中的手动顺序；置顶期间保留原位置，供取消置顶后恢复。</para>
    ///     <para>
    ///         The manual order of projects in the regular category; pinned projects retain their position
    ///         for restoration when unpinned.
    ///     </para>
    /// </summary>
    public IReadOnlyList<string> ManualProjectOrder { get; init; } = [];

    /// <summary>
    ///     <para>此会话存储目录中的手动会话顺序；运行中的会话仍按最近活动排列。</para>
    ///     <para>The manual session order for this store; running sessions remain ordered by recent activity.</para>
    /// </summary>
    public IReadOnlyList<string> ManualSessionOrder { get; init; } = [];

    /// <summary>
    ///     <para>已折叠的项目或展示组键；未列出的组默认展开。</para>
    ///     <para>Collapsed project or display-group keys; groups not listed are expanded by default.</para>
    /// </summary>
    public IReadOnlyList<string> CollapsedGroupKeys { get; init; } = [];

    /// <summary>
    ///     <para>是否已将旧版追加到末尾的最新项目顺序迁移到顶部。</para>
    ///     <para>Whether the latest project appended by an older version has been migrated to the top.</para>
    /// </summary>
    public bool ManualProjectOrderMigrationCompleted { get; init; }

    /// <summary>
    ///     <para>旧版 Desktop 偏好中的置顶项目顺序；启动时迁入 Core 后清空。</para>
    ///     <para>The pinned project order from legacy Desktop preferences; cleared after migration to Core.</para>
    /// </summary>
    [JsonPropertyName("pinnedProjectOrder")]
    public IReadOnlyList<string> LegacyPinnedProjectOrder { get; init; } = [];

    /// <summary>
    ///     <para>旧版 Desktop 偏好中的置顶会话 ID；启动时迁入 Core 后清空。</para>
    ///     <para>The pinned session IDs from legacy Desktop preferences; cleared after migration to Core.</para>
    /// </summary>
    [JsonPropertyName("pinnedSessionIds")]
    public IReadOnlyList<string> LegacyPinnedSessionIds { get; init; } = [];
}
