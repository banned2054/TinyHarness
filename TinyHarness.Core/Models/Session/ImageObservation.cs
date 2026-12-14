using System.Collections.Immutable;
using TinyHarness.Core.Models.ChatCompletions;
using TinyHarness.Core.Models.Configuration;

namespace TinyHarness.Core.Models.Session;

internal enum ImageInputRoute { Unavailable, Native, OnDemand, PreRead }

internal sealed record ImageInputAvailability(ImageInputRoute Route, string Message, ImageAssistanceModel? Target = null,
                                               ImageAssistanceMcp? McpTarget = null)
{
    internal bool IsAvailable => Route != ImageInputRoute.Unavailable;
}

internal sealed record ImageObservationApproval(
    ImageAssistanceModel Target, string Endpoint, ChatApiKind Api, bool IsPreRead, string Text,
    ImmutableArray<ImageObservationPreview> Images);

internal sealed record ImageObservationPreview(Guid InputId, UserImageAttachment Attachment, ReadOnlyMemory<byte> Bytes);

internal enum ImageObservationStatus { Unread, Completed, Partial, Rejected, NotDispatched, Failed, Unknown }

internal sealed record ImageObservationUpdate(
    Guid InputId, ImageObservationStatus Status, string Message, IReadOnlyList<Guid> AttachmentIds);
