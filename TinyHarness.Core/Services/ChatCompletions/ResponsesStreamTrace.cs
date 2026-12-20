#if DEBUG
using Microsoft.Extensions.AI;
using OpenAI.Responses;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace TinyHarness.Core.Services.ChatCompletions;

/// <summary>
///     <para>用进程内的会话密钥关联模型原始帧、SDK 更新和校验结果。</para>
///     <para>Correlates raw model frames, SDK updates, and validation results with an in-process session key.</para>
/// </summary>
internal sealed partial class ResponsesStreamTrace : IDisposable
{
    private const string Category = "responses-stream";
    private const int MaximumEventRows = 1_024;

    private static readonly AsyncLocal<ResponsesStreamTrace?> Active = new();
    private static readonly ConditionalWeakTable<object, byte[]> SessionKeys = new();

    private readonly byte[] _key;
    private readonly string _scope;
    private readonly ResponsesStreamTrace? _previous;
    private int _eventRows;
    private int _sdkUpdate;
    private int _rawStream;

    private ResponsesStreamTrace(byte[] key, string? runId, int requestNumber, bool isChat)
    {
        IsChat = isChat;
        _key = key;
        _scope = $"run={Alias(runId)} request={requestNumber} trace={Convert.ToHexString(RandomNumberGenerator.GetBytes(12))}";
        _previous = Active.Value;
        Active.Value = this;
        Write("side=check event=request-start");
    }

    internal static ResponsesStreamTrace? Current => Active.Value;

    internal static ResponsesStreamTrace? TryBegin(object session, string? runId, int requestNumber, bool isChat)
    {
        if (!ModelRequestDiagnosticLog.IsEnabled) return null;
        try
        {
            return new ResponsesStreamTrace(SessionKeys.GetValue(session, static _ => RandomNumberGenerator.GetBytes(32)),
                                            runId, requestNumber, isChat);
        }
        catch (CryptographicException)
        {
            return null;
        }
    }

    public void Dispose()
    {
        if (IsChat) FinishChat();
        Write("side=check event=request-end");
        Active.Value = _previous;
    }

    internal int StartRawStream() => Interlocked.Increment(ref _rawStream);

    internal void RawStatus(int stream, string reason)
    {
        if (IsChat)
        {
            if (reason == "capture-through-terminal") _chatTerminal = true;
            if (stream > 1 || reason.StartsWith("capture-incomplete", StringComparison.Ordinal)) _chatIncomplete = true;
        }
        Write($"side=raw stream={stream} event={reason}");
    }

    internal void Check(string reason, int? slot = null) =>
        Event($"side=check event={reason} slot={Slot(slot)}");

    internal bool ObserveRaw(int stream, int number, string header, JsonElement payload)
    {
        if (IsChat) return ObserveChatFrame(stream, number, payload);
        var type = EventType(StringProperty(payload, "type"));
        var prefix = $"side=raw stream={stream} n={number} event={type} sse={header}";
        var hasItem = TryProperty(payload, "item", out var item);
        RawIdentity(prefix, IntProperty(payload, "output_index"), item, hasItem, StringProperty(payload, "item_id"));

        if (IsTerminal(type) && TryProperty(payload, "response", out var response) &&
            TryProperty(response, "output", out var output) && output.ValueKind == JsonValueKind.Array)
        {
            var index = 0;
            foreach (var terminalItem in output.EnumerateArray())
            {
                if (!CanWrite()) break;
                RawIdentity(prefix + " part=terminal-item", index++, terminalItem, true);
            }
        }

        return IsTerminal(type);
    }

    internal void RawFrameMarker(int stream, int number, string header, string type) =>
        Event($"side=raw stream={stream} n={number} event={type} sse={header}");

    private void RawIdentity(string prefix, int? slot, JsonElement item, bool hasItem, string? itemId = null)
    {
        var kind = hasItem ? ItemKind(StringProperty(item, "type")) : "missing";
        Identity(prefix, slot, kind, hasItem ? StringProperty(item, "id") : itemId,
                 kind == "function_call" ? StringProperty(item, "call_id") : null,
                 kind == "function_call" ? StringProperty(item, "name") : null);
    }

#pragma warning disable OPENAI001
    internal void ObserveSdk(ChatResponseUpdate update)
    {
        var number = ++_sdkUpdate;
        if (!CanWrite()) return;
        try
        {
            (string Type, int? Slot, ResponseItem? Item, string? ItemId) metadata = update.RawRepresentation switch
            {
                StreamingResponseOutputItemAddedUpdate added => ("response.output_item.added", (int?)added.OutputIndex, added.Item, null),
                StreamingResponseOutputItemDoneUpdate done => ("response.output_item.done", (int?)done.OutputIndex, done.Item, null),
                StreamingResponseFunctionCallArgumentsDeltaUpdate delta => ("response.function_call_arguments.delta", (int?)delta.OutputIndex, null, delta.ItemId),
                StreamingResponseFunctionCallArgumentsDoneUpdate done => ("response.function_call_arguments.done", (int?)done.OutputIndex, null, done.ItemId),
                StreamingResponseOutputTextDeltaUpdate delta => ("response.output_text.delta", (int?)delta.OutputIndex, null, delta.ItemId),
                StreamingResponseCompletedUpdate => ("response.completed", null, null, null),
                StreamingResponseIncompleteUpdate => ("response.incomplete", null, null, null),
                StreamingResponseFailedUpdate => ("response.failed", null, null, null),
                StreamingResponseCreatedUpdate => ("response.created", null, null, null),
                StreamingResponseInProgressUpdate => ("response.in_progress", null, null, null),
                StreamingResponseQueuedUpdate => ("response.queued", null, null, null),
                StreamingResponseErrorUpdate => ("error", null, null, null),
                null => ("missing", null, null, null),
                _ => ("unknown", null, null, null)
            };
            var (type, slot, item, itemId) = metadata;
            var prefix = $"side=sdk n={number} event={type}";
            var hasMappedCall = update.Contents.Any(content => content is FunctionCallContent);
            SdkIdentity($"{prefix} mapped={(hasMappedCall ? "yes" : "no")}", slot, item, itemId);
            foreach (var content in update.Contents.OfType<FunctionCallContent>())
            {
                if (!CanWrite()) break;
                Identity(prefix + " part=function-call-content", slot, "function_call", null, content.CallId, content.Name);
            }

            var terminal = update.RawRepresentation switch
            {
                StreamingResponseCompletedUpdate completed => completed.Response,
                StreamingResponseIncompleteUpdate incomplete => incomplete.Response,
                StreamingResponseFailedUpdate failed => failed.Response,
                _ => null
            };
            if (terminal is null) return;
            var output = terminal.OutputItems;
            for (var index = 0; index < output.Count && CanWrite(); index++)
                SdkIdentity(prefix + " part=terminal-item", index, output[index]);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException and not StackOverflowException)
        {
            Write("side=sdk event=capture-incomplete-observer");
        }
    }

    private void SdkIdentity(string prefix, int? slot, ResponseItem? item, string? itemId = null)
    {
        var kind = item switch
        {
            FunctionCallResponseItem => "function_call",
            MessageResponseItem => "message",
            ReasoningResponseItem => "reasoning",
            null => "missing",
            _ => "unknown"
        };
        var function = item as FunctionCallResponseItem;
        Identity(prefix, slot, kind, item?.Id ?? itemId, function?.CallId, function?.FunctionName);
    }
#pragma warning restore OPENAI001

    private void Identity(string prefix, int? slot, string kind, string? itemId, string? callId, string? tool) =>
        Event($"{prefix} slot={Slot(slot)} kind={kind} item={Alias(itemId)} call={Alias(callId)} tool={Alias(tool)}");

    private string Alias(string? value)
    {
        if (value is null) return "missing";
        if (value.Length == 0) return "empty";
        if (value.Length > 1_024) return "over-limit";

        Span<byte> digest = stackalloc byte[32];
        HMACSHA256.HashData(_key, Encoding.UTF8.GetBytes(value), digest);
        return Convert.ToHexString(digest[..16]);
    }

    private static string Slot(int? slot) => slot?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "missing";

    private void Event(string detail)
    {
        var rows = Interlocked.Increment(ref _eventRows);
        if (rows <= MaximumEventRows) Write(detail);
        else if (rows == MaximumEventRows + 1) Write("side=check event=capture-incomplete-row-limit");
    }

    private bool CanWrite()
    {
        if (Volatile.Read(ref _eventRows) < MaximumEventRows) return true;
        Event(string.Empty);
        return false;
    }

    private void Write(string detail) => ModelRequestDiagnosticLog.Event(IsChat ? "chat-stream" : Category, $"{_scope} {detail}");

    internal static string EventType(string? type) => type switch
    {
        "response.created" or "response.queued" or "response.in_progress" or "response.completed" or
        "response.failed" or "response.incomplete" or "error" or "response.output_item.added" or
        "response.output_item.done" or "response.function_call_arguments.delta" or
        "response.function_call_arguments.done" or "response.output_text.delta" => type,
        null => "missing",
        _ => "unknown"
    };

    private static bool IsTerminal(string type) =>
        type is "response.completed" or "response.failed" or "response.incomplete" or "error";

    private static string ItemKind(string? kind) => kind switch
    {
        "function_call" or "message" or "reasoning" => kind,
        null => "missing",
        _ => "unknown"
    };

    private static bool TryProperty(JsonElement element, string property, out JsonElement value)
    {
        value = default;
        return element.ValueKind == JsonValueKind.Object && element.TryGetProperty(property, out value);
    }

    private static string? StringProperty(JsonElement element, string property) =>
        TryProperty(element, property, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private static int? IntProperty(JsonElement element, string property) =>
        TryProperty(element, property, out var value) && value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var number)
            ? number
            : null;
}
#endif
