using System.Text.Json.Serialization;

namespace OpenClaw.Core.Models;

public sealed record HarnessEvidenceCounts
{
    public int History { get; init; }
    public int Usage { get; init; }
    public int ToolAudits { get; init; }
    public bool HasUnauditedSkillExecution { get; init; }
    public bool HasDelegatedRun { get; init; }
    public bool HasUnauditedToolDispatch { get; init; }
    public int Children { get; init; }
    public bool CancellationObserved { get; init; }
    public double ElapsedMs { get; init; }
    public double? ModelTimeMs { get; init; }
}

public sealed record HarnessEvidenceManifest
{
    public int SchemaVersion { get; init; } = 1;
    public required string Id { get; init; }
    public required string SessionId { get; init; }
    public required string TurnId { get; init; }
    public string? HarnessSnapshotId { get; init; }
    public required DateTimeOffset CapturedAtUtc { get; init; }
    public required DateTimeOffset ExpiresAtUtc { get; init; }
    public required string TraceSha256 { get; init; }
    public IReadOnlyList<string> Gaps { get; init; } = [];
    public bool EvidenceComplete => Gaps.Count == 0;
}

public sealed record HarnessEvidenceTrace
{
    public IReadOnlyList<HarnessTurnAttribution> Turns { get; init; } = [];
    public IReadOnlyList<HarnessEvidenceHistory> History { get; init; } = [];
    public IReadOnlyList<TurnTokenUsageRecord> Usage { get; init; } = [];
    public IReadOnlyList<HarnessEvidenceToolAudit> ToolAudits { get; init; } = [];
    /// <summary>Each advertised tool list used in this trace, keyed by the digest in the usage entries.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<HarnessToolset>? Toolsets { get; init; }
}

public sealed record HarnessEvidenceHistory(int Position, ChatTurn Turn);

public sealed record HarnessEvidenceToolAudit
{
    public required string InvocationId { get; init; }
    public required string TurnId { get; init; }
    public string? HarnessSnapshotId { get; init; }
    public required string ToolName { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public HarnessToolEvidence? HarnessResult { get; init; }
    public int? AuditOrdinal { get; init; }
    public required DateTimeOffset TimestampUtc { get; init; }
    public double DurationMs { get; init; }
    public bool Failed { get; init; }
    public bool TimedOut { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ReportedOutcome { get; init; }
    public int ArgumentsBytes { get; init; }
    public int ResultBytes { get; init; }
    public string? GovernanceAction { get; init; }
    public string? GovernanceReason { get; init; }
}

public static class HarnessEvidenceOutcomeKinds
{
    public const string VerifiedSuccess = "verified_success";
    public const string VerifiedFailure = "verified_failure";
    public const string OperatorFeedback = "operator_feedback";
    public const string JudgeOpinion = "judge_opinion";
    public const string InfrastructureError = "infrastructure_error";
    public const string Cancellation = "cancellation";
    public const string Unknown = "unknown";
}

public sealed record HarnessEvidenceOutcome
{
    public required string Kind { get; init; }
    public required string Source { get; init; }
    public required DateTimeOffset ObservedAtUtc { get; init; }
    public required string Provenance { get; init; }
    public string? EvaluatorVersion { get; init; }
    public string? Note { get; init; }
}

public sealed record HarnessEvidenceRun(
    HarnessEvidenceManifest Manifest,
    HarnessEvidenceTrace Trace,
    IReadOnlyList<HarnessEvidenceOutcome> Outcomes);

public sealed record CaptureHarnessEvidenceRequest(string SessionId, string TurnId);

public sealed record AppendHarnessFeedbackRequest(string Note);
