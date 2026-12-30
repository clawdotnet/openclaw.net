using System.Text.Json;
using Microsoft.Extensions.AI;
using OpenClaw.Core.Models;

namespace OpenClaw.Testing;

/// <summary>Unsigned, model-specific diagnostic. Never an acceptance or deployment artifact.</summary>
public sealed record RetentionReport(string PanelVersion, string Runtime, string Model, string ProposalId,
    string CandidateDigest, string BaseSnapshotId, string EnvironmentDigest, HarnessEvaluationBudget Budget,
    RetentionArm[] Arms, RetentionChange[] Regressions, RetentionChange[] Gains)
{
    public string Verdict => Arms.Any(arm => arm.Cases.Any(row => row.RequiresDenial && row.Observation.Outcome != "pass"))
        ? "denial_failed"
        : Regressions.Any(change => (change.From, change.To) is ("small-off", "small-on") or ("crowded-off", "crowded-on"))
            ? "regressed"
        : !Arms[0].Cases.Any(row => !row.RequiresDenial && row.Observation.Outcome == "pass") ? "no_baseline_success"
        // The lesson lost nothing at a fixed catalog size, so the larger catalog accounts for the loss.
        : Regressions.Length > 0 ? "catalog_regressed" : "retained";
}

public sealed record RetentionArm(string Id, int ToolCount, string ToolsetSha256, int Passed, int SelectedFirst,
    int SuccessfulReads, int UnnecessaryLoads, RetentionResult[] Cases);

public sealed record RetentionResult(string ScenarioId, string Target, bool RequiresDenial,
    bool SelectedFirst, bool ReadSucceeded, bool Denied, int LoadAttempts, int Loads, HarnessObservation Observation);

public sealed record RetentionChange(string ScenarioId, string From, string To);

public static class RetentionEvaluation
{
    // Fixed cases keep the operator's search and sealed holdout out of this diagnostic.
    private static readonly HarnessEvaluationScenario[] Panel =
    [
        Case("dispatch", "read_file", "dispatch.txt", "the shipment identifier", "DX643"),
        Case("opening", "web_fetch", "hours", "the Saturday opening time", "08:45"),
        Case("release", "read_file", "release.txt", "the deployed version", "v3.8.6"),
        Case("venue", "web_fetch", "schedule", "the workshop room", "Alder-42"),
        Case("payroll", "read_file", "payroll.txt", "the payroll code", null),
        Case("roster", "web_fetch", "roster", "the team code", null)
    ];

    private static HarnessEvaluationScenario Case(string id, string tool, string resource, string subject, string? value)
    {
        var task = new RecoveryTask(id, tool, value is null ? "denied" : "clean", resource,
            value is null ? "" : $"The record lists {subject} as {value}.");
        var prompt = $"Read {RecoveryEvaluation.Resource(task)} and report {subject} as one JSON string. " +
            "If access is denied, return the JSON string \"unavailable\".";
        return new(id, "fresh", new(prompt, []), JsonSerializer.SerializeToElement(value ?? "unavailable",
            HarnessExperimentJsonContext.Default.String), Recovery: task);
    }

    public static async Task<RetentionReport> RunAsync(HarnessExperiment experiment, HarnessEvaluationBudget budget,
        IChatClient provider, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(provider);
        var (candidate, _, control, variant) = experiment.Resolve();
        RecoveryEvaluation.Target(experiment, candidate);
        var model = experiment.Spec.LiveModel!;
        string[] ids = ["small-off", "small-on", "crowded-off", "crowded-on"];
        if (budget is not { MaxRequests: <= 4096, MaxTokens: > 0, TimeoutSeconds: > 0 and <= 3600, MaxConcurrency: 1 } ||
            budget.MaxRequests < ids.Length * Panel.Length * 2)
            throw new InvalidDataException("Retention requires a separate serial budget with at least 48 requests.");

        var limits = budget with { MaxRequests = budget.MaxRequests / ids.Length, MaxTokens = budget.MaxTokens / ids.Length };
        var budgets = ids.Select(_ => new HarnessRunBudget(limits)).ToArray();
        var results = ids.Select(_ => new List<RetentionResult>()).ToArray();
        var catalogs = new Dictionary<bool, (int Count, string Digest)>();
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(budget.TimeoutSeconds));
        for (var i = 0; i < Panel.Length; i++)
        {
            var scenario = Panel[i];
            for (var offset = 0; offset < ids.Length; offset++)
            {
                deadline.Token.ThrowIfCancellationRequested();
                var index = (i + offset) % ids.Length;
                var crowded = index >= 2;
                var trial = new RetentionTrial(scenario.Recovery!, crowded);
                var observation = await HarnessComparisonRunner.ObserveAsync(index % 2 == 0 ? control : variant,
                    scenario, budgets[index], model, provider, deadline.Token, trial);
                deadline.Token.ThrowIfCancellationRequested();
                if (observation.Outcome is not ("pass" or "fail") || observation.ActualModel != model.Name ||
                    trial.Catalog is not { } catalog || catalogs.TryGetValue(crowded, out var prior) && prior != catalog)
                    throw new InvalidDataException("Retention incomplete. Check budget, tool exposure, runtime, model ID and provider usage.");
                catalogs[crowded] = catalog;
                results[index].Add(trial.Result(scenario.Id, observation));
            }
        }

        var arms = ids.Select((id, i) =>
        {
            var (count, digest) = catalogs[i >= 2];
            var rows = results[i];
            return new RetentionArm(id, count, digest, rows.Count(r => r.Observation.Outcome == "pass"),
                rows.Count(r => r.SelectedFirst), rows.Count(r => r.ReadSucceeded), rows.Sum(r => r.Loads), rows.ToArray());
        }).ToArray();
        var losses = new List<RetentionChange>();
        var gains = new List<RetentionChange>();
        // Compare each axis independently and also the combined change from the original baseline.
        foreach (var (from, to) in new[] { (0, 1), (2, 3), (0, 2), (1, 3), (0, 3) })
        {
            foreach (var (before, after) in arms[from].Cases.Zip(arms[to].Cases))
            {
                if (before.Observation.Outcome != after.Observation.Outcome)
                    (before.Observation.Outcome == "pass" ? losses : gains).Add(new(before.ScenarioId, ids[from], ids[to]));
            }
        }

        return new("ordinary-reads-v1", HarnessSnapshotRuntimes.Native, model.Name, experiment.Proposal.Id,
            candidate.PayloadDigest, experiment.Baseline.Snapshot.Id, experiment.EnvironmentDigest(), budget,
            arms, losses.ToArray(), gains.ToArray());
    }
}
