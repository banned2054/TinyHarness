namespace TinyHarness.Core.Services.McpClient;

/// <summary>
///     <para>
///         MCP 客户端的资源上限。全部是宿主固定的硬上限，模型、MCP server 与项目配置都不能放宽；
///         默认值面向普通交互会话，测试可以收紧以覆盖超限分支。
///     </para>
///     <para>
///         Resource ceilings of the MCP client. All are host-fixed hard limits that neither the model, an MCP server nor
///         project configuration can relax; the defaults target ordinary interactive sessions, and tests may tighten them
///         to cover the over-limit branches.
///     </para>
/// </summary>
public sealed record McpClientLimits
{
    /// <summary>
    ///     <para>一次运行最多连接的启用 server 数；超出的不连接并给出诊断。</para>
    ///     <para>
    ///         The maximum number of enabled servers contacted per run; excess servers are not contacted and get a
    ///         diagnostic.
    ///     </para>
    /// </summary>
    public int MaxServers { get; init; } = 16;

    /// <summary>
    ///     <para>每个 server 最多读取的 tools/list 页数。</para>
    ///     <para>The maximum number of tools/list pages read per server.</para>
    /// </summary>
    public int MaxPagesPerServer { get; init; } = 32;

    /// <summary>
    ///     <para>单页 tools/list 允许携带的工具数上限。</para>
    ///     <para>The maximum number of tools one tools/list page may carry.</para>
    /// </summary>
    public int MaxToolsPerPage { get; init; } = 512;

    /// <summary>
    ///     <para>每个 server 在白名单内最多登记的工具数。</para>
    ///     <para>The maximum number of allowlisted tools registered per server.</para>
    /// </summary>
    public int MaxToolsPerServer { get; init; } = 256;

    /// <summary>
    ///     <para>server 自报的原始工具名长度上限。</para>
    ///     <para>The maximum length of a server-reported original tool name.</para>
    /// </summary>
    public int MaxToolNameLength { get; init; } = 256;

    /// <summary>
    ///     <para>
    ///         server 自报的工具说明长度上限；超出部分截短并显式标记。宿主加在说明前的来源与审批提示
    ///         不计入这个上限。
    ///     </para>
    ///     <para>
    ///         The maximum length of a server-reported tool description; excess text is truncated and explicitly
    ///         marked. The provenance and approval notice the host prepends does not count towards this limit.
    ///     </para>
    /// </summary>
    public int MaxDescriptionCharacters { get; init; } = 4096;

    /// <summary>
    ///     <para>单个工具 inputSchema 的序列化体积上限（UTF-8 字节）；超限的工具不注册。</para>
    ///     <para>
    ///         The maximum serialized size of one tool inputSchema in UTF-8 bytes; an oversize tool is not registered.
    ///     </para>
    /// </summary>
    public int MaxSchemaBytes { get; init; } = 64 * 1024;

    /// <summary>
    ///     <para>inputSchema 与调用参数允许的最大 JSON 嵌套深度。</para>
    ///     <para>The maximum JSON nesting depth allowed for an inputSchema and for call arguments.</para>
    /// </summary>
    public int MaxJsonDepth { get; init; } = 32;

    /// <summary>
    ///     <para>
    ///         单次调用参数的序列化体积上限（UTF-8 字节）。参数必须能在审批卡上完整展示，超出即拒绝准备。
    ///     </para>
    ///     <para>
    ///         The maximum serialized size of one call's arguments in UTF-8 bytes. Arguments must be shown in full on
    ///         the approval card, so an oversize call is refused at preparation.
    ///     </para>
    /// </summary>
    public int MaxArgumentBytes { get; init; } = 8 * 1024;

    /// <summary>
    ///     <para>图片调用独立的出站协议字节上限。</para>
    ///     <para>Independent outgoing protocol byte ceiling for image calls.</para>
    /// </summary>
    internal int MaxImageRequestBytes { get; init; } = McpImageMapping.MaximumEncodedRequestBytes;

    /// <summary>
    ///     <para>解析前单个 HTTP 响应正文的体积上限；超限即中止读取，结果按未知处理。</para>
    ///     <para>
    ///         The maximum size of one HTTP response body before parsing; reading stops past it and the result counts
    ///         as unknown.
    ///     </para>
    /// </summary>
    public int MaxTransportResponseBytes { get; init; } = 8 * 1024 * 1024;

    /// <summary>
    ///     <para>回传模型的单次结果字符上限；文本截短并标记，放不下的结构化内容明确说明被省略。</para>
    ///     <para>
    ///         The maximum number of characters of one result returned to the model; text is truncated and marked,
    ///         and structured content that does not fit is explicitly reported as omitted.
    ///     </para>
    /// </summary>
    public int MaxResultCharacters { get; init; } = 32 * 1024;

    /// <summary>
    ///     <para>建立 TCP 连接的时限。</para>
    ///     <para>The timeout for establishing the TCP connection.</para>
    /// </summary>
    public TimeSpan ConnectTimeout { get; init; } = TimeSpan.FromSeconds(15);

    /// <summary>
    ///     <para>单个 server 的整段发现（握手与全部分页）的时限。</para>
    ///     <para>The timeout for one server's whole discovery (handshake and all pages).</para>
    /// </summary>
    public TimeSpan DiscoveryTimeout { get; init; } = TimeSpan.FromSeconds(30);

    /// <summary>
    ///     <para>单次工具调用时限的上限；宿主给出的时限超过它时按它截断。</para>
    ///     <para>The ceiling for one tool call's timeout; a longer host-supplied timeout is clamped to it.</para>
    /// </summary>
    public TimeSpan MaximumToolTimeout { get; init; } = TimeSpan.FromHours(1);
}
