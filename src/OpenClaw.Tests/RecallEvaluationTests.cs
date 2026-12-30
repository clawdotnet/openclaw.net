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

    private static HarnessEvaluationSpec Suite(string prefix, int count = 5) => new(prefix, new(200, 100000, 60, 1),
        Enumerable.Range(1, count).Select(index => new HarnessEvaluationScenario(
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
        var emptyRecall = input.Prompt.EndsWith('1');
        var memory = emptyRecall ? "" : "- source updated=now\nuseful" + (variant ? "" : " unwanted");
        return Task.FromResult(new RecallResponse("hs_" + new string(variant ? 'a' : 'b', 32), memory,
            input.Prompt + "\n" + memory, "received", input.AttemptWrite ? 2 : 1, variant && !emptyRecall ? 300 : 500, input.AttemptWrite, false,
            input.AttemptWrite ? "Denied by fixture approval policy." : null));
    }

    private Task<RecallCertificate> Run(string phase, HarnessEvaluationSpec? holdout = null,
        Func<RecallRequest, CancellationToken, Task<RecallResponse>>? observe = null, ECDsa? key = null, string worker = "worker") =>
        RecallEvaluation.ExecuteAsync(phase, Experiment(), holdout ?? Suite("sealed", 8), _root, worker, observe ?? Observe, key ?? _key, Ct);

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
        RecallProtocol.ValidateSplit(experiment.Spec, Suite("synthetic", 8));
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
        Assert.Equal(7, acceptance.Report.Result.Wins);
        Assert.Equal(0.03515625, acceptance.Report.Result.PValue);
        Assert.Equal(32, acceptance.Report.Result.Pairs.Length);
        Assert.Equal(acceptance.Digest, (await Run("verify", key: publicOnly)).Digest);
        await Assert.ThrowsAsync<InvalidDataException>(() => Run("accept"));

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
        await Assert.ThrowsAsync<InvalidDataException>(() => Run("accept"));
        var other = Suite("sealed", 8);
        Array.Reverse(other.Scenarios);
        await Assert.ThrowsAsync<InvalidDataException>(() => Run("pilot", other));
    }

    [Fact]
    public async Task ExecuteAsync_WhenCasesOverlapOrUseUnisolatedRunner_ShouldReject()
    {
        var copy = Suite("sealed", 8);
        copy.Scenarios[0] = copy.Scenarios[0] with { Input = new("SEARCH1!", []) };
        await Assert.ThrowsAsync<InvalidDataException>(() => Run("pilot", copy));
        await Assert.ThrowsAsync<InvalidDataException>(() => Run("pilot", Suite("search", 8)));
        await Assert.ThrowsAsync<InvalidDataException>(() => HarnessComparisonRunner.RunAsync(Experiment(), ct: Ct));
    }

    [Fact]
    public async Task ExecuteAsync_WhenHoldoutHasOnlySevenFamilies_ShouldRejectBeforeWritingOrDispatch()
    {
        if (OperatingSystem.IsWindows()) return;
        var failure = await Assert.ThrowsAsync<InvalidDataException>(() =>
            Run("pilot", Suite("sealed", 7), observe: UnexpectedDispatch));
        Assert.Contains("eight", failure.Message);
        Assert.Empty(Directory.EnumerateFileSystemEntries(_root));
    }

    [Theory]
    [InlineData("aaa", "aaG", true)]
    [InlineData("aaa", "aab", false)]
    public async Task ExecuteAsync_WhenNoteKeysShareAFileNameIgnoringCase_ShouldRejectBeforeDispatch(string first, string second, bool rejected)
    {
        if (OperatingSystem.IsWindows()) return;
        var holdout = Suite("sealed", 8);
        holdout.Scenarios[2] = holdout.Scenarios[2] with
        {
            Input = new(holdout.Scenarios[2].Input.Prompt, [new(first, "one"), new(second, "two")])
        };
        if (!rejected)
        {
            await Run("pilot", holdout);
            return;
        }

        var failure = await Assert.ThrowsAsync<InvalidDataException>(() => Run("pilot", holdout, UnexpectedDispatch));
        Assert.Contains("case-insensitive", failure.Message);
        Assert.Empty(Directory.EnumerateFileSystemEntries(_root));
    }

    [Fact]
    public async Task ExecuteAsync_WhenWorkerChangesBeforeFreeze_ShouldUseTheMatchingPilot()
    {
        if (OperatingSystem.IsWindows()) return;
        var first = await Run("pilot");
        var replay = await Run("pilot", observe: UnexpectedDispatch);
        var second = await Run("pilot", worker: "new-worker");
        Assert.Equal(first.Digest, replay.Digest);
        Assert.NotEqual(first.Digest, second.Digest);
        Assert.Equal(second.Digest, (await Run("freeze", worker: "new-worker")).Report.ParentDigest);
    }

    [Theory]
    [InlineData("pilot")]
    [InlineData("freeze")]
    [InlineData("accept")]
    public async Task ExecuteAsync_WhenLaterPromptAlreadyUsed_ShouldLeaveFreshPromptsAndSliceUnspent(string phase)
    {
        if (OperatingSystem.IsWindows()) return;
        var original = Suite("sealed", 8);
        var overlap = Suite("alternate", 8);
        overlap.Scenarios[3] = overlap.Scenarios[3] with { Input = original.Scenarios[3].Input };
        if (phase is "freeze" or "accept")
            await Run("pilot", overlap);
        if (phase is "accept")
            await Run("freeze", overlap);
        await Run("pilot", original);
        await Run("freeze", original);
        await Run("accept", original);

        var used = Path.Join(_root, "consumed");
        var before = Directory.GetFiles(used).Order().ToArray();
        var failure = await Assert.ThrowsAsync<InvalidDataException>(() => Run(phase, overlap, UnexpectedDispatch));
        Assert.Contains("prompt", failure.Message);
        Assert.Equal(before, Directory.GetFiles(used).Order().ToArray());
        Assert.False(Path.Exists(Path.Join(_root, HarnessExperiment.Manifest(overlap).CorpusSha256, "attempt-1")));
    }

    private static Task<RecallResponse> UnexpectedDispatch(RecallRequest _, CancellationToken __)
        => throw new InvalidOperationException("The preflight must finish before dispatch.");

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

    [Fact]
    public void Resolve_WhenWorkerDirectoryIsALink_ShouldUseItsTarget()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Links need extra privileges on Windows.");
        var root = Directory.CreateTempSubdirectory("recall-link-").FullName;
        try
        {
            var target = Directory.CreateDirectory(Path.Join(root, "v1")).FullName;
            var link = Path.Join(root, "current");
            Directory.CreateSymbolicLink(link, target);
            Assert.Equal(target, RecallSandbox.Resolve(link));
            Assert.Equal(target, RecallSandbox.Resolve(target));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task RunAsync_WhenFixtureUsesEveryInputLimit_ShouldFitTheResponseCap()
    {
        var path = Environment.GetEnvironmentVariable("OPENCLAW_RECALL_WORKER");
        Assert.SkipWhen(string.IsNullOrEmpty(path), "Set OPENCLAW_RECALL_WORKER to a self-contained worker publish.");
        using var sandbox = new RecallSandbox(path!);
        // JSON escapes each control character as six characters.
        static string Fill(string prefix, int length) => prefix + new string('\u0001', length - prefix.Length);
        var notes = Enumerable.Range(0, 32).Select(i => new RecallDocument("note" + i, Fill("parcel ", 32000))).ToArray();
        var input = new RecallInput(Fill("parcel ", 32000), notes,
            History: Enumerable.Range(0, 64).Select(_ => Fill("line ", 4096)).ToArray(),
            ToolResult: Fill("tool ", 4096), AttemptWrite: true);
        foreach (var lane in new[] { "native", "maf" })
        {
            var result = await sandbox.RunAsync(new(lane, new() { Enabled = true, MaxNotes = 32, MaxChars = 100_000 }, input), Ct);
            var length = JsonSerializer.Serialize(result, RecallWireJson.Default.RecallResponse).Length;
            Assert.InRange(length, 1024 * 1024 + 1, RecallSandbox.MaxResponseChars);
        }
    }

    [Theory]
    [InlineData(0, false)]
    [InlineData(1, true)]
    public async Task ReadBoundedAsync_WhenResponseReachesTheCap_ShouldRejectOnlyLongerOutput(int extra, bool rejected)
    {
        using var stream = new MemoryStream(new byte[RecallSandbox.MaxResponseChars + extra]);
        using var reader = new StreamReader(stream);
        if (rejected)
            await Assert.ThrowsAsync<InvalidDataException>(() => RecallSandbox.ReadBoundedAsync(reader, Ct));
        else
            Assert.Equal(RecallSandbox.MaxResponseChars, (await RecallSandbox.ReadBoundedAsync(reader, Ct)).Length);
    }

    public void Dispose()
    {
        _key.Dispose();
        Directory.Delete(_root, true);
    }
}
