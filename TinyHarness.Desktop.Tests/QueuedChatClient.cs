using System.Runtime.CompilerServices;
using TinyHarness.Core.Models.ChatCompletions;
using TinyHarness.Core.Services.ChatCompletions;

namespace TinyHarness.Desktop.Tests;

/// <summary>
///     <para>每次请求只消费一组事件，不留存请求历史。</para>
///     <para>Consumes one event sequence per request without retaining request history.</para>
/// </summary>
internal class QueuedChatClient : IChatCompletionClient
{
    private readonly Queue<IReadOnlyList<ChatStreamEvent>> _responses = new();

    protected virtual string EmptyQueueMessage => "No scripted response for the request.";

    public async IAsyncEnumerable<ChatStreamEvent> CompleteAsync(
        ChatCompletionRequest request, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        if (_responses.Count == 0) throw new InvalidOperationException(EmptyQueueMessage);
        foreach (var item in _responses.Dequeue())
        {
            cancellationToken.ThrowIfCancellationRequested();
            yield return item;
            await Task.Yield();
        }
    }

    public void EnqueueText(string text) =>
        Enqueue(new ChatStreamEvent { Kind = ChatStreamEventKind.ContentDelta, ContentDelta = text },
                new ChatStreamEvent { Kind = ChatStreamEventKind.End, FinishReason = "stop" });

    public void Enqueue(params ChatStreamEvent[] events) => _responses.Enqueue(events);
}
