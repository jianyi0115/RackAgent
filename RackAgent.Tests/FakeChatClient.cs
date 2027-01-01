using System.Runtime.CompilerServices;
using Microsoft.Extensions.AI;

namespace RackAgent.Tests;

internal sealed class FakeChatClient : IChatClient
{
    public FakeChatClient(Func<IReadOnlyList<ChatMessage>, ChatOptions?, CancellationToken, Task<string>>? handler = null)
    {
        Handler = handler ?? ((_, _, _) => Task.FromResult("answer"));
    }

    public Func<IReadOnlyList<ChatMessage>, ChatOptions?, CancellationToken, Task<string>> Handler { get; set; }

    public List<List<ChatMessage>> Requests { get; } = new();

    public List<ChatOptions?> RequestOptions { get; } = new();

    public async Task<ChatResponse> GetResponseAsync(
        IEnumerable<ChatMessage> messages,
        ChatOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        var list = messages.ToList();
        Requests.Add(list);
        RequestOptions.Add(options);
        var text = await Handler(list, options, cancellationToken).ConfigureAwait(false);
        return new ChatResponse(new ChatMessage(ChatRole.Assistant, text));
    }

    public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
        IEnumerable<ChatMessage> messages,
        ChatOptions? options = null,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        var list = messages.ToList();
        Requests.Add(list);
        RequestOptions.Add(options);
        var text = await Handler(list, options, cancellationToken).ConfigureAwait(false);
        yield return new ChatResponseUpdate(ChatRole.Assistant, text);
    }

    public object? GetService(Type serviceType, object? serviceKey = null) => null;

    public void Dispose()
    {
    }
}
