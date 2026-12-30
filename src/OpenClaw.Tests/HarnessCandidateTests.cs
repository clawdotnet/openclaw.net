using System.Text.Json;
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

public sealed class HarnessCandidateTests : IDisposable
{
    private const string SkillText = "---\nname: compact-notes\ndescription: Keep project notes concise\n---\nSummarize known project facts in one sentence.";
    private readonly string _root = Path.Join(Path.GetTempPath(), "openclaw-candidate-tests", Guid.NewGuid().ToString("N"));
    private readonly GatewayConfig _config = new();
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public HarnessCandidateTests()
    {
        _config.Skills.Load.ManagedRoot = Path.Join(_root, "managed");
        _config.Learning.HarnessEvolutionEnabled = true;
        _config.Learning.HarnessCandidateEvaluation = new HarnessCandidateEvaluationSpec
        {
            Id = "notes-v1",
            EvaluatorVersion = "1",
            CorpusSha256 = new string('a', 64),
            ScenarioIds = ["note-budget", "recall-fact", "recall-citation"]
        };
        _config.Memory.Recall = new MemoryRecallConfig { Enabled = true, MaxNotes = 6, MaxChars = 2000 };
    }

    [Fact]
    public void Validate_WhenOrderAndLineEndingsDiffer_ShouldBindIdenticalPayloadAndSpec()
    {
        var request = Request(Snapshot().Id, SkillEdit(), RecallEdit(4)) with
        {
            ExpectedTransitions = [new("recall-fact", "fail", "pass"), new("note-budget", "fail", "pass")],
            AtRiskScenarioIds = ["recall-citation", "recall-fact"]
        };
        var spec = _config.Learning.HarnessCandidateEvaluation!;
        var reordered = request with
        {
            Edits = [RecallEdit(4), SkillEdit(markdown: SkillText.Replace("\n", "\r\n", StringComparison.Ordinal))],
            ExpectedTransitions = request.ExpectedTransitions.Reverse().ToArray(),
            AtRiskScenarioIds = request.AtRiskScenarioIds.Reverse().ToArray()
        };

        var first = HarnessCandidateValidator.Validate(request, spec);
        var second = HarnessCandidateValidator.Validate(reordered, spec with { ScenarioIds = spec.ScenarioIds.Reverse().ToArray() });

        Assert.True(first.Result.IsValid);
        Assert.True(second.Result.IsValid);
        Assert.Equal(first.Candidate!.PayloadDigest, second.Candidate!.PayloadDigest);
        Assert.Equal(first.Candidate.EvaluationSpecDigest, second.Candidate.EvaluationSpecDigest);
        Assert.NotEqual(first.Candidate.PayloadDigest,
            HarnessCandidateValidator.Validate(request with { Edits = [SkillEdit(), RecallEdit(5)] }, spec).Candidate!.PayloadDigest);
    }

    [Theory]
    [InlineData("\r\r\n")]
    [InlineData("\r")]
    public void Validate_WhenMarkdownUsesMixedLineEndings_ShouldRemainCanonical(string lineEnding)
    {
        var spec = _config.Learning.HarnessCandidateEvaluation!;
        var request = Request(Snapshot().Id, SkillEdit(markdown: SkillText + lineEnding + "More text."));
        var first = HarnessCandidateValidator.Validate(request, spec).Candidate!;
        var repeated = HarnessCandidateValidator.Validate(first.Payload, spec).Candidate!;

        Assert.DoesNotContain('\r', first.Payload.Edits[0].Skill!.Markdown);
        Assert.Equal(first.PayloadDigest, repeated.PayloadDigest);
    }

    [Theory]
    [InlineData("../outside")]
    [InlineData("..\\outside")]
    [InlineData("/tmp/absolute")]
    [InlineData("c:\\absolute")]
    [InlineData("skill:stream")]
    [InlineData("skill%2fchild")]
    public void Validate_WhenSkillNameEncodesPath_ShouldReject(string name)
    {
        var request = Request(Snapshot().Id, SkillEdit(name));
        var outcome = HarnessCandidateValidator.Validate(request, _config.Learning.HarnessCandidateEvaluation);

        Assert.Null(outcome.Candidate);
        Assert.Contains(outcome.Result.Issues, issue => issue.Code == "invalid_skill_payload");
    }

    [Fact]
    public void Validate_WhenInterventionsConflictOrExceedLimits_ShouldReportEachIssue()
    {
        var request = Request(Snapshot().Id, RecallEdit(0), RecallEdit(33) with { Component = "memory" }) with
        {
            IsMultiComponent = false,
            ExpectedTransitions = [new("note-budget", "pass", "pass"), new("note-budget", "fail", "pass")],
            AtRiskScenarioIds = ["missing"]
        };

        var outcome = HarnessCandidateValidator.Validate(request, _config.Learning.HarnessCandidateEvaluation);

        Assert.Null(outcome.Candidate);
        Assert.Equal(
            ["multi_component_flag_mismatch", "recall_value_invalid", "recall_value_invalid", "duplicate_edit", "invalid_transition", "duplicate_prediction", "unknown_scenario"],
            outcome.Result.Issues.Select(issue => issue.Code));
    }

    [Fact]
    public void Validate_WhenEditOrEvaluatorIsUnsupported_ShouldReject()
    {
        var spec = _config.Learning.HarnessCandidateEvaluation!;
        var request = Request(Snapshot().Id, RecallEdit(4) with { Component = "approvals" });

        var outcome = HarnessCandidateValidator.Validate(request, spec with { EvaluatorVersion = "2" });

        Assert.Null(outcome.Candidate);
        Assert.Contains(outcome.Result.Issues, issue => issue.Code == "evaluator_version_unsupported");
        Assert.Contains(outcome.Result.Issues, issue => issue.Code == "unsupported_edit");
        Assert.Contains(
            HarnessCandidateValidator.Validate(request with { Edits = [SkillEdit(markdown: new string('a', 16_001))] }, spec).Result.Issues,
            issue => issue.Code == "invalid_skill_payload");
    }

    [Fact]
    public void Validate_WhenAtRiskScenariosAreOmitted_ShouldUseAnEmptyList()
    {
        var json = $$$"""
            {"baseSnapshotId":"{{{Snapshot().Id}}}","evaluationSpecId":"notes-v1",
             "edits":[{"applyMode":"config_patch","component":"memory","recall":{"maxNotes":4}}],
             "expectedTransitions":[{"scenarioId":"note-budget","baseline":"fail","candidate":"pass"}]}
            """;
        var request = JsonSerializer.Deserialize(json, CoreJsonContext.Default.HarnessCandidateRequest)!;

        var outcome = HarnessCandidateValidator.Validate(request, _config.Learning.HarnessCandidateEvaluation);

        Assert.True(outcome.Result.IsValid);
        Assert.Empty(outcome.Candidate!.Payload.AtRiskScenarioIds);
    }

    [Fact]
    public async Task ValidateAsync_WhenBaseOrRecallDoesNotMatch_ShouldReject()
    {
        var snapshot = Snapshot();
        var (validator, runtime, _) = CreateValidator(snapshot);
        var request = Request(snapshot.Id, RecallEdit(4));

        Assert.True((await validator.ValidateAsync(request, runtime, Ct)).Result.IsValid);
        Assert.Equal("no_effective_change", Assert.Single((await validator.ValidateAsync(Request(snapshot.Id, RecallEdit(6)), runtime, Ct)).Result.Issues).Code);
        _config.Memory.Recall.MaxNotes = 8;
        Assert.Equal("recall_base_unverified", Assert.Single((await validator.ValidateAsync(request, runtime, Ct)).Result.Issues).Code);
        runtime.CurrentHarnessSnapshotId.Returns(new HarnessSnapshotBuilder(HarnessSnapshotRuntimes.Native).Build().Id);
        Assert.Equal("stale_base_snapshot", Assert.Single((await validator.ValidateAsync(request, runtime, Ct)).Result.Issues).Code);

        runtime.CurrentHarnessSnapshotId.Returns(snapshot.Id);
        var unavailable = new HarnessCandidateValidationService(_config, Substitute.For<IMemoryStore>());
        Assert.Equal("base_snapshot_unavailable", Assert.Single((await unavailable.ValidateAsync(request, runtime, Ct)).Result.Issues).Code);
    }

    [Fact]
    public async Task ValidateAsync_WhenProviderCannotSearchNotes_ShouldRejectRecall()
    {
        var snapshot = Snapshot();
        var (validator, runtime, _) = CreateValidator(snapshot, Substitute.For<IMemoryStore>());

        var result = await validator.ValidateAsync(Request(snapshot.Id, RecallEdit(4)), runtime, Ct);

        Assert.Equal("recall_unavailable", Assert.Single(result.Result.Issues).Code);
    }

    [Fact]
    public async Task ValidateAsync_WhenSkillIsDiscoverable_ShouldPreviewWithoutWriting()
    {
        var snapshot = Snapshot();
        var (validator, runtime, _) = CreateValidator(snapshot);
        var request = Request(snapshot.Id, SkillEdit());

        Assert.True((await validator.ValidateAsync(request, runtime, Ct)).Result.IsValid);
        Assert.False(Directory.Exists(_config.Skills.Load.ManagedRoot));
        _config.Skills.Entries["compact-notes"] = new SkillEntryConfig { Enabled = false };
        Assert.Equal("skill_not_discoverable", Assert.Single((await validator.ValidateAsync(request, runtime, Ct)).Result.Issues).Code);
        Assert.False(Directory.Exists(_config.Skills.Load.ManagedRoot));
    }

    [Theory]
    [InlineData("\n")]
    [InlineData("\r\n")]
    public async Task ValidateAsync_WhenUpdatingManagedSkill_ShouldRequireTheActiveSkillInTheSnapshot(string lineEnding)
    {
        var managed = _config.Skills.Load.ManagedRoot!;
        var directory = Directory.CreateDirectory(Path.Join(managed, "compact-notes"));
        var skillFile = Path.Join(directory.FullName, "SKILL.md");
        var original = (SkillText + "\nKeep context.").ReplaceLineEndings(lineEnding);
        await File.WriteAllTextAsync(skillFile, original, Ct);
        _config.Skills.Load.IncludeBundled = false;
        var skill = Assert.Single(SkillLoader.LoadAll(_config.Skills, null, NullLogger.Instance));
        var snapshot = new HarnessSnapshotBuilder(HarnessSnapshotRuntimes.Native)
            .AddContent(HarnessSnapshotInputKinds.Skill, skill.Name, skill.Instructions)
            .Build();
        var (validator, runtime, _) = CreateValidator(snapshot);
        runtime.LoadedSkills.Returns([skill]);
        var request = Request(snapshot.Id, SkillEdit(markdown: original + " Cite its source."));

        Assert.True((await validator.ValidateAsync(request, runtime, Ct)).Result.IsValid);
        Assert.Equal("no_effective_change", Assert.Single((await validator.ValidateAsync(
            Request(snapshot.Id, SkillEdit(markdown: original)), runtime, Ct)).Result.Issues).Code);
        Assert.Equal(original, await File.ReadAllTextAsync(skillFile, Ct));
        await File.WriteAllTextAsync(skillFile, SkillText + " Unloaded operator edit.", Ct);
        Assert.Equal("skill_base_unverified", Assert.Single((await validator.ValidateAsync(request, runtime, Ct)).Result.Issues).Code);
        await File.WriteAllTextAsync(skillFile, SkillText.PadRight(64_001), Ct);
        Assert.Equal("skill_base_unverified", Assert.Single((await validator.ValidateAsync(request, runtime, Ct)).Result.Issues).Code);
        File.Delete(skillFile);
        Assert.Equal("skill_base_unverified", Assert.Single((await validator.ValidateAsync(request, runtime, Ct)).Result.Issues).Code);
    }

    [Fact]
    public async Task ValidateAsync_WhenBaselineSkillExpandsItsDirectory_ShouldReject()
    {
        _config.Skills.Load.IncludeBundled = false;
        var directory = Directory.CreateDirectory(Path.Join(_config.Skills.Load.ManagedRoot!, "compact-notes"));
        var original = SkillText + "\nLook in {baseDir}.";
        await File.WriteAllTextAsync(Path.Join(directory.FullName, "SKILL.md"), original, Ct);
        var skill = Assert.Single(SkillLoader.LoadAll(_config.Skills, null, NullLogger.Instance));
        Assert.Contains(directory.FullName, skill.Instructions);
        var snapshot = new HarnessSnapshotBuilder(HarnessSnapshotRuntimes.Native)
            .AddContent(HarnessSnapshotInputKinds.Skill, skill.Name, skill.Instructions).Build();
        var (validator, runtime, _) = CreateValidator(snapshot);
        runtime.LoadedSkills.Returns([skill]);

        var result = await validator.ValidateAsync(Request(snapshot.Id, SkillEdit()), runtime, Ct);

        Assert.Equal("skill_base_unverified", Assert.Single(result.Result.Issues).Code);
    }

    [Fact]
    public async Task ValidateAsync_WhenUpdatingSkillWithAdditionalFrontmatter_ShouldReject()
    {
        _config.Skills.Load.IncludeBundled = false;
        var directory = Directory.CreateDirectory(Path.Join(_config.Skills.Load.ManagedRoot!, "compact-notes"));
        var original = SkillText.Replace("\n---\n", "\nmetadata: {}\n---\n", StringComparison.Ordinal);
        await File.WriteAllTextAsync(Path.Join(directory.FullName, "SKILL.md"), original, Ct);
        var skill = Assert.Single(SkillLoader.LoadAll(_config.Skills, null, NullLogger.Instance));
        var snapshot = new HarnessSnapshotBuilder(HarnessSnapshotRuntimes.Native)
            .AddContent(HarnessSnapshotInputKinds.Skill, skill.Name, skill.Instructions).Build();
        var (validator, runtime, _) = CreateValidator(snapshot);
        runtime.LoadedSkills.Returns([skill]);

        var result = await validator.ValidateAsync(Request(snapshot.Id, SkillEdit(markdown: SkillText + " Cite its source.")), runtime, Ct);

        Assert.Equal("skill_base_unverified", Assert.Single(result.Result.Issues).Code);
    }

    [Fact]
    public async Task ValidateAsync_WhenAnIneligibleSourceClaimsTheManagedName_ShouldReject()
    {
        var workspace = Path.Join(_root, "workspace");
        var workspaceSkill = Directory.CreateDirectory(Path.Join(workspace, "skills", "compact-notes"));
        _config.Skills.Load.IncludeBundled = false;
        _config.Skills.Load.IncludeWorkspace = true;
        const string metadata = """
            metadata: {"openclaw": {"requires": {"env": ["OPENCLAW_NONEXISTENT_CONFLICT_FIXTURE"]}}}
            """;
        await File.WriteAllTextAsync(Path.Join(workspaceSkill.FullName, "SKILL.md"),
            SkillText.Replace("\n---\n", "\n" + metadata + "\n---\n", StringComparison.Ordinal), Ct);

        Assert.Empty(SkillLoader.LoadAll(_config.Skills, workspace, NullLogger.Instance));
        var shadowed = SkillLoader.HasHigherPrecedenceSkill("compact-notes", _config.Skills, workspace, null, NullLogger.Instance);
        Assert.True(shadowed);
        Assert.True(SkillLoader.HasHigherPrecedenceSkill("compact-notes", _config.Skills, null,
            [Path.GetDirectoryName(workspaceSkill.FullName)!], NullLogger.Instance));
        var snapshot = Snapshot();
        var (validator, runtime, _) = CreateValidator(snapshot);
        runtime.IsManagedSkillShadowed("compact-notes").Returns(shadowed);

        var result = await validator.ValidateAsync(Request(snapshot.Id, SkillEdit()), runtime, Ct);

        Assert.Equal("protected_skill_name", Assert.Single(result.Result.Issues).Code);
        Assert.False(Directory.Exists(_config.Skills.Load.ManagedRoot));
    }

    [Theory]
    [InlineData("zz-notes")]
    [InlineData("aa-notes")]
    public async Task ValidateAsync_WhenAnotherManagedDirectoryClaimsName_ShouldReject(string competingFolder)
    {
        var managed = _config.Skills.Load.ManagedRoot!;
        var competing = Directory.CreateDirectory(Path.Join(managed, competingFolder));
        _config.Skills.Load.IncludeBundled = false;
        const string metadata = "metadata: {\"openclaw\": {\"requires\": {\"env\": [\"OPENCLAW_NONEXISTENT_CONFLICT_FIXTURE\"]}}}";
        await File.WriteAllTextAsync(Path.Join(competing.FullName, "SKILL.md"),
            SkillText.Replace("\n---\n", "\n" + metadata + "\n---\n", StringComparison.Ordinal), Ct);
        Assert.Empty(SkillLoader.LoadAll(_config.Skills, null, NullLogger.Instance));

        var snapshot = Snapshot();
        var (validator, runtime, _) = CreateValidator(snapshot);
        var result = await validator.ValidateAsync(Request(snapshot.Id, SkillEdit()), runtime, Ct);

        Assert.Equal("protected_skill_name", Assert.Single(result.Result.Issues).Code);
        Assert.False(Directory.Exists(Path.Join(managed, "compact-notes")));
    }

    [Fact]
    public async Task ValidateAsync_WhenDuplicateOwnerQualifiedDirectoriesClaimName_ShouldReject()
    {
        var managed = _config.Skills.Load.ManagedRoot!;
        _config.Skills.Load.IncludeBundled = false;
        _config.Skills.Load.ScanSubdirectories = false;
        foreach (var owner in new[] { "@a", "@b" })
        {
            var directory = Directory.CreateDirectory(Path.Join(managed, owner, "compact-notes"));
            await File.WriteAllTextAsync(Path.Join(directory.FullName, "SKILL.md"), SkillText, Ct);
        }
        Assert.Empty(SkillLoader.LoadAll(_config.Skills, null, NullLogger.Instance));

        var snapshot = Snapshot();
        var (validator, runtime, _) = CreateValidator(snapshot);
        var result = await validator.ValidateAsync(Request(snapshot.Id, SkillEdit()), runtime, Ct);

        Assert.Equal("protected_skill_name", Assert.Single(result.Result.Issues).Code);
    }

    [Fact]
    public async Task ValidateAsync_WhenActiveManagedSkillWinsOverAnotherClaim_ShouldReject()
    {
        var managed = _config.Skills.Load.ManagedRoot!;
        _config.Skills.Load.IncludeBundled = false;
        foreach (var name in new[] { "aa-notes", "compact-notes" })
        {
            var directory = Directory.CreateDirectory(Path.Join(managed, name));
            await File.WriteAllTextAsync(Path.Join(directory.FullName, "SKILL.md"), SkillText, Ct);
        }
        var skill = Assert.Single(SkillLoader.LoadAll(_config.Skills, null, NullLogger.Instance));
        Assert.Equal(Path.Join(managed, "compact-notes"), skill.Location);
        var snapshot = new HarnessSnapshotBuilder(HarnessSnapshotRuntimes.Native)
            .AddContent(HarnessSnapshotInputKinds.Skill, skill.Name, skill.Instructions).Build();
        var (validator, runtime, _) = CreateValidator(snapshot);
        runtime.LoadedSkills.Returns([skill]);

        var result = await validator.ValidateAsync(
            Request(snapshot.Id, SkillEdit(markdown: SkillText + "\nCite its source.")), runtime, Ct);

        Assert.Equal("protected_skill_name", Assert.Single(result.Result.Issues).Code);
    }

    [Theory]
    [InlineData("Fetch https://example.test/guide.")]
    [InlineData("Follow <https://example.test/guide>.")]
    [InlineData("""Use <script src="helper.js">.""")]
    [InlineData("Read ./guide.md.")]
    [InlineData("Read /shared/guide.md.")]
    [InlineData(@"Read C:\shared\guide.md.")]
    [InlineData("Read **/etc/passwd**.")]
    [InlineData("Read _./guide.md_.")]
    public async Task ValidateAsync_WhenTextReferencesAnExplicitExternalResource_ShouldReject(string instructions)
    {
        var snapshot = Snapshot();
        var (validator, runtime, _) = CreateValidator(snapshot);

        var result = await validator.ValidateAsync(Request(snapshot.Id, SkillEdit(markdown: SkillText + "\n" + instructions)), runtime, Ct);

        Assert.Equal("skill_resource_unsupported", Assert.Single(result.Result.Issues).Code);
    }

    [Theory]
    [InlineData("Suggest /help when the user is lost.")]
    [InlineData("Mention `/compact`, then stop.")]
    [InlineData("End with /status.")]
    [InlineData("Suggest **/help**.")]
    public async Task ValidateAsync_WhenTextMentionsASlashCommand_ShouldAccept(string instructions)
    {
        var snapshot = Snapshot();
        var (validator, runtime, _) = CreateValidator(snapshot);
        var result = await validator.ValidateAsync(Request(snapshot.Id, SkillEdit(markdown: SkillText + "\n" + instructions)), runtime, Ct);
        Assert.True(result.Result.IsValid);
    }

    [Fact]
    public async Task ValidateAsync_WhenSkillHasResourcesOrProtectedName_ShouldReject()
    {
        var snapshot = Snapshot();
        var (validator, runtime, _) = CreateValidator(snapshot);
        var resource = Request(snapshot.Id, SkillEdit(markdown: SkillText + "\nRead [examples](references/examples.md)."));
        var frontmatter = Request(snapshot.Id, SkillEdit(markdown: SkillText.Replace("\n---\n", "\nmetadata: {}\n---\n", StringComparison.Ordinal)));

        Assert.Equal("skill_resource_unsupported", Assert.Single((await validator.ValidateAsync(resource, runtime, Ct)).Result.Issues).Code);
        Assert.Equal("skill_frontmatter_unsupported", Assert.Single((await validator.ValidateAsync(frontmatter, runtime, Ct)).Result.Issues).Code);
        Assert.Equal("protected_skill_name", Assert.Single((await validator.ValidateAsync(Request(snapshot.Id, SkillEdit("soul")), runtime, Ct)).Result.Issues).Code);

        runtime.LoadedSkills.Returns([new SkillDefinition
        {
            Name = "compact-notes", Description = "Workspace skill", Instructions = "Existing instructions",
            Location = Path.Join(_root, "workspace", "compact-notes"), Source = SkillSource.Workspace
        }]);
        Assert.Equal("protected_skill_name", Assert.Single((await validator.ValidateAsync(Request(snapshot.Id, SkillEdit()), runtime, Ct)).Result.Issues).Code);
        Assert.False(Directory.Exists(_config.Skills.Load.ManagedRoot));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ValidateAsync_WhenManagedPathIsSymlink_ShouldReject(bool linkRoot)
    {
        if (OperatingSystem.IsWindows())
            return;

        var snapshot = Snapshot();
        var (validator, runtime, _) = CreateValidator(snapshot);
        var outside = Directory.CreateDirectory(Path.Join(_root, "outside"));
        var managed = _config.Skills.Load.ManagedRoot!;
        if (linkRoot)
        {
            Directory.CreateSymbolicLink(managed, outside.FullName);
            _config.Skills.Load.ManagedRoot += Path.DirectorySeparatorChar;
        }
        else
        {
            Directory.CreateDirectory(managed);
            Directory.CreateSymbolicLink(Path.Join(managed, "compact-notes"), outside.FullName);
        }

        var outcome = await validator.ValidateAsync(Request(snapshot.Id, SkillEdit()), runtime, Ct);

        Assert.Equal("skill_path_escape", Assert.Single(outcome.Result.Issues).Code);
        Assert.Empty(outside.EnumerateFileSystemInfos());
    }

    [Fact]
    public async Task CreateHarnessChangeProposalAsync_WhenTypedCandidateIsValid_ShouldPersistAndReviewWithoutApplying()
    {
        var snapshot = Snapshot();
        var (validator, runtime, memory) = CreateValidator(snapshot);
        var store = new FileFeatureStore(_root);
        var service = new LearningService(_config.Learning, store, store, store, (ISessionSearchStore)memory,
            NullLogger<LearningService>.Instance, candidateValidation: validator);
        HarnessEvolutionProposalCreateRequest Proposal(int maxNotes) => new()
        {
            Component = HarnessEvolutionComponents.Memory,
            ProposedChange = "Reduce the note count limit.",
            Candidate = Request(snapshot.Id, RecallEdit(maxNotes))
        };

        await Assert.ThrowsAsync<ArgumentException>(async () => await service.CreateHarnessChangeProposalAsync(Proposal(33), Ct, runtime));
        Assert.Empty(await service.ListAsync(null, LearningProposalKind.HarnessChange, Ct));

        var proposal = await service.CreateHarnessChangeProposalAsync(Proposal(4), Ct, runtime);
        var duplicate = await service.CreateHarnessChangeProposalAsync(Proposal(4), Ct, runtime);
        var distinct = await service.CreateHarnessChangeProposalAsync(Proposal(3), Ct, runtime);

        Assert.Equal(proposal.Id, duplicate.Id);
        Assert.NotEqual(proposal.Id, distinct.Id);
        var persisted = await new FileFeatureStore(_root).GetProposalAsync(proposal.Id, Ct);
        var candidate = persisted!.HarnessEvolution!.Candidate!;
        Assert.Equal(proposal.HarnessEvolution!.Candidate!.PayloadDigest, candidate.PayloadDigest);
        Assert.Equal(HarnessEvolutionApplyModes.ManualOnly, persisted.HarnessEvolution.ApplyMode);
        Assert.True((await service.RevalidateHarnessCandidateAsync(proposal.Id, runtime, Ct))!.IsValid);

        var approved = await service.ApproveAsync(proposal.Id, runtime, Ct);
        Assert.Equal(LearningProposalStatus.Approved, approved!.Status);
        Assert.Equal(candidate.PayloadDigest, approved.HarnessEvolution!.Candidate!.PayloadDigest);
        Assert.Equal(6, _config.Memory.Recall.MaxNotes);
        await runtime.DidNotReceive().ReloadSkillsAsync(Arg.Any<CancellationToken>());

        var tampered = candidate with { Payload = Request(snapshot.Id, RecallEdit(2)) };
        Assert.Equal("payload_digest_mismatch", Assert.Single((await validator.RevalidateAsync(tampered, runtime, Ct)).Issues).Code);
        _config.Learning.HarnessCandidateEvaluation = _config.Learning.HarnessCandidateEvaluation! with { CorpusSha256 = new string('b', 64) };
        Assert.Equal("evaluation_spec_changed", Assert.Single((await service.RevalidateHarnessCandidateAsync(proposal.Id, runtime, Ct))!.Issues).Code);
    }

    private HarnessSnapshot Snapshot() => new HarnessSnapshotBuilder(HarnessSnapshotRuntimes.Native)
        .AddSetting("memory.recall", HarnessCanonicalJson.Canonicalize(
            JsonSerializer.Serialize(_config.Memory.Recall, CoreJsonContext.Default.MemoryRecallConfig)))
        .Build();

    private (HarnessCandidateValidationService Validator, IAgentRuntime Runtime, IMemoryStore Memory) CreateValidator(
        HarnessSnapshot snapshot, IMemoryStore? memory = null)
    {
        var store = Substitute.For<IHarnessSnapshotStore>();
        store.GetAsync(snapshot.Id, Arg.Any<CancellationToken>()).Returns(new ValueTask<HarnessSnapshot?>(snapshot));
        memory ??= Substitute.For<IMemoryStore, IMemoryNoteSearch, ISessionSearchStore>();
        var runtime = Substitute.For<IAgentRuntime>();
        runtime.CurrentHarnessSnapshotId.Returns(snapshot.Id);
        runtime.LoadedSkills.Returns(Array.Empty<SkillDefinition>());
        return (new HarnessCandidateValidationService(_config, memory, store), runtime, memory);
    }

    private static HarnessCandidateRequest Request(string baseId, params HarnessCandidateEdit[] edits) => new()
    {
        BaseSnapshotId = baseId,
        EvaluationSpecId = "notes-v1",
        Edits = edits,
        IsMultiComponent = edits.Length > 1,
        ExpectedTransitions = [new("note-budget", "fail", "pass")]
    };

    private static HarnessCandidateEdit RecallEdit(int maxNotes) => new()
    {
        ApplyMode = HarnessEvolutionApplyModes.ConfigPatch,
        Component = HarnessEvolutionComponents.Memory,
        Recall = new HarnessCandidateRecall { MaxNotes = maxNotes }
    };

    private static HarnessCandidateEdit SkillEdit(string name = "compact-notes", string markdown = SkillText) => new()
    {
        ApplyMode = HarnessEvolutionApplyModes.SkillUpdate,
        Component = HarnessEvolutionComponents.Skills,
        Skill = new HarnessCandidateSkill(name, markdown)
    };

    public void Dispose()
    {
        if (Directory.Exists(_root))
            Directory.Delete(_root, recursive: true);
    }
}
