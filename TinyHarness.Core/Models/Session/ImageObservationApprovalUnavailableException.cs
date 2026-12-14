namespace TinyHarness.Core.Models.Session;

/// <summary>
///     <para>宿主无法完整呈现读图审批或取得用户答复。</para>
///     <para>The host cannot present the full image approval or obtain a user decision.</para>
/// </summary>
/// <param name="message">
///     <para>宿主提供的固定原因，不含用户内容或凭据。</para>
///     <para>A fixed host-provided reason containing no user content or credentials.</para>
/// </param>
public sealed class ImageObservationApprovalUnavailableException(string message) : InvalidOperationException(message);
