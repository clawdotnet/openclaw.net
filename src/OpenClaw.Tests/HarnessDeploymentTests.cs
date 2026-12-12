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

public sealed class HarnessDeploymentTests : IDisposable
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
    private HarnessDeploymentService Deployment => new(_config, _learning, _validation, _evidence, _ledger);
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

    private AgentRuntime Start(bool approval = true)
    {
        _config.Skills.DeployedSkill = null;
        return new AgentRuntime(Substitute.For<IChatClient>(), [], _memory, _config.Llm, 10,
            SkillLoader.LoadAll(_config.Skills, null, NullLogger.Instance), skillsConfig: _config.Skills,
            requireToolApproval: approval, recall: _config.Memory.Recall, harnessSnapshotSink: _sink);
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
        var candidate = proposal.HarnessEvolution!.Candidate!;
        var id = runtime.CurrentHarnessSnapshotId!;
        var before = new HarnessObservation("fail", 1, 1, 1, 1, 0, "fixture", id);
        var pair = HarnessComparison.Pair(candidate.Payload, "fix", "fresh", before, before with { Outcome = "pass" });
        var digest = new string('a', 64);
        var envelope = HarnessComparison.Seal(new(1, proposal.Id, id, candidate.PayloadDigest, candidate.EvaluationSpecDigest,
            "1", digest, digest, digest, "simulated", "complete", "improved", [pair]), _key);
        Assert.NotNull(await HarnessComparisonImport.ImportAsync(proposal.Id, envelope, _config.Learning,
            _learning, runtime, _evidence, _ledger, "operator", Ct));
        return (proposal.Id, new(id, candidate.PayloadDigest, envelope.Digest));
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
        await Deployment.ChangeAsync(id, null, true, active, "operator", Ct);
        var restored = Start();
        await Deployment.ActivateAsync(restored, Ct);
        Assert.Equal("Respond in two sentences.", Assert.Single(restored.LoadedSkills).Instructions);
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
