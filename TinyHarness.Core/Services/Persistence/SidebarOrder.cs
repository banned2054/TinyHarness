namespace TinyHarness.Core.Services.Persistence;

/// <summary>
///     <para>在侧栏 ID 顺序中相对目标移动来源项。</para>
///     <para>Moves a source ID relative to a target in a sidebar order.</para>
/// </summary>
internal static class SidebarOrder
{
    /// <summary>
    ///     <para>两个 ID 都存在即执行插入并返回 true，包括最终位置相同的情况。</para>
    ///     <para>Returns true when both IDs exist and the insertion runs, including when the position stays the same.</para>
    /// </summary>
    internal static bool TryMove(List<string> order, string source, string target, bool insertAfter)
    {
        var sourceIndex = order.IndexOf(source);
        var targetIndex = order.IndexOf(target);
        if (sourceIndex < 0 || targetIndex < 0) return false;

        order.RemoveAt(sourceIndex);
        var insertIndex = targetIndex + (insertAfter ? 1 : 0);
        if (sourceIndex < insertIndex) insertIndex--;
        order.Insert(Math.Clamp(insertIndex, 0, order.Count), source);
        return true;
    }
}
