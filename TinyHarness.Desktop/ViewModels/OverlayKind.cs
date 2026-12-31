namespace TinyHarness.Desktop.ViewModels;

/// <summary>
///     <para>主窗口内容区内统一管理的窗口内面板类型；同一时间最多显示一个面板。</para>
///     <para>
///         Kind of in-window panel managed inside the main window content area; at most one panel is shown at a time.
///     </para>
/// </summary>
public enum OverlayKind
{
    None,
    Settings,
    About,
    Licenses,
    Update,
    Migration
}
