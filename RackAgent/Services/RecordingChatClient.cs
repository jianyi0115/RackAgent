using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Text;
using Microsoft.Extensions.AI;
using RackAgent.Diagnostics;

namespace RackAgent.Services;

/// <summary>
/// 透明包装 IChatClient：调试上下文存在时旁路记录每次模型调用的实际 messages/ChatOptions/响应，
/// 不改变调用顺序、流式逐条转发语义以及异常/取消行为。
/// </summary>
public sealed class RecordingChatClient : IChatClient
{
    private readonly IChatClient _inner;

    public RecordingChatClient(IChatClient inner)
    {
        _inner = inner;
    }

    public async Task<ChatResponse> GetResponseAsync(
        IEnumerable<ChatMessage> messages,
        ChatOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        var recorder = AgentDebugContext.Current;
        if (recorder is null)
        {
            return await _inner.GetResponseAsync(messages, options, cancellationToken).ConfigureAwait(false);
        }

        var list = messages as IReadOnlyList<ChatMessage> ?? messages.ToList();
        var call = recorder.BeginModelCall(false, list, options);
        var stopwatch = Stopwatch.StartNew();
        try
        {
            var response = await _inner.GetResponseAsync(list, options, cancellationToken).ConfigureAwait(false);
            stopwatch.Stop();

            var reasoning = new StringBuilder();
            var contents = new List<AIContent>();
            var usage = AgentDebugJson.BuildUsage(response.Usage);
            foreach (var message in response.Messages)
            {
                foreach (var content in message.Contents)
                {
                    switch (content)
                    {
                        case TextContent:
                            break;
                        case TextReasoningContent textReasoning:
                            if (!string.IsNullOrEmpty(textReasoning.Text))
                            {
                                reasoning.Append(textReasoning.Text);
                            }

                            break;
                        case UsageContent usageContent:
                            AgentDebugJson.MergeUsage(ref usage, usageContent.Details);
                            break;
                        case DataContent:
                        case FunctionCallContent:
                        case FunctionResultContent:
                        default:
                            contents.Add(content);
                            break;
                    }
                }
            }

            recorder.CompleteModelCall(
                call,
                response.Text ?? string.Empty,
                reasoning.ToString(),
                contents,
                usage,
                stopwatch.ElapsedMilliseconds,
                firstTokenMs: null,
                error: null,
                cancelled: false);
            return response;
        }
        catch (OperationCanceledException ex)
        {
            stopwatch.Stop();
            recorder.CompleteModelCall(
                call,
                string.Empty,
                reasoningText: null,
                Array.Empty<AIContent>(),
                usage: null,
                stopwatch.ElapsedMilliseconds,
                firstTokenMs: null,
                error: ex.Message,
                cancelled: true);
            throw;
        }
        catch (Exception ex)
        {
            stopwatch.Stop();
            recorder.CompleteModelCall(
                call,
                string.Empty,
                reasoningText: null,
                Array.Empty<AIContent>(),
                usage: null,
                stopwatch.ElapsedMilliseconds,
                firstTokenMs: null,
                error: ex.Message,
                cancelled: false);
            throw;
        }
    }

    public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
        IEnumerable<ChatMessage> messages,
        ChatOptions? options = null,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        var recorder = AgentDebugContext.Current;
        if (recorder is null)
        {
            await foreach (var update in _inner.GetStreamingResponseAsync(messages, options, cancellationToken)
                               .ConfigureAwait(false))
            {
                yield return update;
            }

            yield break;
        }

        var list = messages as IReadOnlyList<ChatMessage> ?? messages.ToList();
        var call = recorder.BeginModelCall(true, list, options);
        var stopwatch = Stopwatch.StartNew();
        var text = new StringBuilder();
        var reasoning = new StringBuilder();
        var contents = new List<AIContent>();
        DebugUsageTrace? usage = null;
        long? firstTokenMs = null;
        string? error = null;
        var cancelled = false;
        IAsyncEnumerator<ChatResponseUpdate>? enumerator = null;

        try
        {
            enumerator = _inner.GetStreamingResponseAsync(list, options, cancellationToken)
                .GetAsyncEnumerator(cancellationToken);
            while (true)
            {
                bool hasNext;
                try
                {
                    hasNext = await enumerator.MoveNextAsync().ConfigureAwait(false);
                }
                catch (OperationCanceledException ex)
                {
                    cancelled = true;
                    error = ex.Message;
                    throw;
                }
                catch (Exception ex)
                {
                    error = ex.Message;
                    throw;
                }

                if (!hasNext)
                {
                    break;
                }

                var update = enumerator.Current;
                try
                {
                    if (!string.IsNullOrEmpty(update.Text))
                    {
                        text.Append(update.Text);
                        firstTokenMs ??= stopwatch.ElapsedMilliseconds;
                    }

                    foreach (var content in update.Contents)
                    {
                        switch (content)
                        {
                            case TextContent:
                                break;
                            case TextReasoningContent textReasoning:
                                if (!string.IsNullOrEmpty(textReasoning.Text))
                                {
                                    reasoning.Append(textReasoning.Text);
                                    firstTokenMs ??= stopwatch.ElapsedMilliseconds;
                                }

                                break;
                            case UsageContent usageContent:
                                AgentDebugJson.MergeUsage(ref usage, usageContent.Details);
                                break;
                            default:
                                if (content is FunctionCallContent or FunctionResultContent)
                                {
                                    firstTokenMs ??= stopwatch.ElapsedMilliseconds;
                                }

                                contents.Add(content);
                                break;
                        }
                    }
                }
                catch
                {
                    // 调试旁路记录失败不影响原始流式输出。
                }

                yield return update;
            }
        }
        finally
        {
            stopwatch.Stop();
            if (enumerator is not null)
            {
                try
                {
                    await enumerator.DisposeAsync().ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    if (error is null && !cancelled)
                    {
                        error = ex.Message;
                    }
                }
            }

            recorder.CompleteModelCall(
                call,
                text.ToString(),
                reasoning.ToString(),
                contents,
                usage,
                stopwatch.ElapsedMilliseconds,
                firstTokenMs,
                error,
                cancelled);
        }
    }

    public object? GetService(Type serviceType, object? serviceKey = null) =>
        _inner.GetService(serviceType, serviceKey);

    public void Dispose() => _inner.Dispose();
}
