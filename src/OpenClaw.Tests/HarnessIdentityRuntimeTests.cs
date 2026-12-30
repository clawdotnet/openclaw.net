using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using OpenClaw.Agent;
using OpenClaw.Core.Abstractions;
using OpenClaw.Core.Memory;
using OpenClaw.Core.Models;
using OpenClaw.Core.Observability;
using OpenClaw.Core.Services;
using OpenClaw.Core.Skills;
using OpenClaw.MicrosoftAgentFrameworkAdapter;
using Xunit;

namespace OpenClaw.Tests;

public sealed class HarnessIdentityRuntimeTests : IDisposable
{
    private readonly string _storage = Path.Join(Path.GetTempPath(), "openclaw-identity-" + Guid.NewGuid().ToString("N"));
    private readonly ProviderUsageTracker _usage = new();
    private readonly ToolAuditLog _audit = new(null);
    private readonly RecordingSink _sink = new();
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Run_WhenSavedSamplingDefaultsChange_ShouldKeepStartupOptionsUntilRestart(bool maf)
    {
        using var services = new ServiceCollection().BuildServiceProvider();
        var llm = new LlmProviderConfig { Provider = "offline", Model = "identity-test", MaxTokens = 900, Temperature = 0.3f };
        var provider = new Provider
        {
            OnCall = (_, options) =>
            {
                Assert.Equal(900, options.MaxOutputTokens);
                Assert.Equal(0.3f, options.Temperature);
                return Task.CompletedTask;
            }
        };
        var runtime = CreateRuntime(services, provider, maf, enabled: true, llm: llm);
        var snapshotId = runtime.CurrentHarnessSnapshotId;
        llm.MaxTokens = 1600;
        llm.Temperature = 0.7f;
        var session = NewSession();

        Assert.Equal("done", await runtime.RunAsync(session, "check sampling", Ct));
        var attribution = Assert.Single(session.HarnessTurnAttributions!);
        Assert.Equal(HarnessTurnAttributionStatuses.Stable, attribution.Status);
        Assert.Equal(snapshotId, attribution.HarnessSnapshotId);
        Assert.NotEqual(snapshotId, CreateRuntime(services, new Provider(), maf, enabled: true, llm: llm).CurrentHarnessSnapshotId);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task Run_WhenContractRejectsAtEntry_ShouldNotCreateAnAttribution(bool maf, bool streaming)
    {
        using var services = new ServiceCollection().BuildServiceProvider();
        var provider = new Provider { OnCall = (_, _) => throw new InvalidOperationException("A rejected turn cannot call the model.") };
        var runtime = CreateRuntime(services, provider, maf, enabled: true, isContractBudgetSpent: _ => true);
        var session = NewSession();
        session.ContractPolicy = new ContractPolicy { Id = "spent-contract" };

        if (streaming)
        {
            await foreach (var _ in runtime.RunStreamingAsync(session, "no remaining budget", Ct)) { }
        }
        else
        {
            Assert.Contains("budget", await runtime.RunAsync(session, "no remaining budget", Ct), StringComparison.OrdinalIgnoreCase);
        }

        Assert.Empty(session.HarnessTurnAttributions ?? []);
        Assert.Empty(session.History);
        Assert.Empty(_usage.RecentTurns(session.Id));
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task Run_WhenSessionTokenBudgetIsSpentAtEntry_ShouldNotCreateAnAttribution(bool maf, bool streaming)
    {
        using var services = new ServiceCollection().BuildServiceProvider();
        var provider = new Provider { OnCall = (_, _) => throw new InvalidOperationException("A rejected turn cannot call the model.") };
        var runtime = CreateRuntime(services, provider, maf, enabled: true, sessionTokenBudget: 10);
        var session = NewSession();
        session.AddTokenUsage(10, 0);

        if (streaming)
        {
            await foreach (var _ in runtime.RunStreamingAsync(session, "no remaining tokens", Ct)) { }
        }
        else
        {
            Assert.Contains("token limit", await runtime.RunAsync(session, "no remaining tokens", Ct), StringComparison.OrdinalIgnoreCase);
        }

        Assert.Empty(session.HarnessTurnAttributions ?? []);
        Assert.Empty(_usage.RecentTurns(session.Id));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Run_WhenGoalContinuesAfterAToolCall_ShouldKeepTheRecordedToolCall(bool maf)
    {
        var goals = new InMemoryGoalService(NullLogger<InMemoryGoalService>.Instance);
        using var services = new ServiceCollection().AddSingleton<IGoalService>(goals).BuildServiceProvider();
        var runtime = CreateRuntime(services, new Provider { RequestTool = true }, maf, enabled: true);
        var session = new Session { Id = "goal-session", ChannelId = "cli", SenderId = "test" };
        goals.CreateGoal(session.Id, "finish the lookup", 50_000, 0);

        await runtime.RunAsync(session, "look it up", Ct);

        var recorded = session.History.Where(turn => turn.Content == "[tool_use]").SelectMany(turn => turn.ToolCalls ?? []);
        Assert.Equal("identity_lookup", Assert.Single(recorded).ToolName);
    }

    [Fact]
    public void Begin_WhenGenerationChangesAfterPlanLookup_ShouldRetainObservedSnapshotAndMarkMixed()
    {
        var capture = new HarnessIdentityCapture(_sink, NullLogger.Instance, captureEvidence: false);
        var session = NewSession();
        var first = new HarnessSnapshotBuilder(HarnessSnapshotRuntimes.Native).AddSetting("revision", "1").Build();
        var later = new HarnessSnapshotBuilder(HarnessSnapshotRuntimes.Native).AddSetting("revision", "2").Build();
        capture.Update(static () => { }, () => first);
        var observed = capture.ObserveGeneration();
        Assert.Null(session.HarnessTurnAttributions);

        capture.Update(static () => { }, () => later);
        using (capture.Begin(session, "meta", Ct, observedGeneration: observed)) { }

        var attribution = Assert.Single(session.HarnessTurnAttributions!);
        Assert.Equal(first.Id, attribution.HarnessSnapshotId);
        Assert.Equal(HarnessTurnAttributionStatuses.Mixed, attribution.Status);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task Run_WhenIdentityEnabled_ShouldStampHistoryAndUsageAndPersistTerminalAttribution(bool maf, bool streaming)
    {
        using var services = new ServiceCollection().BuildServiceProvider();
        var provider = new Provider { RequestTool = !streaming };
        var runtime = CreateRuntime(services, provider, maf, enabled: true, observeUsage: streaming);
        var session = NewSession();

        if (streaming)
        {
            await foreach (var _ in runtime.RunStreamingAsync(session, "look it up", Ct)) { }
        }
        else
        {
            Assert.Equal("done", await runtime.RunAsync(session, "look it up", Ct));
        }

        var snapshot = Assert.Single(_sink.Snapshots);
        Assert.Equal(maf ? HarnessSnapshotRuntimes.Maf : HarnessSnapshotRuntimes.Native, snapshot.Runtime);
        var attribution = Assert.Single(Assert.IsAssignableFrom<IReadOnlyList<HarnessTurnAttribution>>(session.HarnessTurnAttributions));
        Assert.Equal(HarnessTurnAttributionStatuses.Stable, attribution.Status);
        Assert.Equal(snapshot.Id, attribution.HarnessSnapshotId);
        Assert.Equal("done", session.History[^1].Content);
        Assert.All(session.History, turn =>
        {
            Assert.Equal(snapshot.Id, turn.HarnessSnapshotId);
            Assert.Equal(attribution.TurnId, turn.HarnessTurnId);
        });

        var usage = _usage.RecentHarnessTurns(session.Id);
        Assert.Equal(streaming ? 1 : 2, usage.Count);
        Assert.All(usage, entry =>
        {
            Assert.Null(entry.HarnessExposure);
            Assert.Equal(snapshot.Id, entry.HarnessSnapshotId);
            Assert.Equal(attribution.TurnId, entry.HarnessTurnId);
        });

        await using var memory = new FileMemoryStore(_storage, 4);
        await memory.SaveSessionAsync(session, Ct);
        await using var reader = new FileMemoryStore(_storage, 4);
        var loaded = await reader.GetSessionAsync(session.Id, Ct);
        Assert.Equal(attribution, Assert.Single(loaded!.HarnessTurnAttributions!));
        if (!streaming)
        {
            var call = Assert.Single(loaded.History.SelectMany(turn => turn.ToolCalls ?? []));
            var audit = Assert.Single(_audit.SnapshotRecent());
            Assert.Equal("initial result", call.Result);
            Assert.Equal(attribution.TurnId, audit.HarnessTurnId);
            Assert.Equal(snapshot.Id, audit.HarnessSnapshotId);
            Assert.False(string.IsNullOrEmpty(call.HarnessInvocationId));
            Assert.Equal(audit.HarnessInvocationId, call.HarnessInvocationId);
            Assert.Equal(audit.HarnessTurnId, call.HarnessTurnId);
            Assert.Equal(audit.HarnessSnapshotId, call.HarnessSnapshotId);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Run_WhenToolChangesAwayAndBackInFlight_ShouldRecordMixedTurn(bool maf)
    {
        using var services = new ServiceCollection().BuildServiceProvider();
        var provider = new Provider { RequestTool = true };
        var runtime = CreateRuntime(services, provider, maf, enabled: true);
        var session = NewSession();
        var initialId = runtime.CurrentHarnessSnapshotId;

        provider.OnCall = async (iteration, options) =>
        {
            if (iteration == 1)
            {
                Assert.Equal("initial declaration", Assert.Single(options.Tools!, tool => tool.Name == "identity_lookup").Description);
                await runtime.ApplyMcpToolChangesAsync([new TestTool("replacement")], ["identity_lookup"], Ct);
                Assert.NotEqual(initialId, runtime.CurrentHarnessSnapshotId);
            }
            else if (iteration == 2)
            {
                await runtime.ApplyMcpToolChangesAsync([new TestTool("initial")], ["identity_lookup"], Ct);
            }
        };

        Assert.Equal("done", await runtime.RunAsync(session, "look it up", Ct));
        var mixed = Assert.Single(session.HarnessTurnAttributions!);
        Assert.Equal(HarnessTurnAttributionStatuses.Mixed, mixed.Status);
        Assert.Equal(initialId, mixed.HarnessSnapshotId);
        Assert.Equal(initialId, runtime.CurrentHarnessSnapshotId);
        Assert.Equal("replacement result", Assert.Single(session.History.SelectMany(turn => turn.ToolCalls ?? [])).Result);

        Assert.Equal("done", await runtime.RunAsync(session, "again", Ct));
        var next = session.HarnessTurnAttributions![^1];
        Assert.Equal(HarnessTurnAttributionStatuses.Stable, next.Status);
        Assert.NotEqual(mixed.TurnId, next.TurnId);
        Assert.Equal(initialId, next.HarnessSnapshotId);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Run_WhenIdentityDisabled_ShouldLeaveExistingRecordsUnattributed(bool maf)
    {
        using var services = new ServiceCollection().BuildServiceProvider();
        var runtime = CreateRuntime(services, new Provider { RequestTool = true }, maf, enabled: false);
        var session = NewSession();

        Assert.Equal("done", await runtime.RunAsync(session, "look it up", Ct));
        Assert.Null(runtime.CurrentHarnessSnapshotId);
        Assert.Empty(_sink.Snapshots);
        Assert.Null(session.HarnessTurnAttributions);
        Assert.All(_usage.RecentTurns(session.Id), entry => Assert.Null(entry.HarnessTurnId));
        Assert.Null(Assert.Single(_audit.SnapshotRecent()).HarnessInvocationId);
        Assert.DoesNotContain("harness", JsonSerializer.Serialize(session, CoreJsonContext.Default.Session), StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Run_WhenSkillBodyReloadsDuringTurn_ShouldMarkTheOnDemandLoadAsMixed(bool maf)
    {
        using var services = new ServiceCollection().BuildServiceProvider();
        var file = Path.Join(_storage, "skills", "harness-test-skill", "SKILL.md");
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        const string header = "---\nname: harness-test-skill\ndescription: Look up a test instruction.\n---\n";
        await File.WriteAllTextAsync(file, header + "Initial instructions.", Ct);
        var provider = new Provider
        {
            RequestTool = true,
            ToolName = "load_skill",
            Arguments = new Dictionary<string, object?> { ["skill"] = "harness-test-skill" }
        };
        IAgentRuntime? runtime = null;
        var loader = new LoadSkillTool(() => runtime!.LoadedSkills);
        runtime = CreateRuntime(services, provider, maf, enabled: true, skillWorkspace: _storage, tools: [loader], evidence: true);
        var startingId = runtime.CurrentHarnessSnapshotId;
        provider.OnCall = async (iteration, _) =>
        {
            if (iteration != 1)
                return;
            await File.WriteAllTextAsync(file, header + "Updated instructions.", Ct);
            Assert.Contains("harness-test-skill", await runtime.ReloadSkillsAsync(Ct));
        };
        var session = NewSession();

        Assert.Equal("done", await runtime.RunAsync(session, "load instructions", Ct));

        var call = Assert.Single(session.History.SelectMany(turn => turn.ToolCalls ?? []));
        Assert.Contains("Updated instructions.", call.Result);
        var loaded = Assert.IsType<HarnessToolEvidence>(Assert.Single(_audit.SnapshotRecent()).HarnessResult);
        Assert.Equal(HarnessCallExposure.Digest("harness-test-skill"), loaded.SkillId);
        Assert.Equal(HarnessCallExposure.Digest(Assert.Single(runtime.LoadedSkills).Instructions), loaded.SkillInstructionsSha256);
        Assert.All(_usage.RecentHarnessTurns(session.Id), record =>
            Assert.Equal(loaded.SkillId, Assert.Single(record.HarnessExposure!.VisibleSkillIds!)));
        Assert.DoesNotContain("Initial instructions.", call.Result);
        Assert.Equal(startingId, call.HarnessSnapshotId);
        Assert.NotEqual(startingId, runtime.CurrentHarnessSnapshotId);
        Assert.Equal(HarnessTurnAttributionStatuses.Mixed, Assert.Single(session.HarnessTurnAttributions!).Status);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Run_WhenHistoryCompacts_ShouldAttributeUsageToAChildTurn(bool maf)
    {
        using var services = new ServiceCollection().BuildServiceProvider();
        var runtime = CreateRuntime(services, new Provider(), maf, enabled: true, compact: true, evidence: true);
        var session = NewSession();
        for (var i = 0; i < 6; i++)
            session.History.Add(new ChatTurn { Role = i % 2 == 0 ? "user" : "assistant", Content = "earlier exchange" });

        Assert.Equal("done", await runtime.RunAsync(session, "continue", Ct));

        var records = session.HarnessTurnAttributions!;
        var parent = Assert.Single(records, record => record.Kind == "turn");
        var compaction = Assert.Single(records, record => record.Kind == "compaction");
        Assert.Equal(parent.TurnId, compaction.ParentTurnId);
        Assert.Equal(compaction.TurnId, session.History[0].HarnessTurnId);
        Assert.Equal(parent.TurnId, session.History[^1].HarnessTurnId);
        var summary = Assert.Single(_usage.RecentHarnessTurns(session.Id), entry => entry.HarnessTurnId == compaction.TurnId);
        Assert.Empty(summary.HarnessExposure!.Tools!);
        Assert.Empty(summary.HarnessExposure.VisibleSkillIds!);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Run_WhenNativeHistoryCompacts_ShouldAccountForBothCallsRegardlessOfIdentity(bool enabled)
    {
        using var services = new ServiceCollection().BuildServiceProvider();
        var runtime = CreateRuntime(services, new Provider(), maf: false, enabled, compact: true);
        var session = NewSession();
        for (var i = 0; i < 6; i++)
            session.History.Add(new ChatTurn { Role = i % 2 == 0 ? "user" : "assistant", Content = "earlier exchange" });

        Assert.Equal("done", await runtime.RunAsync(session, "continue", Ct));

        var records = _usage.RecentTurns(session.Id);
        Assert.Equal(2, records.Count);
        Assert.All(records, record => Assert.Equal(enabled, record.HarnessTurnId is not null));
        Assert.Equal(12, session.GetTotalTokens());
        Assert.Equal(8, Assert.Single(_usage.Snapshot()).InputTokens);
    }

    [Fact]
    public async Task Run_WhenResumingCheckpoint_ShouldPreservePriorHistoryAndLinkNewTurn()
    {
        using var services = new ServiceCollection().BuildServiceProvider();
        var runtime = CreateRuntime(services, new Provider(), maf: false, enabled: true);
        var session = NewSession();
        session.History.Add(new ChatTurn { Role = "user", Content = "original", HarnessTurnId = "original-turn" });
        session.History.Add(new ChatTurn
        {
            Role = "assistant", Content = "[tool_use]", HarnessTurnId = "original-turn",
            ToolCalls = [new ToolInvocation { CallId = "already-run", ToolName = "identity_lookup", Arguments = "{}",
                Result = "cached result", Duration = TimeSpan.Zero, HarnessTurnId = "original-turn" }]
        });
        session.ExecutionCheckpoint = new SessionExecutionCheckpoint
        {
            CheckpointId = "checkpoint", HistoryCount = 2, PersistedAtUtc = DateTimeOffset.UtcNow
        };

        Assert.Equal("done", await runtime.RunAsync(session, "resume", Ct));

        var resumed = Assert.Single(session.HarnessTurnAttributions!);
        Assert.Equal("checkpoint", resumed.ResumeCheckpointId);
        Assert.Equal("original-turn", session.History[0].HarnessTurnId);
        Assert.Equal("original-turn", Assert.Single(session.History[1].ToolCalls!).HarnessTurnId);
        Assert.Equal(resumed.TurnId, session.History[^1].HarnessTurnId);
        Assert.Empty(_audit.SnapshotRecent());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Run_WhenMetaSkillCallsProvider_ShouldLinkUsageToTheChildExecution(bool maf)
    {
        using var services = new ServiceCollection().BuildServiceProvider();
        var skill = new SkillDefinition
        {
            Name = "identity-flow",
            Description = "Test attributed meta execution",
            Instructions = "Use the summarize step.",
            Location = "/skills/identity-flow",
            Kind = SkillKind.Meta,
            FinalTextMode = "step:summarize",
            Composition = new MetaSkillComposition
            {
                Steps = [new MetaSkillStepDefinition { Id = "summarize", Kind = "llm_chat" }]
            }
        };
        var provider = new Provider
        {
            RequestTool = true,
            ToolName = "meta_invoke",
            Arguments = new Dictionary<string, object?> { ["skill"] = skill.Name, ["input"] = "summarize this" }
        };
        var runtime = CreateRuntime(services, provider, maf, enabled: true,
            tools: [new MetaInvokeTool(() => [skill])], initialSkills: [skill]);
        var session = NewSession();

        Assert.Equal("done", await runtime.RunAsync(session, "run the flow", Ct));

        var records = session.HarnessTurnAttributions!;
        var parent = Assert.Single(records, record => record.Kind == "turn");
        var child = Assert.Single(records, record => record.Kind == "meta");
        Assert.Equal(parent.TurnId, child.ParentTurnId);
        Assert.Equal(parent.HarnessSnapshotId, child.HarnessSnapshotId);
        var usage = Assert.Single(_usage.RecentTurns(session.Id), entry => entry.HarnessTurnId == child.TurnId);
        Assert.Equal(child.HarnessSnapshotId, usage.HarnessSnapshotId);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Run_WhenEvidenceCaptureEnabled_ShouldCountRetainedRecordsAndNumberUsage(bool maf)
    {
        using var services = new ServiceCollection().BuildServiceProvider();
        var runtime = CreateRuntime(services, new Provider { RequestTool = true }, maf, enabled: true, evidence: true);
        var session = NewSession();

        Assert.Equal("done", await runtime.RunAsync(session, "look it up", Ct));

        var evidence = Assert.IsType<HarnessEvidenceCounts>(Assert.Single(session.HarnessTurnAttributions!).Evidence);
        Assert.Equal(session.History.Count, evidence.History);
        Assert.Equal(2, evidence.Usage);
        Assert.Equal(1, evidence.ToolAudits);
        Assert.False(evidence.CancellationObserved);
        Assert.True(evidence.ModelTimeMs >= 0);
        Assert.True(evidence.ElapsedMs >= evidence.ModelTimeMs);
        Assert.False(evidence.HasUnauditedToolDispatch);
        Assert.Equal([1, 2], _usage.RecentTurns(session.Id).Select(entry => entry.HarnessCallOrdinal!.Value).Order());
        Assert.All(_usage.RecentHarnessTurns(session.Id), record =>
        {
            var exposure = Assert.IsType<HarnessCallExposure>(record.HarnessExposure);
            var tool = Assert.Single(exposure.Tools!);
            Assert.Equal(HarnessCallExposure.Digest("identity_lookup"), tool.NameSha256);
            Assert.Equal(HarnessCallExposure.Digest("initial declaration"), tool.DescriptionSha256);
            Assert.Equal(HarnessCallExposure.Digest(new TestTool("initial").ParameterSchema), tool.ParametersSha256);
            Assert.Equal(HarnessCallExposure.Digest("reported-model"), exposure.ReportedModelSha256);
        });
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RunStreaming_WhenEvidenceCaptureEnabled_ShouldRecordModelTime(bool maf)
    {
        using var services = new ServiceCollection().BuildServiceProvider();
        var runtime = CreateRuntime(services, new Provider(), maf, enabled: true, evidence: true);
        var session = NewSession();

        await foreach (var _ in runtime.RunStreamingAsync(session, "stream it", Ct)) { }

        var evidence = Assert.IsType<HarnessEvidenceCounts>(Assert.Single(session.HarnessTurnAttributions!).Evidence);
        Assert.Equal(1, evidence.Usage);
        Assert.InRange(Assert.IsType<double>(evidence.ModelTimeMs), 0, evidence.ElapsedMs);
        Assert.Equal(6, session.GetTotalTokens());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Run_WhenMetaToolStepTimesOutAfterDispatch_ShouldRecordTheUnauditedDispatch(bool maf)
    {
        using var services = new ServiceCollection().BuildServiceProvider();
        var skill = new SkillDefinition
        {
            Name = "timeout-flow",
            Description = "Test a tool step that times out",
            Instructions = "Use the slow step.",
            Location = "/skills/timeout-flow",
            Kind = SkillKind.Meta,
            Composition = new MetaSkillComposition
            {
                Steps = [new MetaSkillStepDefinition { Id = "slow", Kind = "tool_call", Tool = "hanging_tool", TimeoutSeconds = 1 }]
            }
        };
        var provider = new Provider
        {
            RequestTool = true,
            ToolName = "meta_invoke",
            Arguments = new Dictionary<string, object?> { ["skill"] = skill.Name, ["input"] = "run it" }
        };
        var hanging = new HangingTool();
        var runtime = CreateRuntime(services, provider, maf, enabled: true, evidence: true,
            tools: [new MetaInvokeTool(() => [skill]), hanging], initialSkills: [skill]);
        var session = NewSession();

        await runtime.RunAsync(session, "run the flow", Ct);

        Assert.True(hanging.Started);
        var child = Assert.Single(session.HarnessTurnAttributions!, record => record.Kind == "meta");
        Assert.Equal(0, child.Evidence!.ToolAudits);
        Assert.True(child.Evidence.HasUnauditedToolDispatch);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task InvokeMetaSkillAsync_WhenCalledDirectly_ShouldExecuteAndAccountRegardlessOfIdentity(bool maf, bool enabled)
    {
        using var services = new ServiceCollection().BuildServiceProvider();
        var skill = new SkillDefinition
        {
            Name = "identity-flow", Description = "Test direct meta execution", Instructions = "Use the summarize step.",
            Location = "/skills/identity-flow", Kind = SkillKind.Meta, FinalTextMode = "step:summarize",
            Composition = new MetaSkillComposition
            {
                Steps = [new MetaSkillStepDefinition { Id = "summarize", Kind = "llm_chat" }]
            }
        };
        var runtime = CreateRuntime(services, new Provider(), maf, enabled, initialSkills: [skill]);
        var session = NewSession();

        Assert.Contains("not found", await runtime.InvokeMetaSkillAsync(session, "missing", "input", Ct));
        Assert.Empty(session.HarnessTurnAttributions ?? []);
        Assert.Contains("done", await runtime.InvokeMetaSkillAsync(session, skill.Name, "input", Ct));

        var usage = Assert.Single(_usage.RecentTurns(session.Id));
        Assert.Equal(enabled, usage.HarnessTurnId is not null);
        Assert.Equal(6, session.GetTotalTokens());
        Assert.Equal(4, Assert.Single(_usage.Snapshot()).InputTokens);
    }

    [Theory]
    [InlineData(false, "missing.txt", "failure")]
    [InlineData(true, "missing.txt", "failure")]
    [InlineData(false, "denied.txt", "denied")]
    [InlineData(false, "present.txt", null)]
    [InlineData(true, "present.txt", null)]
    public async Task Run_WhenReadReturnsErrorText_ShouldAuditTheReportedOutcome(bool maf, string file, string? expected)
    {
        using var services = new ServiceCollection().BuildServiceProvider();
        var allowed = Directory.CreateDirectory(Path.Join(_storage, "allowed")).FullName;
        await File.WriteAllTextAsync(Path.Join(allowed, "present.txt"), "Error: this is file content.", Ct);
        var path = Path.Join(file == "denied.txt" ? _storage : allowed, file);
        var provider = new Provider
        {
            RequestTool = true, ToolName = "read_file", Arguments = new Dictionary<string, object?> { ["path"] = path }
        };
        var runtime = CreateRuntime(services, provider, maf, enabled: true, evidence: true,
            tools: [new OpenClaw.Agent.Tools.FileReadTool(new ToolingConfig { AllowedReadRoots = [allowed] })]);

        await runtime.RunAsync(NewSession(), "read it", Ct);

        var audit = Assert.Single(_audit.SnapshotRecent(10));
        Assert.Equal(expected, audit.ReportedOutcome);
        Assert.Equal(1, audit.ReadOperation?.CallOrdinal);
        Assert.False(audit.Failed);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Run_WhenLessonExpiredBeforeTurn_ShouldAttributeOnlyTheRemainingCatalog(bool maf)
    {
        using var services = new ServiceCollection().BuildServiceProvider();
        var lesson = new SkillDefinition
        {
            Name = "lesson-recovery-read-file-timeout", Description = "When read_file times out",
            Instructions = "Narrow the read.", Location = "/managed/lesson", Source = SkillSource.Managed
        };
        var valid = true;
        var skills = new SkillsConfig { DeployedSkill = lesson, LessonIsValid = () => valid };
        var runtime = CreateRuntime(services, new Provider(), maf, enabled: true, initialSkills: [lesson], skillsConfig: skills);
        var before = runtime.CurrentHarnessSnapshotId;
        Assert.Single(runtime.LoadedSkills);
        valid = false;
        var session = NewSession();
        Assert.Equal("done", await runtime.RunAsync(session, "look it up", Ct));
        var turn = Assert.Single(session.HarnessTurnAttributions!);
        Assert.Equal(HarnessTurnAttributionStatuses.Stable, turn.Status);
        Assert.Empty(runtime.LoadedSkills);
        Assert.NotEqual(before, turn.HarnessSnapshotId);
        Assert.Equal(runtime.CurrentHarnessSnapshotId, turn.HarnessSnapshotId);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task Run_WhenToolVisibilityDiffers_ShouldKeepDefinitionAndCaptureActualExposure(bool maf, bool streaming)
    {
        using var services = new ServiceCollection().BuildServiceProvider();
        var skill = new SkillDefinition
        {
            Name = "private-skill", Description = "Sensitive metadata", Location = "/private/skill",
            Instructions = "Private instructions"
        };
        var hidden = new SkillDefinition
        {
            Name = "hidden", Description = "Hidden metadata", Location = "/private/hidden",
            Instructions = "Hidden instructions", DisableModelInvocation = true
        };
        var runtime = CreateRuntime(services, new Provider(), maf, enabled: true, observeUsage: true,
            initialSkills: [skill, hidden], evidence: true);
        var allowed = NewSession();
        var blocked = new Session { Id = "blocked", ChannelId = "test", SenderId = "test", RouteToolsDisabled = true };
        foreach (var session in new[] { allowed, blocked })
        {
            if (streaming)
            {
                await foreach (var _ in runtime.RunStreamingAsync(session, "private prompt", Ct)) { }
            }
            else
                Assert.Equal("done", await runtime.RunAsync(session, "private prompt", Ct));
        }

        var first = Assert.Single(_usage.RecentHarnessTurns(allowed.Id));
        var second = Assert.Single(_usage.RecentHarnessTurns(blocked.Id));
        Assert.Equal(first.HarnessSnapshotId, second.HarnessSnapshotId);
        var visible = Assert.IsType<HarnessCallExposure>(first.HarnessExposure);
        var empty = Assert.IsType<HarnessCallExposure>(second.HarnessExposure);
        Assert.Single(visible.Tools!);
        Assert.Empty(empty.Tools!);
        Assert.NotEqual(visible.ToolsetSha256, empty.ToolsetSha256);
        Assert.Equal(HarnessCallExposure.Digest(skill.Name), Assert.Single(visible.VisibleSkillIds!));
        Assert.Equal(HarnessCallExposure.Digest(streaming ? "stream-model" : "reported-model"), visible.ReportedModelSha256);
        var json = JsonSerializer.Serialize(first, TurnTokenUsageJsonContext.Default.TurnTokenUsageRecord);
        Assert.DoesNotContain("private", json, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("initial declaration", json);
        Assert.DoesNotContain("identity_lookup", json);
    }

    private IAgentRuntime CreateRuntime(IServiceProvider services, Provider provider, bool maf, bool enabled,
        bool observeUsage = false, bool compact = false, string? skillWorkspace = null, IReadOnlyList<ITool>? tools = null,
        IReadOnlyList<SkillDefinition>? initialSkills = null, bool evidence = false, LlmProviderConfig? llm = null,
        Func<Session, bool>? isContractBudgetSpent = null, long sessionTokenBudget = 0, SkillsConfig? skillsConfig = null)
    {
        var client = Substitute.For<IChatClient>();
        var memory = new FileMemoryStore(_storage, 4);
        var config = new GatewayConfig
        {
            SessionTokenBudget = sessionTokenBudget,
            Llm = llm ?? new LlmProviderConfig { Provider = "offline", Model = "identity-test" },
            Learning = new LearningConfig { HarnessIdentityEnabled = enabled, HarnessEvidenceArchiveEnabled = evidence },
            Memory = new MemoryConfig
            {
                StoragePath = _storage, EnableCompaction = compact, CompactionThreshold = 4, CompactionKeepRecent = 2
            },
            Skills = skillsConfig ?? new SkillsConfig { Load = new SkillLoadConfig { IncludeBundled = false, IncludeManaged = false } }
        };
        tools ??= [new TestTool("initial")];
        var skills = initialSkills ?? (skillWorkspace is null
            ? []
            : SkillLoader.LoadAll(config.Skills, skillWorkspace, NullLogger.Instance));
        var usageObserver = observeUsage ? new ProviderUsageTurnTokenUsageObserver(_usage) : null;
        if (!maf)
        {
            return new AgentRuntime(client, tools, memory, config.Llm, maxHistoryTurns: 20, providerUsage: _usage,
                llmExecutionService: provider, toolAuditLog: _audit, harnessSnapshotSink: enabled ? _sink : null,
                turnTokenUsageObserver: usageObserver, skills: skills, skillsConfig: config.Skills, skillWorkspacePath: skillWorkspace,
                enableCompaction: compact, compactionThreshold: 4, compactionKeepRecent: 2, gatewayConfig: config,
                isContractTokenBudgetExceeded: isContractBudgetSpent, sessionTokenBudget: sessionTokenBudget,
                goalService: services.GetService<IGoalService>());
        }

        var options = Options.Create(new MafOptions { EnableStreaming = true });
        var factory = new MafAgentRuntimeFactory(new MafAgentFactory(options, NullLoggerFactory.Instance, services),
            new MafSessionStateStore(config, options, NullLogger<MafSessionStateStore>.Instance),
            new MafTelemetryAdapter(), options, NullLoggerFactory.Instance);
        return factory.Create(new AgentRuntimeFactoryContext
        {
            Services = services,
            Config = config,
            RuntimeState = new GatewayRuntimeState { RequestedMode = "jit", EffectiveMode = GatewayRuntimeMode.Jit, DynamicCodeSupported = true },
            ChatClient = client,
            Tools = tools,
            MemoryStore = memory,
            RuntimeMetrics = new RuntimeMetrics(),
            ProviderUsage = _usage,
            LlmExecutionService = provider,
            Skills = skills,
            SkillsConfig = config.Skills,
            WorkspacePath = skillWorkspace,
            PluginSkillDirs = [],
            Logger = NullLogger.Instance,
            Hooks = [],
            RequireToolApproval = false,
            ApprovalRequiredTools = [],
            ToolAuditLog = _audit,
            TurnTokenUsageObserver = usageObserver,
            IsContractTokenBudgetExceeded = isContractBudgetSpent,
            HarnessSnapshotSink = enabled ? _sink : null
        });
    }

    private static Session NewSession() => new() { Id = "identity-session", ChannelId = "test", SenderId = "test" };

    public void Dispose()
    {
        _audit.Dispose();
        if (Directory.Exists(_storage))
            Directory.Delete(_storage, recursive: true);
    }

    private sealed class RecordingSink : IHarnessSnapshotSink
    {
        public List<HarnessSnapshot> Snapshots { get; } = [];
        public void Publish(HarnessSnapshot snapshot) => Snapshots.Add(snapshot);
    }

    private sealed class TestTool(string label) : ITool
    {
        public string Name => "identity_lookup";
        public string Description => label + " declaration";
        public string ParameterSchema => """{"type":"object","properties":{}}""";
        public ValueTask<string> ExecuteAsync(string argumentsJson, CancellationToken ct) => ValueTask.FromResult(label + " result");
    }

    private sealed class HangingTool : ITool
    {
        public string Name => "hanging_tool";
        public string Description => "Waits until cancelled.";
        public string ParameterSchema => """{"type":"object","properties":{}}""";
        public bool Started { get; private set; }

        public async ValueTask<string> ExecuteAsync(string argumentsJson, CancellationToken ct)
        {
            Started = true;
            await Task.Delay(Timeout.Infinite, ct);
            return "unreachable";
        }
    }

    private sealed class Provider : ILlmExecutionService
    {
        private int _calls;
        public bool RequestTool { get; init; }
        public string ToolName { get; init; } = "identity_lookup";
        public IDictionary<string, object?>? Arguments { get; init; }
        public Func<int, ChatOptions, Task>? OnCall { get; set; }
        public CircuitState DefaultCircuitState => CircuitState.Closed;

        public async Task<LlmExecutionResult> GetResponseAsync(Session session, IReadOnlyList<ChatMessage> messages, ChatOptions options,
            TurnContext turnContext, LlmExecutionEstimate estimate, CancellationToken ct)
        {
            var call = ++_calls;
            if (OnCall is not null)
                await OnCall(call, options);
            var message = RequestTool && call == 1
                ? new ChatMessage(ChatRole.Assistant, [new FunctionCallContent("provider-call", ToolName, Arguments)])
                : new ChatMessage(ChatRole.Assistant, "done");
            return new LlmExecutionResult
            {
                ProviderId = "offline",
                ModelId = "identity-test",
                Response = new ChatResponse(message) { ModelId = "reported-model", Usage = new UsageDetails { InputTokenCount = 4, OutputTokenCount = 2 } }
            };
        }

        public Task<LlmStreamingExecutionResult> StartStreamingAsync(Session session, IReadOnlyList<ChatMessage> messages, ChatOptions options,
            TurnContext turnContext, LlmExecutionEstimate estimate, CancellationToken ct)
            => Task.FromResult(new LlmStreamingExecutionResult { ProviderId = "offline", ModelId = "identity-test", Updates = StreamAsync(ct) });

        private static async IAsyncEnumerable<ChatResponseUpdate> StreamAsync([EnumeratorCancellation] CancellationToken ct)
        {
            await Task.Yield();
            ct.ThrowIfCancellationRequested();
            yield return new ChatResponseUpdate(ChatRole.Assistant, "done") { ModelId = "stream-model" };
            yield return new ChatResponseUpdate { Contents = [new UsageContent(new UsageDetails { InputTokenCount = 4, OutputTokenCount = 2 })] };
        }
    }
}
