# Desktop 长执行过程滚动回跳

2026-12-26 · [R4-A](../session-storage-refactor-plan.md) 暂停排查。当前可用，Windows 实测仍偶发回跳，尚未通过真机验收。

## 复现与预期

1. 打开约 59 MiB 的长会话，展开含 874 项的执行过程。
2. 展开多条思考和工具详情，向下滚动到滚动条中下段，再逐格下滚并停手。
3. 观察该轮顶部输出是否短暂消失又出现、滚动条是否反向跳回。早期复现还出现过已展开的思考自行折叠。触发位置不固定。

预期是离开底部后保持阅读位置。翻页不应改变用户的展开选择，停手后不应自行反向翻页。

## 已做与待查

已调整组内分页、展开状态保留和锚点重绑。布局收缩时按变更前的偏移补偿，避免重复扣除框架已经收缩的偏移。已移出窗口的条目按实测高度在两端占位，读回时释放。未测量内容不预估高度。

此前 173 项相关测试通过，包括 233 DIP 重复扣减回归和双向翻页占位验证。剩余回跳的原因未确认。下次先对照最后一次向下滚动前后的事件，确认是先发生反向翻页、锚点丢失，还是正文重新测量改变了高度。

## 诊断开关

Debug 和 Release 均默认关闭。启动时读取环境变量 `TINYHARNESS_HISTORY_TRACE`，值为已有的可写目录路径。仅保留程序旁的 `r4a-trace` 目录不会开启记录。旧版 Debug 曾自动启用该目录。

在 PowerShell 中临时开启，先退出已有实例，再运行以下命令。关闭窗口后变量随该 PowerShell 会话结束而失效。

```powershell
$dir = 'C:\Code\Temp\harness-desktop'
$env:TINYHARNESS_HISTORY_TRACE = (New-Item -ItemType Directory -Force "$dir\r4a-trace").FullName
Start-Process "$dir\TinyHarness.Desktop.exe"
```

复现后正常退出程序，让后台写入完成。在同一 PowerShell 中执行 `$env:TINYHARNESS_HISTORY_TRACE = $null`，再启动程序即可关闭。无需删除历史日志。

每次启用生成一份 `tinyharness-history-*.jsonl`，最多接收 20,000 个事件。先看末尾 `Summary.count` 是否有丢弃，再按 `timestamp_ms` 对齐 `Wheel`、`GroupRequest`、`GroupCommit`、`GroupBounds`、`Anchor`、`LostAnchor`、`Rebind` 和 `MarkdownSize`。重点比对 `first/last`、`offset/extent`、`anchor_y`、`earlier_spacer/later_spacer`。
