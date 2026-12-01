using System.Net;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.AspNetCore.StaticFiles;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.FileProviders;
using OpenClaw.Channels;
using OpenClaw.Core.Abstractions;
using OpenClaw.Core.Middleware;
using OpenClaw.Core.Pipeline;
using OpenClaw.Gateway;
using OpenClaw.Gateway.Bootstrap;
using OpenClaw.Gateway.Composition;
using OpenClaw.Gateway.Extensions;

namespace OpenClaw.Gateway.Pipeline;

internal static class PipelineExtensions
{
    internal static string CorsAllowHeaders
        => "Authorization, Content-Type, X-CSRF-Token, mcp-protocol-version, Mcp-Session-Id";

    public static void UseOpenClawPipeline(
        this WebApplication app,
        GatewayStartupContext startup,
        GatewayAppRuntime runtime,
        StartupLaunchOptions launchOptions,
        LocalStartupSession? localSession,
        LocalStartupStateStore stateStore)
    {
        ConfigureForwardedHeaders(app, startup);
        ConfigureCors(app, runtime);

        app.UseStaticFiles();

        var dashboardPhysicalPath = Path.Combine(AppContext.BaseDirectory, "wwwroot", "dashboard");
        if (Directory.Exists(dashboardPhysicalPath))
        {
            var contentTypeProvider = new FileExtensionContentTypeProvider();
            var dashboardRoot = Path.GetFullPath(dashboardPhysicalPath);
            if (!dashboardRoot.EndsWith(Path.DirectorySeparatorChar))
                dashboardRoot += Path.DirectorySeparatorChar;

            app.Map("/dashboard", dashboardApp =>
            {
                dashboardApp.UseStaticFiles(new StaticFileOptions
                {
                    FileProvider = new PhysicalFileProvider(dashboardPhysicalPath),
                    ContentTypeProvider = contentTypeProvider
                });

                dashboardApp.Run(async context =>
                {
                    if (context.Request.Path.HasValue && Path.HasExtension(context.Request.Path.Value))
                    {
                        var relativePath = context.Request.Path.Value.TrimStart('/').Replace('/', Path.DirectorySeparatorChar);
                        var filePath = Path.GetFullPath(Path.Combine(dashboardPhysicalPath, relativePath));
                        if (filePath.StartsWith(dashboardRoot, StringComparison.OrdinalIgnoreCase) && File.Exists(filePath))
                        {
                            if (contentTypeProvider.TryGetContentType(filePath, out var contentType))
                                context.Response.ContentType = contentType;
                            await context.Response.SendFileAsync(filePath);
                            return;
                        }

                        context.Response.StatusCode = StatusCodes.Status404NotFound;
                        return;
                    }

                    var htmlPath = Path.Combine(dashboardPhysicalPath, "index.html");
                    if (File.Exists(htmlPath))
                    {
                        context.Response.ContentType = "text/html";
                        await context.Response.SendFileAsync(htmlPath);
                        return;
                    }

                    context.Response.StatusCode = StatusCodes.Status404NotFound;
                });
            });
        }

        app.UseWebSockets(new WebSocketOptions
        {
            KeepAliveInterval = TimeSpan.FromSeconds(30)
        });

        StartWorkers(app, startup, runtime);
        StartChannels(app, runtime);
        StartupReadyReporter.Register(app, startup, launchOptions, localSession, stateStore);
    }

    private static void ConfigureForwardedHeaders(WebApplication app, GatewayStartupContext startup)
    {
        if (!startup.Config.Security.TrustForwardedHeaders)
            return;

        var opts = new ForwardedHeadersOptions
        {
            ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto,
            ForwardLimit = 1
        };

        foreach (var proxy in startup.Config.Security.KnownProxies)
        {
            if (IPAddress.TryParse(proxy, out var ip))
                opts.KnownProxies.Add(ip);
        }

        app.UseForwardedHeaders(opts);
    }

    private static void ConfigureCors(WebApplication app, GatewayAppRuntime runtime)
    {
        if (runtime.AllowedOriginsSet is null)
            return;

        app.Use(async (ctx, next) =>
        {
            if (ctx.Request.Headers.TryGetValue("Origin", out var origin))
            {
                var originStr = origin.ToString();
                if (runtime.AllowedOriginsSet.Contains(originStr))
                {
                    ctx.Response.Headers["Access-Control-Allow-Origin"] = originStr;
                    ctx.Response.Headers["Access-Control-Allow-Methods"] = "GET, POST, PUT, DELETE, OPTIONS";
                    ctx.Response.Headers["Access-Control-Allow-Headers"] = CorsAllowHeaders;
                    ctx.Response.Headers["Access-Control-Max-Age"] = "3600";
                    ctx.Response.Headers.Vary = "Origin";
                }

                if (ctx.Request.Method == "OPTIONS")
                {
                    ctx.Response.StatusCode = 204;
                    return;
                }
            }

            await next();
        });
    }

    private static void StartWorkers(WebApplication app, GatewayStartupContext startup, GatewayAppRuntime runtime)
    {
        var logger = app.Services.GetRequiredService<ILoggerFactory>().CreateLogger("Gateway");
        // Minimum 2 workers so one can process /stop (or /cancel, /abort) while another
        // is blocked on an LLM call. In 500?MB containers with 1 CPU, 2 async workers
        // add negligible memory (stack-not-committed until blocked) while keeping the
        // abort path responsive. Upper bound 4 workers to cap concurrent LLM pressure.
        var workerCount = Math.Max(2, Math.Min(Environment.ProcessorCount, 4));

        var cleanup = GatewaySessionCleanupWorker.RunAsync(logger, runtime.SessionManager, app.Lifetime.ApplicationStopping);
        app.Services.GetRequiredService<GatewayRuntimeShutdownCoordinator>()
            .RegisterAsyncCleanup("session cleanup worker", _ => new ValueTask(cleanup));

        GatewayWorkers.Start(
            app.Lifetime,
            logger,
            workerCount,
            startup.IsNonLoopbackBind,
            runtime.SessionManager,
            runtime.SessionLocks,
            runtime.LockLastUsed,
            runtime.Pipeline,
            runtime.MiddlewarePipeline,
            runtime.WebSocketChannel,
            runtime.AgentRuntime,
            runtime.ChannelAdapters,
            startup.Config,
            runtime.CronTask,
            runtime.Heartbeat,
            runtime.ToolApprovalService,
            runtime.ApprovalAuditStore,
            runtime.PairingManager,
            runtime.CommandProcessor,
            runtime.Operations,
            runtime.RuntimeMetrics,
            app.Services.GetService<LearningService>(),
            app.Services.GetService<GatewayAutomationService>(),
            app.Services.GetService<ContractGovernanceService>(),
            FeatureFallbackServices.ResolveGovernanceLedgerService(startup, app.Services),
            app.Services.GetService<AudioTranscriptionService>(),
            app.Services.GetService<Background.BackgroundExecutionLimiter>(),        
            app.Services.GetService<MediaCacheStore>(),
            runtime.AbortRegistry);
    }

    private static void StartChannels(WebApplication app, GatewayAppRuntime runtime)
    {
        async ValueTask HandleInboundMessageAsync(IChannelAdapter replyAdapter, OpenClaw.Core.Models.InboundMessage msg, CancellationToken ct)
        {
            await runtime.RecentSenders.RecordAsync(msg.ChannelId, msg.SenderId, msg.SenderName, ct);
            if (!runtime.Pipeline.InboundWriter.TryWrite(msg))
            {
                try
                {
                    await replyAdapter.SendAsync(new OpenClaw.Core.Models.OutboundMessage
                    {
                        ChannelId = msg.ChannelId,
                        RecipientId = msg.SenderId,
                        Text = "Server is busy. Please retry.",
                        ReplyToMessageId = msg.MessageId
                    }, ct);
                }
                catch (Exception ex)
                {
                    app.Logger.LogWarning(ex, "Failed to send busy response on channel {ChannelId}", replyAdapter.ChannelId);
                }
            }
        }

        foreach (var adapter in runtime.ChannelAdapters.Values)
        {
            adapter.OnMessageReceived += (msg, ct) => HandleInboundMessageAsync(adapter, msg, ct);

            _ = Task.Run(async () =>
            {
                try
                {
                    await adapter.StartAsync(app.Lifetime.ApplicationStopping);
                }
                catch (OperationCanceledException) when (app.Lifetime.ApplicationStopping.IsCancellationRequested)
                {
                }
                catch (Exception ex)
                {
                    app.Logger.LogError(ex, "Channel adapter {ChannelId} stopped unexpectedly", adapter.ChannelId);
                }
            }, CancellationToken.None);
        }
    }

}
