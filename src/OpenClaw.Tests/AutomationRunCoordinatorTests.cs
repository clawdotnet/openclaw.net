using Microsoft.Extensions.Logging.Abstractions;
using OpenClaw.Core.Abstractions;
using OpenClaw.Core.Features;
using OpenClaw.Core.Models;
using OpenClaw.Gateway;
using OpenClaw.Gateway.Bootstrap;
using Xunit;

namespace OpenClaw.Tests;

public sealed class AutomationRunCoordinatorTests
{
    [Fact]
    public async Task PrepareDispatch_MarkRunning_AndFinalizeVerified_Run()
    {
        using var harness = CreateHarness();
        var verificationPath = Path.Combine(harness.Root, "verified.txt");
        var automation = new AutomationDefinition
        {
            Id = "auto.verified",
            Name = "Verified automation",
            Prompt = "Create the file.",
            Verification = new VerificationPolicy
            {
                Checks =
                [
                    new VerificationCheckDefinition
                    {
                        Id = "file",
                        Kind = VerificationKinds.FileExists,
                        Path = verificationPath
                    }
                ]
            }
        };

        var message = await harness.Coordinator.PrepareDispatchAsync(new AutomationDispatchRequest
        {
            AutomationId = automation.Id,
            TriggerSource = AutomationRunTriggerSources.Schedule,
            SessionId = "automation:auto.verified",
            ChannelId = "cron",
            SenderId = "automation:auto.verified",
            Prompt = automation.Prompt
        }, TestContext.Current.CancellationToken);

        Assert.NotNull(message);
        Assert.NotNull(message!.AutomationRunId);

        await harness.Coordinator.MarkRunningAsync(automation, message, TestContext.Current.CancellationToken);
        await File.WriteAllTextAsync(verificationPath, "ok");

        var session = new Session
        {
            Id = "automation:auto.verified",
            ChannelId = "cron",
            SenderId = "automation:auto.verified"
        };
        harness.Contracts.AttachToSession(session, new ContractPolicy
        {
            Id = "ctr_verified",
            Verification = automation.Verification
        });

        await harness.Coordinator.FinalizeRunAsync(automation, message, session, new AutomationRunCompletion
        {
            InputTokens = 10,
            OutputTokens = 20
        }, TestContext.Current.CancellationToken);

        var state = await harness.Store.GetRunStateAsync(automation.Id, TestContext.Current.CancellationToken);
        var run = await harness.Store.GetRunRecordAsync(automation.Id, message.AutomationRunId!, TestContext.Current.CancellationToken);

        Assert.NotNull(state);
        Assert.Equal(AutomationVerificationStatuses.Verified, state!.VerificationStatus);
        Assert.Equal(AutomationHealthStates.Healthy, state.HealthState);
        Assert.Equal("success", state.Outcome);
        Assert.NotNull(state.LastVerifiedSuccessAtUtc);

        Assert.NotNull(run);
        Assert.Equal(AutomationVerificationStatuses.Verified, run!.VerificationStatus);
        Assert.Single(run.VerificationChecks);
    }

    [Fact]
    public async Task FinalizeRun_AfterThreeExhaustedFailures_QuarantinesAutomation()
    {
        using var harness = CreateHarness();
        var automation = new AutomationDefinition
        {
            Id = "auto.quarantine",
            Name = "Quarantine automation",
            Prompt = "Fail",
            RetryPolicy = new AutomationRetryPolicy
            {
                Enabled = false,
                MaxRetries = 0
            }
        };

        for (var i = 0; i < 3; i++)
        {
            var message = await harness.Coordinator.PrepareDispatchAsync(new AutomationDispatchRequest
            {
                AutomationId = automation.Id,
                TriggerSource = AutomationRunTriggerSources.Schedule,
                SessionId = $"automation:auto.quarantine:{i}",
                ChannelId = "cron",
                SenderId = "automation:auto.quarantine",
                Prompt = automation.Prompt
            }, TestContext.Current.CancellationToken);

            Assert.NotNull(message);
            await harness.Coordinator.MarkRunningAsync(automation, message!, TestContext.Current.CancellationToken);
            await harness.Coordinator.FinalizeRunAsync(automation, message!, session: null, new AutomationRunCompletion
            {
                VerificationStatus = AutomationVerificationStatuses.Failed,
                VerificationSummary = $"failure {i}",
                RetryAttempt = 0
            }, TestContext.Current.CancellationToken);
        }

        var state = await harness.Store.GetRunStateAsync(automation.Id, TestContext.Current.CancellationToken);

        Assert.NotNull(state);
        Assert.Equal(3, state!.FailureStreak);
        Assert.Equal(AutomationHealthStates.Quarantined, state.HealthState);
        Assert.NotNull(state.QuarantinedAtUtc);
        Assert.Contains("failure", state.QuarantineReason, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task FinalizeRun_DoesNotDetachUnrelatedContractPolicy()
    {
        using var harness = CreateHarness();
        var automation = new AutomationDefinition
        {
            Id = "auto.contract",
            Name = "Contract automation",
            Prompt = "Run"
        };

        var message = await harness.Coordinator.PrepareDispatchAsync(new AutomationDispatchRequest
        {
            AutomationId = automation.Id,
            TriggerSource = AutomationRunTriggerSources.Schedule,
            SessionId = "automation:auto.contract",
            ChannelId = "cron",
            SenderId = "automation:auto.contract",
            Prompt = automation.Prompt
        }, TestContext.Current.CancellationToken);

        Assert.NotNull(message);
        await harness.Coordinator.MarkRunningAsync(automation, message!, TestContext.Current.CancellationToken);

        var session = new Session
        {
            Id = "automation:auto.contract",
            ChannelId = "cron",
            SenderId = "automation:auto.contract"
        };
        harness.Contracts.AttachToSession(session, new ContractPolicy
        {
            Id = "ctr_existing",
            Verification = automation.Verification
        });

        await harness.Coordinator.FinalizeRunAsync(automation, message!, session, new AutomationRunCompletion
        {
            VerificationStatus = AutomationVerificationStatuses.Verified
        }, TestContext.Current.CancellationToken);

        Assert.NotNull(session.ContractPolicy);
        Assert.Equal("ctr_existing", session.ContractPolicy!.Id);
    }

    [Fact]
    public async Task FinalizeRun_DetachesMatchingAutomationRunContract()
    {
        using var harness = CreateHarness();
        var automation = new AutomationDefinition
        {
            Id = "auto.matching",
            Name = "Matching automation",
            Prompt = "Run"
        };

        var message = await harness.Coordinator.PrepareDispatchAsync(new AutomationDispatchRequest
        {
            AutomationId = automation.Id,
            TriggerSource = AutomationRunTriggerSources.Schedule,
            SessionId = "automation:auto.matching",
            ChannelId = "cron",
            SenderId = "automation:auto.matching",
            Prompt = automation.Prompt
        }, TestContext.Current.CancellationToken);

        Assert.NotNull(message);
        await harness.Coordinator.MarkRunningAsync(automation, message!, TestContext.Current.CancellationToken);

        var session = new Session
        {
            Id = "automation:auto.matching",
            ChannelId = "cron",
            SenderId = "automation:auto.matching"
        };
        harness.Contracts.AttachToSession(session, new ContractPolicy
        {
            Id = GatewayAutomationService.BuildAutomationRunContractId(automation.Id, message.AutomationRunId!),
            Verification = automation.Verification
        });

        await harness.Coordinator.FinalizeRunAsync(automation, message!, session, new AutomationRunCompletion
        {
            VerificationStatus = AutomationVerificationStatuses.Verified
        }, TestContext.Current.CancellationToken);

        Assert.Null(session.ContractPolicy);
    }

    [Fact]
    public async Task MarkRunStuckAsync_TransitionsRunningStateToStuck()
    {
        using var harness = CreateHarness();
        var automation = new AutomationDefinition
        {
            Id = "auto.stuck",
            Name = "Stuck automation",
            Prompt = "Wait"
        };

        await harness.Store.SaveRunStateAsync(new AutomationRunState
        {
            AutomationId = automation.Id,
            Outcome = "running",
            LifecycleState = AutomationLifecycleStates.Running,
            VerificationStatus = AutomationVerificationStatuses.NotRun,
            HealthState = AutomationHealthStates.Unknown,
            LastRunAtUtc = DateTimeOffset.UtcNow.Subtract(AutomationRunCoordinator.StuckThreshold).Subtract(TimeSpan.FromMinutes(1)),
            LastRunId = "run-stuck"
        }, TestContext.Current.CancellationToken);

        await harness.Store.SaveRunRecordAsync(new AutomationRunRecord
        {
            RunId = "run-stuck",
            AutomationId = automation.Id,
            TriggerSource = AutomationRunTriggerSources.Schedule,
            LifecycleState = AutomationLifecycleStates.Running,
            VerificationStatus = AutomationVerificationStatuses.NotRun,
            StartedAtUtc = DateTimeOffset.UtcNow.Subtract(AutomationRunCoordinator.StuckThreshold).Subtract(TimeSpan.FromMinutes(1))
        }, TestContext.Current.CancellationToken);

        var state = await harness.Store.GetRunStateAsync(automation.Id, TestContext.Current.CancellationToken);
        var transitioned = await harness.Coordinator.MarkRunStuckAsync(automation, state!, TestContext.Current.CancellationToken);
        var updated = await harness.Store.GetRunStateAsync(automation.Id, TestContext.Current.CancellationToken);

        Assert.True(transitioned);
        Assert.NotNull(updated);
        Assert.Equal(AutomationLifecycleStates.Stuck, updated!.LifecycleState);
        Assert.Equal(AutomationVerificationStatuses.Failed, updated.VerificationStatus);
        Assert.Equal(AutomationHealthStates.Degraded, updated.HealthState);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task EnqueuePreparedAsync_WhenHandoffFails_ShouldFinalizePreparedRun(bool cancelled)
    {
        var ct = TestContext.Current.CancellationToken;
        using var harness = CreateHarness();
        var dispatcher = harness.Coordinator;
        var quarantined = cancelled ? DateTimeOffset.UtcNow : (DateTimeOffset?)null;
        await harness.Store.SaveRunStateAsync(new() { AutomationId = "report", QuarantinedAtUtc = quarantined }, ct);
        var dispatch = await dispatcher.PrepareDispatchAsync(new()
        {
            AutomationId = "report", ChannelId = "test", SessionId = "test", SenderId = "user", Prompt = "report"
        }, ct);
        var queue = System.Threading.Channels.Channel.CreateBounded<InboundMessage>(1);
        if (cancelled)
            Assert.True(queue.Writer.TryWrite(dispatch!));
        else
            queue.Writer.Complete();

        if (cancelled)
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                dispatcher.EnqueuePreparedAsync(queue.Writer, dispatch!, new CancellationToken(true)).AsTask());
        else
            await Assert.ThrowsAsync<System.Threading.Channels.ChannelClosedException>(() =>
                dispatcher.EnqueuePreparedAsync(queue.Writer, dispatch!, ct).AsTask());

        var state = await harness.Store.GetRunStateAsync("report", ct);
        var record = await harness.Store.GetRunRecordAsync("report", dispatch!.AutomationRunId!, ct);
        Assert.Equal(AutomationLifecycleStates.Completed, state!.LifecycleState);
        Assert.Equal(AutomationVerificationStatuses.Failed, record!.VerificationStatus);
        Assert.Equal(state.LastCompletedAtUtc, record.CompletedAtUtc);
        Assert.Equal(quarantined, state.QuarantinedAtUtc);
        Assert.Equal(quarantined.HasValue ? AutomationHealthStates.Quarantined : AutomationHealthStates.Degraded, state.HealthState);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RecordDeliveryAsync_WhenEarlierRunDeliversLate_ShouldPreserveLatestRunAndAggregateTimestamp(bool sqlite)
    {
        using var harness = CreateHarness();
        using var sql = sqlite ? new SqliteFeatureStore(Path.Join(harness.Root, "features.db")) : null;
        IAutomationStore store = sqlite ? sql! : harness.Store;
        var ct = TestContext.Current.CancellationToken;
        var delivered = DateTimeOffset.UtcNow;
        var current = new AutomationRunState { AutomationId = "report", LastRunId = "two" };
        await store.SaveRunStateAsync(current, ct);
        foreach (var runId in new[] { "one", "two" })
            await store.SaveRunRecordAsync(new() { AutomationId = "report", RunId = runId }, ct);
        await store.RecordDeliveryAsync("report", "one", delivered, ct);
        await store.SaveRunStateAsync(current with { LifecycleState = AutomationLifecycleStates.Completed }, ct);
        await store.SaveRunStateAsync(current with { LastRunId = "one" }, ct, expectedQueuedRunId: "one");
        var persisted = await store.GetRunStateAsync("report", ct);
        Assert.Equal(delivered, persisted!.LastDeliveredAtUtc);
        Assert.Equal("two", persisted.LastRunId);
        Assert.Equal(delivered, (await store.GetRunRecordAsync("report", "one", ct))!.LastDeliveredAtUtc);
        Assert.Null((await store.GetRunRecordAsync("report", "two", ct))!.LastDeliveredAtUtc);
    }

    [Fact]
    public void MapHeartbeatState_WhenLegacyStatusOverlapsStuckRun_ShouldUseOnlyTheOverlay()
    {
        var state = new AutomationRunState
        {
            AutomationId = "heartbeat.default", LastRunId = "new", LifecycleState = AutomationLifecycleStates.Stuck
        };
        var legacy = new HeartbeatRunStatusDto { LastDeliveredAtUtc = DateTimeOffset.UtcNow, Outcome = "alert" };
        Assert.Same(state, AutomationRunStatusMapper.MapHeartbeatState(legacy, state));
    }

    private static CoordinatorHarness CreateHarness()
    {
        var root = Path.Combine(Path.GetTempPath(), "openclaw-run-coordinator-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var startup = new GatewayStartupContext
        {
            Config = new GatewayConfig
            {
                Memory = new MemoryConfig
                {
                    StoragePath = root
                }
            },
            RuntimeState = new GatewayRuntimeState
            {
                RequestedMode = "jit",
                EffectiveMode = GatewayRuntimeMode.Jit,
                DynamicCodeSupported = true
            },
            IsNonLoopbackBind = false
        };
        var store = new FileFeatureStore(root);
        var contracts = new ContractGovernanceService(
            startup,
            new ContractStore(root, NullLogger<ContractStore>.Instance),
            new RuntimeEventStore(root, NullLogger<RuntimeEventStore>.Instance),
            new OpenClaw.Core.Observability.ProviderUsageTracker(),
            NullLogger<ContractGovernanceService>.Instance);
        var coordinator = new AutomationRunCoordinator(store, contracts, NullLogger<AutomationRunCoordinator>.Instance);
        return new CoordinatorHarness(root, store, contracts, coordinator);
    }

    private sealed class CoordinatorHarness(
        string root,
        FileFeatureStore store,
        ContractGovernanceService contracts,
        AutomationRunCoordinator coordinator) : IDisposable
    {
        public string Root { get; } = root;
        public FileFeatureStore Store { get; } = store;
        public ContractGovernanceService Contracts { get; } = contracts;
        public AutomationRunCoordinator Coordinator { get; } = coordinator;

        public void Dispose()
        {
            try
            {
                Directory.Delete(Root, recursive: true);
            }
            catch
            {
            }
        }
    }
}
