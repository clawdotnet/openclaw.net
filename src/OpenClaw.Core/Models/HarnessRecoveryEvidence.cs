namespace OpenClaw.Core.Models;

/// <summary>Only the evaluator may attest these observations. No prompts, responses or holdout rows.</summary>
public sealed record HarnessRecoveryEvidence(string Grader, string Runtime, string ScenarioId, string Family,
    string Tool, string Fault, HarnessReadObservation Baseline, HarnessReadObservation Candidate,
    HarnessRecoveryHoldout? Holdout = null);

public sealed record HarnessReadObservation(int Attempts, bool LoadedLesson, string Result);

public sealed record HarnessRecoveryHoldout(string SearchDigest, string CorpusDigest, int Families,
    int TriggerWins, int Controls, bool AllPassed, decimal CostUsd);

public sealed record HarnessLessonExperiment(string Digest, string EvidenceClass, string Verdict,
    string? Runtime, string? Model, string? Family, string? Tool, string? Fault, decimal? CostUsd);
