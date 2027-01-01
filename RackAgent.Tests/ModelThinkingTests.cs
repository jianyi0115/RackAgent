using System.ClientModel.Primitives;
using Microsoft.Extensions.AI;
using ChatCompletionOptions = OpenAI.Chat.ChatCompletionOptions;
using RackAgent.Models;
using RackAgent.Services;
using Xunit;

namespace RackAgent.Tests;

public sealed class ModelThinkingTests
{
    private static ModelProviderConfig DeepSeekProvider => new()
    {
        Id = "legacy",
        Name = "默认",
        Kind = ProviderKinds.OpenAiCompatible,
        BaseUrl = "https://api.deepseek.com/v1",
        Models = { new ModelConfig { Id = "deepseek-flash" } },
    };

    private static ModelProviderConfig OpenAiProvider => new()
    {
        Id = "openai",
        Name = "OpenAI",
        Kind = ProviderKinds.OpenAiCompatible,
        BaseUrl = "https://api.openai.com/v1",
        Models = { new ModelConfig { Id = "o3-mini" } },
    };

    private static string SerializeRaw(ChatOptions? options)
    {
        Assert.NotNull(options);
        Assert.NotNull(options!.RawRepresentationFactory);
        var raw = options.RawRepresentationFactory!(null!);
        var completion = Assert.IsType<ChatCompletionOptions>(raw);
        return ModelReaderWriter.Write(completion).ToString();
    }

    [Fact]
    public void Apply_DeepSeek_SetsDisabledOrEnabledThinkingInRawBody()
    {
        var provider = DeepSeekProvider;
        var model = provider.Models[0];

        var disabled = ModelThinking.Apply(null, provider, model, thinkingEnabled: false);
        var disabledJson = SerializeRaw(disabled);
        Assert.Contains("\"thinking\":{\"type\":\"disabled\"}", disabledJson);

        var enabled = ModelThinking.Apply(null, provider, model, thinkingEnabled: true);
        var enabledJson = SerializeRaw(enabled);
        Assert.Contains("\"thinking\":{\"type\":\"enabled\"}", enabledJson);
    }

    [Fact]
    public void Apply_DeepSeek_DoesNotMutateCallerOptions_AndPreservesExistingFactory()
    {
        var provider = DeepSeekProvider;
        var model = provider.Models[0];
        var original = new ChatOptions { Instructions = "SYS", MaxOutputTokens = 300 };

        var applied = ModelThinking.Apply(original, provider, model, thinkingEnabled: false);

        Assert.Null(original.RawRepresentationFactory);
        Assert.Equal("SYS", applied!.Instructions);
        Assert.Equal(300, applied.MaxOutputTokens);
        Assert.NotNull(applied.RawRepresentationFactory);
        Assert.Contains("\"thinking\":{\"type\":\"disabled\"}", SerializeRaw(applied));
    }

    [Fact]
    public void Apply_ReasoningModel_SetsReasoningEffort_NonReasoningUnaffected()
    {
        var openAi = OpenAiProvider;
        var reasoningModel = openAi.Models[0];
        var disabled = ModelThinking.Apply(new ChatOptions(), openAi, reasoningModel, thinkingEnabled: false);
        Assert.Equal(ReasoningEffort.None, disabled!.Reasoning!.Effort);
        var enabled = ModelThinking.Apply(new ChatOptions(), openAi, reasoningModel, thinkingEnabled: true);
        Assert.Equal(ReasoningEffort.Medium, enabled!.Reasoning!.Effort);

        var nonReasoningProvider = new ModelProviderConfig
        {
            Id = "p",
            Name = "P",
            BaseUrl = "https://api.openai.com/v1",
            Models = { new ModelConfig { Id = "gpt-4o-mini" } },
        };
        var options = new ChatOptions();
        Assert.Same(options, ModelThinking.Apply(options, nonReasoningProvider, nonReasoningProvider.Models[0], false));
        Assert.Null(ModelThinking.Apply(null, nonReasoningProvider, nonReasoningProvider.Models[0], true));
    }

    [Fact]
    public async Task ThinkingChatClient_AppliesToResponseAndStreaming()
    {
        var inner = new FakeChatClient();
        var provider = DeepSeekProvider;
        var model = provider.Models[0];
        using var client = new ThinkingChatClient(inner, provider, model, thinkingEnabled: false);

        await client.GetResponseAsync(new[] { new ChatMessage(ChatRole.User, "hi") });
        Assert.Contains("\"thinking\":{\"type\":\"disabled\"}", SerializeRaw(inner.RequestOptions.Last()));

        await foreach (var _ in client.GetStreamingResponseAsync(new[] { new ChatMessage(ChatRole.User, "hi") }))
        {
        }

        Assert.Contains("\"thinking\":{\"type\":\"disabled\"}", SerializeRaw(inner.StreamingOptions.Last()));
    }

    [Fact]
    public void IsDeepSeekProvider_DetectsUrlNameAndModel()
    {
        Assert.True(ModelThinking.IsDeepSeekProvider(DeepSeekProvider, DeepSeekProvider.Models[0]));
        var urlOnly = new ModelProviderConfig
        {
            Id = "p",
            Name = "P",
            BaseUrl = "https://api.deepseek.com/v1",
            Models = { new ModelConfig { Id = "m" } },
        };
        Assert.True(ModelThinking.IsDeepSeekProvider(urlOnly, urlOnly.Models[0]));
        Assert.False(ModelThinking.IsDeepSeekProvider(OpenAiProvider, OpenAiProvider.Models[0]));
    }
}
