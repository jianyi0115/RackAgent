using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;
using RackAgent.KnowledgeQa;
using RackAgent.KnowledgeQa.Retrieval;
using RackAgent.Models;

namespace RackAgent.Services;

public sealed class KnowledgeQaRuntimeFactory
{
    private readonly KnowledgeQaEngine _engine;
    private readonly ILoggerFactory _loggerFactory;
    private string? _initializationError;

    public KnowledgeQaRuntimeFactory(KnowledgeQaEngine engine, ILoggerFactory loggerFactory)
    {
        _engine = engine;
        _loggerFactory = loggerFactory;
        _engine.Logger ??= loggerFactory.CreateLogger("RackAgent.KnowledgeQa");
    }

    public KnowledgeQaEngine Engine => _engine;

    public void SetInitializationError(string? error) => _initializationError = error;

    public void ApplyOptions(KnowledgeQaOptions options)
    {
        _engine.Options = Map(options);
        _engine.Logger ??= _loggerFactory.CreateLogger("RackAgent.KnowledgeQa");
    }

    public void ConfigureForNormalMode(IChatClient chatClient, AppSettings settings, IChatClient? captionClient = null)
    {
        // 普通模式不做知识库初始化/校验，但把当前默认模型与配置交给知识库窗口的导入/重建使用
        ApplyOptions(settings.KnowledgeQa);
        _engine.ChatClient = chatClient;
        _engine.NavigationChatClient = null;
        _engine.CaptionClient = captionClient;
    }

    public async Task<KnowledgeQaRuntime> CreateAsync(
        IChatClient chatClient,
        IChatClient? navigationChatClient,
        IChatClient? captionClient,
        AppSettings settings,
        CancellationToken cancellationToken = default)
    {
        var options = settings.KnowledgeQa.Clone();
        options.Normalize();
        var validation = options.Validate();
        if (validation is not null)
        {
            throw new InvalidOperationException(validation);
        }

        var initializationError = _initializationError;
        _initializationError = null;
        if (!string.IsNullOrWhiteSpace(initializationError))
        {
            throw new InvalidOperationException(initializationError);
        }

        ApplyOptions(options);
        _engine.ChatClient = chatClient;
        _engine.NavigationChatClient = navigationChatClient;
        _engine.CaptionClient = captionClient;

        var catalog = _engine.CatalogStore.Read();
        await _engine.CreateReindexService()
            .SynchronizeAsync(options.StorageType, catalog.Documents, _engine.JsonRepository, null, cancellationToken)
            .ConfigureAwait(false);

        return new KnowledgeQaRuntime(
            _engine,
            new KnowledgeQaRetriever(_engine),
            _loggerFactory.CreateLogger<KnowledgeQaRuntime>());
    }

    public static KnowledgeQaEngineOptions Map(KnowledgeQaOptions options)
    {
        var clone = options.Clone();
        clone.Normalize();
        return new KnowledgeQaEngineOptions
        {
            StorageType = clone.StorageType,
            TopKChapters = clone.TopKChapters,
            MaxCandidateDocs = clone.MaxCandidateDocs,
            MaxNavigationDepth = clone.MaxNavigationDepth,
            MaxNodesPerLevel = clone.MaxNodesPerLevel,
            RecentTurns = clone.RecentTurns,
            MinImageSide = clone.MinImageSide,
            RenderPageImages = clone.RenderPageImages,
            ModuleFilter = clone.ModuleFilter,
            CaptionModelLabel = !clone.EnableImageCaption
                ? null
                : clone.CaptionModel is { IsEmpty: false }
                    ? $"{clone.CaptionModel.ProviderId}/{clone.CaptionModel.ModelId}"
                    : "default",
        };
    }
}
