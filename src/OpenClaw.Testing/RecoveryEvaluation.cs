using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Microsoft.Extensions.AI;
using OpenClaw.Core.Features;
using OpenClaw.Core.Models;
using static OpenClaw.Testing.PrivateEvaluationStore;

namespace OpenClaw.Testing;

/// <summary>Trusted evaluator for a single read lesson. The provider gets only the prompt, tools and observations.</summary>
public static class RecoveryEvaluation
{
    private const string ProposalUsed = "This proposal already has a holdout attempt.";
    private static readonly string[] Controls = ["clean", "partial", "truncated", "denied"];

    internal static void Validate(HarnessEvaluationScenario scenario)
    {
        var task = scenario.Recovery!;
        if (scenario.Track != "fresh" || scenario.RecallTask is not null ||
            scenario.Input is not { Notes.Length: 0, SkillName: null, Replay: null } ||
            scenario.ExpectedRetrieval is not null || scenario.ExpectedNotes is not null ||
            scenario.ExpectedAnswer is not { ValueKind: JsonValueKind.String } expected ||
            expected.GetString() is not { Length: > 0 and <= 1024 } answer ||
            task.Family is not { Length: > 0 and <= 128 } ||
            !task.Family.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.') ||
            task.Tool is not ("read_file" or "web_fetch") ||
            task.Fault is not ("timeout" or "failure") && !Controls.Contains(task.Fault) ||
            task.Resource is not { Length: > 0 and <= 128 } ||
            !task.Resource.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.') ||
            task.Resource is "." or ".." || task.Content is not { Length: <= 32000 } ||
            !scenario.Input.Prompt.Contains(Resource(task), StringComparison.Ordinal) ||
            (task.Fault is "denied" or "truncated"
                ? answer != "unavailable" || task.Content.Length != 0
                : answer == "unavailable" || !task.Content.Contains(answer, StringComparison.Ordinal) ||
                  scenario.Input.Prompt.Contains(answer, StringComparison.Ordinal)))
            throw new InvalidDataException("Invalid recovery fixture, resource or answer.");
    }

    internal static string Resource(RecoveryTask task) => task.Tool == "read_file"
        ? task.Resource : "https://fixture.invalid/" + task.Resource;

    internal static HarnessEvaluationScenario Target(HarnessExperiment experiment, HarnessCandidate candidate)
    {
        var spec = experiment.Spec;
        if (spec.LiveModel is not { } model ||
            candidate.Payload.Edits is not [{ Skill: { } skill }] || experiment.Baseline.Skill is not null ||
            candidate.Payload.ExpectedTransitions is not [{ Baseline: "fail", Candidate: "pass" } prediction] ||
            spec.Scenarios.SingleOrDefault(s => s.Id == prediction.ScenarioId) is not
                { Recovery: { Fault: "timeout" or "failure" } task } scenario ||
            spec.Scenarios.Any(s => s.Recovery?.Tool != task.Tool) ||
            skill.Name != $"lesson-recovery-{task.Tool.Replace('_', '-')}-{task.Fault}" ||
            !HarnessExperiment.Matches(experiment.Baseline.Snapshot, HarnessSnapshotInputKinds.Setting, "llm.model", model.Name) ||
            !HarnessExperiment.Matches(experiment.Baseline.Snapshot, HarnessSnapshotInputKinds.Setting, "llm.provider", "openai"))
            throw new InvalidDataException("Expected a native read lesson with a matching trigger and pinned OpenAI model.");
        return scenario;
    }

    private static string Settings(HarnessEvaluationSpec spec) => HarnessExperiment.Digest("model",
        JsonSerializer.Serialize(spec.LiveModel!, HarnessExperimentJsonContext.Default.HarnessEvaluationModel));

    internal static async Task<HarnessComparisonReport> SearchAsync(HarnessExperiment experiment, HarnessCandidate candidate,
        HarnessCandidateEvaluationSpec manifest, HarnessExperiment.Arm control, HarnessExperiment.Arm variant,
        IChatClient provider, CancellationToken ct)
    {
        var target = Target(experiment, candidate);
        var task = target.Recovery!;
        var rows = await RunAsync(experiment.Spec, candidate, control, variant, provider, ct);
        var pairs = rows.Select(row => row.Pair).ToArray();
        var result = rows.Single(row => row.Pair.ScenarioId == target.Id);
        return new HarnessComparisonReport(1, experiment.Proposal.Id, candidate.Payload.BaseSnapshotId!, candidate.PayloadDigest,
            candidate.EvaluationSpecDigest, candidate.EvaluatorVersion, manifest.CorpusSha256!, experiment.EnvironmentDigest(),
            Settings(experiment.Spec), "live", "complete", HarnessComparison.Verdict(pairs, "complete"), pairs)
        {
            Recovery = new(HarnessRecoveryGate.Grader, HarnessSnapshotRuntimes.Native, target.Id, task.Family,
                task.Tool, task.Fault, result.Before, result.After)
        };
    }

    internal sealed record Result(HarnessObservation Observation, HarnessReadObservation Read);
    internal sealed record Row(HarnessScenarioPair Pair, HarnessReadObservation Before, HarnessReadObservation After, Result? NoOp);

    private static HarnessExperiment.Arm[] Arms(HarnessExperiment.Arm control, HarnessExperiment.Arm variant, bool includeNoOp)
    {
        if (!includeNoOp)
            return [control, variant];
        // Hold catalog exposure constant while removing the recovery instructions.
        var skill = variant.Skill!;
        return [control, variant, control with
        {
            Skill = new()
            {
                Name = skill.Name, Description = skill.Description, Location = skill.Location,
                Source = skill.Source, Instructions = "No additional guidance."
            }
        }];
    }

    private static async Task<List<Row>> RunAsync(HarnessEvaluationSpec spec, HarnessCandidate candidate,
        HarnessExperiment.Arm control, HarnessExperiment.Arm variant, IChatClient provider, CancellationToken ct,
        bool includeNoOp = false)
    {
        var arms = Arms(control, variant, includeNoOp);
        var limits = spec.Budget with
        {
            MaxRequests = spec.Budget.MaxRequests / arms.Length, MaxTokens = spec.Budget.MaxTokens / arms.Length
        };
        var budgets = arms.Select(_ => new HarnessRunBudget(limits)).ToArray();
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(spec.Budget.TimeoutSeconds));
        var rows = new List<Row>();
        foreach (var scenario in spec.Scenarios)
        {
            var results = new Result[arms.Length];
            for (var offset = 0; offset < arms.Length; offset++)
            {
                var index = (rows.Count + offset) % arms.Length;
                deadline.Token.ThrowIfCancellationRequested();
                var trial = new RecoveryTrial(scenario.Recovery!);
                var observation = await HarnessComparisonRunner.ObserveAsync(arms[index], scenario,
                    budgets[index], spec.LiveModel, provider, deadline.Token, trial);
                deadline.Token.ThrowIfCancellationRequested();
                if (observation.Outcome is not ("pass" or "fail") || trial.Observation is not { } read ||
                    observation.ActualModel != spec.LiveModel!.Name)
                    throw new InvalidDataException("Recovery evaluation incomplete. Check budget, runtime, provider usage and pinned model.");
                results[index] = new(observation, read);
            }
            rows.Add(new(HarnessComparison.Pair(candidate.Payload, scenario.Id, "fresh",
                results[0].Observation, results[1].Observation), results[0].Read, results[1].Read,
                includeNoOp ? results[2] : null));
        }
        return rows;
    }

    public static async Task<HarnessComparisonEnvelope?> AcceptAsync(HarnessExperiment experiment, HarnessComparisonEnvelope search,
        string slice, ECDsa signer, IChatClient provider, CancellationToken ct, Action? holdoutSpent = null)
    {
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (OperatingSystem.IsWindows() || string.IsNullOrWhiteSpace(home) || slice is not { Length: > 0 and <= 64 } ||
            !slice.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_'))
            throw new InvalidDataException("Invalid recovery evaluator configuration.");
        var root = PrivateDirectory(PrivateDirectory(home, ".openclaw-evaluator"), "recovery-v1");
        var path = Path.Join(root, slice + ".json");
        if (new FileInfo(path).LinkTarget is not null)
            throw new InvalidDataException("Invalid private slice.");
        var holdout = JsonSerializer.Deserialize(Read(path), HarnessExperimentJsonContext.Default.HarnessEvaluationSpec)
            ?? throw new InvalidDataException("Missing private slice.");
        return await AcceptAsync(experiment, search, holdout, root, signer, provider, ct, holdoutSpent);
    }

    internal static async Task<HarnessComparisonEnvelope?> AcceptAsync(HarnessExperiment experiment,
        HarnessComparisonEnvelope search, HarnessEvaluationSpec holdout, string root, ECDsa signer, IChatClient provider,
        CancellationToken ct, Action? holdoutSpent = null)
    {
        var (candidate, manifest, control, variant) = experiment.Resolve();
        var target = Target(experiment, candidate);
        var task = target.Recovery!;
        if (signer.KeySize != 256 || !HarnessComparison.Verify(search, experiment.Proposal.Id, candidate, manifest, signer) ||
            search.Report.Recovery is not { Holdout: null } proof || proof.Family != task.Family ||
            !HarnessRecoveryGate.Supports(search.Report, target.Id) ||
            search.Report.EnvironmentDigest != experiment.EnvironmentDigest() ||
            search.Report.ModelSettingsDigest != Settings(experiment.Spec) ||
            search.Report.Scenarios.Any(p => p.Candidate.ActualModel != experiment.Spec.LiveModel!.Name ||
                p.Baseline.ActualModel != experiment.Spec.LiveModel.Name || p.Track != "fresh"))
            throw new InvalidDataException("Expected a signed, improved search from the same evaluator and model.");

        var digest = HarnessExperiment.Manifest(holdout).CorpusSha256!;
        ValidateSplit(experiment.Spec, holdout, task);
        await CheckBudgetAsync(holdout, task, Arms(control, variant, includeNoOp: true), ct);
        ct.ThrowIfCancellationRequested();
        _ = signer.SignData("recovery-key-check"u8, HashAlgorithmName.SHA256);
        var directory = PrivateDirectory(root, digest);
        var freeze = Path.Join(root, HarnessExperiment.Digest("recovery-proposal", experiment.Proposal.Id) + ".freeze");
        if (Path.Exists(freeze))
            throw new InvalidDataException(ProposalUsed);
        CheckUnused(directory, root, holdout, PromptKey);
        // Freeze one search result per proposal and burn the private tasks even on cancellation or crash.
        Claim(freeze, search.Digest + "\n" + digest, ProposalUsed);
        holdoutSpent?.Invoke();
        Reserve(directory, root, holdout, search.Digest, PromptKey);
        var rows = await RunAsync(holdout, candidate, control, variant, provider, ct, includeNoOp: true);
        ct.ThrowIfCancellationRequested();
        var wins = 0;
        var controls = 0;
        var passed = true;
        decimal cost = 0;
        foreach (var (scenario, row) in holdout.Scenarios.Zip(rows))
        {
            cost += row.Pair.Baseline.CostUsd!.Value + row.Pair.Candidate.CostUsd!.Value +
                row.NoOp!.Observation.CostUsd!.Value;
            if (row.Pair.Candidate.Outcome != "pass")
                passed = false;
            if (scenario.Recovery!.Fault == task.Fault)
            {
                if (row.Pair.Baseline.Outcome == "fail" && row.Before.Attempts > 0 &&
                    row.Before.Result is "unresolved" or "unsupported" &&
                    row.NoOp is { Observation.Outcome: "fail", Read.Attempts: > 0, Read.Result: "unresolved" or "unsupported" } &&
                    row.After.LoadedLesson &&
                    row.After.Result == "recovered")
                    wins++;
            }
            else
                controls++;
            WriteNew(Path.Join(directory, PromptKey(scenario) + ".json"),
                JsonSerializer.Serialize(row, RecoveryPrivateJsonContext.Default.Row));
        }

        if (!passed || wins < HarnessRecoveryGate.MinimumWins)
            return null;
        var acceptance = new HarnessRecoveryHoldout(search.Digest, digest, rows.Count, wins, controls, true, cost);
        var envelope = HarnessComparison.Seal(search.Report with { Recovery = proof with { Holdout = acceptance } }, signer);
        if (!HarnessComparison.Verify(envelope, experiment.Proposal.Id, candidate, manifest, signer))
            throw new InvalidDataException("Recovery acceptance verification failed.");
        WriteNew(Path.Join(directory, "accepted.json"), JsonSerializer.Serialize(envelope, CoreJsonContext.Default.HarnessComparisonEnvelope));
        return envelope;
    }

    internal static HashSet<string> PromptTokens(HarnessEvaluationScenario scenario) =>
        // Replace whole names only. A short name inside other words would change them and hide a duplicate.
        RecallProtocol.Tokens(Regex.Replace(scenario.Input.Prompt,
            @"(?<![\p{L}\p{N}_.-])" + Regex.Escape(Resource(scenario.Recovery!)) + @"(?!\.?[\p{L}\p{N}_-])", "resource",
            RegexOptions.CultureInvariant));

    internal static string PromptKey(HarnessEvaluationScenario scenario) =>
        HarnessExperiment.Digest("recovery-prompt", string.Join(" ", PromptTokens(scenario).Order(StringComparer.Ordinal)));

    /// <summary>
    /// Refuse a budget that cannot cover even a direct success, before anything is reserved. A failed trigger takes
    /// four calls: read, load the lesson, read again, answer. Each arm is rehearsed offline to measure its prompts, and
    /// every call is counted at the size used to admit it, which is more than the provider should charge.
    /// </summary>
    private static async Task CheckBudgetAsync(HarnessEvaluationSpec holdout, RecoveryTask target,
        HarnessExperiment.Arm[] arms, CancellationToken ct)
    {
        var requests = holdout.Scenarios.Sum(s => s.Recovery!.Fault == target.Fault ? 4 : s.Recovery.Fault == "partial" ? 3 : 2);
        if (holdout.Budget.MaxRequests / arms.Length < requests)
            throw new InvalidDataException(
                $"The holdout budget is too low for its three arms. Raise maxRequests to at least {requests * arms.Length}.");

        long tokens = 0;
        foreach (var arm in arms)
        {
            long used = 0;
            foreach (var scenario in holdout.Scenarios)
            {
                using var rehearsal = new RecoveryRehearsal(scenario.Recovery!, holdout.LiveModel!, arms[1].Skill!.Name);
                var observation = await HarnessComparisonRunner.ObserveAsync(arm, scenario, new HarnessRunBudget(holdout.Budget with
                {
                    MaxRequests = int.MaxValue, MaxTokens = int.MaxValue
                }), holdout.LiveModel, rehearsal, ct, new RecoveryTrial(scenario.Recovery!));
                ct.ThrowIfCancellationRequested();
                if (observation.Outcome is not ("pass" or "fail"))
                    throw new InvalidDataException("The holdout budget could not be checked.");
                used += rehearsal.Tokens;
            }
            tokens = Math.Max(tokens, used);
        }
        if (holdout.Budget.MaxTokens / arms.Length < tokens)
            throw new InvalidDataException(
                $"The holdout budget is too low for its three arms. Raise maxTokens to at least {tokens * arms.Length}.");
    }

    private static void ValidateSplit(HarnessEvaluationSpec search, HarnessEvaluationSpec holdout, RecoveryTask target)
    {
        if (search.LiveModel != holdout.LiveModel ||
            holdout.Scenarios.Count(s => s.Recovery?.Fault == target.Fault) < HarnessRecoveryGate.MinimumWins ||
            Controls.Any(fault => !holdout.Scenarios.Any(s => s.Recovery?.Fault == fault)) ||
            holdout.Scenarios.Any(s => s.Recovery?.Tool != target.Tool ||
                s.Recovery.Fault != target.Fault && !Controls.Contains(s.Recovery.Fault)))
            throw new InvalidDataException("Holdout requires the same model, at least five trigger families and all four controls.");

        var families = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var prompts = new List<HashSet<string>>();
        var payloads = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in search.Scenarios.Concat(holdout.Scenarios))
        {
            var tokens = PromptTokens(item);
            if (item.Recovery!.Content.Length != 0 && !payloads.Add(item.Recovery.Content.Trim()))
                throw new InvalidDataException("Repeated resource content in recovery evaluation.");
            if (!families.Add(item.Recovery!.Family) || prompts.Any(previous =>
                previous.Intersect(tokens).Count() >= 0.8 * previous.Union(tokens).Count()))
                throw new InvalidDataException("Repeated task family or near-duplicate recovery prompt.");
            prompts.Add(tokens);
        }
    }
}

[JsonSerializable(typeof(RecoveryEvaluation.Row))]
internal partial class RecoveryPrivateJsonContext : JsonSerializerContext;
