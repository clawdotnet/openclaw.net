using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using OpenClaw.Agent;
using OpenClaw.Channels;
using OpenClaw.Core.Abstractions;
using OpenClaw.Core.Features;
using OpenClaw.Core.Memory;
using OpenClaw.Core.Middleware;
using OpenClaw.Core.Models;
using OpenClaw.Core.Observability;
using OpenClaw.Core.Pipeline;
using OpenClaw.Core.Security;
using OpenClaw.Core.Sessions;
using OpenClaw.Gateway;
using OpenClaw.Gateway.Bootstrap;
using OpenClaw.Gateway.Extensions;
using OpenClaw.Gateway.Tools;
using Xunit;

namespace OpenClaw.Tests;

public sealed partial class GatewayWorkersTests
{
    [Theory]
    [InlineData(true, null)]
    [InlineData(false, "explicit-id")]
    public async Task Start_WhenProcessingCronTurns_ShouldSerializeRoutingAndRecordConfirmedDelivery(bool accepted, string? configuredId)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(20));
        var ct = timeout.Token;
        var root = Directory.CreateTempSubdirectory();
        try
        {
            var config = new GatewayConfig { Memory = new() { StoragePath = root.FullName } };
            config.BackgroundExecution.AutoResumeOnStartup = false;
            config.Cron.Enabled = true;
            config.Cron.Jobs = [new()
            {
                Name = "report", AutomationId = configuredId, RunOnStartup = true,
                CronExpression = "@hourly", Prompt = "prepare report", ChannelId = "test",
                RecipientId = "recipient", Subject = "Report"
            }];
            config.Routing.Enabled = true;
            config.Routing.Routes["test:recipient"] = new() { SystemPrompt = "report route" };
            var store = new FileMemoryStore(root.FullName, 4);
            await using var sessions = new SessionManager(store, config);
            var heartbeat = new HeartbeatService(config, store, sessions, NullLogger<HeartbeatService>.Instance);
            var features = new FileFeatureStore(root.FullName);
            var operations = CreateOperations(config, root.FullName);
            var startup = new GatewayStartupContext
            {
                Config = config, IsNonLoopbackBind = false,
                RuntimeState = new() { RequestedMode = "jit", EffectiveMode = GatewayRuntimeMode.Jit, DynamicCodeSupported = true }
            };
            var contracts = new ContractGovernanceService(startup, new ContractStore(root.FullName, NullLogger<ContractStore>.Instance),
                operations.RuntimeEvents, new ProviderUsageTracker(), NullLogger<ContractGovernanceService>.Instance);
            var coordinator = new AutomationRunCoordinator(features, contracts, NullLogger<AutomationRunCoordinator>.Instance);
            var automations = new GatewayAutomationService(config, features, heartbeat, coordinator);
            var source = new GatewayCronJobSource(automations);
            await using var pipeline = new MessagePipeline();
            var scheduler = new CronScheduler(source, NullLogger<CronScheduler>.Instance, NullStartupNoticeSink.Instance, pipeline.InboundWriter, coordinator);

            var runtime = Substitute.For<IAgentRuntime>();
            runtime.RunTurnAsync(Arg.Any<Session>(), Arg.Any<string>(), Arg.Any<CancellationToken>(), Arg.Any<ToolApprovalCallback?>(), Arg.Any<JsonElement?>())
                .Returns(call =>
                {
                    call.Arg<Session>().AddTokenUsage(3, 2);
                    return Task.FromResult(AgentTurnResult.Completed("report ready"));
                });
            var deliveries = new System.Collections.Concurrent.ConcurrentQueue<OutboundMessage>();
            var sending = new TaskCompletionSource<OutboundMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
            var finishSend = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var adapter = Substitute.For<IChannelAdapter>();
            adapter.SendAsync(Arg.Any<OutboundMessage>(), Arg.Any<CancellationToken>()).Returns(call =>
            {
                var message = call.Arg<OutboundMessage>();
                deliveries.Enqueue(message);
                sending.TrySetResult(message);
                return new ValueTask(finishSend.Task.WaitAsync(ct));
            });
            using var lifetime = new TestApplicationLifetime();
            GatewayWorkers.Start(lifetime, NullLogger.Instance, 1, false, sessions, sessions.SessionLocks, sessions.LockLastUsed,
                pipeline, new MiddlewarePipeline([]), new WebSocketChannel(config.WebSocket), runtime,
                new Dictionary<string, IChannelAdapter> { ["test"] = adapter }, config, scheduler, heartbeat, new ToolApprovalService(),
                new ApprovalAuditStore(root.FullName, NullLogger<ApprovalAuditStore>.Instance),
                new PairingManager(root.FullName, NullLogger<PairingManager>.Instance),
                new ChatCommandProcessor(sessions), operations, automationService: automations);

            var id = configuredId ?? "legacy:report";
            var thread = await sessions.GetOrCreateByIdAsync("cron:report", "test", "recipient", ct);
            await using (await sessions.AcquireSessionLockAsync(thread.Id, ct))
            {
                thread.SystemPromptOverride = "current route";
                await scheduler.RunStartupJobsAsync(ct);
                await WaitForAsync(() => pipeline.InboundReader.Count == 0, TimeSpan.FromSeconds(5), "Worker did not consume the run.");
                Assert.Equal("current route", thread.SystemPromptOverride);
                thread.AddTokenUsage(17, 9);
            }

            var outbound = await sending.Task.WaitAsync(ct);
            Assert.Equal("report route", thread.SystemPromptOverride);
            Assert.Equal("recipient", outbound.RecipientId);
            Assert.Equal(id, outbound.CronJobName);
            Assert.NotNull(outbound.AutomationRunId);
            // The turn completes and releases its lease while the channel is still blocked.
            await using (await sessions.AcquireSessionLockAsync(thread.Id, ct))
            {
                var record = await automations.GetRunRecordAsync(id, outbound.AutomationRunId, ct);
                Assert.Equal(AutomationLifecycleStates.Completed, record!.LifecycleState);
                Assert.Null(record.LastDeliveredAtUtc);
                Assert.Equal(3, record.InputTokens);
                Assert.Equal(2, record.OutputTokens);
            }
            if (accepted)
            {
                finishSend.SetResult();
                while ((await automations.GetRunRecordAsync(id, outbound.AutomationRunId, ct))!.LastDeliveredAtUtc is null)
                    await Task.Delay(10, ct);
            }
            else
            {
                finishSend.SetException(new InvalidOperationException("declined"));
            }

            var context = new ToolExecutionContext { Session = thread, TurnContext = new() };
            var result = await new CronTool(source, scheduler).ExecuteAsync("""{"action":"run","name":"report"}""", context, ct);
            Assert.Contains("queued", result);
            await using (await sessions.AcquireSessionLockAsync(thread.Id, ct))
            {
                var history = await automations.ListRunRecordsAsync(id, 10, ct);
                var manual = Assert.Single(history, r => r.TriggerSource == AutomationRunTriggerSources.Manual);
                Assert.NotEqual(outbound.AutomationRunId, manual.RunId);
                Assert.Equal(thread.Id, manual.SessionId);
            }

            // The worker returns the result of the submitted turn to the yielding tool.
            var other = await sessions.GetOrCreateAsync("test", "caller", ct);
            var yielded = await new SessionsYieldTool(sessions, pipeline).ExecuteAsync(
                """{"session_id":"cron:report","message":"read report"}""", new() { Session = other, TurnContext = new() }, ct);
            Assert.EndsWith("report ready", yielded);
            var owned = await sessions.GetOrCreateAsync("test", "owned", ct, "owner");
            var declined = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
            await pipeline.InboundWriter.WriteAsync(new InboundMessage
            {
                SessionId = owned.Id, ChannelId = "test", SenderId = "system", Text = "hello", IsSystem = true,
                CrossSessionCaller = new SessionWriteCaller("different", false), TurnReply = declined
            }, ct);
            Assert.Equal(SessionAccess.DeniedMessage, await declined.Task.WaitAsync(ct));
            Assert.Equal(0, owned.TotalInputTokens);

            await WaitForAsync(() => deliveries.Count == 2, TimeSpan.FromSeconds(5), "Manual report was not sent.");
            Assert.Equal(accepted, (await automations.GetRunRecordAsync(id, outbound.AutomationRunId, ct))!.LastDeliveredAtUtc.HasValue);
            await using var finished = await sessions.AcquireSessionLockAsync(thread.Id, ct);
            var manualDelivery = Assert.Single(deliveries, item => item.AutomationRunId != outbound.AutomationRunId);
            Assert.Equal(outbound.ChannelId, manualDelivery.ChannelId);
            Assert.Equal(outbound.RecipientId, manualDelivery.RecipientId);
            Assert.Equal(outbound.Subject, manualDelivery.Subject);
            Assert.Equal(outbound.SessionId, manualDelivery.SessionId);
            if (accepted)
            {
                while ((await automations.GetRunRecordAsync(id, manualDelivery.AutomationRunId!, ct))?.LastDeliveredAtUtc is null)
                    await Task.Delay(10, ct);
            }
        }
        finally
        {
            root.Delete(true);
        }
    }

    [Fact]
    public void RecordDeliverySucceeded_WhenReceiptBelongsToAnEarlierRun_ShouldPreserveLatestHeartbeatStatus()
    {
        var root = Directory.CreateTempSubdirectory();
        try
        {
            var config = new GatewayConfig { Memory = new() { StoragePath = root.FullName } };
            var store = new FileMemoryStore(root.FullName, 4);
            using var sessions = new SessionManager(store, config);
            var heartbeat = new HeartbeatService(config, store, sessions, NullLogger<HeartbeatService>.Instance);
            var session = new Session { Id = "heartbeat", ChannelId = "test", SenderId = "recipient" };
            heartbeat.RecordResult(session, "first alert", false, 0, 0, "first");
            heartbeat.RecordResult(session, "second alert", false, 0, 0, "second");
            heartbeat.RecordDeliverySucceeded(session.Id, "first");
            Assert.Null(heartbeat.LoadStatus()!.LastDeliveredAtUtc);
            heartbeat.RecordDeliverySucceeded(session.Id, "second");
            Assert.NotNull(heartbeat.LoadStatus()!.LastDeliveredAtUtc);
        }
        finally
        {
            root.Delete(true);
        }
    }
}
