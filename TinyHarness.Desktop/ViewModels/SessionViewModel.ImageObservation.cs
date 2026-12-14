using TinyHarness.Core.Models.ChatCompletions;
using TinyHarness.Core.Models.Session;

namespace TinyHarness.Desktop.ViewModels;

public sealed partial class SessionViewModel
{
    private readonly Dictionary<Guid, Dictionary<Guid, ImageObservationStatus>> _imageObservationStates = [];
    private string? _imageObservationNotice;

    /// <summary>
    ///     <para>按输入和附件标识更新读取状态，允许状态先于消息历史到达。</para>
    ///     <para>Updates image status by input and attachment ID, including updates arriving before message history.</para>
    /// </summary>
    internal void ApplyImageObservation(ImageObservationUpdate update)
    {
        if (!_imageObservationStates.TryGetValue(update.InputId, out var statuses))
        {
            statuses = [];
            _imageObservationStates.Add(update.InputId, statuses);
        }

        foreach (var id in update.AttachmentIds) statuses[id] = update.Status;
        foreach (var message in Items.OfType<MessageItemViewModel>())
            if (message.ImageInput is { } input && input.Id == update.InputId)
                UpdateImageObservationHint(message, input);
    }

    private void UpdateImageObservationHint(MessageItemViewModel message, UserImageInput input)
    {
        if (!_imageObservationStates.TryGetValue(input.Id, out var statuses)) return;
        message.ImageObservationHint = string.Join(" · ", input.Attachments
            .Where(image => statuses.ContainsKey(image.Id)).OrderBy(image => image.Number)
            .Select(image => $"{image.Label} {ImageObservationLabel(statuses[image.Id])}"));
    }

    private static string ImageObservationLabel(ImageObservationStatus status) => status switch
    {
        ImageObservationStatus.Unread        => "未读取",
        ImageObservationStatus.Completed     => "辅助读取已完成",
        ImageObservationStatus.Partial       => "辅助读取不完整",
        ImageObservationStatus.Rejected      => "外发被拒绝",
        ImageObservationStatus.NotDispatched => "未外发",
        ImageObservationStatus.Failed        => "辅助读取失败",
        _                                    => "辅助读取结果未知"
    };
}
