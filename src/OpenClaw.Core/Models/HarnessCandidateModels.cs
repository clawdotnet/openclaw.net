using System.Text.Json.Serialization;

namespace OpenClaw.Core.Models;

/// <summary>Operator-owned metadata for a scenario corpus. The evaluator owns the scenario definitions.</summary>
public sealed record HarnessCandidateEvaluationSpec
{
    public const string SupportedEvaluatorVersion = "1";

    public string? Id { get; init; }
    public string? EvaluatorVersion { get; init; }
    public string? CorpusSha256 { get; init; }
    public string[] ScenarioIds { get; init; } = [];
}

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record HarnessCandidateRequest
{
    public string? BaseSnapshotId { get; init; }
    public string? EvaluationSpecId { get; init; }
    public bool IsMultiComponent { get; init; }
    public IReadOnlyList<HarnessCandidateEdit> Edits { get; init; } = [];
    public IReadOnlyList<HarnessCandidateScenarioTransition> ExpectedTransitions { get; init; } = [];
    public IReadOnlyList<string> AtRiskScenarioIds { get; init; } = [];
}

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record HarnessCandidateEdit
{
    public string? ApplyMode { get; init; }
    public string? Component { get; init; }
    public HarnessCandidateSkill? Skill { get; init; }
    public HarnessCandidateRecall? Recall { get; init; }
}

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record HarnessCandidateSkill(string Name, string Markdown);

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record HarnessCandidateRecall
{
    public int? MaxNotes { get; init; }
    public int? MaxChars { get; init; }
}

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record HarnessCandidateScenarioTransition(string ScenarioId, string Baseline, string Candidate);

public static class HarnessCandidateScenarioOutcomes
{
    public const string Pass = "pass";
    public const string Fail = "fail";
}

public sealed record HarnessCandidate
{
    public required HarnessCandidateRequest Payload { get; init; }
    public required string PayloadDigest { get; init; }
    public required string EvaluationSpecDigest { get; init; }
    public required string EvaluatorVersion { get; init; }
}

public sealed record HarnessCandidateValidationIssue(string Code, string Message);

public sealed record HarnessCandidateValidationResult(IReadOnlyList<HarnessCandidateValidationIssue> Issues)
{
    public bool IsValid => Issues.Count == 0;
}
