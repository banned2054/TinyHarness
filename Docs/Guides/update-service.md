# TinyHarness 更新检查客户端与 banned-api 接口契约

本文说明 TinyHarness 桌面端的更新检查客户端职责、与独立 `banned-api` 项目（`https://api.banned.top`）对接的 `/v1/` 接口契约，以及 GitHub Actions 发布同步通知配置。

> Cloudflare Workers 服务端由独立项目 `banned-api` 维护。TinyHarness 负责 C# 更新检查客户端、桌面 UI、GitHub Actions 发布同步通知及相关测试和文档。

## 1. 客户端与发布同步职责

- **C# 更新检查客户端**（`TinyHarness.Desktop/Services/GitHubReleaseUpdateChecker.cs`）：
  - 首选查询 `GET https://api.banned.top/v1/tinyharness/versions`（无查询参数、无需认证）。
  - 维护进程级成功缓存（10 分钟，按本地版本、渠道与网络路由隔离；凭据明文不写入缓存 Key 或日志）。
  - 面板打开时允许复用有效成功缓存；用户点击「检查更新 / 重试」时绕过普通成功缓存（`forceRefresh: true`），但仍遵守来源限流冷却与同 Key 在途请求合并。
  - 按 `RouteKey` 维护 `ETag` 与已校验清单实体，发送 `If-None-Match` 并在服务端返回 `304` 且本地仍有新鲜有效实体时复用。
  - 按来源（`banned-api` 与 `GitHub`）独立维护限流冷却状态：
    - 有效成功缓存不受备用来源限流影响。
    - `GitHub` 限流不会阻断 `banned-api` 查询。
    - `banned-api` 限流（`429`）时允许回退未处于冷却期的 `GitHub`。
    - 两个来源均处于冷却期时展示各自的预计恢复时间；冷却到期后 UI 自动恢复操作能力，不自动发起网络请求。
  - 并发与取消：按请求 Key 管理在途任务并使用实例身份校验清理归属；单个等待者取消不影响其他等待者；最后一个等待者离开时取消无人使用的底层请求；旧请求不会覆盖更新的缓存或更晚的冷却时间。
  - GitHub 回退校验与分页约束：
    - 使用 `JsonDocument` 严格校验上游数组结构，与 `banned-api` 保持一致：已发布 Release 要求非空 `tag_name`、布尔 `draft`/`prerelease`、严格 ISO 8601 UTC `published_at` 与 `assets` 数组（空数组合法但排除候选；缺失/`null`/类型错误判为结构异常）。附件要求非空 `name`/`state` 与非负有限数字 `size`（`size == 0` 或非 `uploaded` 状态合法但视为未上传完成）。Draft 允许缺失或 `null` 的 `published_at`/`assets`，但若提供仍须通过结构校验。
    - 单页使用 `per_page=100`、最多 `5` 页，并在每页校验 `Link` 中的 `rel=next` 链接（HTTPS、`api.github.com`、默认端口、固定仓库路径、仅允许 `per_page<=100` 与 `page>=1`、无 fragment）及循环分页检测。
    - 达到分页上限且仍存在 `next` 链接、后续页错误（含 `404`/`500`/非法 JSON）、首屏 `404` 或任何结构异常均返回 `Failed`，不得生成 `NoReleases` 或 `UpToDate` 结论，也不写入成功缓存。
  - 代理配置、凭据保护及网络信任边界：
- **GitHub Actions 发布同步通知**：
  - [`.github/workflows/release.yml`](../../.github/workflows/release.yml)：手动 `workflow_dispatch` 仅构建并上传 workflow artifacts，不上传 Release 资产也不通知同步；`release` `published` 事件在 `upload-release-assets` 成功后通过 `workflow_call` 调用同步工作流。
  - [`.github/workflows/sync-releases.yml`](../../.github/workflows/sync-releases.yml)：支持 `workflow_call`、`workflow_dispatch` 与 `release`（`edited`、`deleted`、`unpublished`、`prereleased`、`released`，不重复监听 `published`）。
  - 使用 `jq -cn --arg` 安全构造 JSON 请求体，最小权限 `permissions: {}`，配置 `concurrency: tinyharness-update-sync`（`cancel-in-progress: false`）防止并行重复同步，并在日志中避免输出 Secret。
  - **有限重试策略**（Job `timeout-minutes: 5`）：
    - 保留首次正常请求，最多尝试 `4` 次（单次连接超时 `10s`、单次请求超时 `30s`、累计等待上限 `120s`、总耗时预算 `240s`）。
    - 对临时网络错误（curl exit `5/6/7/18/28/35/52/55/56/92`）与 HTTP `429`、`500`、`502`、`503`、`504` 进行有限重试（同步接口幂等且已串行化，纳入 `500` 以覆盖 Worker/KV 瞬时异常）。
    - 对 `400`、`401`、`403`、`404`、`405`、`3xx` 等请求/配置/重定向错误不重试；`curl` 不启用 `--location`，防止 `Authorization` 头随重定向外泄。
    - 优先解析合法 `Retry-After`（秒数或 HTTP-date）；缺失或无效时退避 `5s`、`15s`、`30s`。若 `Retry-After` 超出剩余等待或总耗时预算，立即失败退出而不提前重试。
    - 所有临时响应体与响应头文件均通过 `trap ... EXIT` 清理，最终失败保留明确的非零退出码和诊断信息，不输出 Secret。
  - 过渡行为：若未配置 `TINYHARNESS_UPDATE_SYNC_SECRET`，`workflow_dispatch` 会报错退出，而 `release` / `workflow_call` 仅发出 warning 并跳过，避免影响现有构建与安装包上传。

## 2. banned-api `/v1/` 接口契约

### 2.1 公共版本查询

- **地址**：`GET https://api.banned.top/v1/tinyharness/versions`（无查询参数、无需认证）
- **响应示例**：
  ```json
  {
    "stable": null,
    "prerelease": {
      "version": "0.1.0-alpha.1",
      "publishedAt": "2026-12-22T08:00:00Z",
      "releaseUrl": "https://github.com/banned2054/TinyHarness/releases/tag/v0.1.0-alpha.1"
    },
    "checkedAt": "2026-12-22T08:15:00Z"
  }
  ```
- **字段与校验约束**：
  - API 版本由路径 `/v1/` 表达，不再要求 `schemaVersion` 或 `tag` 字段。
  - `stable`、`prerelease` 字段必须存在，允许显式 `null`。
  - `checkedAt` 必须存在，为严格 ISO 8601 UTC 时间（以 `Z` 结尾，允许 0～7 位小数秒）。
  - 非 `null` 条目必须包含 `version`（不带 `v` 前缀的 SemVer；`stable` 只能为正式版，`prerelease` 只能为预发布版）、`publishedAt`（严格 ISO 8601 UTC）与 `releaseUrl`。
  - 忽略未知扩展字段以保持向前兼容。
  - 新鲜度窗口：配合服务端每 6 小时补偿同步，客户端允许最多 `18` 小时清单年龄（`ManifestMaxAge`）与 `10` 分钟未来时钟偏差（`ManifestMaxFutureSkew`）。过期或异常未来时间会回退至 GitHub API。
  - URL 安全：`releaseUrl` 必须为 HTTPS、`github.com`、默认端口、无 userinfo/query/fragment，且路径精确匹配 `/banned2054/TinyHarness/releases/tag/v{version}`。客户端最终基于固定仓库与已校验版本构造打开地址。
- **状态码处理**：
  - `200`：严格解析与校验；两个渠道均为显式 `null` 且清单合法时返回 `NoReleases`，不回退。
  - `304`：仅在存在对应有效且未过期缓存实体时复用，否则回退 GitHub。
  - `429`：记录 `banned-api` 独立冷却状态，允许回退 GitHub。
  - `404`、`500`、`503`、超时、非法 JSON、响应超限、字段缺失、非法版本、过期时间或非法 URL：回退 GitHub。
  - 用户取消时直接传播取消，不继续发起备用请求。

### 2.2 受保护发布同步通知

- **地址**：`POST https://api.banned.top/v1/internal/tinyharness/sync`
- **认证**：`Authorization: Bearer <TINYHARNESS_UPDATE_SYNC_SECRET>`
- **请求头**：`Content-Type: application/json`
- **请求体**：
  - 发布/变更事件（例如 `published`、`deleted`、`edited`、`unpublished`、`prereleased`、`released`）：
    ```json
    {
      "trigger": "release",
      "action": "published",
      "tag": "v0.1.0-alpha.1"
    }
    ```
  - 手动补偿同步：
    ```json
    {
      "trigger": "manual"
    }
    ```

## 3. GitHub Secrets 配置

在 GitHub 仓库 **Settings → Secrets and variables → Actions** 中配置：

- `TINYHARNESS_UPDATE_SYNC_SECRET`：与独立 `banned-api` 项目服务端同步密钥保持一致的 Bearer Secret。

## 4. `banned-api` 服务端职责与首次验证

1. 在 `api.banned.top` 上提供路由：
   - `GET /v1/tinyharness/versions`（边缘缓存建议 5 分钟 + `ETag`/`304`，永不从公共请求触发 GitHub API）
   - `POST /v1/internal/tinyharness/sync`（恒定时间校验 Bearer Secret，接收上述 JSON payload 并同步 `banned2054/TinyHarness` Releases）
2. 保留定时补偿同步（Cron `0 */6 * * *`，每 6 小时），与主动同步复用同一同步逻辑。
3. 任何上游拉取、限流、超时、畸形响应或写入失败均应保留上一次有效数据，避免覆盖为错误内容。
4. 可参考的首次验证命令（上线后执行）：
   ```powershell
   curl.exe -X POST "https://api.banned.top/v1/internal/tinyharness/sync" `
     -H "Authorization: Bearer <SYNC_SECRET>" `
     -H "Content-Type: application/json" `
     -d '{"trigger":"manual"}'
   curl.exe -i "https://api.banned.top/v1/tinyharness/versions"
   ```
