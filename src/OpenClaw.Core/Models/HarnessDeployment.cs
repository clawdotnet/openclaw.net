namespace OpenClaw.Core.Models;

public sealed record HarnessApplyRequest(string BaseSnapshotId, string CandidateDigest, string EvaluationDigest,
    string? RecallAcceptanceSignature = null);

public static class HarnessApplicationStates
{
    public const string Staged = "restart_required";
    public const string Applied = "applied";
    /// <summary>Previously applied, but the last startup could not verify it and ran the original harness.</summary>
    public const string Blocked = "blocked";
    public const string Reverting = "rollback_restart_required";
    public const string Retired = "retired";
    public const string RolledBack = "rolled_back";
}

public sealed record HarnessApplication(
    string State,
    HarnessApplyRequest Approval,
    DateTimeOffset AuthorizedAtUtc,
    string ApplyLedgerId,
    string BeforeDigest,
    string AfterDigest,
    string? ActivatedSnapshotId = null,
    string? RollbackLedgerId = null,
    string? RestoredSnapshotId = null);
