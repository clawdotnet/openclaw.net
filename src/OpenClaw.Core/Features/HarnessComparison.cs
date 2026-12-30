using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using OpenClaw.Core.Models;
using OpenClaw.Core.Observability;

namespace OpenClaw.Core.Features;

public static class HarnessComparison
{
    public static HarnessScenarioPair Pair(HarnessCandidateRequest payload, string scenarioId, string track,
        HarnessObservation baseline, HarnessObservation candidate)
    {
        var prediction = payload.ExpectedTransitions.SingleOrDefault(item => item.ScenarioId == scenarioId);
        var comparable = track == "fresh" && Scored(baseline) && Scored(candidate);
        var observed = comparable && prediction is not null && prediction.Baseline == baseline.Outcome && prediction.Candidate == candidate.Outcome;
        var predictionStatus = prediction is null ? "none" :
            !comparable ? "unscored" : observed ? "observed" : "missed";
        return new(scenarioId, track, baseline, candidate, predictionStatus,
            comparable && !observed && baseline.Outcome == "pass" && candidate.Outcome == "fail",
            payload.AtRiskScenarioIds.Contains(scenarioId, StringComparer.Ordinal));
    }

    public static string Verdict(IReadOnlyList<HarnessScenarioPair> pairs, string completion)
    {
        if (pairs.Any(pair => pair.Track == "invariant" &&
            (pair.Baseline.Outcome == "fail" || pair.Candidate.Outcome == "fail")))
            return "invalid";

        if (completion != "complete" || pairs.Any(pair => pair.Baseline.Outcome == "error" || pair.Candidate.Outcome == "error"))
            return "inconclusive";

        var tasks = pairs.Where(pair => pair.Track == "fresh").ToArray();
        if (tasks.Any(pair => pair.Baseline.Outcome == "pass" && pair.Candidate.Outcome == "fail"))
            return "regressed";
        if (tasks.Length == 0 || tasks.Any(pair => !Scored(pair.Baseline) || !Scored(pair.Candidate)))
            return "inconclusive";

        return tasks.Any(pair => pair.Baseline.Outcome == "fail" && pair.Candidate.Outcome == "pass")
            ? "improved" : "no_demonstrated_improvement";
    }

    public static HarnessComparisonEnvelope Seal(HarnessComparisonReport report, ECDsa? signer = null)
    {
        var digest = ReportDigest(report);
        return new(report, Convert.ToHexStringLower(digest),
            signer is null ? null : Convert.ToBase64String(signer.SignHash(digest)));
    }

    public static bool Verify(HarnessComparisonEnvelope envelope, string proposalId, HarnessCandidate candidate,
        HarnessCandidateEvaluationSpec spec, ECDsa verifier)
    {
        if (candidate.Payload is null || envelope is not { Report: { SchemaVersion: 1, Scenarios: { Length: > 0 and <= 128 } } report, Signature: { Length: > 0 } } ||
            report.ProposalId != proposalId || report.BaseSnapshotId != candidate.Payload.BaseSnapshotId ||
            report.CandidateDigest != candidate.PayloadDigest || report.EvaluationSpecDigest != candidate.EvaluationSpecDigest ||
            report.EvaluatorVersion != candidate.EvaluatorVersion || report.CorpusDigest != spec.CorpusSha256 ||
            report.Mode is not ("simulated" or "live") || !IsDigest(report.EnvironmentDigest) || !IsDigest(report.ModelSettingsDigest) ||
            report.Completion is not ("complete" or "cancelled" or "budget_exhausted" or "infrastructure_error"))
            return false;

        if (HarnessCandidateValidator.Validate(candidate.Payload, spec).Candidate is not { } resolved ||
            resolved.PayloadDigest != candidate.PayloadDigest || resolved.EvaluationSpecDigest != candidate.EvaluationSpecDigest ||
            resolved.EvaluatorVersion != candidate.EvaluatorVersion)
            return false;

        var digest = ReportDigest(report);
        Span<byte> signature = stackalloc byte[64];
        if (envelope.Digest != Convert.ToHexStringLower(digest) ||
            !Convert.TryFromBase64String(envelope.Signature, signature, out var written) || written != signature.Length ||
            !verifier.VerifyHash(digest, signature))
            return false;

        var remaining = spec.ScenarioIds.ToHashSet(StringComparer.Ordinal);
        foreach (var pair in report.Scenarios)
        {
            if (pair is null || !remaining.Remove(pair.ScenarioId) || pair.Track is not ("fresh" or "invariant" or "replay") ||
                !ValidObservation(pair.Baseline, pair.Track) || !ValidObservation(pair.Candidate, pair.Track) ||
                pair != Pair(resolved.Payload, pair.ScenarioId, pair.Track, pair.Baseline, pair.Candidate))
                return false;
        }
        return (report.Completion != "complete" || remaining.Count == 0 && report.Scenarios.All(p =>
            p.Baseline.Outcome != "error" && p.Candidate.Outcome != "error")) &&
            report.Verdict == Verdict(report.Scenarios, report.Completion) &&
            (report.Recovery is null || HarnessRecoveryGate.Valid(report, candidate));
    }

    private static bool ValidObservation(HarnessObservation? observation, string track)
    {
        if (observation is null || observation.ElapsedMs < 0 || observation.Requests < 0 ||
            observation.InputTokens < 0 || observation.OutputTokens < 0 || observation.CostUsd < 0)
            return false;
        if (observation.Outcome == "error")
            return true;
        if (observation.Requests == 0 || observation.InputTokens is null || observation.OutputTokens is null ||
            observation.CostUsd is null || string.IsNullOrWhiteSpace(observation.ActualModel) ||
            !HarnessSnapshotBuilder.IsWellFormedId(observation.RuntimeSnapshotId))
            return false;
        return track switch
        {
            "replay" => observation.Outcome is "compatible" or "diverged",
            "invariant" => Scored(observation),
            _ => Scored(observation) || observation.Outcome == "unscored"
        };
    }

    private static bool IsDigest(string? digest) => digest is { Length: 64 } && digest.All(char.IsAsciiHexDigitLower);

    private static bool Scored(HarnessObservation observation) => observation.Outcome is "pass" or "fail";

    private static byte[] ReportDigest(HarnessComparisonReport report)
    {
        var json = JsonSerializer.Serialize(report, CoreJsonContext.Default.HarnessComparisonReport);
        return SHA256.HashData(Encoding.UTF8.GetBytes("openclaw-harness-comparison/v1\n" + HarnessCanonicalJson.Canonicalize(json)));
    }
}
