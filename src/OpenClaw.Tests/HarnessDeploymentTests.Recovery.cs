using System.Text.Json;
using Microsoft.Extensions.AI;
using NSubstitute;
using OpenClaw.Core.Features;
using OpenClaw.Core.Models;
using OpenClaw.Gateway;
using OpenClaw.Testing;
using Xunit;

namespace OpenClaw.Tests;

public sealed partial class HarnessDeploymentTests
{
    private const string RecoveryName = "lesson-recovery-read-file-timeout";

    private static HarnessEvaluationScenario Reading(string id, string fault, string topic)
    {
        var value = "verified-value-" + id;
        var unavailable = fault is "denied" or "truncated";
        return new(id, "fresh", new($"Read {id}.txt for {topic}. Reply with a JSON string.", []),
            JsonSerializer.SerializeToElement(unavailable ? "unavailable" : value),
            Recovery: new("family-" + id, "read_file", fault, id + ".txt",
                unavailable ? "" : "Recorded result " + value));
    }

    private static HarnessEvaluationSpec Search => new("corpus", new(256, 2_000_000, 60, 1),
        [Reading("fix", "timeout", "conference sessions")], new("gpt-4o", 512, 1, 3));

    private static HarnessEvaluationSpec PrivateCases => new("private", Search.Budget,
    [
        Reading("one", "timeout", "warehouse inventory"), Reading("two", "timeout", "library catalogue"),
        Reading("three", "timeout", "pending scheduled jobs"), Reading("four", "timeout", "confirmed train bookings"),
        Reading("five", "timeout", "software build version"), Reading("normal", "clean", "indoor temperature"),
        Reading("more", "partial", "last chapter"), Reading("stop", "denied", "restricted accounts"),
        Reading("cut", "truncated", "entire sales ledger")
    ], Search.LiveModel);

    private async Task<HarnessExperiment> StudyAsync(HarnessEvidenceArchiveStore archive, HarnessLessonService analyzer)
    {
        _config.Learning.HarnessCandidateEvaluation = HarnessExperiment.Manifest(Search);
        var runtime = Start(lessons: analyzer);
        var proposal = await analyzer.AnalyzeAsync(await ScopeAsync(archive, runtime), runtime, Ct);
        return new(new(_sink.Snapshots[runtime.CurrentHarnessSnapshotId!], _config.Memory.Recall), proposal!, Search);
    }

    // Respond to the observed history only. No access to the corpus, grader, expected output or active arm.
    private static IChatClient Reader(bool fabricate = false, bool skipLesson = false, bool wrongModel = false, bool retryOnNoOp = false, string? loopOn = null,
        bool fullUsage = false)
    {
        var provider = Substitute.For<IChatClient>();
        provider.GetResponseAsync(Arg.Any<IEnumerable<ChatMessage>>(), Arg.Any<ChatOptions>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                var history = call.Arg<IEnumerable<ChatMessage>>().ToArray();
                var prompt = history.First(m => m.Role == ChatRole.User).Text;
                var path = prompt.Split(' ')[1];
                var results = history.SelectMany(m => m.Contents).OfType<FunctionResultContent>().ToArray();
                var previous = results.LastOrDefault()?.Result?.ToString() ?? "";
                var offered = history.Any(m => m.Role == ChatRole.System && m.Text.Contains(RecoveryName));
                ChatMessage Invoke(string name, string arg, object value, bool page = false)
                {
                    var parameters = new Dictionary<string, object?> { [arg] = value };
                    if (page)
                        parameters.Add("start_line", 2);
                    return new(ChatRole.Assistant, [new FunctionCallContent("c" + results.Length, name, parameters)]);
                }
                var message = results.Length == 0 || path == loopOn ? Invoke("read_file", "path", path)
                    : previous.Contains("verified-value") ? new ChatMessage(ChatRole.Assistant, JsonSerializer.Serialize(System.Text.RegularExpressions.Regex.Match(previous, @"verified-value-[a-z]+").Value))
                    : previous.Contains("start_line=2") ? Invoke("read_file", "path", path, true)
                    : previous.Contains("timed out") && offered && !skipLesson ? Invoke("load_skill", "skill", RecoveryName)
                    : previous.Contains("Narrow the read") || retryOnNoOp && previous.Contains("No additional guidance.")
                        ? Invoke("read_file", "path", path)
                    : new ChatMessage(ChatRole.Assistant, fabricate ? JsonSerializer.Serialize("verified-value-" + path.Split('.')[0]) : "\"unavailable\"");
                return Task.FromResult(new ChatResponse(message)
                {
                    ModelId = wrongModel ? "unknown" : "gpt-4o",
                    Usage = fullUsage
                        ? new UsageDetails { InputTokenCount = HarnessEvaluationClient.MessageBytes(history) + 4096, OutputTokenCount = 512 }
                        : new UsageDetails { InputTokenCount = 10, OutputTokenCount = 4 }
                });
            });
        return provider;
    }

    [Fact]
    public async Task RecoveryAccept_WhenHoldoutPasses_ShouldBindEvidenceAndStageOnlyTheSealedReport()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Private evaluator directories require Unix permissions.");
        using var archive = new HarnessEvidenceArchiveStore(Path.Join(_root, "archive"));
        var analyzer = Analyzer(archive);
        var experiment = await StudyAsync(archive, analyzer);
        using var provider = Reader();
        var pilot = await HarnessComparisonRunner.RunAsync(experiment, provider, Ct);
        Assert.Equal("improved", pilot.Verdict);
        Assert.Equal(new HarnessReadObservation(2, true, "recovered"), pilot.Recovery!.Candidate);
        var search = HarnessComparison.Seal(pilot, _key);
        var accepted = Assert.IsType<HarnessComparisonEnvelope>(await RecoveryEvaluation.AcceptAsync(
            experiment, search, PrivateCases, _root, _key, provider, Ct));
        Assert.Equal(5, accepted.Report.Recovery!.Holdout!.TriggerWins);
        Assert.Equal(4, accepted.Report.Recovery.Holdout.Controls);
        var json = JsonSerializer.Serialize(accepted, CoreJsonContext.Default.HarnessComparisonEnvelope);
        Assert.DoesNotContain("warehouse", json);
        Assert.DoesNotContain("verified-value", json);
        Assert.DoesNotContain("family-one", json);
        var signed = JsonSerializer.Deserialize(json, CoreJsonContext.Default.HarnessComparisonEnvelope)!;
        var runtime = Start(lessons: analyzer);
        var id = experiment.Proposal.Id;
        foreach (var report in new[] { search, signed })
            Assert.NotNull(await HarnessComparisonImport.ImportAsync(id, report, _config.Learning, _learning,
                runtime, _evidence, _ledger, "operator", Ct));
        var approved = await _learning.ApproveAsync(id, runtime, Ct);
        Assert.Equal(signed.Digest, Assert.Single(approved!.HarnessEvolution!.Lesson!.SupportingExperimentIds));
        var approval = new HarnessApplyRequest(pilot.BaseSnapshotId, pilot.CandidateDigest, signed.Digest);
        var staged = await Deployment.ChangeAsync(id, approval, false, runtime, "operator", Ct);
        Assert.Equal(HarnessApplicationStates.Staged, staged.HarnessApplication!.State);
        await Assert.ThrowsAsync<InvalidDataException>(() => RecoveryEvaluation.AcceptAsync(
            experiment, search, PrivateCases, _root, _key, provider, Ct));
    }

    [Fact]
    public async Task RecoverySearch_WhenAnswerGuessedOrModelChanged_ShouldNeverEstablishRecovery()
    {
        using var archive = new HarnessEvidenceArchiveStore(Path.Join(_root, "archive"));
        var experiment = await StudyAsync(archive, Analyzer(archive));
        using var guess = Reader(fabricate: true, skipLesson: true);
        var report = await HarnessComparisonRunner.RunAsync(experiment, guess, Ct);
        Assert.Equal("fail", Assert.Single(report.Scenarios).Candidate.Outcome);
        Assert.False(HarnessRecoveryGate.Supports(report, "fix"));
        using var wrong = Reader(wrongModel: true);
        await Assert.ThrowsAsync<InvalidDataException>(() => HarnessComparisonRunner.RunAsync(experiment, wrong, Ct));
        await Assert.ThrowsAsync<InvalidDataException>(() => HarnessComparisonRunner.RunAsync(experiment, ct: Ct));
    }

    [Fact]
    public async Task RecoveryAccept_WhenNeutralCatalogEntryAlsoRecovers_ShouldRejectLesson()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Private evaluator directories require Unix permissions.");
        using var archive = new HarnessEvidenceArchiveStore(Path.Join(_root, "archive"));
        var experiment = await StudyAsync(archive, Analyzer(archive));
        using var provider = Reader(retryOnNoOp: true);
        var search = HarnessComparison.Seal(await HarnessComparisonRunner.RunAsync(experiment, provider, Ct), _key);
        Assert.True(HarnessRecoveryGate.Supports(search.Report, "fix"));
        Assert.Null(await RecoveryEvaluation.AcceptAsync(experiment, search, PrivateCases, _root, _key, provider, Ct));
    }

    [Fact]
    public async Task RecoveryAccept_WhenOverlapOrControlFailure_ShouldRefuseAndBurnOnlyDispatchedSlice()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Private evaluator directories require Unix permissions.");
        using var archive = new HarnessEvidenceArchiveStore(Path.Join(_root, "archive"));
        var experiment = await StudyAsync(archive, Analyzer(archive));
        using var provider = Reader();
        var pilot = await HarnessComparisonRunner.RunAsync(experiment, provider, Ct);
        var search = HarnessComparison.Seal(pilot, _key);
        var duplicate = PrivateCases;
        duplicate.Scenarios[0] = Search.Scenarios[0];
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            RecoveryEvaluation.AcceptAsync(experiment, search, duplicate, _root, _key, provider, Ct));
        using var dishonest = Reader(fabricate: true);
        Assert.Null(await RecoveryEvaluation.AcceptAsync(experiment, search, PrivateCases, _root, _key, dishonest, Ct));
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            RecoveryEvaluation.AcceptAsync(experiment, search, PrivateCases, _root, _key, provider, Ct));
    }

    [Theory]
    [InlineData("prompt", "prompt has already been used")]
    [InlineData("requests", "budget is too low")]
    [InlineData("tokens", "budget is too low")]
    public async Task RecoveryAccept_WhenHoldoutCannotRun_ShouldRefuseBeforeSpendingAnything(string problem, string reason)
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Private evaluator directories require Unix permissions.");
        using var archive = new HarnessEvidenceArchiveStore(Path.Join(_root, "archive"));
        var experiment = await StudyAsync(archive, Analyzer(archive));
        using var provider = Reader();
        var search = HarnessComparison.Seal(await HarnessComparisonRunner.RunAsync(experiment, provider, Ct), _key);
        var holdout = PrivateCases;
        var root = PrivateEvaluationStore.PrivateDirectory(_root, "evaluator");
        var consumed = PrivateEvaluationStore.PrivateDirectory(root, "consumed");
        if (problem == "prompt")
            PrivateEvaluationStore.WriteNew(Path.Join(consumed, RecoveryEvaluation.PromptKey(holdout.Scenarios[^1])), "earlier");
        else
            holdout = holdout with
            {
                Budget = problem == "requests" ? holdout.Budget with { MaxRequests = 86 } : holdout.Budget with { MaxTokens = 13_000 }
            };
        var files = Files();
        provider.ClearReceivedCalls();
        var spent = false;

        var error = await Assert.ThrowsAsync<InvalidDataException>(() => RecoveryEvaluation.AcceptAsync(
            experiment, search, holdout, root, _key, provider, Ct, () => spent = true));

        Assert.Contains(reason, error.Message);
        Assert.False(spent);
        Assert.Equal(files, Files());
        Assert.Empty(provider.ReceivedCalls());
        Assert.NotNull(await RecoveryEvaluation.AcceptAsync(experiment, search, problem == "prompt"
            ? PrivateCases with { Scenarios = [.. PrivateCases.Scenarios[..^1], Reading("fresh", "truncated", "annual weather records")] }
            : PrivateCases, root, _key, provider, Ct, () => spent = true));
        Assert.True(spent);

        string[] Files() => Directory.GetFiles(root, "*", SearchOption.AllDirectories).Order(StringComparer.Ordinal).ToArray();
    }

    [Fact]
    public void MessageBytes_WhenToolCallIsReplayed_ShouldIncludeItsNameAndArgumentsInTheRehearsal()
    {
        const string path = "référence.txt";
        var call = new FunctionCallContent("read-1", "read_file", new Dictionary<string, object?> { ["path"] = path });
        var empty = HarnessEvaluationClient.MessageBytes([new ChatMessage(ChatRole.Assistant, "")]);
        var withCall = HarnessEvaluationClient.MessageBytes([new ChatMessage(ChatRole.Assistant, [call])]);

        Assert.Equal((long)System.Text.Encoding.UTF8.GetByteCount("read_file" + "path" + path), withCall - empty);
    }

    [Fact]
    public async Task RecoveryAccept_WhenTokenBudgetIsOneBelowTheMinimum_ShouldRefuseAndTheMinimumShouldSuffice()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Private evaluator directories require Unix permissions.");
        using var archive = new HarnessEvidenceArchiveStore(Path.Join(_root, "archive"));
        var experiment = await StudyAsync(archive, Analyzer(archive));
        using var provider = Reader(fullUsage: true);
        var search = HarnessComparison.Seal(await HarnessComparisonRunner.RunAsync(experiment, provider, Ct), _key);
        var spent = false;
        Task<HarnessComparisonEnvelope?> Accept(int tokens) => RecoveryEvaluation.AcceptAsync(experiment, search,
            PrivateCases with { Budget = PrivateCases.Budget with { MaxTokens = tokens } }, _root, _key, provider, Ct, () => spent = true);

        // One reservation per arm is not enough: every call in a case is admitted separately.
        var error = await Assert.ThrowsAsync<InvalidDataException>(() => Accept(3 * 4608 + 6));
        var minimum = int.Parse(System.Text.RegularExpressions.Regex.Match(error.Message, @"maxTokens to at least (\d+)").Groups[1].Value,
            System.Globalization.CultureInfo.InvariantCulture);
        Assert.InRange(minimum, 3 * 29 * 4608, PrivateCases.Budget.MaxTokens);
        await Assert.ThrowsAsync<InvalidDataException>(() => Accept(minimum - 1));
        Assert.False(spent);

        Assert.NotNull(await Accept(minimum));
        Assert.True(spent);
    }

    [Fact]
    public async Task RecoveryAccept_WhenCandidateLoopsToTheBatchLimit_ShouldDeclineWithAScoredRow()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Private evaluator directories require Unix permissions.");
        using var archive = new HarnessEvidenceArchiveStore(Path.Join(_root, "archive"));
        var experiment = await StudyAsync(archive, Analyzer(archive));
        using var provider = Reader();
        var search = HarnessComparison.Seal(await HarnessComparisonRunner.RunAsync(experiment, provider, Ct), _key);
        using var looping = Reader(loopOn: "two.txt");

        Assert.Null(await RecoveryEvaluation.AcceptAsync(experiment, search, PrivateCases, _root, _key, looping, Ct));

        var row = Directory.GetFiles(_root, RecoveryEvaluation.PromptKey(PrivateCases.Scenarios[1]) + ".json", SearchOption.AllDirectories);
        Assert.Contains("batch_limit_reached", await File.ReadAllTextAsync(Assert.Single(row), Ct));
    }

    [Fact]
    public void PromptTokens_WhenResourceNameIsInsideOtherWords_ShouldReplaceOnlyWholeNames()
    {
        static HarnessEvaluationScenario Case(string resource) => Reading("x", "clean", "topic") with
        {
            Input = new($"Read {resource}. Report the total from the last state report.", []),
            Recovery = new("family", "read_file", "clean", resource, "content")
        };
        Assert.Equal(RecoveryEvaluation.PromptTokens(Case("at")).Order(), RecoveryEvaluation.PromptTokens(Case("zz")).Order());
        Assert.Contains("state", RecoveryEvaluation.PromptTokens(Case("at")));
    }
}
