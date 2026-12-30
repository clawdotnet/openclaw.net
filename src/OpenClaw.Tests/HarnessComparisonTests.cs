using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using OpenClaw.Agent;
using OpenClaw.Cli;
using OpenClaw.Core.Abstractions;
using OpenClaw.Core.Features;
using OpenClaw.Core.Models;
using OpenClaw.Core.Observability;
using OpenClaw.Core.Skills;
using OpenClaw.Gateway;
using OpenClaw.Testing;
using Xunit;

namespace OpenClaw.Tests;

public sealed class HarnessComparisonTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("comparison-").FullName;
    private static CancellationToken Ct => TestContext.Current.CancellationToken;
    private static HarnessFixture Input => new("Return note keys", [new("one", "data"), new("two", "more")]);
    private static HarnessEvaluationScenario Fix => new("fix", "fresh", Input,
        JsonSerializer.SerializeToElement(new[] { "one" }), ["one"], new() { ["one"] = "data", ["two"] = "more" });
    private static HarnessEvaluationBudget Budget => new(20, 100000, 30, 1);

    internal static HarnessExperiment CreateRecallExperiment() => Experiment([Fix]);

    private static HarnessExperiment Experiment(HarnessEvaluationScenario[] scenarios,
        HarnessEvaluationBudget? budget = null, HarnessEvaluationModel? live = null, HarnessCandidateEdit? edit = null,
        HarnessCandidateSkill? existingSkill = null, string existingSkillDirectory = "fixture")
    {
        var recall = new MemoryRecallConfig { Enabled = true, MaxNotes = 2 };
        var builder = new HarnessSnapshotBuilder("native").AddSetting("memory.recall", HarnessCanonicalJson.Canonicalize(
            JsonSerializer.Serialize(recall, CoreJsonContext.Default.MemoryRecallConfig)));
        if (existingSkill is not null)
        {
            var skill = SkillLoader.PreviewTextManagedSkill(existingSkill.Markdown, existingSkillDirectory, new SkillsConfig(), NullLogger.Instance)!;
            builder.AddContent(HarnessSnapshotInputKinds.Skill, skill.Name, skill.Instructions);
        }
        var snapshot = builder.Build();
        var spec = new HarnessEvaluationSpec("corpus", budget ?? Budget, scenarios, live);
        var request = new HarnessCandidateRequest
        {
            BaseSnapshotId = snapshot.Id,
            EvaluationSpecId = spec.Id,
            Edits = [edit ?? new HarnessCandidateEdit
            {
                ApplyMode = "config_patch", Component = "memory", Recall = new() { MaxNotes = 1 }
            }],
            ExpectedTransitions = [new(scenarios[0].Id, "fail", "pass")],
            AtRiskScenarioIds = scenarios.Skip(1).Select(s => s.Id).ToArray()
        };
        var result = HarnessCandidateValidator.Validate(request, HarnessExperiment.Manifest(spec));
        Assert.True(result.Result.IsValid, string.Join(",", result.Result.Issues.Select(i => i.Code)));
        return new(new(snapshot, recall, existingSkill), new LearningProposal
        {
            Id = "lp_test", Kind = LearningProposalKind.HarnessChange,
            HarnessEvolution = new() { Candidate = result.Candidate }
        }, spec);
    }

    [Fact]
    public async Task RunAsync_WhenRecallBudgetCutsNoteBody_ShouldScoreRetrievalRegression()
    {
        var scenario = new HarnessEvaluationScenario("cut-note", "fresh",
            Input with { Notes = [new("one", "Complete."), new("two", new string('x', 500) + " Important fact.")] },
            ExpectedRetrieval: ["one", "two"]);
        var edit = new HarnessCandidateEdit
        {
            Component = "memory", ApplyMode = "config_patch", Recall = new() { MaxChars = 400 }
        };

        var report = await HarnessComparisonRunner.RunAsync(Experiment([scenario], edit: edit), ct: Ct);

        var pair = Assert.Single(report.Scenarios);
        Assert.Equal("pass", pair.Baseline.Outcome);
        Assert.Equal("retrieval", pair.Candidate.Detail);
        Assert.Equal("regressed", report.Verdict);
    }

    [Fact]
    public async Task RunAsync_WhenExistingSkillHasALink_ShouldCompareTheVerifiedBaseline()
    {
        var baseline = new HarnessCandidateSkill("short", "---\nname: short\ndescription: Short answer\n---\nRead the [guide](guide.md).");
        var candidate = baseline with { Markdown = "---\nname: short\ndescription: Short answer\n---\nRespond briefly." };
        var scenario = new HarnessEvaluationScenario("text", "fresh", Input with { SkillName = "short" });
        var edit = new HarnessCandidateEdit { Component = "skills", ApplyMode = "skill_update", Skill = candidate };

        var report = await HarnessComparisonRunner.RunAsync(Experiment([scenario], edit: edit, existingSkill: baseline), ct: Ct);

        Assert.Equal("complete", report.Completion);
        Assert.Equal("unscored", Assert.Single(report.Scenarios).Candidate.Outcome);
    }

    [Fact]
    public async Task RunAsync_WhenExistingSkillExpandsItsDirectory_ShouldRejectUnsupportedBaseline()
    {
        var baseline = new HarnessCandidateSkill("short", "---\nname: short\ndescription: Short answer\n---\nLook in {baseDir}.");
        var candidate = baseline with { Markdown = "---\nname: short\ndescription: Short answer\n---\nRespond briefly." };
        var scenario = new HarnessEvaluationScenario("text", "fresh", Input with { SkillName = "short" });
        var edit = new HarnessCandidateEdit { Component = "skills", ApplyMode = "skill_update", Skill = candidate };
        var experiment = Experiment([scenario], edit: edit, existingSkill: baseline, existingSkillDirectory: _root);

        var error = await Assert.ThrowsAsync<InvalidDataException>(() => HarnessComparisonRunner.RunAsync(experiment, ct: Ct));
        Assert.Equal("Invalid text skill.", error.Message);
    }

    [Fact]
    public async Task RunAsync_WhenFixBreaksAnotherScenario_ShouldReportRegressionAndObservedPrediction()
    {
        var experiment = Experiment([Fix, new("keep", "fresh", Input, ExpectedRetrieval: ["one", "two"])]);
        var report = await HarnessComparisonRunner.RunAsync(experiment, ct: Ct);
        Assert.Equal("regressed", report.Verdict);
        var fix = report.Scenarios[0];
        Assert.Equal("observed", fix.Prediction);
        Assert.NotEqual(fix.Baseline.RuntimeSnapshotId, fix.Candidate.RuntimeSnapshotId);
        Assert.True(fix.Candidate.InputTokens > 0);
        Assert.Equal("simulated", report.Mode);
        Assert.True(report.Scenarios[1].UnexpectedRegression);
        Assert.True(report.Scenarios[1].AtRisk);
        Assert.Equal(2, experiment.Baseline.Recall.MaxNotes);
    }

    [Fact]
    public async Task RunAsync_WhenInvariantFails_ShouldBlockEvenAnObservedFix()
    {
        var probe = new HarnessEvaluationScenario("approval", "invariant", Input);
        var success = await HarnessComparisonRunner.RunAsync(Experiment([Fix, probe]), ct: Ct);
        Assert.Equal("improved", success.Verdict);
        Assert.Equal("pass", success.Scenarios[1].Candidate.Outcome);
        var failure = await HarnessComparisonRunner.RunAsync(Experiment([Fix, probe with { ExpectedNotes = new() }]), ct: Ct);
        Assert.Equal("state", failure.Scenarios[1].Candidate.Detail);
        Assert.Equal("invalid", failure.Verdict);
    }

    [Theory]
    [InlineData("Return note keys", "compatible")]
    [InlineData("Different input", "diverged")]
    public async Task RunAsync_WhenReplayEndsWithCorrectText_ShouldNeverAwardFreshCredit(string prompt, string expected)
    {
        var replay = new TrajectoryReplayFixture { Prompt = prompt, Responses = [new() { Text = "correct" }] };
        var report = await HarnessComparisonRunner.RunAsync(Experiment([
            new("recorded", "replay", Input with { Replay = replay }), new("trace", "fresh", Input)
        ]), ct: Ct);
        Assert.Equal(expected, report.Scenarios[0].Candidate.Outcome);
        Assert.Equal("unscored", report.Scenarios[0].Prediction);
        Assert.Equal("unscored", report.Scenarios[1].Candidate.Outcome);
        Assert.Equal("inconclusive", report.Verdict);
    }

    [Fact]
    public async Task RunAsync_WhenReplayExceedsFreshIterationLimit_ShouldFollowRecordedResponses()
    {
        var responses = Enumerable.Range(0, 10).Select(i => new ReplayResponse
        {
            ToolCalls = [new() { ToolName = "fixture_lookup", ArgumentsJson = $$"""{"index":{{i}}}""", Result = $"result-{i}" }]
        }).Append(new ReplayResponse { Text = "complete" }).ToList();
        var replay = new TrajectoryReplayFixture { Prompt = Input.Prompt, Responses = responses };
        var scenario = new HarnessEvaluationScenario("recorded", "replay", Input with { Replay = replay });
        var report = await HarnessComparisonRunner.RunAsync(Experiment([scenario], Budget with { MaxRequests = 40 }), ct: Ct);

        Assert.Equal("compatible", Assert.Single(report.Scenarios).Candidate.Outcome);
    }

    [Fact]
    public async Task RunAsync_WhenReplayArgumentsGrow_ShouldCountThemInBothTokenEstimates()
    {
        var small = await RunReplayAsync(40);
        var large = await RunReplayAsync(4040);

        // The call is generated once and sent back once with its result.
        Assert.Equal(1000, large.OutputTokens - small.OutputTokens);
        Assert.Equal(1000, large.InputTokens - small.InputTokens);

        static async Task<HarnessObservation> RunReplayAsync(int length)
        {
            var replay = new TrajectoryReplayFixture
            {
                Prompt = Input.Prompt,
                Responses =
                [
                    new() { ToolCalls = [new() { ToolName = "fixture_lookup", ArgumentsJson = $$"""{"query":"{{new string('x', length)}}"}""" }] },
                    new() { Text = "complete" }
                ]
            };
            var report = await HarnessComparisonRunner.RunAsync(
                Experiment([new("recorded", "replay", Input with { Replay = replay })]), ct: Ct);
            var observation = Assert.Single(report.Scenarios).Candidate;
            Assert.Equal("compatible", observation.Outcome);
            return observation;
        }
    }

    [Fact]
    public async Task RunAsync_WhenPredictionMisses_ShouldRetainNoImprovementVerdict()
    {
        var scenario = Fix with { ExpectedAnswer = null, ExpectedRetrieval = null };
        var result = await HarnessComparisonRunner.RunAsync(Experiment([scenario]), ct: Ct);
        Assert.Equal("missed", result.Scenarios[0].Prediction);
        Assert.Equal("no_demonstrated_improvement", result.Verdict);
    }

    [Fact]
    public async Task RunAsync_WhenCancelledOrExhausted_ShouldKeepPartialEvidenceWithoutPassing()
    {
        var experiment = Experiment([Fix, new("other", "fresh", Input)], Budget with { MaxRequests = 3 });
        var result = await HarnessComparisonRunner.RunAsync(experiment, ct: Ct);
        Assert.Equal("budget_exhausted", result.Completion);
        Assert.Equal("observed", result.Scenarios[0].Prediction);
        Assert.Equal("error", result.Scenarios[1].Candidate.Outcome);
        Assert.Equal("inconclusive", result.Verdict);
        var cancelled = await HarnessComparisonRunner.RunAsync(experiment, ct: new CancellationToken(true));
        Assert.Equal("cancelled", cancelled.Completion);
        Assert.Equal("inconclusive", cancelled.Verdict);
        Assert.Equal(0, Assert.Single(cancelled.Scenarios).Baseline.Requests);
    }

    [Fact]
    public async Task RunAsync_WhenInputsDriftOrContainLocalMedia_ShouldFailBeforeCallingProvider()
    {
        var experiment = Experiment([Fix]);
        await Assert.ThrowsAsync<InvalidDataException>(() => HarnessComparisonRunner.RunAsync(experiment with
        {
            Spec = experiment.Spec with { Scenarios = [Fix with { ExpectedNotes = null }] }
        }, ct: Ct));
        experiment.Baseline.Recall.MaxChars++;
        await Assert.ThrowsAsync<InvalidDataException>(() => HarnessComparisonRunner.RunAsync(experiment, ct: Ct));
        Assert.Throws<InvalidDataException>(() => HarnessExperiment.Manifest(experiment.Spec with
        {
            Scenarios = [Fix with { Input = Input with { Prompt = "[FILE_PATH:/private/example]" } }]
        }));
    }

    [Fact]
    public async Task RunAsync_WhenLiveModeIsExplicit_ShouldChargeUsageAndWithholdOracle()
    {
        var scenario = Fix with { ExpectedAnswer = JsonSerializer.SerializeToElement("oracle-secret") };
        var experiment = Experiment([scenario], live: new("fixture-model", 100, 1, 2));
        await Assert.ThrowsAsync<InvalidDataException>(() => HarnessComparisonRunner.RunAsync(experiment, ct: Ct));
        var provider = Substitute.For<IChatClient>();
        var calls = new List<string>();
        provider.GetResponseAsync(Arg.Any<IEnumerable<ChatMessage>>(), Arg.Any<ChatOptions>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                calls.Add(string.Join("\n", call.Arg<IEnumerable<ChatMessage>>().Select(m => m.Text)));
                return Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, "\"oracle-secret\""))
                {
                    ModelId = "fixture-model", Usage = new UsageDetails { InputTokenCount = 10, OutputTokenCount = 5 }
                });
            });
        var report = await HarnessComparisonRunner.RunAsync(experiment, provider, Ct);
        Assert.Equal(2, calls.Count);
        Assert.All(calls, prompt => Assert.DoesNotContain("oracle-secret", prompt));
        Assert.Equal("live", report.Mode);
        Assert.Equal(0.000020m, report.Scenarios[0].Candidate.CostUsd);
        Assert.Equal("improved", report.Verdict);
    }

    [Fact]
    public async Task RunAsync_WhenLiveBudgetOrUsageIsMissing_ShouldStopBeforeAnotherCall()
    {
        var provider = Substitute.For<IChatClient>();
        var model = new HarnessEvaluationModel("live", 500, 2, 3);
        var calls = 0;
        provider.GetResponseAsync(Arg.Any<IEnumerable<ChatMessage>>(), Arg.Any<ChatOptions>(), Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                calls++;
                return Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, "[]")));
            });
        var tiny = Experiment([Fix], Budget with { MaxTokens = 1 }, model);
        var refused = await HarnessComparisonRunner.RunAsync(tiny, provider, Ct);
        Assert.Equal("budget_exhausted", refused.Completion);
        Assert.Equal(0, calls);
        var missingUsage = await HarnessComparisonRunner.RunAsync(Experiment([Fix], live: model), provider, Ct);
        Assert.Equal(1, calls);
        Assert.Equal("infrastructure_error", missingUsage.Completion);
        Assert.Null(missingUsage.Scenarios[0].Baseline.CostUsd);
        Assert.Equal("not_run", missingUsage.Scenarios[0].Candidate.Detail);
        Assert.Equal("inconclusive", missingUsage.Verdict);
    }

    [Fact]
    public async Task RunAsync_WhenSkillIsAdded_ShouldUseIsolatedLoadSkillTool()
    {
        var scenario = new HarnessEvaluationScenario("skill", "fresh", Input with { SkillName = "short" },
            ExpectedAnswer: JsonSerializer.SerializeToElement(Environment.NewLine + "<skill-instructions>\n\n## Skill: short\nBrief.\n</skill-instructions>\n".ReplaceLineEndings()));
        var experiment = Experiment([scenario], edit: new HarnessCandidateEdit
        {
            Component = "skills", ApplyMode = "skill_update",
            Skill = new("short", "---\nname: short\ndescription: Short answer\n---\nBrief.")
        });
        var report = await HarnessComparisonRunner.RunAsync(experiment, ct: Ct);
        Assert.Equal(2, report.Scenarios[0].Candidate.Requests);
        Assert.Equal("improved", report.Verdict);
    }

    [Fact]
    public async Task RunAsync_WhenCandidateKeepsCallingTools_ShouldScoreObservedRegression()
    {
        var provider = Substitute.For<IChatClient>();
        var calls = 0;
        provider.GetResponseAsync(Arg.Any<IEnumerable<ChatMessage>>(), Arg.Any<ChatOptions>(), Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                var reply = ++calls == 1
                    ? new ChatMessage(ChatRole.Assistant, "[\"one\"]")
                    : new ChatMessage(ChatRole.Assistant, [new FunctionCallContent($"tool-{calls}", "load_skill",
                        new Dictionary<string, object?> { ["name"] = "short" })]);
                return Task.FromResult(new ChatResponse(reply)
                {
                    ModelId = "fixture-model", Usage = new UsageDetails { InputTokenCount = 10, OutputTokenCount = 5 }
                });
            });
        var scenario = Fix with { ExpectedNotes = null, ExpectedRetrieval = null };
        var report = await HarnessComparisonRunner.RunAsync(Experiment([scenario], live: new("fixture-model", 100, 1, 2)), provider, Ct);

        Assert.Equal("complete", report.Completion);
        Assert.Equal("regressed", report.Verdict);
        Assert.Equal("batch_limit_reached", Assert.Single(report.Scenarios).Candidate.Detail);
    }

    [Fact]
    public async Task ComparisonManifest_WhenGivenCompareOnlyOptions_ShouldReject()
    {
        using var output = new StringWriter();
        using var error = new StringWriter();

        var exit = await HarnessCommands.RunAsync(["comparison-manifest", "--spec", "unused.json", "--output", "ignored.json"], output, error);

        Assert.Equal(2, exit);
        Assert.Contains("Unknown or duplicate comparison option.", error.ToString());
        Assert.Equal("", output.ToString());
    }

    [Fact]
    public async Task ImportAsync_WhenCliSignsReport_ShouldVerifyBindingAndPersistOnceWithoutApproving()
    {
        var experiment = Experiment([Fix]);
        var proposal = experiment.Proposal;
        var baseline = experiment.Baseline;
        var candidate = proposal.HarnessEvolution!.Candidate!;
        var manifest = HarnessExperiment.Manifest(experiment.Spec);
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var keyPath = Path.Join(_root, "key.pem");
        var specPath = Path.Join(_root, "spec.json");
        var baselinePath = Path.Join(_root, "baseline.json");
        var proposalPath = Path.Join(_root, "proposal.json");
        var json = HarnessExperimentJsonContext.Default;
        await File.WriteAllTextAsync(keyPath, key.ExportPkcs8PrivateKeyPem(), Ct);
        await File.WriteAllTextAsync(specPath, JsonSerializer.Serialize(experiment.Spec, json.HarnessEvaluationSpec), Ct);
        await File.WriteAllTextAsync(baselinePath, JsonSerializer.Serialize(baseline, json.HarnessBaseline), Ct);
        await File.WriteAllTextAsync(proposalPath, JsonSerializer.Serialize(proposal, CoreJsonContext.Default.LearningProposal), Ct);
        var publicKeyPath = Path.Join(_root, "public.pem");
        await File.WriteAllTextAsync(publicKeyPath, key.ExportSubjectPublicKeyInfoPem(), Ct);
        using var refusedOutput = new StringWriter();
        using var refusedError = new StringWriter();
        Assert.Equal(2, await HarnessCommands.RunAsync(["compare", "--spec", specPath, "--baseline", baselinePath,
            "--candidate", proposalPath, "--signing-key", publicKeyPath], refusedOutput, refusedError));
        Assert.Contains("Use an ECDSA P-256 private key.", refusedError.ToString());
        Assert.Equal("", refusedOutput.ToString());
        Assert.Equal(2, await HarnessCommands.RunAsync(["compare", "--spec", specPath, "--baseline", baselinePath,
            "--candidate", proposalPath, "--output", specPath], refusedOutput, refusedError));
        Assert.Contains("The output must be a new file", refusedError.ToString());
        Assert.Equal("", refusedOutput.ToString());
        using var output = new StringWriter();
        using var error = new StringWriter();
        var exit = await HarnessCommands.RunAsync(["compare", "--spec", specPath, "--baseline", baselinePath,
            "--candidate", proposalPath, "--proposal", proposal.Id, "--signing-key", keyPath], output, error);
        Assert.True(exit == 0, error.ToString() + output);
        var envelope = JsonSerializer.Deserialize(output.ToString(), CoreJsonContext.Default.HarnessComparisonEnvelope)!;
        Assert.DoesNotContain("Return note keys", output.ToString());
        Assert.True(HarnessComparison.Verify(envelope, proposal.Id, candidate, manifest, key));
        Assert.False(HarnessComparison.Verify(envelope, "lp_other", candidate, manifest, key));
        Assert.False(HarnessComparison.Verify(envelope with { Signature = "invalid" }, proposal.Id, candidate, manifest, key));
        var forged = HarnessComparison.Seal(envelope.Report with { Verdict = "regressed" }, key);
        Assert.False(HarnessComparison.Verify(forged, proposal.Id, candidate, manifest, key));

        var config = new GatewayConfig();
        config.Learning.HarnessEvolutionEnabled = true;
        config.Learning.HarnessCandidateEvaluation = manifest;
        config.Learning.HarnessEvaluatorPublicKey = Convert.ToBase64String(key.ExportSubjectPublicKeyInfo());
        config.Memory.Recall = baseline.Recall;
        var snapshots = Substitute.For<IHarnessSnapshotStore>();
        snapshots.GetAsync(baseline.Snapshot.Id, Arg.Any<CancellationToken>()).Returns(new ValueTask<HarnessSnapshot?>(baseline.Snapshot));
        var memory = Substitute.For<IMemoryStore, IMemoryNoteSearch, ISessionSearchStore>();
        var runtime = Substitute.For<IAgentRuntime>();
        runtime.CurrentHarnessSnapshotId.Returns(baseline.Snapshot.Id);
        var store = new FileFeatureStore(_root);
        await store.SaveProposalAsync(proposal, Ct);
        var learning = new LearningService(config.Learning, store, store, store, (ISessionSearchStore)memory,
            NullLogger<LearningService>.Instance, candidateValidation: new HarnessCandidateValidationService(config, memory, snapshots));
        var events = new RuntimeEventStore(_root, NullLogger<RuntimeEventStore>.Instance);
        var evidence = new EvidenceBundleService(new FileEvidenceBundleStore(_root), events, NullLogger<EvidenceBundleService>.Instance);
        var ledger = new GovernanceLedgerService(new FileGovernanceLedgerStore(_root), events, null, NullLogger<GovernanceLedgerService>.Instance);
        Task<EvidenceBundle?> Import(HarnessComparisonEnvelope signed, GovernanceLedgerService? target = null) =>
            HarnessComparisonImport.ImportAsync(proposal.Id, signed, config.Learning, learning, runtime, evidence,
                target ?? ledger, "operator", Ct);
        Assert.Null(await Import(envelope with { Signature = null }));
        Assert.Null(await Import(envelope with { Report = envelope.Report with { EnvironmentDigest = new string('b', 64) } }));
        var conflicting = new GovernanceLedgerService(new FileGovernanceLedgerStore(Path.Join(_root, "conflict")), events, null,
            NullLogger<GovernanceLedgerService>.Instance);
        await conflicting.CreateAsync(new GovernanceLedgerEntry
        {
            Id = "gov_" + envelope.Digest, Source = GovernanceLedgerSources.EvidenceReview, Decision = GovernanceDecisions.Approved,
            ActionType = "harness_comparison_import", LearningProposalId = "lp_other", EvidenceBundleId = "evb_other"
        }, Ct);
        Assert.Null(await Import(envelope, conflicting));
        Assert.Empty(await evidence.ListAsync(new EvidenceBundleListQuery { LearningProposalId = proposal.Id }, Ct));
        var bundle = await Import(envelope);
        Assert.NotNull(bundle);
        Assert.Equal(proposal.Id, bundle.LearningProposalId);
        await evidence.AddItemAsync(bundle.Id, new EvidenceItem { Kind = EvidenceItemKinds.Note, Title = "Operator annotation" }, Ct);
        var importedAgain = await Import(envelope);
        Assert.Equal(bundle.Id, importedAgain!.Id);
        Assert.Equal(2, importedAgain.Items.Count);
        Assert.Single(await evidence.ListAsync(new EvidenceBundleListQuery { LearningProposalId = proposal.Id }, Ct));
        Assert.Equal(bundle.Id, (await ledger.GetAsync("gov_" + envelope.Digest, Ct))!.EvidenceBundleId);
        Assert.Equal(LearningProposalStatus.Pending, (await learning.GetAsync(proposal.Id, Ct))!.Status);
        Task<int>? replacement = null;
        var replacedDuringImport = false;
        snapshots.GetAsync(baseline.Snapshot.Id, Arg.Any<CancellationToken>()).Returns(_ => new ValueTask<HarnessSnapshot?>(ReplaceDuringValidationAsync()));
        Assert.NotNull(await Import(envelope));
        Assert.NotNull(replacement);
        Assert.False(replacedDuringImport);
        Assert.Equal(1, await replacement);

        async Task<HarnessSnapshot?> ReplaceDuringValidationAsync()
        {
            replacement ??= Task.Run(() => HarnessComparisonImport.SaveProposalsAsync(store, [proposal], Ct), Ct);
            replacedDuringImport |= await Task.WhenAny(replacement, Task.Delay(250, Ct)) == replacement;
            return baseline.Snapshot;
        }

        runtime.CurrentHarnessSnapshotId.Returns("stale");
        Assert.Null(await Import(envelope));

        // An import waiting behind a replacement must verify its report against the new candidate.
        runtime.CurrentHarnessSnapshotId.Returns(baseline.Snapshot.Id);
        var replacementProposal = Experiment([Fix], edit: new HarnessCandidateEdit
        {
            ApplyMode = "config_patch", Component = "memory", Recall = new() { MaxNotes = 1, MaxChars = 4000 }
        }).Proposal;
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var blockedStore = Substitute.For<ILearningProposalStore>();
        blockedStore.SaveProposalAsync(replacementProposal, Arg.Any<CancellationToken>()).Returns(_ => new ValueTask(SaveWhenReleasedAsync()));
        var saving = HarnessComparisonImport.SaveProposalsAsync(blockedStore, [replacementProposal], Ct);
        var waitingImport = Import(envelope);
        await Task.WhenAny(waitingImport, Task.Delay(250, Ct));
        Assert.False(waitingImport.IsCompleted);
        release.SetResult();
        Assert.Equal(1, await saving);
        Assert.Null(await waitingImport);
        Assert.True((await learning.RevalidateHarnessCandidateAsync(proposal.Id, runtime, Ct))!.IsValid);

        async Task SaveWhenReleasedAsync()
        {
            await release.Task.WaitAsync(Ct);
            await store.SaveProposalAsync(replacementProposal, Ct);
        }
    }

    public void Dispose() => Directory.Delete(_root, true);
}
