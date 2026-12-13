using System.Collections.Immutable;

namespace TinyHarness.Core.Models.ChatCompletions;

/// <summary>
///     <para>冻结的输入与准备完成的原件，仅用于本机提交。</para>
///     <para>Frozen input and prepared originals for local submission.</para>
/// </summary>
internal sealed record PreparedUserImageInput(
    UserImageInput Input, ImmutableDictionary<Guid, ImmutableArray<byte>> Originals);
