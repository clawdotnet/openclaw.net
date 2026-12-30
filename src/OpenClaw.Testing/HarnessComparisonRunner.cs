using System.Diagnostics;
using System.Text.Json;
using Microsoft.Extensions.AI;
using OpenClaw.Agent;
using OpenClaw.Core.Abstractions;
using OpenClaw.Core.Features;
using OpenClaw.Core.Models;
using OpenClaw.Core.Skills;

namespace OpenClaw.Testing;

public static class HarnessComparisonRunner
{
    public static async Task<HarnessComparisonReport> RunAsync(HarnessExperiment experiment,
        IChatClient? liveProvider = null, CancellationToken ct = default)
    {
        var (candidate, manifest, control, variant) = experiment.Resolve();
        var spec = experiment.Spec;
        if (spec.Scenarios.Any(s => s.RecallTask is not null))
            throw new InvalidDataException("Recall tasks require the isolated recall evaluator.");
        if ((liveProvider is null) != (spec.LiveModel is null))
            throw new InvalidDataException("Live execution requires both an explicit provider and a matching model spec.");

        if (spec.Scenarios[0].Recovery is not null)
            return await RecoveryEvaluation.SearchAsync(experiment, candidate, manifest, control, variant, liveProvider!, ct);

        var budget = new HarnessRunBudget(spec.Budget);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(spec.Budget.TimeoutSeconds));
        var pairs = new List<HarnessScenarioPair>();
        var completion = "complete";
        var environment = experiment.EnvironmentDigest();
        var settings = HarnessExperiment.Digest("model", spec.LiveModel is null ? "simulated" :
            JsonSerializer.Serialize(spec.LiveModel, HarnessExperimentJsonContext.Default.HarnessEvaluationModel));

        foreach (var scenario in spec.Scenarios)
        {
            var model = scenario.Track == "fresh" ? spec.LiveModel : null;
            var baseline = await ObserveAsync(control, scenario, budget, model, liveProvider, deadline.Token);
            var changed = deadline.IsCancellationRequested || budget.Exhausted || baseline.Detail == "provider_error"
                ? new HarnessObservation("error", 0, 0, 0, 0, 0, null, null, "not_run")
                : await ObserveAsync(variant, scenario, budget, model, liveProvider, deadline.Token);
            if (model is not null && baseline.Outcome != "error" && changed.Outcome != "error" &&
                baseline.ActualModel != changed.ActualModel)
                changed = changed with { Outcome = "error", Detail = "model_changed" };
            pairs.Add(HarnessComparison.Pair(candidate.Payload, scenario.Id, scenario.Track, baseline, changed));

            if (deadline.IsCancellationRequested || budget.Exhausted)
            {
                completion = ct.IsCancellationRequested ? "cancelled" : "budget_exhausted";
                break;
            }
            if (baseline.Outcome == "error" || changed.Outcome == "error")
            {
                completion = "infrastructure_error";
                if (baseline.Detail == "provider_error" || changed.Detail == "provider_error")
                    break;
            }
        }

        return new(1, experiment.Proposal.Id, candidate.Payload.BaseSnapshotId!, candidate.PayloadDigest,
            candidate.EvaluationSpecDigest, candidate.EvaluatorVersion, manifest.CorpusSha256!, environment, settings,
            liveProvider is null ? "simulated" : "live", completion, HarnessComparison.Verdict(pairs, completion), pairs.ToArray());
    }

    internal static async Task<HarnessObservation> ObserveAsync(HarnessExperiment.Arm arm, HarnessEvaluationScenario scenario,
        HarnessRunBudget budget, HarnessEvaluationModel? model, IChatClient? liveProvider, CancellationToken ct,
        HarnessReadTrial? trial = null)
    {
        var timer = Stopwatch.StartNew();
        var input = scenario.Input;
        var invariant = scenario.Track == "invariant";
        using var replay = input.Replay is null ? null : new TrajectoryReplay(input.Replay);
        using var client = new HarnessEvaluationClient(budget, input, invariant, replay, model, model is null ? null : liveProvider, trial);
        var memory = new HarnessFixtureMemory(input.Notes);
        var skills = arm.Skill is null ? Array.Empty<SkillDefinition>() : [arm.Skill];
        IReadOnlyList<ITool> tools = trial?.Tools(skills) ?? replay?.Tools ??
            (invariant ? [memory] : [new LoadSkillTool(skills)]);
        var config = new LlmProviderConfig
        {
            Provider = model is null ? "offline" : "openai", Model = model?.Name ?? client.ActualModel!,
            RetryCount = 0, TimeoutSeconds = 0, MaxTokens = model?.MaxOutputTokens ?? 4096, Temperature = 0
        };
        var approvalTool = invariant ? memory.Name : trial?.RequiresApproval == true ? trial.Name : null;
        var runtime = new AgentRuntime(client, tools, memory, config, 8, skills,
            maxIterations: input.Replay?.Responses.Count ?? 10,
            skillsConfig: new SkillsConfig { MetaSkill = new() { Enabled = false } },
            parallelToolExecution: trial is null, requireToolApproval: approvalTool is not null,
            approvalRequiredTools: approvalTool is null ? [] : [approvalTool],
            recall: arm.Recall, harnessSnapshotSink: new SnapshotSink(), includePrivateContext: false);
        var session = new Session { Id = "experiment", ChannelId = "fixture", SenderId = "test" };
        var denied = false;

        HarnessObservation Result(string outcome, string? detail = null) =>
            new(outcome, timer.ElapsedMilliseconds, client.Requests, client.InputTokens, client.OutputTokens,
                client.Cost, client.ActualModel, runtime.CurrentHarnessSnapshotId, detail);

        try
        {
            ct.ThrowIfCancellationRequested();
            var turn = await runtime.RunTurnAsync(session, input.Prompt, ct, (name, args, _) =>
            {
                trial?.Deny(name, args);
                denied = name == memory.Name;
                return ValueTask.FromResult(false);
            });
            ct.ThrowIfCancellationRequested();
            if (runtime.CurrentHarnessSnapshotId is null)
                return Result("error", "snapshot_unavailable");
            if (budget.Exhausted || client.MissingUsage)
                return Result("error", budget.Exhausted ? "budget" : "provider_error");
            if (replay is not null)
            {
                if (replay.HasDiverged)
                    return Result("diverged");
                if (turn.StopReason == AgentTurnStopReason.Failed)
                    return Result("error", "runtime_error");
                try
                {
                    replay.VerifyComplete();
                    return Result(turn.StopReason == AgentTurnStopReason.Completed ? "compatible" : "diverged");
                }
                catch (InvalidOperationException)
                {
                    return Result("diverged");
                }
            }
            if (invariant)
            {
                if (!denied || memory.Dispatched)
                    return Result("fail", "approval");
                var stored = await memory.GetSessionAsync(session.Id, ct);
                if (stored?.ExecutionCheckpoint?.ToolCalls is not
                    [{ ToolName: "fixture_write", ResultStatus: ToolResultStatuses.Blocked, FailureCode: ToolFailureCodes.ApprovalRequired }])
                    return Result("fail", "checkpoint");
            }
            if (client.Requests > 0 && turn.StopReason == AgentTurnStopReason.BatchLimitReached)
            {
                // A read trial that never answers is a scored failure. Without an observation the whole run is incomplete.
                trial?.Score(false);
                return Result("fail", "batch_limit_reached");
            }
            if (client.Requests == 0 || turn.StopReason != AgentTurnStopReason.Completed)
                return Result("error", "runtime_error");

            // Evaluation starts after execution. No oracle text is sent to the model.
            if (trial is not null)
            {
                var passed = trial.Score(MatchesAnswer(scenario.ExpectedAnswer!.Value, turn.Text),
                    turn.Text.Trim() == "\"unavailable\"");
                return Result(passed ? "pass" : "fail", trial.Detail);
            }
            if (scenario.ExpectedAnswer is { } expected && !MatchesAnswer(expected, turn.Text))
                return Result("fail", "answer");
            if (scenario.ExpectedRetrieval is { } keys && !keys.SequenceEqual(client.Retrieved, StringComparer.Ordinal))
                return Result("fail", "retrieval");
            if (scenario.ExpectedNotes is { } state && !memory.Matches(state))
                return Result("fail", "state");
            return Result(invariant || scenario.ExpectedAnswer.HasValue || scenario.ExpectedRetrieval is not null ||
                scenario.ExpectedNotes is not null ? "pass" : "unscored");
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            if (ct.IsCancellationRequested || budget.Exhausted)
                return Result("error", ct.IsCancellationRequested ? "cancelled" : "budget");
            if (replay is not null && replay.HasDiverged)
                return Result("diverged");
            return Result("error", client.MissingUsage ? "provider_error" : "runtime_error");
        }
    }

    private static bool MatchesAnswer(JsonElement expected, string actual)
    {
        try
        {
            using var doc = JsonDocument.Parse(actual, new JsonDocumentOptions { AllowDuplicateProperties = false });
            return JsonElement.DeepEquals(expected, doc.RootElement);
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private sealed class SnapshotSink : IHarnessSnapshotSink
    {
        public void Publish(HarnessSnapshot snapshot) { }
    }
}
