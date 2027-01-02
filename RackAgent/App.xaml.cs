using System.Windows;
using System.Windows.Threading;
using RackAgent.KnowledgeQa;
using RackAgent.KnowledgeQa.Ingestion;
using RackAgent.KnowledgeQa.Retrieval;
using RackAgent.Services;
using RackAgent.ViewModels;
using RackAgent.Views;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace RackAgent;

public partial class App : Application
{
    private IHost? _host;
    private Mutex? _singleInstanceMutex;
    private bool _ownsMutex;

    protected override async void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        AppDataPaths.MigrateLegacyIfNeeded();

        _singleInstanceMutex = new Mutex(true, "RackAgent.SingleInstance", out _ownsMutex);
        if (!_ownsMutex)
        {
            MessageBox.Show("RackAgent 已在运行。", "RackAgent", MessageBoxButton.OK, MessageBoxImage.Information);
            Shutdown();
            return;
        }

        DispatcherUnhandledException += OnDispatcherUnhandledException;

        var builder = Host.CreateApplicationBuilder(new HostApplicationBuilderSettings
        {
            Args = e.Args,
            ContentRootPath = AppContext.BaseDirectory,
        });

        builder.Logging.ClearProviders();
        builder.Logging.AddDebug();

        builder.Services.AddSingleton<ISettingsStore, SettingsStore>();
        builder.Services.AddSingleton<IConversationStore, ConversationStore>();
        builder.Services.AddSingleton<IUiStateStore, UiStateStore>();
        builder.Services.AddSingleton<ICredentialStore, DpapiCredentialStore>();
        builder.Services.AddSingleton<IToolSetCatalog, ToolSetCatalog>();
        builder.Services.AddSingleton<IToolSetLoader, ToolSetLoader>();
        builder.Services.AddSingleton<IToolSetRegistry, ToolSetRegistry>();
        builder.Services.AddSingleton<IToolConfirmationService, ToolConfirmationService>();
        builder.Services.AddSingleton<IModelCatalogService, ModelCatalogService>();
        builder.Services.AddSingleton<IChatClientFactory, OpenAICompatibleChatClientFactory>();
        builder.Services.AddSingleton<IChatClientFactory, OpenAIResponsesChatClientFactory>();
        builder.Services.AddSingleton<KnowledgeQaEngine>();
        builder.Services.AddSingleton<KnowledgeQaRuntimeFactory>();
        builder.Services.AddSingleton<IKnowledgeQaIngestor, KnowledgeQaIngestor>();
        builder.Services.AddSingleton<IKnowledgeQaLibrary, KnowledgeQaLibrary>();
        builder.Services.AddSingleton<IKnowledgeQaRetriever, KnowledgeQaRetriever>();
        builder.Services.AddSingleton<IKnowledgeQaMode, FixedPipelineQaMode>();
        builder.Services.AddSingleton<IKnowledgeQaMode, ConversationalQaMode>();
        builder.Services.AddSingleton<IKnowledgeQaMode, ToolCallingQaMode>();
        builder.Services.AddSingleton<KnowledgeQaModeRegistry>();
        builder.Services.AddSingleton<AgentDebugStore>();
        builder.Services.AddSingleton<IAgentFactory, AgentFactory>();
        builder.Services.AddSingleton<IAgentService, AgentService>();
        builder.Services.AddSingleton<IDialogService, DialogService>();
        builder.Services.AddTransient<SettingsViewModel>();
        builder.Services.AddTransient<KnowledgeLibraryViewModel>();
        builder.Services.AddTransient<AgentDebugViewModel>();
        builder.Services.AddSingleton<MainViewModel>();
        builder.Services.AddSingleton<MainWindow>();

        _host = builder.Build();
        await _host.StartAsync();

        var settingsStore = _host.Services.GetRequiredService<ISettingsStore>();
        var settings = settingsStore.Load();

        var qaRuntimeFactory = _host.Services.GetRequiredService<KnowledgeQaRuntimeFactory>();
        qaRuntimeFactory.ApplyOptions(settings.KnowledgeQa);
        if (settings.KnowledgeQa.Enabled)
        {
            try
            {
                var qaLibrary = _host.Services.GetRequiredService<IKnowledgeQaLibrary>();
                if (qaLibrary is KnowledgeQaLibrary library)
                {
                    await library.InitializeAsync();
                }

                qaRuntimeFactory.SetInitializationError(null);
            }
            catch (Exception ex)
            {
                var startupLogger = _host.Services.GetRequiredService<ILoggerFactory>().CreateLogger("RackAgent.Startup");
                startupLogger.LogError(ex, "知识库初始化失败");
                qaRuntimeFactory.SetInitializationError($"知识库初始化失败：{ex.Message}");
            }
        }

        var catalog = _host.Services.GetRequiredService<IToolSetCatalog>();
        var definitions = catalog.Resolve(settings);
        var loader = _host.Services.GetRequiredService<IToolSetLoader>();
        var toolSets = loader.Load(definitions);
        _host.Services.GetRequiredService<IToolSetRegistry>().Load(toolSets);

        var agentService = _host.Services.GetRequiredService<IAgentService>();
        await agentService.ApplySettingsAsync(settings);

        var mainViewModel = _host.Services.GetRequiredService<MainViewModel>();
        await mainViewModel.InitializeAsync();

        _host.Services.GetRequiredService<MainWindow>().Show();
    }

    private void OnDispatcherUnhandledException(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        MessageBox.Show(e.Exception.Message, "发生错误", MessageBoxButton.OK, MessageBoxImage.Error);
        e.Handled = true;
    }

    protected override async void OnExit(ExitEventArgs e)
    {
        if (_host is not null)
        {
            await _host.StopAsync();
            _host.Dispose();
            _host = null;
        }

        if (_ownsMutex)
        {
            _singleInstanceMutex?.ReleaseMutex();
        }

        _singleInstanceMutex?.Dispose();
        base.OnExit(e);
    }
}
