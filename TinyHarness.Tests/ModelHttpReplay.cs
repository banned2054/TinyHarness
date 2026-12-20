using Microsoft.Extensions.AI;
using OpenAI;
using OpenAI.Chat;
using OpenAI.Responses;
using System.ClientModel;
using System.ClientModel.Primitives;
using System.Net;
using System.Text;
using TinyHarness.Core.Models.Configuration;
using TinyHarness.Core.Services.ChatCompletions;

namespace TinyHarness.Tests;

/// <summary>
///     <para>按请求顺序记录模型正文并返回预设 SSE。</para>
///     <para>Records model request bodies and replays SSE replies in request order.</para>
/// </summary>
internal class ModelHttpReplay(params string[] replies) : HttpMessageHandler
{
    internal List<string> Requests { get; } = [];

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
        Reply(await request.Content!.ReadAsStringAsync(cancellationToken).ConfigureAwait(false));

    protected HttpResponseMessage Reply(string body)
    {
        Requests.Add(body);
        return new HttpResponseMessage(HttpStatusCode.OK) { Content = CreateContent(replies[Requests.Count - 1]) };
    }

    protected virtual HttpContent CreateContent(string reply) => new StringContent(reply, Encoding.UTF8, "text/event-stream");

    internal static MicrosoftAiChatClient CreateClient(
        HttpClient http, ChatApiKind api, string model, string address, string apiKey,
        PipelinePolicy? responsesPolicy = null, bool disableRetries = false)
    {
        var transport = new HttpClientPipelineTransport(http);
        var endpoint = new Uri(address);
        var key = new ApiKeyCredential(apiKey);
        if (api == ChatApiKind.ChatCompletions)
        {
            var chatOptions = new OpenAIClientOptions
            {
                Endpoint = endpoint, Transport = transport,
                RetryPolicy = disableRetries ? new ClientRetryPolicy(0) : ClientRetryPolicy.Default
            };
            if (responsesPolicy is not null) chatOptions.AddPolicy(responsesPolicy, PipelinePosition.PerCall);
            return new MicrosoftAiChatClient(new ChatClient(model, key, chatOptions).AsIChatClient(), api);
        }

#pragma warning disable OPENAI001
        var options = new ResponsesClientOptions
        {
            Endpoint = endpoint, Transport = transport,
            RetryPolicy = disableRetries ? new ClientRetryPolicy(0) : ClientRetryPolicy.Default
        };
        if (responsesPolicy is not null) options.AddPolicy(responsesPolicy, PipelinePosition.PerCall);
        return new MicrosoftAiChatClient(new ResponsesClient(key, options).AsIChatClient(model), api);
#pragma warning restore OPENAI001
    }
}
