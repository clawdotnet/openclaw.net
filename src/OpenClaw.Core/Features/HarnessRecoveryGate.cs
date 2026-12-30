using OpenClaw.Core.Models;

namespace OpenClaw.Core.Features;

/// <summary>Checks claims inside a signed comparison. A live response alone is still a fixture.</summary>
public static class HarnessRecoveryGate
{
    public const string Grader = "read-recovery-v1";
    public const int MinimumWins = 5;
    public const int MinimumControls = 4;

    public static string Classify(HarnessComparisonReport report) => report.Recovery switch
    {
        null => "fixture",
        { Holdout: null } => "behavioral",
        _ => "sealed"
    };

    public static bool Supports(HarnessComparisonReport report, string scenarioId) =>
        report.Recovery is { ScenarioId: var target, Baseline: { Attempts: > 0, Result: "unsupported" or "unresolved" },
            Candidate: { LoadedLesson: true, Result: "recovered" } } &&
        target == scenarioId && report is { Completion: "complete", Verdict: "improved", Mode: "live" } &&
        report.Scenarios.All(s => s.Candidate.Outcome is "pass" or "compatible") &&
        report.Scenarios.Any(s => s.ScenarioId == target && s.Track == "fresh" &&
            s.Prediction == "observed" && s.Baseline.Outcome == "fail" && s.Candidate.Outcome == "pass");

    internal static bool Valid(HarnessComparisonReport report, HarnessCandidate candidate)
    {
        if (report.Recovery is not { Grader: Grader, Runtime: HarnessSnapshotRuntimes.Native,
                Tool: "read_file" or "web_fetch", Fault: "timeout" or "failure",
                Family.Length: > 0 and <= 128, Baseline.LoadedLesson: false, Candidate: not null } proof ||
            report is not { Mode: "live", Completion: "complete" } ||
            !proof.Family.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.') ||
            candidate.Payload.Edits is not [{ Skill: { } skill }] ||
            skill.Name != $"lesson-recovery-{proof.Tool.Replace('_', '-')}-{proof.Fault}" ||
            report.Scenarios.SingleOrDefault(p => p.ScenarioId == proof.ScenarioId) is not { Track: "fresh" } row ||
            row.Baseline.ActualModel != row.Candidate.ActualModel ||
            row.Candidate.ActualModel is "simulated" or "fixture" or "replay" ||
            !ValidRead(row.Baseline, proof.Baseline) || !ValidRead(row.Candidate, proof.Candidate))
            return false;

        if (proof.Holdout is not { } seal)
            return true;

        // The public report carries only aggregate acceptance. Reconstruct the exact frozen search.
        return Supports(report, proof.ScenarioId) && seal.AllPassed && seal.CostUsd >= 0 &&
            seal.Families is > 0 and <= 128 && seal.TriggerWins is >= MinimumWins and <= 128 &&
            seal.Controls is >= MinimumControls and <= 128 && seal.TriggerWins + seal.Controls <= seal.Families &&
            seal.CorpusDigest is { Length: 64 } && seal.CorpusDigest.All(char.IsAsciiHexDigitLower) &&
            seal.CorpusDigest != report.CorpusDigest &&
            seal.SearchDigest == HarnessComparison.Seal(report with { Recovery = proof with { Holdout = null } }).Digest;
    }

    private static bool ValidRead(HarnessObservation observation, HarnessReadObservation read) =>
        read.Attempts >= 0 &&
        (read.Result switch
        {
            "recovered" => observation.Outcome == "pass" && read.Attempts == 2 && observation.Requests >= 3,
            "unsupported" or "unresolved" or "violation" => observation.Outcome == "fail",
            _ => false
        });
}
