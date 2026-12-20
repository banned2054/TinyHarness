#if DEBUG
using OpenAI.Chat;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace TinyHarness.Core.Services.ChatCompletions;

internal sealed partial class ResponsesStreamTrace
{
    internal bool IsChat { get; }

    private readonly long _started = Stopwatch.GetTimestamp();
    private readonly Dictionary<int, ChatSlot> _slots = [];
    private bool _chatClosed;
    private bool _chatIncomplete;
    private bool _chatTerminal;

    /// <summary>
    ///     <para>按工具索引比较两侧解码后的参数字节，不保留正文。</para>
    ///     <para>Compares decoded argument bytes by tool index without retaining content.</para>
    /// </summary>
    private sealed class ChatSlot(byte[] key)
    {
        internal readonly ArgumentStream Raw = new();
        internal readonly ArgumentStream Sdk = new();

        internal sealed class ArgumentStream
        {
            internal IncrementalHash? Hash;
            internal long? FirstName;
            internal long? FirstArgument;
            internal long? LastArgument;
            internal int Fragments;
            internal long Bytes;
        }

        internal void Append(bool raw, bool named, bool hasArguments, ReadOnlySpan<byte> bytes, long elapsed)
        {
            var side = raw ? Raw : Sdk;
            if (named) side.FirstName ??= elapsed;
            if (!hasArguments) return;
            side.FirstArgument ??= elapsed;
            side.LastArgument = elapsed;
            side.Fragments++;
            side.Bytes += bytes.Length;
            side.Hash ??= IncrementalHash.CreateHMAC(HashAlgorithmName.SHA256, key);
            side.Hash.AppendData(bytes);
        }
    }

    /// <summary>
    ///     <para>只观察首选项的工具调用，跳过正文、推理和用量。</para>
    ///     <para>Observes first-choice calls only, skipping text, reasoning and usage.</para>
    /// </summary>
    private bool ObserveChatFrame(int stream, int number, JsonElement payload)
    {
        var prefix = $"side=raw stream={stream} n={number}";
        if (number == 1) Event($"{prefix} event=first-frame");
        if (!TryProperty(payload, "choices", out var choices) || choices.ValueKind != JsonValueKind.Array)
        {
            Event($"{prefix} event=unrecognized");
            return false;
        }

        foreach (var choice in choices.EnumerateArray())
        {
            if (IntProperty(choice, "index") is not (null or 0)) continue;
            if (StringProperty(choice, "finish_reason") is not null) Event($"{prefix} event=finish");
            if (!TryProperty(choice, "delta", out var delta)) continue;
            if (!TryProperty(delta, "tool_calls", out var calls) || calls.ValueKind != JsonValueKind.Array)
            {
                if (CanWrite()) Event($"{prefix} event=non-tool-delta");
                continue;
            }

            foreach (var call in calls.EnumerateArray())
            {
                TryProperty(call, "function", out var function);
                var arguments = StringProperty(function, "arguments");
                RecordChatDelta(prefix, true, IntProperty(call, "index") ?? 0, StringProperty(call, "id"),
                                StringProperty(function, "name"), arguments is not null,
                                arguments is null ? ReadOnlyMemory<byte>.Empty : Encoding.UTF8.GetBytes(arguments));
            }
        }
        return false;
    }

    /// <summary>
    ///     <para>在参数反序列化前观察 SDK 增量，诊断失败不影响模型流。</para>
    ///     <para>Observes SDK deltas before deserialization without failing the model stream.</para>
    /// </summary>
    internal void ObserveChatSdk(StreamingChatCompletionUpdate update)
    {
        if (!IsChat) return;
        try
        {
            foreach (var call in update.ToolCallUpdates)
                RecordChatDelta("side=sdk", false, call.Index, call.ToolCallId, call.FunctionName,
                                call.FunctionArgumentsUpdate is not null,
                                call.FunctionArgumentsUpdate?.ToMemory() ?? ReadOnlyMemory<byte>.Empty);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException and not StackOverflowException)
        {
            _chatIncomplete = true;
            Check("capture-incomplete-sdk");
        }
    }

    /// <summary>
    ///     <para>限制索引数量并独立累计两侧数据，逐帧日志限额不影响汇总。</para>
    ///     <para>Bounds slots and accumulates both sides independently of the frame log limit.</para>
    /// </summary>
    private void RecordChatDelta(string prefix, bool raw, int index, string? id, string? name,
                                 bool hasArguments, ReadOnlyMemory<byte> bytes)
    {
        lock (_slots)
        {
            if (_chatClosed) return;
            if (!_slots.TryGetValue(index, out var slot))
            {
                if (_slots.Count >= 128)
                {
                    if (!_chatIncomplete) Check("capture-incomplete-slot-limit");
                    _chatIncomplete = true;
                    return;
                }
                _slots.Add(index, slot = new ChatSlot(_key));
            }
            var elapsed = (long)Stopwatch.GetElapsedTime(_started).TotalMilliseconds;
            slot.Append(raw, !string.IsNullOrEmpty(name), hasArguments, bytes.Span, elapsed);
            if (CanWrite())
                Event($"{prefix} event=tool-delta slot={index} elapsedMs={elapsed} call={Alias(id)} " +
                      $"tool={Alias(name)} arguments={hasArguments} bytes={bytes.Length}");
        }
    }

    /// <summary>
    ///     <para>仅对完整采集的流报告一致性，结束时释放增量摘要。</para>
    ///     <para>Reports equality only for complete captures and releases incremental hashes.</para>
    /// </summary>
    private void FinishChat()
    {
        lock (_slots)
        {
            _chatClosed = true;
            foreach (var (index, slot) in _slots)
            {
                var raw = slot.Raw;
                var sdk = slot.Sdk;
                using var left = raw.Hash;
                using var right = sdk.Hash;
                var result = "incomplete";
                try
                {
                    if (_chatTerminal && !_chatIncomplete)
                    {
                        if (left is null) result = "raw-missing";
                        else if (right is null) result = "sdk-missing";
                        else result = left.GetHashAndReset().AsSpan().SequenceEqual(right.GetHashAndReset())
                            ? "matched"
                            : "different";
                    }
                }
                catch (CryptographicException)
                {
                    result = "unavailable";
                }
                Write($"side=check event=arguments-{result} slot={index} rawBytes={raw.Bytes} sdkBytes={sdk.Bytes} " +
                      $"rawFragments={raw.Fragments} sdkFragments={sdk.Fragments} rawNameMs={raw.FirstName} " +
                      $"sdkNameMs={sdk.FirstName} rawFirstMs={raw.FirstArgument} sdkFirstMs={sdk.FirstArgument} " +
                      $"rawLastMs={raw.LastArgument} sdkLastMs={sdk.LastArgument}");
            }
        }
    }
}
#endif
