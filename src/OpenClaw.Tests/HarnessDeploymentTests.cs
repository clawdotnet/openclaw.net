using System.Security.Cryptography;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using OpenClaw.Agent;
using OpenClaw.Core.Abstractions;
using OpenClaw.Core.Features;
using OpenClaw.Core.Models;
using OpenClaw.Core.Observability;
using OpenClaw.Core.Skills;
using OpenClaw.Gateway;
using Xunit;

namespace OpenClaw.Tests;

public sealed partial class HarnessDeploymentTests : IDisposable
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;
    private readonly string _root = Directory.CreateTempSubdirectory("deploy-").FullName;
    private readonly ECDsa _key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
    private readonly GatewayConfig _config = new();
    private readonly IMemoryStore _memory = Substitute.For<IMemoryStore, IMemoryNoteSearch, ISessionSearchStore>();
    private readonly FileFeatureStore _store;
    private readonly LearningService _learning;
    private readonly GovernanceLedgerService _ledger;
    private readonly EvidenceBundleService _evidence;
    private readonly HarnessCandidateValidationService _validation;
    private readonly Sink _sink = new();
    private HarnessDeploymentService Deployment { get; set; } = null!;
    private const string Markdown = "---\nname: concise\ndescription: Brief answers\n---\nRespond in one sentence.";
    private static HarnessCandidateEdit Skill => new()
    {
        ApplyMode = "skill_update", Component = "skills", Skill = new("concise", Markdown)
    };

    public HarnessDeploymentTests()
    {
        _config.Memory.StoragePath = _root;
        _config.Skills.Load.ManagedRoot = Path.Join(_root, "managed");
        _config.Skills.Load.IncludeBundled = false;
        _config.Learning.HarnessEvolutionEnabled = true;
        _config.Learning.HarnessIdentityEnabled = true;
        _config.Learning.HarnessApplyEnabled = true;
        _config.Learning.HarnessEvaluatorPublicKey = Convert.ToBase64String(_key.ExportSubjectPublicKeyInfo());
        _config.Learning.HarnessCandidateEvaluation = new()
        {
            Id = "corpus", EvaluatorVersion = "1", CorpusSha256 = new string('a', 64), ScenarioIds = ["fix"]
        };
        _store = new FileFeatureStore(_root);
        var snapshots = Substitute.For<IHarnessSnapshotStore>();
        snapshots.GetAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(args => new ValueTask<HarnessSnapshot?>(_sink.Snapshots.GetValueOrDefault(args.Arg<string>())));
        _validation = new HarnessCandidateValidationService(_config, _memory, snapshots);
        _learning = new LearningService(_config.Learning, _store, _store, _store, (ISessionSearchStore)_memory,
            NullLogger<LearningService>.Instance, candidateValidation: _validation);
        var events = new RuntimeEventStore(_root, NullLogger<RuntimeEventStore>.Instance);
        _evidence = new EvidenceBundleService(new FileEvidenceBundleStore(_root), events, NullLogger<EvidenceBundleService>.Instance);
        _ledger = new GovernanceLedgerService(new FileGovernanceLedgerStore(_root), events, null, NullLogger<GovernanceLedgerService>.Instance);
    }

    private AgentRuntime Start(bool approval = true, HarnessLessonService? lessons = null)
    {
        _config.Skills.DeployedSkill = null;
        _config.Skills.LessonIsValid = null;
        Deployment = new(_config, _learning, _validation, _evidence, _ledger, lessons: lessons);
        return new AgentRuntime(Substitute.For<IChatClient>(), lessons is null ? [] : [new ReadFixture()], _memory, _config.Llm, 10,
            SkillLoader.LoadAll(_config.Skills, null, NullLogger.Instance), skillsConfig: _config.Skills,
            requireToolApproval: approval, recall: Deployment.RuntimeConfig.Memory.Recall, harnessSnapshotSink: _sink);
    }

    private static HarnessEvolutionProposalCreateRequest Request(IAgentRuntime runtime, HarnessCandidateEdit edit,
        string? mode = null, bool auto = false) => new()
    {
        Component = edit.Component!, ApplyMode = mode ?? edit.ApplyMode, ProposedChange = "Reduce excess output.",
        IsAutoApplicable = auto, Candidate = new()
        {
            BaseSnapshotId = runtime.CurrentHarnessSnapshotId, EvaluationSpecId = "corpus",
            Edits = [edit], ExpectedTransitions = [new("fix", "fail", "pass")]
        }
    };

    private async Task<(string Id, HarnessApplyRequest Approval)> PrepareAsync(IAgentRuntime runtime)
    {
        var proposal = await _learning.CreateHarnessChangeProposalAsync(Request(runtime, Skill), Ct, runtime);
        return (proposal.Id, await ImportAsync(runtime, proposal));
    }

    private async Task<HarnessApplyRequest> ImportAsync(IAgentRuntime runtime, LearningProposal proposal, bool improved = true, string? evidenceClass = null)
    {
        var candidate = proposal.HarnessEvolution!.Candidate!;
        var id = runtime.CurrentHarnessSnapshotId!;
        evidenceClass ??= proposal.HarnessEvolution.Lesson is null ? "fixture" : improved ? "sealed" : "behavioral";
        var live = evidenceClass != "fixture";
        var before = new HarnessObservation("fail", 1, 3, 1, 1, 0, live ? "gpt-4o" : "fixture", id);
        var pair = HarnessComparison.Pair(candidate.Payload, "fix", "fresh", before, before with { Outcome = improved ? "pass" : "fail" });
        var digest = new string('a', 64);
        var report = new HarnessComparisonReport(1, proposal.Id, id, candidate.PayloadDigest, candidate.EvaluationSpecDigest,
            "1", digest, digest, digest, live ? "live" : "simulated", "complete", HarnessComparison.Verdict([pair], "complete"), [pair]);
        if (evidenceClass is "behavioral" or "sealed")
        {
            var proof = new HarnessRecoveryEvidence(HarnessRecoveryGate.Grader, "native", "fix", "reading", "read_file", "timeout",
                new(1, false, "unresolved"), new(2, true, improved ? "recovered" : "unsupported"));
            report = report with { Recovery = proof };
            if (evidenceClass == "sealed")
            {
                var seal = new HarnessRecoveryHoldout(HarnessComparison.Seal(report).Digest, new string('b', 64), 9, 5, 4, true, 1);
                report = report with { Recovery = proof with { Holdout = seal } };
            }
        }
        var envelope = HarnessComparison.Seal(report, _key);
        Assert.NotNull(await HarnessComparisonImport.ImportAsync(proposal.Id, envelope, _config.Learning,
            _learning, runtime, _evidence, _ledger, "operator", Ct));
        return new(id, candidate.PayloadDigest, envelope.Digest);
    }

    [Fact]
    public async Task ChangeAsync_WhenSkillApproved_ShouldStageThenActivateAndRollBackOnce()
    {
        var original = Start();
        var (id, binding) = await PrepareAsync(original);
        Task<LearningProposal> Apply() => Deployment.ChangeAsync(id, binding, false, original, "operator", Ct);
        await Assert.ThrowsAsync<HarnessDeploymentConflictException>(Apply);
        var reviewed = await _learning.ApproveAsync(id, original, Ct);
        Assert.Null(reviewed!.HarnessApplication);
        var staged = (await Apply()).HarnessApplication!;
        Assert.Equal("restart_required", staged.State);
        Assert.NotNull(await _evidence.AddItemAsync("evb_" + binding.EvaluationDigest,
            new EvidenceItem { Kind = EvidenceItemKinds.Note, Title = "Additional operator evidence" }, Ct));
        Assert.Empty(original.LoadedSkills);
        Assert.Equal(binding.BaseSnapshotId, original.CurrentHarnessSnapshotId);
        Assert.Equal(staged, (await Apply()).HarnessApplication);
        Assert.Equal("harness_apply", (await _ledger.GetAsync(staged.ApplyLedgerId, Ct))!.ActionType);

        // Recover a committed journal entry whose proposal projection never reached disk.
        await _store.SaveProposalAsync(reviewed, Ct);
        var active = Start();
        await Deployment.ActivateAsync(active, Ct);
        Assert.Equal("Respond in one sentence.", Assert.Single(active.LoadedSkills).Instructions);
        Assert.NotEqual(binding.BaseSnapshotId, active.CurrentHarnessSnapshotId);
        var applied = (await _learning.GetAsync(id, Ct))!.HarnessApplication!;
        Assert.Equal("applied", applied.State);
        Assert.Equal(active.CurrentHarnessSnapshotId, applied.ActivatedSnapshotId);
        await active.ReloadSkillsAsync(Ct);
        Assert.Equal(applied.ActivatedSnapshotId, active.CurrentHarnessSnapshotId);

        Task<LearningProposal> Rollback() => Deployment.ChangeAsync(id, null, true, active, "operator", Ct);
        var pending = (await Rollback()).HarnessApplication!;
        Assert.Equal("rollback_restart_required", pending.State);
        Assert.Equal(pending, (await Rollback()).HarnessApplication);
        Assert.Single(active.LoadedSkills);
        var restored = Start();
        await Deployment.ActivateAsync(restored, Ct);
        Assert.Empty(restored.LoadedSkills);
        var result = await Rollback();
        Assert.Equal("approved", result.Status);
        Assert.Equal("rolled_back", result.HarnessApplication!.State);
        Assert.Equal(binding.BaseSnapshotId, result.HarnessApplication.RestoredSnapshotId);
        Assert.Equal("harness_rollback", (await _ledger.GetAsync(pending.RollbackLedgerId!, Ct))!.ActionType);
        await Assert.ThrowsAsync<HarnessDeploymentConflictException>(Apply);
    }

    [Fact]
    public async Task ChangeAsync_WhenDisabledUntrustedOrDrifted_ShouldKeepHistoricalApproval()
    {
        var runtime = Start();
        var (id, binding) = await PrepareAsync(runtime);
        await _learning.ApproveAsync(id, runtime, Ct);
        Task Reject(HarnessApplyRequest request) => Assert.ThrowsAsync<HarnessDeploymentConflictException>(() =>
            Deployment.ChangeAsync(id, request, false, runtime, "operator", Ct));
        _config.Learning.HarnessApplyEnabled = false;
        await Reject(binding);
        _config.Learning.HarnessApplyEnabled = true;
        await Reject(binding with { CandidateDigest = "wrong" });
        await Reject(binding with { BaseSnapshotId = "wrong" });
        await Reject(binding with { EvaluationDigest = new string('f', 64) });
        using var other = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        _config.Learning.HarnessEvaluatorPublicKey = Convert.ToBase64String(other.ExportSubjectPublicKeyInfo());
        await Reject(binding);
        _config.Learning.HarnessEvaluatorPublicKey = Convert.ToBase64String(_key.ExportSubjectPublicKeyInfo());
        _config.Skills.Entries["concise"] = new();
        await Reject(binding);
        _config.Skills.Entries.Clear();
        await Assert.ThrowsAsync<HarnessDeploymentConflictException>(() => Deployment.ChangeAsync(id, binding, false, Start(false), "operator", Ct));
        Assert.Equal("approved", (await _learning.GetAsync(id, Ct))!.Status);
        Assert.Null((await _learning.GetAsync(id, Ct))!.HarnessApplication);
    }

    [Fact]
    public async Task ActivateAsync_WhenBaseChangesBeforeRestart_ShouldLeaveOriginalAvailableForCancellation()
    {
        var original = Start();
        var (id, binding) = await PrepareAsync(original);
        await _learning.ApproveAsync(id, original, Ct);
        await Deployment.ChangeAsync(id, binding, false, original, "operator", Ct);
        var changed = Start(approval: false);
        await Deployment.ActivateAsync(changed, Ct);
        Assert.Empty(changed.LoadedSkills);
        Assert.Equal("restart_required", (await _learning.GetAsync(id, Ct))!.HarnessApplication!.State);
        var cancelled = await Deployment.ChangeAsync(id, null, true, changed, "operator", Ct);
        Assert.Equal(changed.CurrentHarnessSnapshotId, cancelled.HarnessApplication!.RestoredSnapshotId);
        Assert.Equal("approved", cancelled.Status);
    }

    [Theory]
    [InlineData("spec")]
    [InlineData("base64")]
    [InlineData("key")]
    public async Task ActivateAsync_WhenStagedBindingIsInvalid_ShouldKeepOriginalAndAllowCancellation(string change)
    {
        var original = Start();
        var (id, binding) = await PrepareAsync(original);
        await _learning.ApproveAsync(id, original, Ct);
        await Deployment.ChangeAsync(id, binding, false, original, "operator", Ct);
        switch (change)
        {
            case "spec": _config.Learning.HarnessCandidateEvaluation = null; break;
            case "base64": _config.Learning.HarnessEvaluatorPublicKey = "not base64"; break;
            case "key": _config.Learning.HarnessEvaluatorPublicKey = Convert.ToBase64String([1, 2, 3]); break;
        }
        var restarted = Start();
        await Deployment.ActivateAsync(restarted, Ct);
        Assert.Empty(restarted.LoadedSkills);
        Assert.Equal("restart_required", (await _learning.GetAsync(id, Ct))!.HarnessApplication!.State);
        var cancelled = await Deployment.ChangeAsync(id, null, true, restarted, "operator", Ct);
        Assert.Equal("rolled_back", cancelled.HarnessApplication!.State);
    }

    [Theory]
    [InlineData("spec")]
    [InlineData("key")]
    [InlineData("base")]
    public async Task ActivateAsync_WhenAppliedVersionCannotBeVerified_ShouldRunOriginalAndAllowRecoveryOrRollback(string change)
    {
        var original = Start();
        var (id, binding) = await PrepareAsync(original);
        await _learning.ApproveAsync(id, original, Ct);
        await Deployment.ChangeAsync(id, binding, false, original, "operator", Ct);
        await Deployment.ActivateAsync(Start(), Ct);
        var spec = _config.Learning.HarnessCandidateEvaluation;
        var key = _config.Learning.HarnessEvaluatorPublicKey;
        if (change == "spec")
            _config.Learning.HarnessCandidateEvaluation = null;
        if (change == "key")
            _config.Learning.HarnessEvaluatorPublicKey = "not base64";

        var blocked = Start(approval: change != "base");
        await Deployment.ActivateAsync(blocked, Ct);
        Assert.Empty(blocked.LoadedSkills);
        Assert.Equal("blocked", (await _learning.GetAsync(id, Ct))!.HarnessApplication!.State);
        Assert.True((await _learning.GetDetailAsync(id, Ct))!.CanRollback);

        _config.Learning.HarnessCandidateEvaluation = spec;
        _config.Learning.HarnessEvaluatorPublicKey = key;
        var recovered = Start();
        await Deployment.ActivateAsync(recovered, Ct);
        Assert.Single(recovered.LoadedSkills);
        Assert.Equal("applied", (await _learning.GetAsync(id, Ct))!.HarnessApplication!.State);

        _config.Learning.HarnessCandidateEvaluation = null;
        blocked = Start();
        await Deployment.ActivateAsync(blocked, Ct);
        var result = (await Deployment.ChangeAsync(id, null, true, blocked, "operator", Ct, "key rotated")).HarnessApplication!;
        Assert.Equal("rolled_back", result.State);
        Assert.Equal(blocked.CurrentHarnessSnapshotId, result.RestoredSnapshotId);
        Assert.Equal("key rotated", (await _ledger.GetAsync(result.RollbackLedgerId!, Ct))!.Metadata!.Properties["reason"]);
        Assert.False(Deployment.HasOpenVersion());
    }

    [Theory]
    [InlineData("permissions", false)]
    [InlineData("permissions", true)]
    [InlineData("record", false)]
    [InlineData("record", true)]
    public async Task ActivateAsync_WhenJournalCannotBeRead_ShouldRunOriginalAndRefuseChangesUntilRepaired(string damage, bool enabled)
    {
        Assert.SkipWhen(damage == "permissions" && OperatingSystem.IsWindows(), "Requires Unix file permissions.");
        var original = Start();
        var (id, binding) = await PrepareAsync(original);
        await _learning.ApproveAsync(id, original, Ct);
        await Deployment.ChangeAsync(id, binding, false, original, "operator", Ct);
        await Deployment.ChangeAsync(id, null, true, original, "operator", Ct);
        var journal = Path.Join(_root, "harness-deployments");
        var record = Assert.Single(Directory.GetFiles(journal, "*.json"));
        var content = await File.ReadAllTextAsync(record, Ct);
        if (damage == "record")
            await File.WriteAllTextAsync(record, content[..20], Ct);
        else if (!OperatingSystem.IsWindows())
            File.SetUnixFileMode(journal, (UnixFileMode)Convert.ToInt32("770", 8));
        _config.Learning.HarnessApplyEnabled = enabled;

        var restarted = Start();
        Assert.False(Deployment.HasOpenVersion());
        await Deployment.ActivateAsync(restarted, Ct);
        Assert.Empty(restarted.LoadedSkills);
        _config.Learning.HarnessApplyEnabled = true;
        await Assert.ThrowsAsync<InvalidDataException>(() => Deployment.ChangeAsync(id, null, true, restarted, "operator", Ct));

        if (damage == "record")
            await File.WriteAllTextAsync(record, content, Ct);
        else if (!OperatingSystem.IsWindows())
            File.SetUnixFileMode(journal, (UnixFileMode)Convert.ToInt32("700", 8));
        var repaired = await Deployment.ChangeAsync(id, null, true, restarted, "operator", Ct);
        Assert.Equal("rolled_back", repaired.HarnessApplication!.State);
    }

    [Theory]
    [InlineData("spec")]
    [InlineData("scenario")]
    [InlineData("proposal")]
    public async Task ActivateAsync_WhenBindingChangesDuringPendingRollback_ShouldFinishRollback(string change)
    {
        var original = Start();
        var (id, binding) = await PrepareAsync(original);
        await _learning.ApproveAsync(id, original, Ct);
        await Deployment.ChangeAsync(id, binding, false, original, "operator", Ct);
        var active = Start();
        await Deployment.ActivateAsync(active, Ct);
        await Deployment.ChangeAsync(id, null, true, active, "operator", Ct);
        if (change == "proposal")
            await DamageProposalAsync(id);
        else
            _config.Learning.HarnessCandidateEvaluation = change == "spec" ? null : new()
            {
                Id = "corpus", EvaluatorVersion = "1", CorpusSha256 = new string('a', 64), ScenarioIds = ["other"]
            };

        var restored = Start();
        await Deployment.ActivateAsync(restored, Ct);

        Assert.False(Deployment.HasOpenVersion());
        var result = (await Deployment.ChangeAsync(id, null, true, restored, "operator", Ct)).HarnessApplication!;
        Assert.Equal("rolled_back", result.State);
        Assert.Equal(binding.BaseSnapshotId, result.RestoredSnapshotId);
    }

    [Fact]
    public async Task ActivateAsync_WhenRollbackDecisionIsMissing_ShouldKeepRollbackPending()
    {
        var original = Start();
        var (id, binding) = await PrepareAsync(original);
        await _learning.ApproveAsync(id, original, Ct);
        await Deployment.ChangeAsync(id, binding, false, original, "operator", Ct);
        var active = Start();
        await Deployment.ActivateAsync(active, Ct);
        var pending = (await Deployment.ChangeAsync(id, null, true, active, "operator", Ct)).HarnessApplication!;
        foreach (var file in Directory.GetFiles(Path.Join(_root, "harness", "governance"), "*.json"))
            File.Delete(file);
        Assert.Null(await _ledger.GetAsync(pending.RollbackLedgerId!, Ct));

        await Deployment.ActivateAsync(Start(), Ct);

        Assert.True(Deployment.HasOpenVersion());
        Assert.Equal("rollback_restart_required", (await _learning.GetAsync(id, Ct))!.HarnessApplication!.State);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ChangeAsync_WhenProposalCannotBeRead_ShouldCancelFromJournal(bool blocked)
    {
        var original = Start();
        var (id, binding) = await PrepareAsync(original);
        await _learning.ApproveAsync(id, original, Ct);
        await Deployment.ChangeAsync(id, binding, false, original, "operator", Ct);
        if (blocked)
            await Deployment.ActivateAsync(Start(), Ct);
        await DamageProposalAsync(id);
        var restarted = Start();
        await Deployment.ActivateAsync(restarted, Ct);
        Assert.Empty(restarted.LoadedSkills);
        Assert.True(await Deployment.MayHaveVersionAsync(id, Ct));
        Assert.False(await Deployment.MayHaveVersionAsync("lp_unknown", Ct));

        var result = await Deployment.ChangeAsync(id, null, true, restarted, "operator", Ct);

        Assert.Equal(id, result.Id);
        Assert.Equal("rolled_back", result.HarnessApplication!.State);
        Assert.Equal("harness_rollback", (await _ledger.GetAsync(result.HarnessApplication.RollbackLedgerId!, Ct))!.ActionType);
        Assert.False(Deployment.HasOpenVersion());
    }

    private async Task DamageProposalAsync(string id)
    {
        foreach (var file in Directory.GetFiles(Path.Join(_root, "learning-proposals"), "*.json"))
            await File.WriteAllTextAsync(file, "{", Ct);
        Assert.Null(await _learning.GetAsync(id, Ct));
    }

    [Fact]
    public async Task LoadAll_WhenWorkspaceSkillTakesDeployedName_ShouldRefuseReloadButAllowListing()
    {
        var workspace = Directory.CreateDirectory(Path.Join(_root, "workspace", "skills", "concise")).FullName;
        await File.WriteAllTextAsync(Path.Join(workspace, "SKILL.md"), Markdown, Ct);
        _config.Skills.DeployedSkill = SkillLoader.PreviewTextManagedSkill(Markdown,
            Path.Join(_root, "managed", "concise"), _config.Skills, NullLogger.Instance);
        var path = Path.Join(_root, "workspace");

        Assert.Throws<InvalidOperationException>(() => SkillLoader.LoadAll(_config.Skills, path, NullLogger.Instance));
        var listed = SkillLoader.LoadAll(_config.Skills, path, NullLogger.Instance, null, allowDeployedConflict: true);
        Assert.Equal(SkillSource.Workspace, Assert.Single(listed).Source);
    }

    [Fact]
    public async Task CreateHarnessChangeProposalAsync_WhenApprovedDuplicateCannotBeApplied_ShouldCreateANewProposal()
    {
        var runtime = Start();
        var (id, binding) = await PrepareAsync(runtime);
        await _learning.ApproveAsync(id, runtime, Ct);
        Assert.Equal(id, (await _learning.CreateHarnessChangeProposalAsync(Request(runtime, Skill), Ct, runtime)).Id);
        await Deployment.ChangeAsync(id, binding, false, runtime, "operator", Ct);
        Assert.Equal(id, (await _learning.CreateHarnessChangeProposalAsync(Request(runtime, Skill), Ct, runtime)).Id);
        await Deployment.ChangeAsync(id, null, true, runtime, "operator", Ct);

        var second = await _learning.CreateHarnessChangeProposalAsync(Request(runtime, Skill), Ct, runtime);
        Assert.NotEqual(id, second.Id);
        await _store.SaveProposalAsync(new LearningProposal
        {
            Id = second.Id, Kind = second.Kind, Status = LearningProposalStatus.Approved, ActorId = second.ActorId,
            ProposalFingerprint = second.ProposalFingerprint, HarnessEvolution = second.HarnessEvolution,
            ReviewedAtUtc = DateTimeOffset.UtcNow.AddDays(-2), UpdatedAtUtc = DateTimeOffset.UtcNow.AddDays(-2)
        }, Ct);
        var third = await _learning.CreateHarnessChangeProposalAsync(Request(runtime, Skill), Ct, runtime);
        Assert.DoesNotContain(third.Id, new[] { id, second.Id });
    }

    [Fact]
    public async Task InitialLoad_WhenWorkspaceServersFailOrAreDisabled_ShouldStillComplete()
    {
        foreach (var enabled in new[] { true, false })
        {
            var runtime = Substitute.For<IAgentRuntime>();
            runtime.ApplyMcpToolChangesAsync(default!, default!, default).ReturnsForAnyArgs(_ => throw new IOException());
            await using var registry = new OpenClaw.Agent.Plugins.McpServerToolRegistry(
                new OpenClaw.Core.Plugins.McpPluginsConfig(), NullLogger<OpenClaw.Agent.Plugins.McpServerToolRegistry>.Instance);
            await using var watcher = new McpWorkspaceWatcherService(registry, runtime, null,
                NullLogger<McpWorkspaceWatcherService>.Instance,
                new OpenClaw.Gateway.Mcp.McpConfigStore(_root, NullLogger<OpenClaw.Gateway.Mcp.McpConfigStore>.Instance),
                new OpenClaw.Agent.Tools.CapabilityBindingCache(), enabled);
            Assert.False(watcher.InitialLoad.IsCompleted);
            watcher.Start(Ct);
            await watcher.InitialLoad.WaitAsync(TimeSpan.FromSeconds(10), Ct);
        }
    }

    [Fact]
    public void LoadAll_WhenManagedRootContainsParentSegment_ShouldUseCanonicalLocation()
    {
        var actual = Directory.CreateDirectory(Path.Join(_root, "managed", "concise")).FullName;
        File.WriteAllText(Path.Join(actual, "SKILL.md"), Markdown);
        _config.Skills.Load.ManagedRoot = Path.Join(_root, "subdirectory", "..", "managed");

        var loaded = Assert.Single(SkillLoader.LoadAll(_config.Skills, null, NullLogger.Instance));
        Assert.Equal(actual, loaded.Location);
    }

    [Fact]
    public async Task ActivateAsync_WhenReloadFails_ShouldRemainStagedAndAllowCancellation()
    {
        var runtime = Start();
        var (id, binding) = await PrepareAsync(runtime);
        await _learning.ApproveAsync(id, runtime, Ct);
        await Deployment.ChangeAsync(id, binding, false, runtime, "operator", Ct);
        var broken = Substitute.For<IAgentRuntime>();
        broken.CurrentHarnessSnapshotId.Returns(binding.BaseSnapshotId);
        broken.LoadedSkills.Returns(Array.Empty<SkillDefinition>());
        broken.ReloadSkillsAsync(Arg.Any<CancellationToken>()).Returns(Task.FromException<IReadOnlyList<string>>(new IOException()));
        await Assert.ThrowsAsync<IOException>(() => Deployment.ActivateAsync(broken, Ct));
        Assert.Equal("restart_required", (await _learning.GetAsync(id, Ct))!.HarnessApplication!.State);
        var cancelled = await Deployment.ChangeAsync(id, null, true, runtime, "operator", Ct);
        Assert.Equal("rolled_back", cancelled.HarnessApplication!.State);
    }

    [Fact]
    public async Task ChangeAsync_WhenOwnedSkillIsEditedAfterActivation_ShouldRefuseToOverwriteIt()
    {
        var dir = Directory.CreateDirectory(Path.Join(_config.Skills.Load.ManagedRoot!, "concise")).FullName;
        var skill = Path.Join(dir, "SKILL.md");
        var original = Markdown.Replace("one sentence", "two sentences", StringComparison.Ordinal);
        await File.WriteAllTextAsync(skill, original, Ct);
        var hash = LearningService.ComputeDraftHash(original);
        var owner = new LearningProposal
        {
            Id = "lp_owner", Kind = LearningProposalKind.SkillDraft, Status = LearningProposalStatus.Approved,
            ManagedSkillPath = dir, SkillName = "concise", DraftContentHash = hash
        };
        await _store.SaveProposalAsync(owner, Ct);
        var runtime = Start();
        var (id, binding) = await PrepareAsync(runtime);
        await _learning.ApproveAsync(id, runtime, Ct);
        Task<LearningProposal> Apply() => Deployment.ChangeAsync(id, binding, false, runtime, "operator", Ct);
        await Assert.ThrowsAsync<HarnessDeploymentConflictException>(Apply);
        await File.WriteAllTextAsync(Path.Join(dir, ".openclaw-learning.json"),
            System.Text.Json.JsonSerializer.Serialize(new ManagedLearningSkillMetadata
            {
                CreatedByProposalId = owner.Id, SkillName = "concise", OriginalDraftHash = hash
            }, CoreJsonContext.Default.ManagedLearningSkillMetadata), Ct);
        await Apply();
        var active = Start();
        await Deployment.ActivateAsync(active, Ct);
        Assert.Equal("Respond in one sentence.", Assert.Single(active.LoadedSkills).Instructions);
        await File.AppendAllTextAsync(skill, " operator change", Ct);
        await Assert.ThrowsAsync<HarnessDeploymentConflictException>(() => Deployment.ChangeAsync(id, null, true, active, "operator", Ct));
        Assert.EndsWith(" operator change", await File.ReadAllTextAsync(skill, Ct));
        await File.WriteAllTextAsync(skill, original, Ct);
        var dependent = await Assert.ThrowsAsync<HarnessDeploymentConflictException>(() =>
            _learning.RollbackAsync(owner.Id, "not needed", active, Ct).AsTask());
        Assert.Contains(id, dependent.Message);
        Assert.True(File.Exists(skill));
        await Deployment.ChangeAsync(id, null, true, active, "operator", Ct);
        var restored = Start();
        await Deployment.ActivateAsync(restored, Ct);
        Assert.Equal("Respond in two sentences.", Assert.Single(restored.LoadedSkills).Instructions);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ActivateAsync_WhenSkillMetadataCannotBeRead_ShouldBlockAndRunOriginal(bool unreadable)
    {
        Assert.SkipWhen(unreadable && (OperatingSystem.IsWindows() || Environment.IsPrivilegedProcess),
            "Requires Unix file permissions and an unprivileged user.");
        var dir = Directory.CreateDirectory(Path.Join(_config.Skills.Load.ManagedRoot!, "concise")).FullName;
        var original = Markdown.Replace("one sentence", "two sentences", StringComparison.Ordinal);
        await File.WriteAllTextAsync(Path.Join(dir, "SKILL.md"), original, Ct);
        var hash = LearningService.ComputeDraftHash(original);
        await _store.SaveProposalAsync(new LearningProposal
        {
            Id = "lp_owner", Kind = LearningProposalKind.SkillDraft, Status = LearningProposalStatus.Approved,
            ManagedSkillPath = dir, SkillName = "concise", DraftContentHash = hash
        }, Ct);
        var metadata = Path.Join(dir, ".openclaw-learning.json");
        await File.WriteAllTextAsync(metadata, System.Text.Json.JsonSerializer.Serialize(new ManagedLearningSkillMetadata
        {
            CreatedByProposalId = "lp_owner", SkillName = "concise", OriginalDraftHash = hash
        }, CoreJsonContext.Default.ManagedLearningSkillMetadata), Ct);
        var runtime = Start();
        var (id, binding) = await PrepareAsync(runtime);
        await _learning.ApproveAsync(id, runtime, Ct);
        await Deployment.ChangeAsync(id, binding, false, runtime, "operator", Ct);
        await Deployment.ActivateAsync(Start(), Ct);
        if (unreadable && !OperatingSystem.IsWindows())
            File.SetUnixFileMode(metadata, UnixFileMode.None);
        else
            await File.WriteAllTextAsync(metadata, "{\"managedBy", Ct);

        var restarted = Start();
        await Deployment.ActivateAsync(restarted, Ct);

        Assert.Equal("blocked", (await _learning.GetAsync(id, Ct))!.HarnessApplication!.State);
        Assert.Equal("Respond in two sentences.", Assert.Single(restarted.LoadedSkills).Instructions);
    }

    [Fact]
    public async Task ChangeAsync_WhenReviewExpired_ShouldRefuseAndKeepApproved()
    {
        var runtime = Start();
        var (id, binding) = await PrepareAsync(runtime);
        var proposal = await _learning.GetAsync(id, Ct);
        await _store.SaveProposalAsync(new LearningProposal
        {
            Id = id, Kind = LearningProposalKind.HarnessChange, Status = LearningProposalStatus.Approved,
            ReviewedAtUtc = DateTimeOffset.UtcNow.AddDays(-2), HarnessEvolution = proposal!.HarnessEvolution
        }, Ct);
        var error = await Assert.ThrowsAsync<HarnessDeploymentConflictException>(() => Deployment.ChangeAsync(id, binding, false, runtime, "operator", Ct));
        Assert.Contains("expired", error.Message);
        Assert.Equal("approved", (await _learning.GetAsync(id, Ct))!.Status);
    }

    [Theory]
    [InlineData(2, null)]
    [InlineData(null, 1024)]
    [InlineData(4, 4096)]
    public async Task ChangeAsync_WhenRecallAccepted_ShouldPinRuntimeLimitsUntilRestartAndRestoreOnlyThoseLimits(
        int? notes, int? chars)
    {
        _config.Memory.Recall = new MemoryRecallConfig { Enabled = true, MaxNotes = 8, MaxChars = 8000 };
        var original = Start();
        var edit = new HarnessCandidateEdit
        {
            ApplyMode = "config_patch", Component = "memory", Recall = new() { MaxNotes = notes, MaxChars = chars }
        };
        var proposal = await _learning.CreateHarnessChangeProposalAsync(Request(original, edit), Ct, original);
        var id = proposal.Id;
        var candidate = proposal.HarnessEvolution!.Candidate!;
        await _learning.ApproveAsync(id, original, Ct);
        var unsigned = new HarnessApplyRequest(original.CurrentHarnessSnapshotId!, candidate.PayloadDigest, new string('c', 64));
        Task<LearningProposal> Apply(HarnessApplyRequest body) => Deployment.ChangeAsync(id, body, false, original, "operator", Ct);
        await Assert.ThrowsAsync<HarnessDeploymentConflictException>(() => Apply(unsigned));
        var binding = unsigned with
        {
            RecallAcceptanceSignature = Convert.ToBase64String(_key.SignHash(
                HarnessRecallAcceptance.Hash(id, candidate.EvaluationSpecDigest, unsigned)))
        };
        await Assert.ThrowsAsync<HarnessDeploymentConflictException>(() => Apply(binding with { EvaluationDigest = new string('d', 64) }));
        Assert.Equal("restart_required", (await Apply(binding)).HarnessApplication!.State);
        Assert.Equal(8, Deployment.RuntimeConfig.Memory.Recall.MaxNotes);
        Assert.Equal(8000, Deployment.RuntimeConfig.Memory.Recall.MaxChars);
        var active = Start();
        await Deployment.ActivateAsync(active, Ct);
        Assert.Equal(notes ?? 8, Deployment.RuntimeConfig.Memory.Recall.MaxNotes);
        Assert.Equal(chars ?? 8000, Deployment.RuntimeConfig.Memory.Recall.MaxChars);
        Assert.Equal(8, _config.Memory.Recall.MaxNotes);
        Assert.Equal(8000, _config.Memory.Recall.MaxChars);
        Assert.NotEqual(original.CurrentHarnessSnapshotId, active.CurrentHarnessSnapshotId);
        Assert.Equal("applied", (await _learning.GetAsync(id, Ct))!.HarnessApplication!.State);
        var after = active.CurrentHarnessSnapshotId;
        active = Start();
        await Deployment.ActivateAsync(active, Ct);
        Assert.Equal(after, active.CurrentHarnessSnapshotId);

        Task<LearningProposal> Rollback() => Deployment.ChangeAsync(id, null, true, active, "operator", Ct);
        var recall = Deployment.RuntimeConfig.Memory.Recall;
        var limit = recall.MaxChars;
        recall.MaxChars = 1111;
        await Assert.ThrowsAsync<HarnessDeploymentConflictException>(Rollback);
        recall.MaxChars = limit;
        Assert.Equal("rollback_restart_required", (await Rollback()).HarnessApplication!.State);
        Assert.Equal(limit, recall.MaxChars);
        _config.Memory.RegressionCaptureMaxFiles = 71;
        var restored = Start();
        await Deployment.ActivateAsync(restored, Ct);
        Assert.Equal(original.CurrentHarnessSnapshotId, restored.CurrentHarnessSnapshotId);
        Assert.Equal(71, Deployment.RuntimeConfig.Memory.RegressionCaptureMaxFiles);
        Assert.Equal("rolled_back", (await _learning.GetAsync(id, Ct))!.HarnessApplication!.State);
    }

    [Theory]
    [InlineData("skill_update", true)]
    [InlineData("config_patch", false)]
    [InlineData("policy_patch", false)]
    [InlineData("memory_update", false)]
    public async Task CreateHarnessChangeProposalAsync_WhenModeMismatchesOrAutomatic_ShouldReject(string mode, bool auto)
    {
        var runtime = Start();
        await Assert.ThrowsAsync<ArgumentException>(async () =>
            await _learning.CreateHarnessChangeProposalAsync(Request(runtime, Skill, mode, auto), Ct, runtime));
    }

    private sealed class Sink : IHarnessSnapshotSink
    {
        public Dictionary<string, HarnessSnapshot> Snapshots { get; } = [];
        public void Publish(HarnessSnapshot snapshot) => Snapshots[snapshot.Id] = snapshot;
    }

    public void Dispose()
    {
        _key.Dispose();
        Directory.Delete(_root, true);
    }
}
