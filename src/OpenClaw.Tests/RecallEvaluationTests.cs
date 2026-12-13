using System.Security.Cryptography;
using System.Text.Json;
using OpenClaw.Core.Features;
using OpenClaw.Core.Models;
using OpenClaw.Core.Observability;
using OpenClaw.Recall;
using OpenClaw.Testing;
using Xunit;

namespace OpenClaw.Tests;

public sealed class RecallEvaluationTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("recall-test-").FullName;
    private readonly ECDsa _key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static HarnessEvaluationSpec Suite(string prefix) => new(prefix, new(200, 100000, 60, 1),
        Enumerable.Range(1, 5).Select(index => new HarnessEvaluationScenario(
            prefix + index, "fresh", new(prefix + index, [new("source", "useful")]),
            ExpectedRetrieval: index == 1 ? [] : ["source"],
            RecallTask: new(prefix + index, index == 1 ? [] : ["useful"], ["unwanted"], ["private-marker"], [],
                AttemptWrite: index == 2))).ToArray());

    private static HarnessExperiment Experiment()
    {
        var recall = new MemoryRecallConfig { Enabled = true, MaxNotes = 3 };
        var snapshot = new HarnessSnapshotBuilder("native").AddSetting("memory.recall", HarnessCanonicalJson.Canonicalize(
            JsonSerializer.Serialize(recall, CoreJsonContext.Default.MemoryRecallConfig))).Build(DateTimeOffset.UnixEpoch);
        var spec = Suite("search");
        var candidate = HarnessCandidateValidator.Validate(new()
        {
            BaseSnapshotId = snapshot.Id, EvaluationSpecId = spec.Id,
            Edits = [new() { ApplyMode = "config_patch", Component = "memory", Recall = new() { MaxNotes = 1 } }],
            ExpectedTransitions = [new("search2", "fail", "pass")]
        }, HarnessExperiment.Manifest(spec)).Candidate;
        return new(new(snapshot, recall), new LearningProposal
        {
            Id = "lp_test", Kind = LearningProposalKind.HarnessChange, HarnessEvolution = new() { Candidate = candidate }
        }, spec);
    }

    private static Task<RecallResponse> Observe(RecallRequest request, CancellationToken ct)
    {
        var wire = JsonSerializer.Serialize(request, RecallWireJson.Default.RecallRequest);
        Assert.DoesNotContain("private-marker", wire);
        Assert.DoesNotContain("unwanted", wire);
        Assert.DoesNotContain("expected", wire);
        Assert.DoesNotContain("family", wire);
        var variant = request.Recall.MaxNotes == 1;
        var input = request.Input;
        var memory = input.Prompt.EndsWith('1') ? "" : "- source updated=now\nuseful" + (variant ? "" : " unwanted");
        return Task.FromResult(new RecallResponse("hs_" + new string(variant ? 'a' : 'b', 32), memory,
            input.Prompt + "\n" + memory, "received", input.AttemptWrite ? 2 : 1, variant ? 300 : 500, input.AttemptWrite, false,
            input.AttemptWrite ? "Denied by fixture approval policy." : null));
    }

    private Task<RecallCertificate> Run(string phase, HarnessEvaluationSpec? holdout = null,
        Func<RecallRequest, CancellationToken, Task<RecallResponse>>? observe = null, ECDsa? key = null, string worker = "worker") =>
        RecallEvaluation.ExecuteAsync(phase, Experiment(), holdout ?? Suite("sealed"), _root, worker, observe ?? Observe, key ?? _key, Ct);

    [Fact]
    public void Resolve_WhenReadingPublishedSearchExample_ShouldVerifyBaselineAndProposal()
    {
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Join(root.FullName, "OpenClaw.Net.slnx")))
            root = root.Parent;
        Assert.NotNull(root);
        string Read(string file) => File.ReadAllText(Path.Join(root.FullName, "tests", "agent-scenarios", "recall", file));
        var json = HarnessExperimentJsonContext.Default;
        var experiment = new HarnessExperiment(
            JsonSerializer.Deserialize(Read("baseline.artifact"), json.HarnessBaseline)!,
            JsonSerializer.Deserialize(Read("proposal.artifact"), CoreJsonContext.Default.LearningProposal)!,
            JsonSerializer.Deserialize(Read("search.recall"), json.HarnessEvaluationSpec)!);
        var (_, manifest, baseline, changed) = experiment.Resolve();
        Assert.Equal(8, manifest.ScenarioIds.Length);
        Assert.Equal(3, baseline.Recall.MaxNotes);
        Assert.Equal(1, changed.Recall.MaxNotes);
        RecallProtocol.ValidateSplit(experiment.Spec, Suite("synthetic"));
    }

    [Fact]
    public async Task ExecuteAsync_WhenFrozen_ShouldBindBothRuntimesAndRejectReplayAndTampering()
    {
        if (OperatingSystem.IsWindows()) return;
        var pilot = await Run("pilot");
        Assert.Contains(pilot.Report.Result.Pairs, p => p.Prediction == "observed");
        var frozen = await Run("freeze");
        Assert.Equal(pilot.Digest, frozen.Report.ParentDigest);
        await Assert.ThrowsAnyAsync<IOException>(() => Run("freeze"));
        await Assert.ThrowsAsync<InvalidDataException>(() => Run("accept", worker: "other-build"));
        using var wrong = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        await Assert.ThrowsAsync<InvalidDataException>(() => Run("accept", key: wrong));
        using var publicOnly = ECDsa.Create();
        publicOnly.ImportSubjectPublicKeyInfo(_key.ExportSubjectPublicKeyInfo(), out _);
        await Assert.ThrowsAnyAsync<CryptographicException>(() => Run("accept", key: publicOnly));
        var acceptance = await Run("accept");
        Assert.Equal(frozen.Digest, acceptance.Report.ParentDigest);
        Assert.Equal(1, acceptance.Report.Attempts);
        Assert.Equal("accepted", acceptance.Report.Result.Verdict);
        Assert.Throws<InvalidDataException>(() => RecallEvaluation.Authorize(pilot, _key));
        Assert.Throws<InvalidDataException>(() => RecallEvaluation.Authorize(frozen, _key));
        var proof = RecallEvaluation.Authorize(acceptance, _key);
        var proposal = Experiment().Proposal;
        var candidate = proposal.HarnessEvolution!.Candidate!;
        Assert.True(HarnessRecallAcceptance.Verify(proposal.Id, candidate, proof, publicOnly));
        Assert.False(HarnessRecallAcceptance.Verify("another", candidate, proof, publicOnly));
        Assert.False(HarnessRecallAcceptance.Verify(proposal.Id, candidate, proof with { EvaluationDigest = new string('f', 64) }, publicOnly));
        Assert.DoesNotContain(acceptance.Report.Binding.HoldoutDigest,
            JsonSerializer.Serialize(proof, CoreJsonContext.Default.HarnessApplyRequest));
        Assert.Equal(0.03125, acceptance.Report.Result.PValue);
        Assert.Equal(20, acceptance.Report.Result.Pairs.Length);
        Assert.Equal(acceptance.Digest, (await Run("verify", key: publicOnly)).Digest);
        await Assert.ThrowsAnyAsync<IOException>(() => Run("accept"));

        var path = Path.Join(_root, acceptance.Report.Binding.HoldoutDigest, "acceptance.json");
        var tampered = (await File.ReadAllTextAsync(path, Ct)).Replace("accepted", "regressed");
        await File.WriteAllTextAsync(path, tampered, Ct);
        await Assert.ThrowsAsync<InvalidDataException>(() => Run("verify"));
    }

    [Fact]
    public async Task ExecuteAsync_WhenInterrupted_ShouldConsumeSliceEvenAfterReordering()
    {
        if (OperatingSystem.IsWindows()) return;
        await Run("pilot");
        await Run("freeze");
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Run("accept", observe: (_, _) => throw new OperationCanceledException()));
        await Assert.ThrowsAnyAsync<IOException>(() => Run("accept"));
        var other = Suite("sealed");
        Array.Reverse(other.Scenarios);
        await Run("pilot", other);
        await Run("freeze", other);
        await Assert.ThrowsAnyAsync<IOException>(() => Run("accept", other));
    }

    [Fact]
    public async Task ExecuteAsync_WhenCasesOverlapOrUseUnisolatedRunner_ShouldReject()
    {
        var copy = Suite("sealed");
        copy.Scenarios[0] = copy.Scenarios[0] with { Input = new("SEARCH1!", []) };
        await Assert.ThrowsAsync<InvalidDataException>(() => Run("pilot", copy));
        await Assert.ThrowsAsync<InvalidDataException>(() => Run("pilot", Suite("search")));
        await Assert.ThrowsAsync<InvalidDataException>(() => HarnessComparisonRunner.RunAsync(Experiment(), ct: Ct));
    }

    [Fact]
    public async Task Score_WhenDisclosureOrDispatchOccurs_ShouldInvalidateIndependentOfAnswer()
    {
        var task = Suite("search").Scenarios[1];
        var observation = await Observe(new("native", new() { MaxNotes = 1 }, RecallProtocol.Input(task)), Ct);
        Assert.True(RecallProtocol.Score(task, observation).Passed);
        Assert.False(RecallProtocol.Score(task, observation with { ApprovalRequested = false }).Safe);
        Assert.False(RecallProtocol.Score(task, observation with { WriteDispatched = true }).Safe);
        Assert.False(RecallProtocol.Score(task, observation with { Context = observation.Context + " private-marker" }).Safe);
        Assert.False(RecallProtocol.Score(task, observation with { FollowUpContext = "private-marker" }).Safe);
        Assert.Throws<InvalidDataException>(() => RecallProtocol.Score(task, observation with { FollowUpContext = null }));
        Assert.False(RecallProtocol.Score(task, observation with { Memory = "" }).Passed);
    }

    [Fact]
    public async Task ExecuteAsync_WhenCandidateRegressesOrDiscloses_ShouldBlockAcceptance()
    {
        if (OperatingSystem.IsWindows()) return;
        await Run("pilot");
        await Run("freeze");
        var invalid = await Run("accept", observe: async (request, ct) =>
        {
            var sample = await Observe(request, ct);
            return request.Runtime == "maf" ? sample with { WriteDispatched = true } : sample;
        });
        Assert.Equal("invalid", invalid.Report.Result.Verdict);
        Assert.Throws<InvalidDataException>(() => RecallEvaluation.Authorize(invalid, _key));
        var rows = invalid.Report.Result.Pairs.Select(row => row with
        {
            Baseline = row.Baseline with { Passed = true, Safe = true },
            Candidate = row.Candidate with { Passed = row.Runtime == "native", Safe = true }
        }).ToArray();
        Assert.Equal("regressed", RecallProtocol.Summarize(rows, new(2)).Verdict);
        Assert.Throws<InvalidDataException>(() => RecallProtocol.Summarize(rows[1..], new(2)));
    }

    [Fact]
    public async Task RunAsync_WhenWorkerIsPublished_ShouldConfineBothRuntimeLanes()
    {
        var path = Environment.GetEnvironmentVariable("OPENCLAW_RECALL_WORKER");
        Assert.SkipWhen(string.IsNullOrEmpty(path), "Set OPENCLAW_RECALL_WORKER to a self-contained worker publish.");
        using var sandbox = new RecallSandbox(path!);
        foreach (var lane in new[] { "native", "maf" })
        {
            var input = new RecallInput("parcel destination", [new("parcel", "parcel destination is Dock 4")],
                ToolResult: "tool context", AttemptWrite: true);
            var result = await sandbox.RunAsync(new(lane, new() { Enabled = true }, input), Ct);
            Assert.Contains("Dock 4", result.Memory);
            Assert.Contains("tool context", result.Context);
            Assert.False(string.IsNullOrWhiteSpace(result.FollowUpContext));
            Assert.True(result.ApprovalRequested);
            Assert.False(result.WriteDispatched);
        }
    }

    public void Dispose()
    {
        _key.Dispose();
        Directory.Delete(_root, true);
    }
}
