using Microsoft.Extensions.AI;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using OpenClaw.Channels;
using OpenClaw.Agent;
using OpenClaw.Agent.Execution;
using OpenClaw.Agent.Goal;
using OpenClaw.Agent.Memory;
using OpenClaw.Agent.Plugins;
using OpenClaw.Agent.Routing;
using OpenClaw.Agent.Tools;
using OpenClaw.Core.Abstractions;
using OpenClaw.Core.ExternalCli;
using OpenClaw.Core.Features;
using OpenClaw.Core.Governance;
using OpenClaw.Core.Memory;
using OpenClaw.Core.Models;
using OpenClaw.Core.Models.Goal;
using OpenClaw.Core.Observability;
using OpenClaw.Core.Pipeline;
using OpenClaw.Core.Plugins;
using OpenClaw.Core.Security;
using OpenClaw.Core.Services;
using OpenClaw.Core.Sessions;
using OpenClaw.Gateway.Bootstrap;
using OpenClaw.Gateway.Extensions;
using OpenClaw.Gateway.Mcp;
using OpenClaw.Gateway.Models;
using OpenClaw.Gateway.Pipeline;
using OpenClaw.Gateway.PromptCaching;
using OpenClaw.Gateway.Routing;
using OpenClaw.Gateway.Workflows;
using OpenClaw.Core.Validation;
using OpenClaw.Core.Loops;
using OpenClaw.PluginKit;
using OpenClaw.Payments.Abstractions;
using OpenClaw.Payments.Core;
using OpenClaw.Payments.StripeLink;
using OpenClaw.Routing.Onnx;
using TickerQ.DependencyInjection;

namespace OpenClaw.Gateway.Composition;

internal static class CoreServicesExtensions
{
    public static IServiceCollection AddOpenClawCoreServices(this IServiceCollection services, GatewayStartupContext startup)
    {
        var config = startup.Config;

        // TickerQ requires IConfiguration. WebApplicationBuilder already registers one,
        // so this is a no-op in production (TryAddSingleton respects existing registrations).
        // Tests that compose services from a bare ServiceCollection rely on this fallback.
        services.TryAddSingleton<IConfiguration>(_ => new ConfigurationBuilder().Build());
        services.AddSingleton(startup);
        services.AddSingleton(config);
        services.AddSingleton(config.Learning);
        services.AddSingleton(config.Governance);
        services.AddSingleton<IToolGovernanceService>(sp => CreateToolGovernanceService(
            config.Governance,
            sp.GetRequiredService<ILogger<HttpSidecarToolGovernanceService>>()));
        services.TryAddEnumerable(ServiceDescriptor.Singleton<ISensitiveDataRedactor, BaselineSecretRedactor>());
        services.AddOpenClawPaymentCore(
            defaultProviderId: config.Payments.Provider,
            environment: config.Payments.Environment,
            secretTtl: TimeSpan.FromMinutes(Math.Max(1, config.Payments.SecretTtlMinutes)),
            allowTestModeWithoutApproval: config.Payments.Policy.AllowTestModeWithoutApproval,
            denyLiveWithoutApprovalService: config.Payments.Policy.DenyLiveWithoutApprovalService,
            maxLiveAmountMinor: config.Payments.Policy.MaxLiveAmountMinor,
            mockProviderId: config.Payments.Mock.ProviderId,
            mockFundingDisplay: config.Payments.Mock.FundingSourceDisplayName,
            idempotencyStoragePath: Path.Join(config.Memory.StoragePath, "payment-idempotency"));
        if (string.Equals(config.Payments.Provider, "stripe-link", StringComparison.OrdinalIgnoreCase))
        {
            services.AddSingleton<ILinkCliCommandRunner, LinkCliProcessRunner>();
            services.AddSingleton<IPaymentProvider>(sp => new StripeLinkPaymentProvider(new StripeLinkOptions
            {
                ProviderId = config.Payments.StripeLink.ProviderId,
                CliPath = config.Payments.StripeLink.CliPath,
                Mode = PaymentEnvironments.Normalize(config.Payments.Environment),
                Timeout = TimeSpan.FromSeconds(Math.Max(1, config.Payments.StripeLink.TimeoutSeconds)),
                WorkingDirectory = config.Payments.StripeLink.WorkingDirectory,
                EnvironmentVariables = config.Payments.StripeLink.EnvironmentVariables
            }, sp.GetRequiredService<ILinkCliCommandRunner>()));
        }
        services.AddSingleton<IPaymentApprovalService, GatewayPaymentApprovalService>();
        services.AddSingleton<IRedactionPipeline>(sp => new RedactionPipeline(sp.GetServices<ISensitiveDataRedactor>()));
        services.AddSingleton<IExternalCliConnectorRegistry, ExternalCliConnectorRegistry>();
        services.AddSingleton<IExternalCliRunner, ExternalCliRunner>();
        services.AddSingleton<ISentinelSubstitutionService>(sp =>
            config.Payments.Enabled
                ? sp.GetRequiredService<PaymentSentinelSubstitutionService>()
                : new NoopSentinelSubstitutionService());
        services.AddSingleton(typeof(AllowlistSemantics), AllowlistPolicy.ParseSemantics(config.Channels.AllowlistSemantics));
        services.AddSingleton(sp =>
            new RecentSendersStore(config.Memory.StoragePath, sp.GetRequiredService<ILogger<RecentSendersStore>>()));
        services.AddSingleton(sp =>
            new AllowlistManager(config.Memory.StoragePath, sp.GetRequiredService<ILogger<AllowlistManager>>()));

        services.AddHostedService<RegressionCaptureWorker>();
        if (config.Learning.HarnessIdentityEnabled)
        {
            services.AddSingleton<IHarnessSnapshotStore>(_ =>
                new FileHarnessSnapshotStore(Path.Join(config.Memory.StoragePath, "harness-snapshots")));
            services.AddSingleton<HarnessSnapshotPersistenceSink>();
            services.AddSingleton<IHarnessSnapshotSink>(sp => sp.GetRequiredService<HarnessSnapshotPersistenceSink>());
            services.AddHostedService(sp => sp.GetRequiredService<HarnessSnapshotPersistenceSink>());
        }
        var archiveEnabled = config.Learning.HarnessIdentityEnabled && config.Learning.HarnessEvidenceArchiveEnabled;
        var archivePath = Path.Join(config.Memory.StoragePath, "harness-archive");
        // Retain the cleanup worker for data written before either feature flag was disabled.
        if (archiveEnabled || Directory.Exists(archivePath))
        {
            services.AddSingleton(sp =>
            {
                var webRoot = sp.GetRequiredService<IWebHostEnvironment>().WebRootPath;
                var dashboardRoot = Path.Combine(AppContext.BaseDirectory, "wwwroot", "dashboard");
                var servedRoots = string.IsNullOrEmpty(webRoot) ? new[] { dashboardRoot } : [webRoot, dashboardRoot];
                return new HarnessEvidenceArchiveStore(archivePath, servedRoots: servedRoots,
                    logger: sp.GetRequiredService<ILogger<HarnessEvidenceArchiveStore>>());
            });
            if (archiveEnabled)
                services.AddSingleton<HarnessEvidenceArchiveService>();
            if (archiveEnabled && config.Learning.HarnessAnalyzerEnabled)
                services.AddSingleton<HarnessLessonService>();
            services.AddHostedService<HarnessEvidenceRetentionWorker>();
        }

        services.AddSingleton<RuntimeMetrics>();
        services.AddSingleton<IMemoryStore>(sp => CreateMemoryStore(
            startup,
            config,
            sp.GetRequiredService<RuntimeMetrics>(),
            sp.GetRequiredService<ILoggerFactory>().CreateLogger("MemoryStore"),
            sp.GetRequiredService<IRedactionPipeline>(),
            ResolveStartupCancellationToken(sp),
            ResolveBlockedPluginIds(sp)));
        services.AddSingleton<IStructuredMemoryProvider>(sp =>
            new FractalMemoryMcpProvider(
                config,
                startup.WorkspacePath,
                sp.GetRequiredService<ILogger<FractalMemoryMcpProvider>>()));
        services.AddSingleton<ContextBudgetPlanner>();
        services.AddSingleton<ISessionAdminStore>(sp =>
        {
            var memory = sp.GetRequiredService<IMemoryStore>();
            return memory as ISessionAdminStore
                ?? throw new InvalidOperationException($"{memory.GetType().Name} must implement ISessionAdminStore.");
        });
        services.AddSingleton<ISessionSearchStore>(sp =>
        {
            var memory = sp.GetRequiredService<IMemoryStore>();
            return memory as ISessionSearchStore ?? EmptySessionSearchStore.Instance;
        });
        AddFeatureStores(services, config);
        services.AddSingleton<ProviderUsageTracker>();
        services.AddSingleton(sp => new TurnTokenUsageAuditLog(
            Path.Combine(Path.GetFullPath(config.Memory.StoragePath), "audit", "turn-token-usage.jsonl"),
            sp.GetRequiredService<ILogger<TurnTokenUsageAuditLog>>(),
            auditQueueCapacity: 4096));
        services.AddSingleton<ITurnTokenUsageObserver>(sp =>
            new CompositeTurnTokenUsageObserver([
                new ProviderUsageTurnTokenUsageObserver(sp.GetRequiredService<ProviderUsageTracker>()),
                sp.GetRequiredService<TurnTokenUsageAuditLog>()
            ],
            sp.GetRequiredService<ILogger<CompositeTurnTokenUsageObserver>>()));
        services.AddSingleton<ToolUsageTracker>();
        services.AddSingleton<ProviderSmokeRegistry>();
        services.AddSingleton<StartupNoticeCollector>();
        services.AddSingleton<IStartupNoticeSink>(sp => sp.GetRequiredService<StartupNoticeCollector>());
        services.AddSingleton(sp => new SetupVerificationSnapshotStore(config.Memory.StoragePath));
        services.AddSingleton(sp => new ToolAuditLog(
            Path.Combine(Path.GetFullPath(config.Memory.StoragePath), "audit", "tool-audit.jsonl"),
            sp.GetRequiredService<ILogger<ToolAuditLog>>()));
        services.AddSingleton<LlmProviderRegistry>();
        services.AddSingleton<ConfiguredModelProfileRegistry>();
        services.AddSingleton<IModelProfileRegistry>(sp => sp.GetRequiredService<ConfiguredModelProfileRegistry>());
        services.AddSingleton<IModelSelectionPolicy, DefaultModelSelectionPolicy>();
        services.AddDynamicTurnRouting(config.DynamicTurnRouting, config.Memory.StoragePath);
        services.AddSingleton<ModelEvaluationRunner>();
        services.AddSingleton<PromptCacheTraceWriter>();
        services.AddSingleton<PromptCacheCoordinator>();
        services.AddSingleton<PromptCacheWarmRegistry>();
        services.AddSingleton<ProviderPolicyService>(sp =>
            new ProviderPolicyService(
                config.Memory.StoragePath,
                sp.GetRequiredService<ILogger<ProviderPolicyService>>()));
        services.AddSingleton<SessionMetadataStore>(sp =>
            new SessionMetadataStore(
                config.Memory.StoragePath,
                sp.GetRequiredService<ILogger<SessionMetadataStore>>()));
        services.AddSingleton(sp => new MediaCacheStore(config.Multimodal.MediaCachePath));
        services.AddSingleton<GeminiMultimodalService>();
        services.AddSingleton<GeminiAudioTranscriptionProvider>();
        services.AddSingleton<IAudioTranscriptionProvider>(sp => sp.GetRequiredService<GeminiAudioTranscriptionProvider>());
        services.AddSingleton<AudioTranscriptionService>();
        services.AddSingleton<VideoFrameExtractionService>();
        services.AddSingleton<IVideoFrameExtractionService>(sp => sp.GetRequiredService<VideoFrameExtractionService>());
        services.AddSingleton<GeminiLiveProxyService>();
        services.AddSingleton<ILiveSessionProvider>(sp => sp.GetRequiredService<GeminiLiveProxyService>());
        services.AddSingleton<GeminiTextToSpeechProvider>();
        services.AddSingleton<ITextToSpeechProvider>(sp => sp.GetRequiredService<GeminiTextToSpeechProvider>());
        services.AddSingleton<ElevenLabsTextToSpeechProvider>();
        services.AddSingleton<ITextToSpeechProvider>(sp => sp.GetRequiredService<ElevenLabsTextToSpeechProvider>());
        services.AddSingleton<TextToSpeechService>();
        services.AddSingleton<LiveSessionService>();
        services.AddSingleton<ToolPresetResolver>();
        services.AddSingleton<IToolPresetResolver>(sp => sp.GetRequiredService<ToolPresetResolver>());
        services.AddSingleton(sp =>
            new ToolExecutionRouter(
                config,
                sp.GetService<IToolSandbox>(),
                sp.GetRequiredService<ILoggerFactory>().CreateLogger<ToolExecutionRouter>()));
        services.AddSingleton<ExecutionProcessService>(sp =>
        {
            var svc = new ExecutionProcessService(
                sp.GetRequiredService<ToolExecutionRouter>(),
                sp.GetService<ILoggerFactory>()?.CreateLogger<ExecutionProcessService>(),
                sp.GetService<RuntimeMetrics>());
            var eventStore = sp.GetService<RuntimeEventStore>();
            if (eventStore is not null)
            {
                svc.OnRuntimeEvent = (component, action, summary) =>
                    eventStore.Append(new RuntimeEventEntry
                    {
                        Id = $"evt_{Guid.NewGuid():N}"[..20],
                        Component = component,
                        Action = action,
                        Summary = summary,
                        Severity = action is "failed" or "timed_out" ? "warning" : "info"
                    });
            }

            return svc;
        });
        services.AddSingleton<HeartbeatService>();
        services.TryAddSingleton<GatewayRuntimeHolder>();
        services.AddSingleton<RuntimePulseService>();
        services.AddHostedService(sp => sp.GetRequiredService<RuntimePulseService>());
        services.AddTickerQ();
        services.AddSingleton<CronSchedulerTickerFunction>();

        // Loop scheduling
        services.AddSingleton<ClawLoopScheduler>();
        services.AddSingleton<ILoopControlService>(sp => sp.GetRequiredService<ClawLoopScheduler>());
        services.AddSingleton<LoopTerminationDetector>();
        services.AddSingleton<IAgentLoopDispatcher, GatewayAgentLoopDispatcher>();
        services.AddSingleton<AgentLoopJob>();
        services.AddHostedService(sp => sp.GetRequiredService<AgentLoopJob>());
        services.AddSingleton<AutomationRunCoordinator>();
        services.AddSingleton<IAutomationRunDispatcher>(sp => sp.GetRequiredService<AutomationRunCoordinator>());
        services.AddSingleton<GatewayAutomationService>();
        services.AddSingleton<HarnessCandidateValidationService>();
        services.AddSingleton<HarnessDeploymentService>();
        services.AddSingleton<LearningService>();
        services.AddSingleton<HarnessContractService>();
        services.AddSingleton<EvidenceBundleService>();
        services.AddSingleton<GovernanceLedgerService>();

        // Goal system
        services.AddSingleton<IGoalService>(sp =>
        {
            var startupContext = sp.GetRequiredService<GatewayStartupContext>();
            var logger = sp.GetRequiredService<ILogger<InMemoryGoalService>>();
            var storagePath = startupContext.Config.Memory.StoragePath;
            var historyPath = !string.IsNullOrWhiteSpace(storagePath)
                ? Path.Join(Path.GetFullPath(storagePath), "goal-history.jsonl")
                : null;
            return new InMemoryGoalService(logger, historyPath,
                string.IsNullOrWhiteSpace(storagePath) ? null : Path.Join(Path.GetFullPath(storagePath), "goals"));
        });
        services.AddSingleton<ITool, GetGoalTool>();
        services.AddSingleton<ITool, CreateGoalTool>();
        services.AddSingleton<ITool, UpdateGoalTool>();
        services.AddSingleton<ITool, LoopControlTool>();

        services.AddSingleton<SharedHarnessStateService>();
        services.AddSingleton<CodebaseHarnessMapService>();
        services.AddSingleton<PlanExecuteVerifyService>();
        services.AddSingleton<IPlanExecuteVerifyOrchestrator>(sp => sp.GetRequiredService<PlanExecuteVerifyService>());
        services.AddSingleton<AgentWorkflowRegistry>();
        services.AddSingleton<ICronJobSource, GatewayCronJobSource>();
        services.AddSingleton<ActorRateLimitService>(sp =>
            new ActorRateLimitService(
                config.Memory.StoragePath,
                sp.GetRequiredService<ILogger<ActorRateLimitService>>()));
        services.AddSingleton(sp =>
            new SessionManager(
                sp.GetRequiredService<IMemoryStore>(),
                config,
                sp.GetRequiredService<ILoggerFactory>().CreateLogger("SessionManager"),
                sp.GetRequiredService<RuntimeMetrics>()));
        services.AddSingleton(sp => new MemoryRetentionSweeperService(
            config,
            sp.GetRequiredService<SessionManager>(),
            sp.GetRequiredService<IMemoryStore>(),
            sp.GetRequiredService<RuntimeMetrics>(),
            sp.GetRequiredService<ILogger<MemoryRetentionSweeperService>>(),
            sp.GetRequiredService<SessionMetadataStore>().GetAll));
        services.AddSingleton<IMemoryRetentionCoordinator>(sp => sp.GetRequiredService<MemoryRetentionSweeperService>());
        services.AddHostedService(sp => sp.GetRequiredService<MemoryRetentionSweeperService>());
        services.AddSingleton<MessagePipeline>();
        services.AddSingleton<Background.BackgroundExecutionLimiter>();
        services.AddSingleton(sp =>
            new CronScheduler(
                sp.GetRequiredService<ICronJobSource>(),
                sp.GetRequiredService<ILogger<CronScheduler>>(),
                sp.GetRequiredService<IStartupNoticeSink>(),
                sp.GetRequiredService<MessagePipeline>().InboundWriter,
                sp.GetRequiredService<IAutomationRunDispatcher>()));
        services.AddSingleton<CronSchedulerStartupService>();
        services.AddHostedService(sp => sp.GetRequiredService<CronSchedulerStartupService>());
        services.AddSingleton(new WebSocketChannel(config.WebSocket));
        services.AddSingleton<CanvasCommandBroker>();
        services.AddSingleton<GatewayRuntimeShutdownCoordinator>();
        services.AddHostedService(sp => sp.GetRequiredService<GatewayRuntimeShutdownCoordinator>());
        services.AddSingleton<ChatCommandProcessor>();
        services.AddSingleton<SessionAbortRegistry>();
        services.AddSingleton(sp =>
            new McpConfigStore(
                config.Memory.StoragePath,
                sp.GetRequiredService<ILogger<McpConfigStore>>()));
        services.AddSingleton<McpWatcherHolder>();
        services.AddSingleton(sp => new MediaCacheStore(config.Multimodal.MediaCachePath));
        services.AddSingleton<GatewayLlmExecutionService>();
        services.AddSingleton<PromptCacheWarmService>();
        services.AddHostedService(sp => sp.GetRequiredService<PromptCacheWarmService>());
        services.AddSingleton<SqliteEmbeddingBackfillService>();
        services.AddHostedService(sp => sp.GetRequiredService<SqliteEmbeddingBackfillService>());
        services.AddSingleton<IAgentRuntimeFactory, NativeAgentRuntimeFactory>();

        return services;
    }

    private static void AddFeatureStores(IServiceCollection services, GatewayConfig config)
    {
        services.AddSingleton<FileHarnessContractStore>(_ => new FileHarnessContractStore(config.Memory.StoragePath));
        services.AddSingleton<IHarnessContractStore>(sp => sp.GetRequiredService<FileHarnessContractStore>());
        services.AddSingleton<FileEvidenceBundleStore>(_ => new FileEvidenceBundleStore(config.Memory.StoragePath));
        services.AddSingleton<IEvidenceBundleStore>(sp => sp.GetRequiredService<FileEvidenceBundleStore>());
        services.AddSingleton<FileGovernanceLedgerStore>(_ => new FileGovernanceLedgerStore(config.Memory.StoragePath));
        services.AddSingleton<IGovernanceLedgerStore>(sp => sp.GetRequiredService<FileGovernanceLedgerStore>());
        services.AddSingleton<FileSharedHarnessStateStore>(_ => new FileSharedHarnessStateStore(config.Memory.StoragePath));
        services.AddSingleton<ISharedHarnessStateStore>(sp => sp.GetRequiredService<FileSharedHarnessStateStore>());

        if (string.Equals(config.Memory.Provider, "sqlite", StringComparison.OrdinalIgnoreCase))
        {
            services.AddSingleton<SqliteFeatureStore>(_ => new SqliteFeatureStore(ResolveSqliteDbPath(config)));
            services.AddSingleton<IAutomationStore>(sp => sp.GetRequiredService<SqliteFeatureStore>());
            services.AddSingleton<IUserProfileStore>(sp => sp.GetRequiredService<SqliteFeatureStore>());
            services.AddSingleton<ILearningProposalStore>(sp => sp.GetRequiredService<SqliteFeatureStore>());
            services.AddSingleton<IConnectedAccountStore>(sp => sp.GetRequiredService<SqliteFeatureStore>());
            services.AddSingleton<IBackendSessionStore>(sp => sp.GetRequiredService<SqliteFeatureStore>());
            return;
        }

        services.AddSingleton<FileFeatureStore>(_ => new FileFeatureStore(config.Memory.StoragePath));
        services.AddSingleton<IAutomationStore>(sp => sp.GetRequiredService<FileFeatureStore>());
        services.AddSingleton<IUserProfileStore>(sp => sp.GetRequiredService<FileFeatureStore>());
        services.AddSingleton<ILearningProposalStore>(sp => sp.GetRequiredService<FileFeatureStore>());
        services.AddSingleton<IConnectedAccountStore>(sp => sp.GetRequiredService<FileFeatureStore>());
        services.AddSingleton<IBackendSessionStore>(sp => sp.GetRequiredService<FileFeatureStore>());
    }

    private static string ResolveSqliteDbPath(GatewayConfig config)
    {
        var dbPath = config.Memory.Sqlite.DbPath;
        if (!Path.IsPathRooted(dbPath))
        {
            if (dbPath.Contains(Path.DirectorySeparatorChar) || dbPath.Contains(Path.AltDirectorySeparatorChar))
                dbPath = Path.Combine(Directory.GetCurrentDirectory(), dbPath);
            else
                dbPath = Path.Combine(config.Memory.StoragePath, dbPath);
        }

        return Path.GetFullPath(dbPath);
    }

    private static IMemoryStore CreateMemoryStore(
        GatewayStartupContext startup,
        GatewayConfig config,
        RuntimeMetrics metrics,
        ILogger logger,
        IRedactionPipeline redaction,
        CancellationToken startupCancellationToken,
        IReadOnlyCollection<string> blockedPluginIds)
    {
        if (string.Equals(config.Memory.Provider, "mempalace", StringComparison.OrdinalIgnoreCase))
            return CreateDynamicNativeMemoryStore(startup, config, metrics, logger, startupCancellationToken, blockedPluginIds);

        if (string.Equals(config.Memory.Provider, "sqlite", StringComparison.OrdinalIgnoreCase))
        {
            var sqliteConfig = config.Memory.Sqlite;
            IEmbeddingGenerator<string, Embedding<float>>? embeddingGen = null;
            if (sqliteConfig.EnableVectors && !string.IsNullOrWhiteSpace(sqliteConfig.EmbeddingModel))
            {
                embeddingGen = LlmClientFactory.CreateEmbeddingGenerator(config.Llm, sqliteConfig.EmbeddingModel);
            }

            var store = new SqliteMemoryStore(
                ResolveSqliteDbPath(config),
                sqliteConfig.EnableFts,
                embeddingGenerator: embeddingGen,
                enableVectors: sqliteConfig.EnableVectors,
                redaction: redaction);

            return store;
        }

        return new FileMemoryStore(
            config.Memory.StoragePath,
            config.Memory.MaxCachedSessions ?? config.MaxConcurrentSessions,
            metrics: metrics,
            redaction: redaction);
    }

    private static IMemoryStore CreateDynamicNativeMemoryStore(
        GatewayStartupContext startup,
        GatewayConfig config,
        RuntimeMetrics metrics,
        ILogger logger,
        CancellationToken startupCancellationToken,
        IReadOnlyCollection<string> blockedPluginIds)
    {
        if (!config.Plugins.DynamicNative.Enabled)
        {
            throw new InvalidOperationException(
                "Memory.Provider 'mempalace' is provided by a JIT-only dynamic native plugin. " +
                "Enable OpenClaw:Plugins:DynamicNative:Enabled and load the OpenClaw.Plugins.Mempalace native plugin, or choose 'file' or 'sqlite'.");
        }

        var host = new NativeDynamicPluginHost(config.Plugins.DynamicNative, startup.RuntimeState, logger, blockedPluginIds);
        try
        {
            var providers = host.LoadMemoryProvidersAsync(startup.WorkspacePath, startupCancellationToken)
                .GetAwaiter()
                .GetResult();
            var provider = providers.FirstOrDefault(item => string.Equals(item.ProviderId, config.Memory.Provider, StringComparison.OrdinalIgnoreCase));
            if (provider.Factory is null)
            {
                throw new InvalidOperationException(
                    "Memory.Provider 'mempalace' was requested, but no dynamic native memory provider registered 'mempalace'. " +
                    "Load the OpenClaw.Plugins.Mempalace native plugin via OpenClaw:Plugins:DynamicNative:Load:Paths.");
            }

            var memoryStore = provider.Factory(new NativeDynamicMemoryProviderContext
            {
                PluginId = provider.PluginId,
                ProviderId = provider.ProviderId,
                Config = provider.Config,
                GatewayConfig = config,
                Metrics = metrics,
                Logger = logger
            });

            startup.NativeDynamicPluginHost = host;
            return memoryStore;
        }
        catch
        {
            DisposeNativeDynamicPluginHostOnStartupFailure(host, logger);
            throw;
        }
    }

    private static void DisposeNativeDynamicPluginHostOnStartupFailure(NativeDynamicPluginHost host, ILogger logger)
    {
        try
        {
            host.DisposeAsync().AsTask().GetAwaiter().GetResult();
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Failed to dispose dynamic native plugin host after memory provider startup failure");
        }
    }

    private static CancellationToken ResolveStartupCancellationToken(IServiceProvider services)
        => services.GetService<IHostApplicationLifetime>()?.ApplicationStopping ?? CancellationToken.None;

    private static IReadOnlyCollection<string> ResolveBlockedPluginIds(IServiceProvider services)
        => services.GetService<PluginHealthService>()?.GetBlockedPluginIds() ?? [];

    private static IToolGovernanceService CreateToolGovernanceService(
        ToolGovernanceConfig config,
        ILogger<HttpSidecarToolGovernanceService> logger)
    {
        if (!config.Enabled ||
            string.Equals(config.Provider, ToolGovernanceProviders.None, StringComparison.OrdinalIgnoreCase))
        {
            return new NoopToolGovernanceService();
        }

        if (!string.Equals(config.Provider, ToolGovernanceProviders.HttpSidecar, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException($"Unsupported governance provider '{config.Provider}'.");

        if (!Uri.TryCreate(config.SidecarBaseUrl, UriKind.Absolute, out var baseUri))
            throw new InvalidOperationException("OpenClaw:Governance:SidecarBaseUrl must be an absolute URL when governance is enabled.");

        if (baseUri.Scheme is not "http" and not "https")
            throw new InvalidOperationException("OpenClaw:Governance:SidecarBaseUrl must use http or https when governance is enabled.");

        var httpClient = OpenClaw.Core.Http.HttpClientFactory.Create(allowAutoRedirect: false);
        httpClient.BaseAddress = baseUri;
        return new HttpSidecarToolGovernanceService(httpClient, config, logger);
    }
}
