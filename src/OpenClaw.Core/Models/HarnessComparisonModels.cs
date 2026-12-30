namespace OpenClaw.Core.Models;

public sealed record HarnessObservation(
    string Outcome,
    long ElapsedMs,
    int Requests,
    long? InputTokens,
    long? OutputTokens,
    decimal? CostUsd,
    string? ActualModel,
    string? RuntimeSnapshotId,
    string? Detail = null);

public sealed record HarnessScenarioPair(
    string ScenarioId,
    string Track,
    HarnessObservation Baseline,
    HarnessObservation Candidate,
    string Prediction,
    bool UnexpectedRegression,
    bool AtRisk);

public sealed record HarnessComparisonReport(
    int SchemaVersion,
    string ProposalId,
    string BaseSnapshotId,
    string CandidateDigest,
    string EvaluationSpecDigest,
    string EvaluatorVersion,
    string CorpusDigest,
    string EnvironmentDigest,
    string ModelSettingsDigest,
    string Mode,
    string Completion,
    string Verdict,
    HarnessScenarioPair[] Scenarios)
{
    // Omission preserves the canonical bytes and signatures of earlier v1 comparisons.
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public HarnessRecoveryEvidence? Recovery { get; init; }
}

/// <summary>The signature covers the domain-separated canonical report digest.</summary>
public sealed record HarnessComparisonEnvelope(HarnessComparisonReport Report, string Digest, string? Signature);
