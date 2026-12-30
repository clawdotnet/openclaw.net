using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using OpenClaw.Core.Contacts;
using OpenClaw.Core.Observability;
using OpenClaw.Core.Plugins;
using OpenClaw.Core.Skills;

namespace OpenClaw.Core.Models;

/// <summary>
/// Represents a conversation session between a user and the agent.
/// Designed for zero-allocation serialization via source generators.
/// </summary>
public sealed class Session
{
    private long _totalInputTokens;
    private long _totalOutputTokens;
    private long _totalCacheReadTokens;
    private long _totalCacheWriteTokens;
    private readonly Lock _contractCostGate = new();
    private decimal _contractAccumulatedCostUsd;
    private IReadOnlyList<HarnessTurnAttribution>? _harnessTurnAttributions;

    public string? AudienceContextKey { get; set; }

    public required string Id { get; init; }
    // ChannelId / SenderId describe the *current* routing identity of the conversation party.
    // They must be mutable because a persisted session can be reactivated by a fresh connection
    // (e.g. a WebSocket reconnect produces a new Connection.Id) and mid-turn envelope routing
    // (artifact, stage gate) consults Session.SenderId to look up the live socket.
    public required string ChannelId { get; set; }
    public required string SenderId { get; set; }

    /// <summary>
    /// Authenticated user identity from the identity provider when the channel can establish one.
    /// Falls back to <see cref="SenderId"/> for anonymous or non-authenticated channels.
    /// </summary>
    public string? AuthenticatedUserId { get; set; }

    /// <summary>
    /// Account that created the session, set once at creation and never reassigned. Owned sessions accept turns
    /// only from the owner or an admin; sessions created without an account (channels, cron, older data) stay unowned.
    /// </summary>
    public string? OwnerAccountId { get; set; }

    public StableSessionBindingInfo? StableSessionBinding { get; set; }
    public DateTimeOffset CreatedAt { get; init; } = DateTimeOffset.UtcNow;
    public DateTimeOffset LastActiveAt { get; set; } = DateTimeOffset.UtcNow;
    public List<ChatTurn> History { get; init; } = [];

    public IReadOnlyList<HarnessTurnAttribution>? HarnessTurnAttributions
    {
        get => Volatile.Read(ref _harnessTurnAttributions);
        init => _harnessTurnAttributions = value;
    }

    public void RecordHarnessTurnAttribution(HarnessTurnAttribution attribution)
    {
        const int maxRecords = 128;
        while (true)
        {
            var prior = HarnessTurnAttributions;
            var records = prior is null
                ? new[] { attribution }
                : prior.TakeLast(maxRecords - 1).Append(attribution).ToArray();
            if (ReferenceEquals(Interlocked.CompareExchange(ref _harnessTurnAttributions, records, prior), prior))
                return;
        }
    }

    public SessionState State { get; set; } = SessionState.Active;
    public SessionRunState RunState { get; set; } = SessionRunState.Idle;
    public BackgroundRunMetadata? BackgroundRun { get; set; }
    
    /// <summary>Optional model override for this specific session (set via /model command).</summary>
    public string? ModelOverride { get; set; }

    /// <summary>Optional named model profile selected for this session or route.</summary>
    public string? ModelProfileId { get; set; }

    /// <summary>Optional route/session profile preferences used by profile-aware model selection.</summary>
    public string[] PreferredModelTags { get; set; } = [];

    /// <summary>Optional route/session fallback profile order used when the selected profile lacks required capabilities.</summary>
    public string[] FallbackModelProfileIds { get; set; } = [];

    /// <summary>Optional route/session capability requirements used during profile-aware model selection.</summary>
    public ModelSelectionRequirements ModelRequirements { get; set; } = new();

    /// <summary>Optional route-scoped system prompt appended by gateway routing before runtime execution.</summary>
    public string? SystemPromptOverride { get; set; }

    /// <summary>Optional route-scoped tool preset that overrides the default preset resolution.</summary>
    public string? RoutePresetId { get; set; }

    /// <summary>Optional route-scoped tool allowlist applied in addition to preset filtering.</summary>
    public string[] RouteAllowedTools { get; set; } = [];

    /// <summary>When true, the current route disables all tool exposure and execution.</summary>
    public bool RouteToolsDisabled { get; set; }

    /// <summary>Optional dynamic routing tier retained across turns for sticky-tier policy decisions.</summary>
    public string? RouteModelTier { get; set; }

    /// <summary>Origin of the retained tier; survives restoration of turn-scoped routing settings.</summary>
    public string? RouteModelTierSource { get; set; }

    /// <summary>Optional turn-scoped routing explanation selected by dynamic turn routing.</summary>
    public string? RouteReason { get; set; }

    /// <summary>Reasoning effort level for extended thinking (null/off, low, medium, high). Set via /think command.</summary>
    public string? ReasoningEffort { get; set; }

    /// <summary>When true, shows tool calls and token counts in responses. Set via /verbose command.</summary>
    public bool VerboseMode { get; set; }

    /// <summary>Response style preference for this session.</summary>
    public string ResponseMode { get; set; } = SessionResponseModes.Default;

    /// <summary>Total input tokens consumed across all turns in this session.</summary>
    public long TotalInputTokens
    {
        get => Interlocked.Read(ref _totalInputTokens);
        set => Interlocked.Exchange(ref _totalInputTokens, value);
    }

    /// <summary>Total output tokens consumed across all turns in this session.</summary>
    public long TotalOutputTokens
    {
        get => Interlocked.Read(ref _totalOutputTokens);
        set => Interlocked.Exchange(ref _totalOutputTokens, value);
    }

    /// <summary>Total input tokens served from upstream prompt cache across all turns.</summary>
    public long TotalCacheReadTokens
    {
        get => Interlocked.Read(ref _totalCacheReadTokens);
        set => Interlocked.Exchange(ref _totalCacheReadTokens, value);
    }

    /// <summary>Total input tokens written into upstream prompt cache across all turns.</summary>
    public long TotalCacheWriteTokens
    {
        get => Interlocked.Read(ref _totalCacheWriteTokens);
        set => Interlocked.Exchange(ref _totalCacheWriteTokens, value);
    }

    /// <summary>Optional contract policy governing this session's execution limits.</summary>
    public ContractPolicy? ContractPolicy { get; set; }

    /// <summary>Structured metadata for sessions created by delegate_agent.</summary>
    public SessionDelegationMetadata? Delegation { get; set; }

    /// <summary>Summaries of delegated child sessions spawned from this session.</summary>
    public List<SessionDelegationChildSummary> DelegatedSessions { get; init; } = [];

    /// <summary>Timestamp when the current contract was attached to this session.</summary>
    public DateTimeOffset? ContractAttachedAtUtc { get; set; }

    /// <summary>Session token counters at the time the current contract was attached.</summary>
    public long ContractBaselineInputTokens { get; set; }
    public long ContractBaselineOutputTokens { get; set; }

    /// <summary>Session tool-call count at the time the current contract was attached.</summary>
    public int ContractBaselineToolCalls { get; set; }

    /// <summary>Accumulated USD cost incurred since the current contract was attached.</summary>
    public decimal ContractAccumulatedCostUsd
    {
        get { lock (_contractCostGate) return _contractAccumulatedCostUsd; }
        set { lock (_contractCostGate) _contractAccumulatedCostUsd = value; }
    }

    public void AddContractCost(decimal costUsd)
    {
        lock (_contractCostGate)
            _contractAccumulatedCostUsd += costUsd;
    }

    /// <summary>Last durable execution checkpoint written by the agent runtime.</summary>
    public SessionExecutionCheckpoint? ExecutionCheckpoint { get; set; }

    /// <summary>Optional in-progress meta execution checkpoint used for user_input pause/resume.</summary>
    public SessionMetaExecutionCheckpoint? MetaExecutionCheckpoint { get; set; }

    /// <summary>Recent meta execution outcomes retained on the session for audit, replay, and diagnostics.</summary>
    public List<SessionMetaRunRecord> MetaRunHistory { get; init; } = [];

    public void AddTokenUsage(long inputTokens, long outputTokens)
    {
        if (inputTokens != 0)
            Interlocked.Add(ref _totalInputTokens, inputTokens);
        if (outputTokens != 0)
            Interlocked.Add(ref _totalOutputTokens, outputTokens);
    }

    public void AddCacheUsage(long cacheReadTokens, long cacheWriteTokens)
    {
        if (cacheReadTokens != 0)
            Interlocked.Add(ref _totalCacheReadTokens, cacheReadTokens);
        if (cacheWriteTokens != 0)
            Interlocked.Add(ref _totalCacheWriteTokens, cacheWriteTokens);
    }

    public long GetTotalTokens()
        => TotalInputTokens + TotalOutputTokens;
}

public sealed class StableSessionBindingInfo
{
    public string ExternalSessionId { get; set; } = "";
    public string Namespace { get; set; } = "";
    public string OwnerKey { get; set; } = "";
    public DateTimeOffset BoundAtUtc { get; set; } = DateTimeOffset.UtcNow;
}

public enum SessionState : byte
{
    Active,
    Paused,
    Expired
}

public sealed class BackgroundRunMetadata
{
    public string RunId { get; set; } = string.Empty;
    public string? Objective { get; set; }
    public DateTimeOffset StartedAtUtc { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset LastContinuedAtUtc { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset? LastNotificationAtUtc { get; set; }
    public int ContinuationCount { get; set; }
    public int ContinuationSequence { get; set; }
    public int ConsecutiveNoProgressCount { get; set; }
    public long ToolCallCount { get; set; }
    public long TokenBudget { get; set; }
    public int MaxContinuationTurns { get; set; }
    public string? LastCheckpointId { get; set; }
    public string? LastStopReason { get; set; }
}

public sealed record ChatTurn
{
    public string? HarnessSnapshotId { get; init; }
    public string? HarnessTurnId { get; init; }
    public required string Role { get; init; }
    public required string Content { get; init; }
    public DateTimeOffset Timestamp { get; init; } = DateTimeOffset.UtcNow;
    public List<ToolInvocation>? ToolCalls { get; init; }
}

public sealed record ToolInvocation
{
    public string? HarnessInvocationId { get; init; }
    /// <summary>Expected audit record ordinal for an actually executed tool, when evidence is enabled.</summary>
    public int? HarnessAuditOrdinal { get; init; }
    public string? HarnessTurnId { get; init; }
    public string? HarnessSnapshotId { get; init; }
    public string? CallId { get; init; }
    public required string ToolName { get; init; }
    public required string Arguments { get; init; }
    public string? Result { get; init; }
    public TimeSpan Duration { get; init; }
    public string? ResultStatus { get; init; }
    public string? FailureCode { get; init; }
    public string? FailureMessage { get; init; }
    public string? NextStep { get; init; }
    public bool? GovernanceAllowed { get; init; }
    public string? GovernanceAction { get; init; }
    public string? GovernanceReason { get; init; }
    public string? GovernancePolicyId { get; init; }
    public string? GovernanceRuleId { get; init; }
    public double? GovernanceTrustScore { get; init; }
    public double? GovernanceEvaluationMs { get; init; }
    public bool? GovernanceUnavailable { get; init; }
}

public static class SessionCheckpointKinds
{
    public const string ToolBatch = "tool_batch";
}

public static class SessionCheckpointStates
{
    public const string ReadyToResume = "ready_to_resume";
    public const string Completed = "completed";
    public const string Failed = "failed";
}

public sealed class SessionExecutionCheckpoint
{
    public required string CheckpointId { get; init; }
    public string Kind { get; init; } = SessionCheckpointKinds.ToolBatch;
    public string State { get; set; } = SessionCheckpointStates.ReadyToResume;
    public int Sequence { get; init; }
    public int Iteration { get; init; }
    public int HistoryCount { get; init; }
    public string? CorrelationId { get; init; }
    public DateTimeOffset CreatedAtUtc { get; init; } = DateTimeOffset.UtcNow;
    public DateTimeOffset? PersistedAtUtc { get; set; }
    public DateTimeOffset? LastResumeAttemptAtUtc { get; set; }
    public DateTimeOffset? CompletedAtUtc { get; set; }
    public string? CompletionReason { get; set; }
    public List<SessionCheckpointToolCall> ToolCalls { get; init; } = [];
}

public sealed class SessionCheckpointToolCall
{
    public string? CallId { get; init; }
    public required string ToolName { get; init; }
    public string ResultStatus { get; init; } = ToolResultStatuses.Completed;
    public string? FailureCode { get; init; }
    public long DurationMs { get; init; }
    public int ArgumentsBytes { get; init; }
    public int ResultBytes { get; init; }
}

public sealed class SessionMetaExecutionCheckpoint
{
    public required string SkillName { get; init; }
    public required string PendingStepId { get; init; }
    public string? Prompt { get; init; }
    public DateTimeOffset CreatedAtUtc { get; init; } = DateTimeOffset.UtcNow;
    public DateTimeOffset LastUpdatedAtUtc { get; set; } = DateTimeOffset.UtcNow;
    public List<string> PendingStepIds { get; init; } = [];
    public List<string> BlockedStepIds { get; init; } = [];
    public Dictionary<string, string> Outputs { get; init; } = new(StringComparer.OrdinalIgnoreCase);
    public Dictionary<string, string> FailureAliases { get; init; } = new(StringComparer.OrdinalIgnoreCase);
    public List<SessionMetaStepResult> StepResults { get; init; } = [];
}

public sealed class SessionMetaRunRecord
{
    public required string RunId { get; init; }
    public required string SkillName { get; init; }
    public string Status { get; init; } = "completed";
    public string? FinalText { get; init; }
    public string? Error { get; init; }
    public string? ErrorCode { get; init; }
    public DateTimeOffset StartedAtUtc { get; init; } = DateTimeOffset.UtcNow;
    public DateTimeOffset CompletedAtUtc { get; init; } = DateTimeOffset.UtcNow;
    public List<SessionMetaStepResult> StepResults { get; init; } = [];
}

public sealed class SessionMetaStepResult
{
    public required string Id { get; init; }
    public required string Kind { get; init; }
    public required string Status { get; init; }
    public string? FailureCode { get; init; }
    public double DurationMs { get; init; }
    public bool Continued { get; init; }
    public SessionMetaStepExecutionEvidence? ExecutionEvidence { get; init; }
}

public sealed class SessionMetaStepExecutionEvidence
{
    public string CommandPreview { get; init; } = string.Empty;
    public string InputMode { get; init; } = "none";
    public int StdinBytes { get; init; }
    public string ParseMode { get; init; } = "text";
    public CapabilityBindingTrajectory? CapabilityBinding { get; init; }
    public ToolInvocation? CapabilityInvocation { get; init; }
}

/// <summary>
/// The recorded binding path of one capability slot execution (issue #234).
/// Persisted with the run's step results so `meta-runs --json` and the
/// OpenClaw.Testing harness can audit and replay bindings offline.
/// Upstream search returns no scores, so candidates carry the positional
/// rank only — none are fabricated (issue #230 contract).
/// </summary>
public sealed class CapabilityBindingTrajectory
{
    public string Provider { get; set; } = "";
    public long Revision { get; set; }
    public string? SchemaFingerprint { get; set; }
    public string? Schema { get; set; }
    /// <summary>Binding mode: <c>static</c> or <c>dynamic</c>.</summary>
    public string Binding { get; set; } = "";

    /// <summary>SHA-256 hex of the normalised intent (dynamic only).</summary>
    public string? IntentKey { get; set; }

    /// <summary>Intent task description fed to the resolver (dynamic only).</summary>
    public string? CapabilityType { get; set; }
    public string? TaskDescription { get; set; }

    /// <summary>Comma-separated intent keywords (dynamic only).</summary>
    public string? KeyWords { get; set; }

    /// <summary>Resolver selection policy as the wire value: <c>first</c> or <c>exact_name</c>.</summary>
    public string SelectionPolicy { get; set; } = "first";

    /// <summary>True when the session binding cache supplied the binding (dynamic only).</summary>
    public bool CacheHit { get; set; }

    /// <summary>The bound server; null when binding failed.</summary>
    public string? Server { get; set; }

    /// <summary>The bound tool; null when binding failed.</summary>
    public string? Tool { get; set; }

    /// <summary>Elapsed milliseconds of the binding phase only (excludes use_tool).</summary>
    public double ElapsedMs { get; set; }

    /// <summary>Search Top-N candidates in upstream rank order (dynamic only).</summary>
    public List<CapabilityBindingCandidate> Candidates { get; set; } = [];

    /// <summary>Candidates the resolver actually attempted to add, in rank order.</summary>
    public List<CapabilityBindingCandidate> Attempted { get; set; } = [];
}

public sealed class CapabilityBindingCandidate
{
    public string Name { get; set; } = "";
    public int Rank { get; set; }
}

public sealed class MetaRunReplayPreviewResponse
{
    public required string SessionId { get; init; }
    public required string RunId { get; init; }
    public required string SkillName { get; init; }
    public bool ReplayAvailable { get; init; }
    public string Reason { get; init; } = "";
    public string[] AvailableArtifacts { get; init; } = [];
    public MetaRunReplayStepPreview[] RetainedSteps { get; init; } = [];
    public MetaRunReplayPlanPreview Plan { get; init; } = new();
    public MetaRunReplayRequirementPreview[] MissingRequirements { get; init; } = [];
    public MetaRunReplayOperatorSummary OperatorSummary { get; init; } = new();
    public MetaRunReplayTriageHint[] TriageHints { get; init; } = [];
}

public sealed class MetaRunReplayStepPreview
{
    public required string Id { get; init; }
    public required string Kind { get; init; }
    public required string Status { get; init; }
    public string? FailureCode { get; init; }
    public double DurationMs { get; init; }
    public bool Continued { get; init; }
}

public sealed class MetaRunReplayRequirementPreview
{
    public required string Name { get; init; }
    public required string Kind { get; init; }
    public required string Reason { get; init; }
}

public sealed class MetaRunReplayPlanPreview
{
    public string Summary { get; init; } = MetaRunReplayPlanSummaries.AuditableNotReplayable;
    public string Mode { get; init; } = MetaRunReplayModes.PreviewOnly;
    public bool Executable { get; init; }
    public MetaRunReplayStepReadinessPreview[] ReplayableSteps { get; init; } = [];
    public MetaRunReplayRequirementPreview[] BlockedByRequirements { get; init; } = [];
}

public static class MetaRunReplayPlanSummaries
{
    public const string AuditableNotReplayable = "auditable_not_replayable";
    public const string MetadataOnlyNotReplayable = "metadata_only_not_replayable";
}

public static class MetaRunReplayModes
{
    public const string PreviewOnly = "preview_only";
}

public static class MetaRunReplayArtifactNames
{
    public const string FinalText = "final_text";
    public const string ErrorCode = "error_code";
    public const string ErrorMessage = "error_message";
    public const string StepResults = "step_results";
}

public static class MetaRunReplayRequirementNames
{
    public const string PromptContext = "prompt_context";
    public const string StepInputs = "step_inputs";
    public const string ToolArguments = "tool_arguments";
    public const string StepResults = "step_results";
    public const string SkillExecInputs = "skill_exec_inputs";
}

public static class MetaRunReplayRequirementKinds
{
    public const string NotPersisted = "not_persisted";
    public const string NotRetained = "not_retained";
}

public static class MetaRunReplayReasons
{
    public const string NotEnoughInputsForExecutableReplay = "Persisted meta run history does not yet include enough inputs to build an executable replay plan.";
}

public static class MetaRunReplayRequirementReasons
{
    public const string PromptContextNotPersisted = "Persisted meta run history does not retain the originating prompt context needed to rebuild the replay request.";
    public const string StepInputsNotPersisted = "Persisted meta run history records step outcomes but not the step-level inputs needed to re-run the graph deterministically.";
    public const string ToolArgumentsNotPersisted = "Persisted meta run history does not retain the original tool arguments required to reconstruct tool calls.";
    public const string StepResultsNotRetained = "This run did not retain any step results, so replay preview cannot show even a step-level execution trace.";
    public const string SkillExecInputsNotPersisted = "skill_exec_inputs_not_persisted";
}

public static class MetaRunReplayStepReadinessReasons
{
    public const string TraceOnly = "Persisted meta run history retains a step summary only; replay inputs for this step were not recorded.";
    public const string FailureTraceOnly = "Persisted meta run history retains only a failed step summary; replay inputs for this step were not recorded.";
    public const string ContinuationTraceOnly = "Persisted meta run history retains only a continued step summary; replay inputs for this step were not recorded.";
    public const string FailureTraceContinued = "Persisted meta run history retains only a failed step summary and shows execution continued after the failure; replay inputs for this step were not recorded.";
}

public static class MetaRunReplayStepReadinessKinds
{
    public const string TraceOnly = "trace_only";
    public const string FailureTraceOnly = "failure_trace_only";
    public const string ContinuationTraceOnly = "continuation_trace_only";
    public const string FailureTraceContinued = "failure_trace_continued";
}

public sealed class MetaRunReplayStepReadinessPreview
{
    public required string Id { get; init; }
    public required string Readiness { get; init; }
    public required string Reason { get; init; }
}

public sealed class MetaRunReplayResultResponse
{
    public required string SessionId { get; init; }
    public required string RunId { get; init; }
    public required string SkillName { get; init; }
    public string Mode { get; init; } = MetaRunReplayExecutionModes.AuditReconstruction;
    public required string Status { get; init; }
    public string Source { get; init; } = MetaRunReplayExecutionSources.HistoryOnly;
    public string? FinalText { get; init; }
    public string? Error { get; init; }
    public string? ErrorCode { get; init; }
    public MetaRunReplayTimelineItem[] Timeline { get; init; } = [];
    public MetaRunReplayCheckpointSummary? Checkpoint { get; init; }
    public MetaRunProposalSummary ProposalSummary { get; init; } = new();
    public MetaRunReplayOperatorSummary OperatorSummary { get; init; } = new();
    public MetaRunReplayTriageHint[] TriageHints { get; init; } = [];
}

public sealed class MetaRunReplayOperatorSummary
{
    public int TotalSteps { get; init; }
    public int FailedSteps { get; init; }
    public int ContinuedSteps { get; init; }
    public int SkillExecSteps { get; init; }
    public int SkillExecStepsWithoutEvidence { get; init; }
    public MetaRunReplayCountBucket[] StepKinds { get; init; } = [];
    public MetaRunReplayCountBucket[] FailureClusters { get; init; } = [];
}

public sealed class MetaRunReplayCountBucket
{
    public required string Name { get; init; }
    public int Count { get; init; }
}

public sealed class MetaRunReplayTriageHint
{
    public required string Code { get; init; }
    public int Priority { get; init; }
    public required string Message { get; init; }
    public string[] StepIds { get; init; } = [];
    public string[] RequirementNames { get; init; } = [];
}

public static class MetaRunReplayTriageHintCodes
{
    public const string SkillExecInputsNotPersisted = "skill_exec_inputs_not_persisted";
    public const string SkillExecParseModeAnomaly = "skill_exec_parse_mode_anomaly";
    public const string SkillExecCommandPreviewPossiblyTruncated = "skill_exec_command_preview_possibly_truncated";
    public const string DominantFailureCluster = "dominant_failure_cluster";
}

public sealed class MetaRunReplayTimelineItem
{
    public int Sequence { get; init; }
    public required string StepId { get; init; }
    public required string Kind { get; init; }
    public required string Status { get; init; }
    public string? FailureCode { get; init; }
    public double DurationMs { get; init; }
    public bool Continued { get; init; }
    public string Source { get; init; } = MetaRunReplayTimelineSources.RunHistory;
    public string? Notes { get; init; }
}

public sealed class MetaRunReplayCheckpointSummary
{
    public required string PendingStepId { get; init; }
    public string[] PendingStepIds { get; init; } = [];
    public string[] BlockedStepIds { get; init; } = [];
    public bool PromptPresent { get; init; }
    public string[] OutputStepIds { get; init; } = [];
    public string[] FailureAliasStepIds { get; init; } = [];
}

public sealed class MetaRunProposalSummary
{
    public bool Available { get; init; }
    public int Count { get; init; }
    public string[] Kinds { get; init; } = [];
    public string Reason { get; init; } = MetaRunProposalReasons.NotImplemented;
}

public sealed class MetaRunDerivedProposalListResponse
{
    public required string SessionId { get; init; }
    public string Entrypoint { get; init; } = MetaRunProposalEntrypoints.MetaRuns;
    public bool ReadOnlyAlias { get; init; }
    public int Count { get; init; }
    public MetaRunDerivedProposalSummary[] Proposals { get; init; } = [];
}

public sealed class MetaRunDerivedProposalSummary
{
    public required string Id { get; init; }
    public required string RunId { get; init; }
    public required string SkillName { get; init; }
    public required string Status { get; init; }
    public required string Kind { get; init; }
    public required string Title { get; init; }
    public required string Summary { get; init; }
    public string Source { get; init; } = MetaRunProposalSources.DerivedMetaRunEvidence;
    public string[] AvailableActions { get; init; } = [MetaRunProposalActions.Show];
    public string ReviewStatus { get; init; } = MetaRunProposalReviewStatuses.Pending;
    public DateTimeOffset? ReviewedAtUtc { get; init; }
}

public sealed class MetaRunDerivedProposalDetailResponse
{
    public required string SessionId { get; init; }
    public string Entrypoint { get; init; } = MetaRunProposalEntrypoints.MetaRuns;
    public bool ReadOnlyAlias { get; init; }
    public required MetaRunDerivedProposalDetail Proposal { get; init; }
}

public sealed class MetaRunDerivedProposalDetail
{
    public required string Id { get; init; }
    public required string RunId { get; init; }
    public required string SkillName { get; init; }
    public required string Status { get; init; }
    public required string Kind { get; init; }
    public required string Title { get; init; }
    public required string Summary { get; init; }
    public string Source { get; init; } = MetaRunProposalSources.DerivedMetaRunEvidence;
    public string[] AvailableActions { get; init; } = [MetaRunProposalActions.Show];
    // Prefer grouped detail for new consumers; the flat fields below remain as compatibility mirrors.
    public MetaRunDerivedProposalCheckpointDetail? Checkpoint { get; init; }
    public MetaRunDerivedProposalEvidenceDetail? Evidence { get; init; }
    public MetaRunProposalProvenanceDetail? Provenance { get; init; }
    public MetaRunProposalLifecycleDetail? Lifecycle { get; init; }
    public MetaRunProposalAuditDetail? Audit { get; init; }
    public MetaRunProposalWorkflowDetail? Workflow { get; init; }
    public MetaRunProposalProvenanceTransition[] ProvenanceHistory { get; init; } = [];
    public MetaRunProposalReviewDetail? Review { get; init; }
    public string? PendingStepId { get; init; }
    public string[] PendingStepIds { get; init; } = [];
    public string[] BlockedStepIds { get; init; } = [];
    public string[] TimelineStepIds { get; init; } = [];
    public MetaRunDerivedProposalStepDetail[] Steps { get; init; } = [];
    public string? ErrorCode { get; init; }
    public string? Error { get; init; }
    public string? FinalText { get; init; }
}

public sealed class MetaRunProposalLifecycleDetail
{
    public required string Status { get; init; }
    public bool RolledBack { get; init; }
    public DateTimeOffset? ReviewedAtUtc { get; init; }
    public DateTimeOffset? RolledBackAtUtc { get; init; }
    public string? ReviewNotes { get; init; }
    public string? RollbackReason { get; init; }
}

public sealed class MetaRunProposalProvenanceTransition
{
    public required string Action { get; init; }
    public required string FromStatus { get; init; }
    public required string ToStatus { get; init; }
    public required DateTimeOffset ChangedAtUtc { get; init; }
    public string? Reason { get; init; }
}

public sealed class MetaRunProposalProvenanceDetail
{
    // Durable lifecycle snapshot captured when proposal review is persisted.
    public string SnapshotVersion { get; init; } = "v1";
    public DateTimeOffset CapturedAtUtc { get; init; }
    public string RunStatus { get; init; } = string.Empty;
    public DateTimeOffset RunStartedAtUtc { get; init; }
    public DateTimeOffset RunCompletedAtUtc { get; init; }
    public int StepCount { get; init; }
    public string[] StepIds { get; init; } = [];
    public string? CheckpointPendingStepId { get; init; }
    public bool CheckpointPromptPresent { get; init; }
}

public sealed class MetaRunProposalReviewRecord
{
    public required string SessionId { get; init; }
    public required string ProposalId { get; init; }
    public required string ReviewStatus { get; init; }
    public string? Reason { get; init; }
    public DateTimeOffset ReviewedAtUtc { get; init; } = DateTimeOffset.UtcNow;
    public string? ReviewedBy { get; init; }
}

public sealed class MetaRunProposalReviewMutationResponse
{
    public required string SessionId { get; init; }
    public required string ProposalId { get; init; }
    public required string ReviewStatus { get; init; }
    public required string LifecycleStatus { get; init; }
    public bool AlreadyReviewed { get; init; }
    public DateTimeOffset ReviewedAtUtc { get; init; }
    public string? Reason { get; init; }
    public MetaRunProposalAuditDetail? Audit { get; init; }
    public MetaRunProposalWorkflowDetail? Workflow { get; init; }
}

public sealed class MetaRunProposalWorkflowDetail
{
    public required string WorkflowId { get; init; }
    public required string Stage { get; init; }
    public required string LastAction { get; init; }
    public string? LastActorId { get; init; }
    public DateTimeOffset? LastChangedAtUtc { get; init; }
    public int TransitionCount { get; init; }
}

public sealed class MetaRunProposalAuditDetail
{
    public string SchemaVersion { get; init; } = "v1";
    public string? ActorId { get; init; }
    public DateTimeOffset? ChangedAtUtc { get; init; }
    public string? TransitionAction { get; init; }
}

public sealed class MetaRunProposalReviewDetail
{
    public required string Status { get; init; }
    public required DateTimeOffset ReviewedAtUtc { get; init; }
    public string? Reason { get; init; }
}

public sealed class MetaRunDerivedProposalCheckpointDetail
{
    // Canonical grouped checkpoint detail for operator-facing proposal inspection.
    public required string PendingStepId { get; init; }
    public string[] PendingStepIds { get; init; } = [];
    public string[] BlockedStepIds { get; init; } = [];
    public bool PromptPresent { get; init; }
    public string[] OutputStepIds { get; init; } = [];
    public string[] FailureAliasStepIds { get; init; } = [];
}

public sealed class MetaRunDerivedProposalEvidenceDetail
{
    // Canonical grouped run-level evidence for operator-facing proposal inspection.
    public string[] TimelineStepIds { get; init; } = [];
    public string? ErrorCode { get; init; }
    public string? Error { get; init; }
    public string? FinalText { get; init; }
}

public sealed class MetaRunDerivedProposalStepDetail
{
    public required string Id { get; init; }
    public required string Kind { get; init; }
    public required string Status { get; init; }
    public string? FailureCode { get; init; }
    public double DurationMs { get; init; }
    public bool Continued { get; init; }
}

public static class MetaRunReplayExecutionModes
{
    public const string AuditReconstruction = "audit_reconstruction";
}

public static class MetaRunReplayExecutionSources
{
    public const string HistoryOnly = "history_only";
    public const string HistoryPlusCheckpoint = "history_plus_checkpoint";
}

public static class MetaRunReplayTimelineSources
{
    public const string RunHistory = "run_history";
    public const string Checkpoint = "checkpoint";
}

public static class MetaRunProposalReasons
{
    public const string NotImplemented = "proposal_workflow_not_implemented";
}

public static class MetaRunProposalSources
{
    public const string DerivedMetaRunEvidence = "derived_meta_run_evidence";
}

public static class MetaRunProposalActions
{
    public const string Show = "show";
    public const string Accept = "accept";
    public const string Dismiss = "dismiss";
    public const string Rollback = "rollback";
    public const string Change = "change";
}

public static class MetaRunProposalReviewStatuses
{
    public const string Pending = "pending";
    public const string Accepted = "accepted";
    public const string Dismissed = "dismissed";
    public const string RolledBack = "rolled_back";
}

public static class MetaRunProposalKinds
{
    public const string PausedRunFollowup = "paused_run_followup";
    public const string FailedRunReview = "failed_run_review";
}

public static class MetaRunProposalEntrypoints
{
    public const string MetaRuns = "skills meta-runs proposals";
    public const string ReadOnlyAlias = "skills proposals";
}

public sealed class SessionDelegationMetadata
{
    public string? ParentSessionId { get; set; }
    public string? ParentChannelId { get; set; }
    public string? ParentSenderId { get; set; }
    public string Profile { get; set; } = "";
    public string RequestedTask { get; set; } = "";
    public string[] AllowedTools { get; set; } = [];
    public int Depth { get; set; }
    public DateTimeOffset StartedAtUtc { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset? CompletedAtUtc { get; set; }
    public string Status { get; set; } = "running";
    public string? FinalResponsePreview { get; set; }
    public IReadOnlyList<SessionDelegationToolUsage> ToolUsage { get; set; } = [];
    public IReadOnlyList<SessionDelegationChangeSummary> ProposedChanges { get; set; } = [];
}

public sealed class SessionDelegationToolUsage
{
    public required string ToolName { get; init; }
    public string Action { get; init; } = "";
    public string Summary { get; init; } = "";
    public bool IsMutation { get; init; }
    public int Count { get; init; }
}

public sealed class SessionDelegationChangeSummary
{
    public required string ToolName { get; init; }
    public string Action { get; init; } = "";
    public string Summary { get; init; } = "";
}

public sealed class SessionDelegationChildSummary
{
    public required string SessionId { get; init; }
    public string Profile { get; set; } = "";
    public string TaskPreview { get; set; } = "";
    public DateTimeOffset StartedAtUtc { get; init; } = DateTimeOffset.UtcNow;
    public DateTimeOffset? CompletedAtUtc { get; set; }
    public string Status { get; set; } = "running";
    public IReadOnlyList<SessionDelegationToolUsage> ToolUsage { get; set; } = [];
    public IReadOnlyList<SessionDelegationChangeSummary> ProposedChanges { get; set; } = [];
    public string? FinalResponsePreview { get; set; }
}

/// <summary>
/// AOT-compatible JSON serialization context for all core models.
/// </summary>
[JsonSerializable(typeof(Session))]
[JsonSerializable(typeof(SessionRunState))]
[JsonSerializable(typeof(BackgroundRecoveryIndexEntry))]
[JsonSerializable(typeof(BackgroundRunMetadata))]
[JsonSerializable(typeof(StableSessionBindingInfo))]
[JsonSerializable(typeof(ChatTurn))]
[JsonSerializable(typeof(List<ChatTurn>))]
[JsonSerializable(typeof(ToolInvocation))]
[JsonSerializable(typeof(List<ToolInvocation>))]
[JsonSerializable(typeof(SessionExecutionCheckpoint))]
[JsonSerializable(typeof(SessionCheckpointToolCall))]
[JsonSerializable(typeof(List<SessionCheckpointToolCall>))]
[JsonSerializable(typeof(SessionMetaExecutionCheckpoint))]
[JsonSerializable(typeof(SessionMetaRunRecord))]
[JsonSerializable(typeof(List<SessionMetaRunRecord>))]
[JsonSerializable(typeof(SessionMetaStepResult))]
[JsonSerializable(typeof(List<SessionMetaStepResult>))]
[JsonSerializable(typeof(SessionMetaStepExecutionEvidence))]
[JsonSerializable(typeof(CapabilityBindingTrajectory))]
[JsonSerializable(typeof(List<CapabilityBindingTrajectory>))]
[JsonSerializable(typeof(CapabilityBindingCandidate))]
[JsonSerializable(typeof(List<CapabilityBindingCandidate>))]
[JsonSerializable(typeof(MetaRunReplayPreviewResponse))]
[JsonSerializable(typeof(MetaRunReplayStepPreview))]
[JsonSerializable(typeof(MetaRunReplayStepPreview[]))]
[JsonSerializable(typeof(MetaRunReplayRequirementPreview))]
[JsonSerializable(typeof(MetaRunReplayRequirementPreview[]))]
[JsonSerializable(typeof(MetaRunReplayPlanPreview))]
[JsonSerializable(typeof(MetaRunReplayStepReadinessPreview))]
[JsonSerializable(typeof(MetaRunReplayStepReadinessPreview[]))]
[JsonSerializable(typeof(MetaRunReplayResultResponse))]
[JsonSerializable(typeof(MetaRunReplayOperatorSummary))]
[JsonSerializable(typeof(MetaRunReplayCountBucket))]
[JsonSerializable(typeof(MetaRunReplayCountBucket[]))]
[JsonSerializable(typeof(MetaRunReplayTriageHint))]
[JsonSerializable(typeof(MetaRunReplayTriageHint[]))]
[JsonSerializable(typeof(MetaRunReplayTimelineItem))]
[JsonSerializable(typeof(MetaRunReplayTimelineItem[]))]
[JsonSerializable(typeof(MetaRunReplayCheckpointSummary))]
[JsonSerializable(typeof(MetaRunProposalSummary))]
[JsonSerializable(typeof(SessionDelegationMetadata))]
[JsonSerializable(typeof(SessionDelegationToolUsage))]
[JsonSerializable(typeof(List<SessionDelegationToolUsage>))]
[JsonSerializable(typeof(SessionDelegationChangeSummary))]
[JsonSerializable(typeof(List<SessionDelegationChangeSummary>))]
[JsonSerializable(typeof(SessionDelegationChildSummary))]
[JsonSerializable(typeof(List<SessionDelegationChildSummary>))]
[JsonSerializable(typeof(InboundMessage))]
[JsonSerializable(typeof(OutboundMessage))]
[JsonSerializable(typeof(MetaRunDerivedProposalListResponse))]
[JsonSerializable(typeof(MetaRunDerivedProposalSummary))]
[JsonSerializable(typeof(MetaRunDerivedProposalSummary[]))]
[JsonSerializable(typeof(MetaRunDerivedProposalDetailResponse))]
[JsonSerializable(typeof(MetaRunDerivedProposalDetail))]
[JsonSerializable(typeof(MetaRunProposalAuditDetail))]
[JsonSerializable(typeof(MetaRunProposalProvenanceDetail))]
[JsonSerializable(typeof(MetaRunProposalLifecycleDetail))]
[JsonSerializable(typeof(MetaRunProposalProvenanceTransition))]
[JsonSerializable(typeof(MetaRunProposalProvenanceTransition[]))]
[JsonSerializable(typeof(MetaRunDerivedProposalCheckpointDetail))]
[JsonSerializable(typeof(MetaRunDerivedProposalEvidenceDetail))]
[JsonSerializable(typeof(MetaRunProposalReviewRecord))]
[JsonSerializable(typeof(MetaRunProposalReviewRecord[]))]
[JsonSerializable(typeof(MetaRunProposalReviewMutationResponse))]
[JsonSerializable(typeof(MetaRunProposalReviewDetail))]
[JsonSerializable(typeof(MetaRunProposalWorkflowDetail))]
[JsonSerializable(typeof(MetaRunDerivedProposalStepDetail))]
[JsonSerializable(typeof(MetaRunDerivedProposalStepDetail[]))]
[JsonSerializable(typeof(WsClientEnvelope))]
[JsonSerializable(typeof(WsServerEnvelope))]
[JsonSerializable(typeof(OpenClaw.Core.Skills.Meta.CapabilityRuntimeStatus))]
[JsonSerializable(typeof(GatewayConfig))]
[JsonSerializable(typeof(OpenClaw.Core.Plugins.McpServerConfig))]
[JsonSerializable(typeof(OpenClaw.Core.Plugins.McpAppEntryConfig))]
[JsonSerializable(typeof(OpenClaw.Core.Plugins.McpDelegatedCredentialsConfig))]
[JsonSerializable(typeof(BackgroundExecutionConfig))]
[JsonSerializable(typeof(RuntimeConfig))]
[JsonSerializable(typeof(CanvasConfig))]
[JsonSerializable(typeof(DeploymentConfig))]
[JsonSerializable(typeof(GatewayRuntimeState))]
[JsonSerializable(typeof(LlmProviderConfig))]
[JsonSerializable(typeof(LocalInferenceConfig))]
[JsonSerializable(typeof(PromptCachingConfig))]
[JsonSerializable(typeof(DiagnosticsConfig))]
[JsonSerializable(typeof(PromptCacheTraceConfig))]
[JsonSerializable(typeof(ModelsConfig))]
[JsonSerializable(typeof(LocalModelPresetDefinition))]
[JsonSerializable(typeof(List<LocalModelPresetDefinition>))]
[JsonSerializable(typeof(LocalModelPresetListResponse))]
[JsonSerializable(typeof(LocalModelRuntimeDefaults))]
[JsonSerializable(typeof(LocalModelPackageFileDefinition))]
[JsonSerializable(typeof(List<LocalModelPackageFileDefinition>))]
[JsonSerializable(typeof(LocalModelPackageDefinition))]
[JsonSerializable(typeof(List<LocalModelPackageDefinition>))]
[JsonSerializable(typeof(LocalModelInstallFileManifest))]
[JsonSerializable(typeof(List<LocalModelInstallFileManifest>))]
[JsonSerializable(typeof(LocalModelInstallManifest))]
[JsonSerializable(typeof(LocalModelPackageFileStatus))]
[JsonSerializable(typeof(List<LocalModelPackageFileStatus>))]
[JsonSerializable(typeof(LocalModelPackageStatus))]
[JsonSerializable(typeof(List<LocalModelPackageStatus>))]
[JsonSerializable(typeof(ModelProfileConfig))]
[JsonSerializable(typeof(List<ModelProfileConfig>))]
[JsonSerializable(typeof(ModelCapabilities))]
[JsonSerializable(typeof(ModelSelectionRequirements))]
[JsonSerializable(typeof(ModelProfile))]
[JsonSerializable(typeof(List<ModelProfile>))]
[JsonSerializable(typeof(ModelProfileStatus))]
[JsonSerializable(typeof(List<ModelProfileStatus>))]
[JsonSerializable(typeof(ModelProfilesStatusResponse))]
[JsonSerializable(typeof(ModelSelectionDoctorResponse))]
[JsonSerializable(typeof(ModelSelectionDescriptor))]
[JsonSerializable(typeof(ModelEvaluationRequest))]
[JsonSerializable(typeof(ModelEvaluationScenarioResult))]
[JsonSerializable(typeof(List<ModelEvaluationScenarioResult>))]
[JsonSerializable(typeof(ModelEvaluationProfileReport))]
[JsonSerializable(typeof(List<ModelEvaluationProfileReport>))]
[JsonSerializable(typeof(ModelEvaluationReport))]
[JsonSerializable(typeof(TokenCostRateConfig))]
[JsonSerializable(typeof(Dictionary<string, TokenCostRateConfig>))]
[JsonSerializable(typeof(MemoryConfig))]
[JsonSerializable(typeof(MemorySqliteConfig))]
[JsonSerializable(typeof(MemoryMempalaceConfig))]
[JsonSerializable(typeof(FractalMemoryConfig))]
[JsonSerializable(typeof(MemoryRecallConfig))]
[JsonSerializable(typeof(MemoryRetentionConfig))]
[JsonSerializable(typeof(StructuredMemoryStatusResponse))]
[JsonSerializable(typeof(StructuredMemorySearchResult))]
[JsonSerializable(typeof(StructuredMemoryOpenResult))]
[JsonSerializable(typeof(StructuredMemoryRecentResult))]
[JsonSerializable(typeof(StructuredMemoryExportResult))]
[JsonSerializable(typeof(StructuredMemoryHandoffResult))]
[JsonSerializable(typeof(StructuredMemoryWorkflowResult))]
[JsonSerializable(typeof(StructuredMemoryValidationResult))]
[JsonSerializable(typeof(StructuredMemoryValidationIssue))]
[JsonSerializable(typeof(StructuredMemorySourceRef))]
[JsonSerializable(typeof(List<StructuredMemorySourceRef>))]
[JsonSerializable(typeof(List<StructuredMemoryValidationIssue>))]
[JsonSerializable(typeof(StructuredMemoryContextRequest))]
[JsonSerializable(typeof(StructuredMemoryContextResult))]
[JsonSerializable(typeof(StructuredMemoryPathRequest))]
[JsonSerializable(typeof(SecurityConfig))]
[JsonSerializable(typeof(OidcConfig))]
[JsonSerializable(typeof(UrlSafetyConfig))]
[JsonSerializable(typeof(WebSocketConfig))]
[JsonSerializable(typeof(ToolingConfig))]
[JsonSerializable(typeof(HarnessConfig))]
[JsonSerializable(typeof(PlanExecuteVerifyOptions))]
[JsonSerializable(typeof(PlanExecuteVerifyRun))]
[JsonSerializable(typeof(List<PlanExecuteVerifyRun>))]
[JsonSerializable(typeof(PlanExecuteVerifyDecision))]
[JsonSerializable(typeof(HarnessVerificationResult))]
[JsonSerializable(typeof(HarnessVerificationCheck))]
[JsonSerializable(typeof(List<HarnessVerificationCheck>))]
[JsonSerializable(typeof(PlanExecuteVerifyRunListResponse))]
[JsonSerializable(typeof(PlanExecuteVerifyRunDetailResponse))]
[JsonSerializable(typeof(PlanExecuteVerifyRunMutationResponse))]
[JsonSerializable(typeof(ToolGovernanceConfig))]
[JsonSerializable(typeof(GovernanceAction))]
[JsonSerializable(typeof(ToolGovernanceRiskLevel))]
[JsonSerializable(typeof(GovernanceDecision))]
[JsonSerializable(typeof(ToolGovernanceDescriptor))]
[JsonSerializable(typeof(ToolGovernanceContext))]
[JsonSerializable(typeof(ToolGovernanceExecutionResult))]
[JsonSerializable(typeof(ToolGovernanceSidecarRequest))]
[JsonSerializable(typeof(ToolGovernanceSidecarResponse))]
[JsonSerializable(typeof(ToolGovernanceSidecarResultRequest))]
[JsonSerializable(typeof(PaymentConfig))]
[JsonSerializable(typeof(PaymentPolicyConfig))]
[JsonSerializable(typeof(PaymentMockProviderConfig))]
[JsonSerializable(typeof(PaymentStripeLinkConfig))]
[JsonSerializable(typeof(PaymentMachineConfig))]
[JsonSerializable(typeof(ExternalCliOptions))]
[JsonSerializable(typeof(ExternalCliConnectorOptions))]
[JsonSerializable(typeof(Dictionary<string, ExternalCliConnectorOptions>))]
[JsonSerializable(typeof(ExternalCliCommandOptions))]
[JsonSerializable(typeof(Dictionary<string, ExternalCliCommandOptions>))]
[JsonSerializable(typeof(ExternalCliStatusCommandOptions))]
[JsonSerializable(typeof(ExternalCliParameterOptions))]
[JsonSerializable(typeof(Dictionary<string, ExternalCliParameterOptions>))]
[JsonSerializable(typeof(ExternalCliPreviewRequest))]
[JsonSerializable(typeof(ExternalCliExecuteRequest))]
[JsonSerializable(typeof(ExternalCliToolRequest))]
[JsonSerializable(typeof(ExternalCliConnectorSummary))]
[JsonSerializable(typeof(List<ExternalCliConnectorSummary>))]
[JsonSerializable(typeof(ExternalCliConnectorListResponse))]
[JsonSerializable(typeof(ExternalCliPresetSummary))]
[JsonSerializable(typeof(List<ExternalCliPresetSummary>))]
[JsonSerializable(typeof(ExternalCliPresetListResponse))]
[JsonSerializable(typeof(ExternalCliCommandSummary))]
[JsonSerializable(typeof(List<ExternalCliCommandSummary>))]
[JsonSerializable(typeof(ExternalCliCommandListResponse))]
[JsonSerializable(typeof(ExternalCliCommandSchemaResponse))]
[JsonSerializable(typeof(ExternalCliInvocationPreview))]
[JsonSerializable(typeof(ExternalCliPreviewResponse))]
[JsonSerializable(typeof(ExternalCliExecutionResult))]
[JsonSerializable(typeof(ExternalCliConnectorStatus))]
[JsonSerializable(typeof(ExternalCliAuditEntry))]
[JsonSerializable(typeof(List<ExternalCliAuditEntry>))]
[JsonSerializable(typeof(ExternalCliRuntimeEvent))]
[JsonSerializable(typeof(JsonElement))]
[JsonSerializable(typeof(JsonDocument))]
[JsonSerializable(typeof(ToolsetConfig))]
[JsonSerializable(typeof(Dictionary<string, ToolsetConfig>))]
[JsonSerializable(typeof(AudienceProfile))]
[JsonSerializable(typeof(ToolPresetConfig))]
[JsonSerializable(typeof(Dictionary<string, ToolPresetConfig>))]
[JsonSerializable(typeof(ResolvedToolPreset))]
[JsonSerializable(typeof(List<ResolvedToolPreset>))]
[JsonSerializable(typeof(ToolActionDescriptor))]
[JsonSerializable(typeof(SandboxConfig))]
[JsonSerializable(typeof(SandboxToolConfig))]
[JsonSerializable(typeof(SandboxExecutionRequest))]
[JsonSerializable(typeof(SandboxResult))]
[JsonSerializable(typeof(ExecutionConfig))]
[JsonSerializable(typeof(ExecutionBackendProfileConfig))]
[JsonSerializable(typeof(Dictionary<string, ExecutionBackendProfileConfig>))]
[JsonSerializable(typeof(ExecutionToolRouteConfig))]
[JsonSerializable(typeof(Dictionary<string, ExecutionToolRouteConfig>))]
[JsonSerializable(typeof(ExecutionRequest))]
[JsonSerializable(typeof(ExecutionResult))]
[JsonSerializable(typeof(ExecutionBackendCapabilities))]
[JsonSerializable(typeof(ExecutionProcessStartRequest))]
[JsonSerializable(typeof(ExecutionProcessHandle))]
[JsonSerializable(typeof(List<ExecutionProcessHandle>))]
[JsonSerializable(typeof(ExecutionProcessStatus))]
[JsonSerializable(typeof(List<ExecutionProcessStatus>))]
[JsonSerializable(typeof(ExecutionProcessLogRequest))]
[JsonSerializable(typeof(ExecutionProcessLogResult))]
[JsonSerializable(typeof(ExecutionProcessInputRequest))]
[JsonSerializable(typeof(MultimodalConfig))]
[JsonSerializable(typeof(CodingBackendsConfig))]
[JsonSerializable(typeof(CodingCliBackendConfig))]
[JsonSerializable(typeof(BackendCredentialSourceConfig))]
[JsonSerializable(typeof(ConnectedAccount))]
[JsonSerializable(typeof(List<ConnectedAccount>))]
[JsonSerializable(typeof(ConnectedAccountSecretRef))]
[JsonSerializable(typeof(ConnectedAccountSecretPayload))]
[JsonSerializable(typeof(ResolvedBackendCredential))]
[JsonSerializable(typeof(BackendDefinition))]
[JsonSerializable(typeof(List<BackendDefinition>))]
[JsonSerializable(typeof(BackendCapabilities))]
[JsonSerializable(typeof(BackendAccessPolicy))]
[JsonSerializable(typeof(BackendSessionHandle))]
[JsonSerializable(typeof(BackendSessionRecord))]
[JsonSerializable(typeof(List<BackendSessionRecord>))]
[JsonSerializable(typeof(StartBackendSessionRequest))]
[JsonSerializable(typeof(BackendInput))]
[JsonSerializable(typeof(BackendProbeRequest))]
[JsonSerializable(typeof(BackendProbeResult))]
[JsonSerializable(typeof(BackendEvent))]
[JsonSerializable(typeof(List<BackendEvent>))]
[JsonSerializable(typeof(BackendAssistantMessageEvent))]
[JsonSerializable(typeof(BackendStdoutOutputEvent))]
[JsonSerializable(typeof(BackendStderrOutputEvent))]
[JsonSerializable(typeof(BackendToolCallRequestedEvent))]
[JsonSerializable(typeof(BackendShellCommandProposedEvent))]
[JsonSerializable(typeof(BackendShellCommandExecutedEvent))]
[JsonSerializable(typeof(BackendPatchProposedEvent))]
[JsonSerializable(typeof(BackendPatchAppliedEvent))]
[JsonSerializable(typeof(BackendFileReadEvent))]
[JsonSerializable(typeof(BackendFileWriteEvent))]
[JsonSerializable(typeof(BackendErrorEvent))]
[JsonSerializable(typeof(BackendSessionCompletedEvent))]
[JsonSerializable(typeof(AudioTranscriptionConfig))]
[JsonSerializable(typeof(VideoProcessingConfig))]
[JsonSerializable(typeof(TextToSpeechConfig))]
[JsonSerializable(typeof(GeminiLiveConfig))]
[JsonSerializable(typeof(ElevenLabsConfig))]
[JsonSerializable(typeof(StoredMediaAsset))]
[JsonSerializable(typeof(LiveSessionOpenRequest))]
[JsonSerializable(typeof(LiveSessionOpened))]
[JsonSerializable(typeof(LiveClientEnvelope))]
[JsonSerializable(typeof(LiveServerEnvelope))]
[JsonSerializable(typeof(ChannelsConfig))]
[JsonSerializable(typeof(SmsChannelConfig))]
[JsonSerializable(typeof(TwilioSmsConfig))]
[JsonSerializable(typeof(Contact))]
[JsonSerializable(typeof(ContactStoreState))]
[JsonSerializable(typeof(List<ChatTurn>))]
[JsonSerializable(typeof(IDictionary<string, object?>))]
[JsonSerializable(typeof(Dictionary<string, object?>))]
[JsonSerializable(typeof(PluginManifest))]
[JsonSerializable(typeof(PluginsConfig))]
[JsonSerializable(typeof(PluginLoadConfig))]
[JsonSerializable(typeof(PluginEntryConfig))]
[JsonSerializable(typeof(NativeDynamicPluginsConfig))]
[JsonSerializable(typeof(NativeDynamicPluginManifest))]
[JsonSerializable(typeof(PluginToolRegistration))]
[JsonSerializable(typeof(PluginCompatibilityDiagnostic))]
[JsonSerializable(typeof(BridgeRequest))]
[JsonSerializable(typeof(BridgeResponse))]
[JsonSerializable(typeof(BridgeError))]
[JsonSerializable(typeof(BridgeInitResult))]
[JsonSerializable(typeof(BridgeToolResult))]
[JsonSerializable(typeof(ToolContentItem))]
[JsonSerializable(typeof(BridgeNotification))]
[JsonSerializable(typeof(BridgeTransportConfig))]
[JsonSerializable(typeof(BridgeTransportRuntimeConfig))]
[JsonSerializable(typeof(BridgeChannelRegistration))]
[JsonSerializable(typeof(BridgeChannelRegistration[]))]
[JsonSerializable(typeof(BridgeCommandRegistration))]
[JsonSerializable(typeof(BridgeCommandRegistration[]))]
[JsonSerializable(typeof(BridgeCliCommandRegistration))]
[JsonSerializable(typeof(BridgeCliCommandRegistration[]))]
[JsonSerializable(typeof(BridgeProviderRegistration))]
[JsonSerializable(typeof(BridgeProviderRegistration[]))]
[JsonSerializable(typeof(BridgeProviderRequest))]
[JsonSerializable(typeof(BridgeProviderOptions))]
[JsonSerializable(typeof(BridgeReasoningOptions))]
[JsonSerializable(typeof(BridgeResponseFormat))]
[JsonSerializable(typeof(BridgeToolMode))]
[JsonSerializable(typeof(BridgeToolDescriptor))]
[JsonSerializable(typeof(BridgeToolDescriptor[]))]
[JsonSerializable(typeof(BridgeInitRequest))]
[JsonSerializable(typeof(BridgeExecuteRequest))]
[JsonSerializable(typeof(BridgeChannelControlRequest))]
[JsonSerializable(typeof(BridgeChannelSendRequest))]
[JsonSerializable(typeof(BridgeCommandExecuteRequest))]
[JsonSerializable(typeof(BridgeHookBeforeRequest))]
[JsonSerializable(typeof(BridgeHookAfterRequest))]
[JsonSerializable(typeof(Dictionary<string, JsonElement>), TypeInfoPropertyName = "BridgeDictionaryStringJsonElement")]
[JsonSerializable(typeof(Dictionary<string, PluginEntryConfig>))]
[JsonSerializable(typeof(Dictionary<string, string>))]
[JsonSerializable(typeof(NativePluginsConfig))]
[JsonSerializable(typeof(WebSearchConfig))]
[JsonSerializable(typeof(WebFetchConfig))]
[JsonSerializable(typeof(GitToolsConfig))]
[JsonSerializable(typeof(CodeExecConfig))]
[JsonSerializable(typeof(ImageGenConfig))]
[JsonSerializable(typeof(PdfReadConfig))]
[JsonSerializable(typeof(CalendarConfig))]
[JsonSerializable(typeof(EmailConfig))]
[JsonSerializable(typeof(DatabaseConfig))]
[JsonSerializable(typeof(SkillsConfig))]
[JsonSerializable(typeof(SkillLoadConfig))]
[JsonSerializable(typeof(SkillEntryConfig))]
[JsonSerializable(typeof(Dictionary<string, SkillEntryConfig>))]
[JsonSerializable(typeof(SkillArtifactContract))]
[JsonSerializable(typeof(SkillArtifactStageContract))]
[JsonSerializable(typeof(List<SkillArtifactStageContract>))]
[JsonSerializable(typeof(SkillArtifactStageGateContract))]
[JsonSerializable(typeof(SkillArtifactTypeContract))]
[JsonSerializable(typeof(List<SkillArtifactTypeContract>))]
[JsonSerializable(typeof(MetricsSnapshot))]
[JsonSerializable(typeof(SessionBranch))]
[JsonSerializable(typeof(List<SessionBranch>))]
[JsonSerializable(typeof(RetentionSweepRequest))]
[JsonSerializable(typeof(RetentionSweepResult))]
[JsonSerializable(typeof(RetentionStoreStats))]
[JsonSerializable(typeof(RetentionRunStatus))]
[JsonSerializable(typeof(AgentProfile))]
[JsonSerializable(typeof(DelegationConfig))]
[JsonSerializable(typeof(Dictionary<string, AgentProfile>))]
[JsonSerializable(typeof(WorkflowsConfig))]
[JsonSerializable(typeof(WorkflowBackendConfig))]
[JsonSerializable(typeof(WorkflowAuthenticationConfig))]
[JsonSerializable(typeof(Dictionary<string, WorkflowBackendConfig>))]
[JsonSerializable(typeof(TelegramChannelConfig))]
[JsonSerializable(typeof(CronConfig))]
[JsonSerializable(typeof(CronJobConfig))]
[JsonSerializable(typeof(AutomationsConfig))]
[JsonSerializable(typeof(AutomationRetryPolicy))]
[JsonSerializable(typeof(AutomationDefinition))]
[JsonSerializable(typeof(List<AutomationDefinition>))]
[JsonSerializable(typeof(AutomationRunState))]
[JsonSerializable(typeof(AutomationRunRecord))]
[JsonSerializable(typeof(List<AutomationRunRecord>))]
[JsonSerializable(typeof(AutomationTemplate))]
[JsonSerializable(typeof(List<AutomationTemplate>))]
[JsonSerializable(typeof(AutomationTemplateListResponse))]
[JsonSerializable(typeof(AutomationValidationIssue))]
[JsonSerializable(typeof(List<AutomationValidationIssue>))]
[JsonSerializable(typeof(AutomationPreview))]
[JsonSerializable(typeof(ProfilesConfig))]
[JsonSerializable(typeof(UserProfile))]
[JsonSerializable(typeof(List<UserProfile>))]
[JsonSerializable(typeof(UserProfileFact))]
[JsonSerializable(typeof(List<UserProfileFact>))]
[JsonSerializable(typeof(SessionSearchQuery))]
[JsonSerializable(typeof(SessionSearchHit))]
[JsonSerializable(typeof(List<SessionSearchHit>))]
[JsonSerializable(typeof(SessionSearchResult))]
[JsonSerializable(typeof(LearningConfig))]
[JsonSerializable(typeof(HarnessAnalysisRequest))]
[JsonSerializable(typeof(HarnessLesson))]
[JsonSerializable(typeof(HarnessApplyRequest))]
[JsonSerializable(typeof(LearningProposal))]
[JsonSerializable(typeof(List<LearningProposal>))]
[JsonSerializable(typeof(AutomationSuggestionIntent))]
[JsonSerializable(typeof(AutomationSuggestionQualityDimension))]
[JsonSerializable(typeof(AutomationSuggestionQualityDimension[]))]
[JsonSerializable(typeof(AutomationSuggestionQualityResult))]
[JsonSerializable(typeof(LearningAutomationSuggestionPreview))]
[JsonSerializable(typeof(LearningProposalFeedbackEvent))]
[JsonSerializable(typeof(LearningProposalFeedbackEvent[]))]
[JsonSerializable(typeof(IReadOnlyList<LearningProposalFeedbackEvent>))]
[JsonSerializable(typeof(IReadOnlyList<AutomationSuggestionQualityDimension>))]
[JsonSerializable(typeof(LearningToolObservation))]
[JsonSerializable(typeof(List<LearningToolObservation>))]
[JsonSerializable(typeof(ManagedLearningSkillMetadata))]
[JsonSerializable(typeof(HarnessEvolutionProposal))]
[JsonSerializable(typeof(HarnessEvolutionProposalCreateRequest))]
[JsonSerializable(typeof(HarnessComparisonReport))]
[JsonSerializable(typeof(HarnessComparisonEnvelope))]
[JsonSerializable(typeof(HarnessCandidateRequest))]
[JsonSerializable(typeof(HarnessCandidateEvaluationSpec))]
[JsonSerializable(typeof(HarnessCandidateValidationResult))]
[JsonSerializable(typeof(HarnessEvolutionDetectionRequest))]
[JsonSerializable(typeof(HarnessEvolutionDetectionResponse))]
[JsonSerializable(typeof(HarnessContract))]
[JsonSerializable(typeof(List<HarnessContract>))]
[JsonSerializable(typeof(HarnessContractAction))]
[JsonSerializable(typeof(List<HarnessContractAction>))]
[JsonSerializable(typeof(HarnessContractToolRequirement))]
[JsonSerializable(typeof(List<HarnessContractToolRequirement>))]
[JsonSerializable(typeof(HarnessContractResourceRef))]
[JsonSerializable(typeof(List<HarnessContractResourceRef>))]
[JsonSerializable(typeof(HarnessContractVerificationStep))]
[JsonSerializable(typeof(List<HarnessContractVerificationStep>))]
[JsonSerializable(typeof(HarnessContractRollbackStep))]
[JsonSerializable(typeof(List<HarnessContractRollbackStep>))]
[JsonSerializable(typeof(HarnessContractAssumption))]
[JsonSerializable(typeof(List<HarnessContractAssumption>))]
[JsonSerializable(typeof(HarnessContractConstraint))]
[JsonSerializable(typeof(List<HarnessContractConstraint>))]
[JsonSerializable(typeof(HarnessContractMetadata))]
[JsonSerializable(typeof(HarnessContractListQuery))]
[JsonSerializable(typeof(HarnessContractStatusUpdateRequest))]
[JsonSerializable(typeof(HarnessContractListResponse))]
[JsonSerializable(typeof(HarnessContractDetailResponse))]
[JsonSerializable(typeof(HarnessContractMutationResponse))]
[JsonSerializable(typeof(EvidenceBundle))]
[JsonSerializable(typeof(List<EvidenceBundle>))]
[JsonSerializable(typeof(EvidenceItem))]
[JsonSerializable(typeof(List<EvidenceItem>))]
[JsonSerializable(typeof(EvidenceCheck))]
[JsonSerializable(typeof(List<EvidenceCheck>))]
[JsonSerializable(typeof(EvidenceRisk))]
[JsonSerializable(typeof(List<EvidenceRisk>))]
[JsonSerializable(typeof(EvidenceAssumption))]
[JsonSerializable(typeof(List<EvidenceAssumption>))]
[JsonSerializable(typeof(EvidenceUntestedArea))]
[JsonSerializable(typeof(List<EvidenceUntestedArea>))]
[JsonSerializable(typeof(EvidenceHumanReview))]
[JsonSerializable(typeof(List<EvidenceHumanReview>))]
[JsonSerializable(typeof(EvidenceSource))]
[JsonSerializable(typeof(EvidenceBundleMetadata))]
[JsonSerializable(typeof(EvidenceBundleListQuery))]
[JsonSerializable(typeof(EvidenceBundleListResponse))]
[JsonSerializable(typeof(EvidenceBundleDetailResponse))]
[JsonSerializable(typeof(EvidenceBundleMutationResponse))]
[JsonSerializable(typeof(GovernanceLedgerEntry))]
[JsonSerializable(typeof(List<GovernanceLedgerEntry>))]
[JsonSerializable(typeof(GovernancePolicyHint))]
[JsonSerializable(typeof(GovernanceLedgerMetadata))]
[JsonSerializable(typeof(GovernanceLedgerListQuery))]
[JsonSerializable(typeof(GovernanceLedgerRevokeRequest))]
[JsonSerializable(typeof(GovernanceLedgerListResponse))]
[JsonSerializable(typeof(GovernanceLedgerDetailResponse))]
[JsonSerializable(typeof(GovernanceLedgerMutationResponse))]
[JsonSerializable(typeof(SharedHarnessState))]
[JsonSerializable(typeof(List<SharedHarnessState>))]
[JsonSerializable(typeof(HarnessParticipant))]
[JsonSerializable(typeof(List<HarnessParticipant>))]
[JsonSerializable(typeof(HarnessStateAction))]
[JsonSerializable(typeof(List<HarnessStateAction>))]
[JsonSerializable(typeof(HarnessReadWriteSet))]
[JsonSerializable(typeof(HarnessResourceRef))]
[JsonSerializable(typeof(List<HarnessResourceRef>))]
[JsonSerializable(typeof(HarnessAssumption))]
[JsonSerializable(typeof(List<HarnessAssumption>))]
[JsonSerializable(typeof(HarnessVersionDependency))]
[JsonSerializable(typeof(List<HarnessVersionDependency>))]
[JsonSerializable(typeof(HarnessVerifierObligation))]
[JsonSerializable(typeof(List<HarnessVerifierObligation>))]
[JsonSerializable(typeof(HarnessConflict))]
[JsonSerializable(typeof(List<HarnessConflict>))]
[JsonSerializable(typeof(SharedHarnessStateListQuery))]
[JsonSerializable(typeof(SharedHarnessStateListResponse))]
[JsonSerializable(typeof(SharedHarnessStateDetailResponse))]
[JsonSerializable(typeof(SharedHarnessStateMutationResponse))]
[JsonSerializable(typeof(CodebaseHarnessMap))]
[JsonSerializable(typeof(CodebaseMapSummary))]
[JsonSerializable(typeof(CodebaseProject))]
[JsonSerializable(typeof(List<CodebaseProject>))]
[JsonSerializable(typeof(CodebaseModule))]
[JsonSerializable(typeof(List<CodebaseModule>))]
[JsonSerializable(typeof(CodebaseArtifact))]
[JsonSerializable(typeof(List<CodebaseArtifact>))]
[JsonSerializable(typeof(CodebaseEndpoint))]
[JsonSerializable(typeof(List<CodebaseEndpoint>))]
[JsonSerializable(typeof(CodebaseToolSurface))]
[JsonSerializable(typeof(List<CodebaseToolSurface>))]
[JsonSerializable(typeof(CodebaseProviderSurface))]
[JsonSerializable(typeof(List<CodebaseProviderSurface>))]
[JsonSerializable(typeof(CodebaseChannelSurface))]
[JsonSerializable(typeof(List<CodebaseChannelSurface>))]
[JsonSerializable(typeof(CodebaseConfigSurface))]
[JsonSerializable(typeof(List<CodebaseConfigSurface>))]
[JsonSerializable(typeof(CodebaseTestSurface))]
[JsonSerializable(typeof(List<CodebaseTestSurface>))]
[JsonSerializable(typeof(CodebaseEvidenceLink))]
[JsonSerializable(typeof(List<CodebaseEvidenceLink>))]
[JsonSerializable(typeof(CodebaseContractLink))]
[JsonSerializable(typeof(List<CodebaseContractLink>))]
[JsonSerializable(typeof(CodebaseSharedStateLink))]
[JsonSerializable(typeof(List<CodebaseSharedStateLink>))]
[JsonSerializable(typeof(CodebaseRuntimeTraceLink))]
[JsonSerializable(typeof(List<CodebaseRuntimeTraceLink>))]
[JsonSerializable(typeof(CodebaseMapDiagnostic))]
[JsonSerializable(typeof(List<CodebaseMapDiagnostic>))]
[JsonSerializable(typeof(CodebaseMapOptions))]
[JsonSerializable(typeof(CodebaseMapQuery))]
[JsonSerializable(typeof(WebhooksConfig))]
[JsonSerializable(typeof(WebhookEndpointConfig))]
[JsonSerializable(typeof(List<string>))]
[JsonSerializable(typeof(OperationStatusResponse))]
[JsonSerializable(typeof(HealthResponse))]
[JsonSerializable(typeof(OpenAiChatCompletionRequest))]
[JsonSerializable(typeof(OpenAiChatCompletionResponse))]
[JsonSerializable(typeof(OpenAiMessage))]
[JsonSerializable(typeof(OpenAiMessageContent))]
[JsonSerializable(typeof(OpenAiMessageContentPart))]
[JsonSerializable(typeof(OpenAiChoice))]
[JsonSerializable(typeof(OpenAiResponseMessage))]
[JsonSerializable(typeof(OpenAiUsage))]
[JsonSerializable(typeof(OpenAiStreamChunk))]
[JsonSerializable(typeof(OpenAiStreamChoice))]
[JsonSerializable(typeof(OpenAiDelta))]
[JsonSerializable(typeof(OpenAiToolCallDelta))]
[JsonSerializable(typeof(OpenAiFunctionCallDelta))]
[JsonSerializable(typeof(OpenAiToolOutputDelta))]
[JsonSerializable(typeof(OpenAiToolResultDelta))]
[JsonSerializable(typeof(OpenAiResponseRequest))]
[JsonSerializable(typeof(OpenAiResponseResponse))]
[JsonSerializable(typeof(OpenAiResponseOutput))]
[JsonSerializable(typeof(OpenAiResponseContent))]
[JsonSerializable(typeof(OpenAiResponseStreamResponse))]
[JsonSerializable(typeof(OpenAiResponseStreamItem))]
[JsonSerializable(typeof(OpenAiResponseCreatedEvent))]
[JsonSerializable(typeof(OpenAiResponseError))]
[JsonSerializable(typeof(OpenAiResponseInProgressEvent))]
[JsonSerializable(typeof(OpenAiResponseCompletedEvent))]
[JsonSerializable(typeof(OpenAiResponseFailedEvent))]
[JsonSerializable(typeof(OpenAiResponseOutputItemAddedEvent))]
[JsonSerializable(typeof(OpenAiResponseOutputItemDoneEvent))]
[JsonSerializable(typeof(OpenAiResponseContentPartAddedEvent))]
[JsonSerializable(typeof(OpenAiResponseContentPartDoneEvent))]
[JsonSerializable(typeof(OpenAiResponseOutputTextDeltaEvent))]
[JsonSerializable(typeof(OpenAiResponseOutputTextDoneEvent))]
[JsonSerializable(typeof(OpenAiResponseFunctionCallArgumentsDeltaEvent))]
[JsonSerializable(typeof(OpenAiResponseFunctionCallArgumentsDoneEvent))]
[JsonSerializable(typeof(OpenAiResponseToolOutputDeltaEvent))]
[JsonSerializable(typeof(OpenAiResponseToolResultEvent))]
[JsonSerializable(typeof(List<OpenAiChoice>))]
[JsonSerializable(typeof(List<OpenAiStreamChoice>))]
[JsonSerializable(typeof(List<OpenAiToolCallDelta>))]
[JsonSerializable(typeof(List<OpenAiMessage>))]
[JsonSerializable(typeof(List<OpenAiResponseOutput>))]
[JsonSerializable(typeof(List<OpenAiResponseContent>))]
[JsonSerializable(typeof(List<OpenAiResponseStreamItem>))]
[JsonSerializable(typeof(OpenClaw.Core.Plugins.HomeAssistantConfig))]
[JsonSerializable(typeof(OpenClaw.Core.Plugins.HomeAssistantPolicyConfig))]
[JsonSerializable(typeof(OpenClaw.Core.Plugins.HomeAssistantEventsConfig))]
[JsonSerializable(typeof(OpenClaw.Core.Plugins.HomeAssistantEventRule))]
[JsonSerializable(typeof(List<OpenClaw.Core.Plugins.HomeAssistantEventRule>))]
[JsonSerializable(typeof(OpenClaw.Core.Plugins.MqttConfig))]
[JsonSerializable(typeof(OpenClaw.Core.Plugins.MqttPolicyConfig))]
[JsonSerializable(typeof(OpenClaw.Core.Plugins.MqttEventsConfig))]
[JsonSerializable(typeof(OpenClaw.Core.Plugins.MqttSubscriptionConfig))]
[JsonSerializable(typeof(List<OpenClaw.Core.Plugins.MqttSubscriptionConfig>))]
[JsonSerializable(typeof(OpenClaw.Core.Plugins.NotionConfig))]
[JsonSerializable(typeof(OpenClaw.Core.Pipeline.ToolApprovalRequest))]
[JsonSerializable(typeof(OpenClaw.Core.Pipeline.ToolApprovalDecisionOutcome))]
[JsonSerializable(typeof(OpenClaw.Core.Abstractions.MemoryNoteHit))]
[JsonSerializable(typeof(List<OpenClaw.Core.Abstractions.MemoryNoteHit>))]
[JsonSerializable(typeof(OpenClaw.Core.Pipeline.RecentSendersFile))]
[JsonSerializable(typeof(OpenClaw.Core.Pipeline.RecentSenderEntry))]
[JsonSerializable(typeof(List<OpenClaw.Core.Pipeline.RecentSenderEntry>))]
[JsonSerializable(typeof(OpenClaw.Core.Security.ChannelAllowlistFile))]
[JsonSerializable(typeof(AdminSettingsSnapshot))]
[JsonSerializable(typeof(AdminSettingsPersistenceInfo))]
[JsonSerializable(typeof(WhatsAppFirstPartyWorkerConfig))]
[JsonSerializable(typeof(WhatsAppWorkerAccountConfig))]
[JsonSerializable(typeof(List<WhatsAppWorkerAccountConfig>))]
[JsonSerializable(typeof(AuthSessionRequest))]
[JsonSerializable(typeof(OperatorTokenExchangeRequest))]
[JsonSerializable(typeof(PairingApproveResponse))]
[JsonSerializable(typeof(PairingRevokeResponse))]
[JsonSerializable(typeof(AllowlistSnapshotResponse))]
[JsonSerializable(typeof(SenderMutationResponse))]
[JsonSerializable(typeof(CountMutationResponse))]
[JsonSerializable(typeof(SkillsReloadResponse))]
[JsonSerializable(typeof(AuthSessionResponse))]
[JsonSerializable(typeof(OperatorTokenExchangeResponse))]
[JsonSerializable(typeof(ApprovalListResponse))]
[JsonSerializable(typeof(ApprovalHistoryQuery))]
[JsonSerializable(typeof(ApprovalHistoryEntry))]
[JsonSerializable(typeof(ApprovalHistoryResponse))]
[JsonSerializable(typeof(ChannelFixGuidanceDto))]
[JsonSerializable(typeof(ChannelReadinessDto))]
[JsonSerializable(typeof(AdminSettingsResponse))]
[JsonSerializable(typeof(HeartbeatConfigDto))]
[JsonSerializable(typeof(HeartbeatTaskDto))]
[JsonSerializable(typeof(HeartbeatConditionDto))]
[JsonSerializable(typeof(List<HeartbeatConditionDto>))]
[JsonSerializable(typeof(List<HeartbeatTaskDto>))]
[JsonSerializable(typeof(HeartbeatTemplateDto))]
[JsonSerializable(typeof(List<HeartbeatTemplateDto>))]
[JsonSerializable(typeof(HeartbeatSuggestionDto))]
[JsonSerializable(typeof(List<HeartbeatSuggestionDto>))]
[JsonSerializable(typeof(HeartbeatValidationIssueDto))]
[JsonSerializable(typeof(List<HeartbeatValidationIssueDto>))]
[JsonSerializable(typeof(HeartbeatCostEstimateDto))]
[JsonSerializable(typeof(HeartbeatRunStatusDto))]
[JsonSerializable(typeof(HeartbeatPreviewResponse))]
[JsonSerializable(typeof(HeartbeatStatusResponse))]
[JsonSerializable(typeof(PulseConfig))]
[JsonSerializable(typeof(PulseActiveHoursConfig))]
[JsonSerializable(typeof(PulseVisibilityConfig))]
[JsonSerializable(typeof(PulseRunRequest))]
[JsonSerializable(typeof(PulseRunResponse))]
[JsonSerializable(typeof(PulseStatusResponse))]
[JsonSerializable(typeof(PulseAlertDto))]
[JsonSerializable(typeof(List<PulseAlertDto>))]
[JsonSerializable(typeof(PulseState))]
[JsonSerializable(typeof(PulseTaskDefinition))]
[JsonSerializable(typeof(List<PulseTaskDefinition>))]
[JsonSerializable(typeof(Dictionary<string, DateTimeOffset>))]
[JsonSerializable(typeof(SessionSummary))]
[JsonSerializable(typeof(PagedSessionList))]
[JsonSerializable(typeof(SessionListQuery))]
[JsonSerializable(typeof(SessionBranchListResponse))]
[JsonSerializable(typeof(AdminSessionDetailResponse))]
[JsonSerializable(typeof(AdminSessionsResponse))]
[JsonSerializable(typeof(AdminSummaryResponse))]
[JsonSerializable(typeof(AdminSummaryAuth))]
[JsonSerializable(typeof(AdminSummaryRuntime))]
[JsonSerializable(typeof(AdminSummarySettings))]
[JsonSerializable(typeof(AdminSummaryChannels))]
[JsonSerializable(typeof(AdminSummaryRetention))]
[JsonSerializable(typeof(AdminSummaryPlugins))]
[JsonSerializable(typeof(AdminSummaryUsage))]
[JsonSerializable(typeof(OperatorDashboardSnapshot))]
[JsonSerializable(typeof(DashboardNamedMetric))]
[JsonSerializable(typeof(List<DashboardNamedMetric>))]
[JsonSerializable(typeof(DashboardSessionSummary))]
[JsonSerializable(typeof(DashboardApprovalSummary))]
[JsonSerializable(typeof(DashboardMemorySummary))]
[JsonSerializable(typeof(DashboardAutomationItem))]
[JsonSerializable(typeof(List<DashboardAutomationItem>))]
[JsonSerializable(typeof(DashboardAutomationSummary))]
[JsonSerializable(typeof(DashboardLearningSummary))]
[JsonSerializable(typeof(DashboardDelegationSummary))]
[JsonSerializable(typeof(DashboardChannelSummary))]
[JsonSerializable(typeof(DashboardPluginSummary))]
[JsonSerializable(typeof(OpenClaw.Core.Observability.ProviderUsageSnapshot))]
[JsonSerializable(typeof(List<OpenClaw.Core.Observability.ProviderUsageSnapshot>))]
[JsonSerializable(typeof(MutationResponse))]
[JsonSerializable(typeof(InputTokenComponentEstimate))]
[JsonSerializable(typeof(ProviderPolicyRule))]
[JsonSerializable(typeof(List<ProviderPolicyRule>))]
[JsonSerializable(typeof(ProviderPolicyListResponse))]
[JsonSerializable(typeof(ProviderRouteHealthSnapshot))]
[JsonSerializable(typeof(List<ProviderRouteHealthSnapshot>))]
[JsonSerializable(typeof(TurnTokenUsageRecord))]
[JsonSerializable(typeof(List<TurnTokenUsageRecord>))]
[JsonSerializable(typeof(ProviderAdminResponse))]
[JsonSerializable(typeof(IntegrationStatusResponse))]
[JsonSerializable(typeof(IntegrationSessionsResponse))]
[JsonSerializable(typeof(IntegrationSessionDetailResponse))]
[JsonSerializable(typeof(IntegrationSessionTimelineResponse))]
[JsonSerializable(typeof(IntegrationMessageRequest))]
[JsonSerializable(typeof(IntegrationMessageResponse))]
[JsonSerializable(typeof(ConnectedAccountCreateRequest))]
[JsonSerializable(typeof(BackendCredentialResolutionRequest))]
[JsonSerializable(typeof(BackendCredentialResolutionResponse))]
[JsonSerializable(typeof(IntegrationAccountsResponse))]
[JsonSerializable(typeof(IntegrationConnectedAccountResponse))]
[JsonSerializable(typeof(IntegrationBackendsResponse))]
[JsonSerializable(typeof(IntegrationBackendResponse))]
[JsonSerializable(typeof(IntegrationBackendSessionResponse))]
[JsonSerializable(typeof(IntegrationBackendEventsResponse))]
[JsonSerializable(typeof(IntegrationProfileUpdateRequest))]
[JsonSerializable(typeof(IntegrationTextToSpeechRequest))]
[JsonSerializable(typeof(IntegrationTextToSpeechResponse))]
[JsonSerializable(typeof(AutomationRunRequest))]
[JsonSerializable(typeof(LearningProposalReviewRequest))]
[JsonSerializable(typeof(IntegrationRuntimeEventsResponse))]
[JsonSerializable(typeof(IntegrationApprovalsResponse))]
[JsonSerializable(typeof(IntegrationApprovalHistoryResponse))]
[JsonSerializable(typeof(IntegrationProvidersResponse))]
[JsonSerializable(typeof(IntegrationPluginsResponse))]
[JsonSerializable(typeof(IntegrationCompatibilityCatalogResponse))]
[JsonSerializable(typeof(IntegrationCompatibilityExportResponse))]
[JsonSerializable(typeof(IntegrationOperatorAuditResponse))]
[JsonSerializable(typeof(IntegrationDashboardResponse))]
[JsonSerializable(typeof(IntegrationSessionSearchResponse))]
[JsonSerializable(typeof(IntegrationProfilesResponse))]
[JsonSerializable(typeof(IntegrationProfileResponse))]
[JsonSerializable(typeof(IntegrationAutomationsResponse))]
[JsonSerializable(typeof(IntegrationAutomationDetailResponse))]
[JsonSerializable(typeof(IntegrationAutomationRunsResponse))]
[JsonSerializable(typeof(IntegrationAutomationRunDetailResponse))]
[JsonSerializable(typeof(IntegrationWorkflowsResponse))]
[JsonSerializable(typeof(AgentWorkflowBackendSummary))]
[JsonSerializable(typeof(List<AgentWorkflowBackendSummary>))]
[JsonSerializable(typeof(AgentWorkflowRequest))]
[JsonSerializable(typeof(AgentWorkflowResponse))]
[JsonSerializable(typeof(AgentWorkflowRunResult))]
[JsonSerializable(typeof(AgentWorkflowRunSnapshot))]
[JsonSerializable(typeof(AgentWorkflowEvent))]
[JsonSerializable(typeof(List<AgentWorkflowEvent>))]
[JsonSerializable(typeof(AgentWorkflowPendingInput))]
[JsonSerializable(typeof(List<AgentWorkflowPendingInput>))]
[JsonSerializable(typeof(LearningProposalListResponse))]
[JsonSerializable(typeof(IntegrationToolPresetsResponse))]
[JsonSerializable(typeof(RuntimeEventQuery))]
[JsonSerializable(typeof(RuntimeEventEntry))]
[JsonSerializable(typeof(List<RuntimeEventEntry>))]
[JsonSerializable(typeof(RuntimeEventListResponse))]
[JsonSerializable(typeof(PluginOperatorState))]
[JsonSerializable(typeof(List<PluginOperatorState>))]
[JsonSerializable(typeof(PluginHealthSnapshot))]
[JsonSerializable(typeof(List<PluginHealthSnapshot>))]
[JsonSerializable(typeof(PluginListResponse))]
[JsonSerializable(typeof(CompatibilityCatalogEntry))]
[JsonSerializable(typeof(List<CompatibilityCatalogEntry>))]
[JsonSerializable(typeof(CompatibilityCatalogResponse))]
[JsonSerializable(typeof(SkillHealthSnapshot))]
[JsonSerializable(typeof(List<SkillHealthSnapshot>))]
[JsonSerializable(typeof(SkillListResponse))]
[JsonSerializable(typeof(SkillInstallRequest))]
[JsonSerializable(typeof(SkillMutationResponse))]
[JsonSerializable(typeof(WorkspaceBrowseEntry))]
[JsonSerializable(typeof(WorkspaceBrowseResponse))]
[JsonSerializable(typeof(SkillCostBreakdown))]
[JsonSerializable(typeof(List<SkillCostBreakdown>))]
[JsonSerializable(typeof(SkillCostEstimateResponse))]
[JsonSerializable(typeof(PluginMutationRequest))]
[JsonSerializable(typeof(ToolApprovalGrant))]
[JsonSerializable(typeof(List<ToolApprovalGrant>))]
[JsonSerializable(typeof(ApprovalGrantListResponse))]
[JsonSerializable(typeof(OperatorAuditQuery))]
[JsonSerializable(typeof(OperatorAuditEntry))]
[JsonSerializable(typeof(List<OperatorAuditEntry>))]
[JsonSerializable(typeof(OperatorAuditListResponse))]
[JsonSerializable(typeof(OperatorIdentitySnapshot))]
[JsonSerializable(typeof(OperatorAccountSummary))]
[JsonSerializable(typeof(List<OperatorAccountSummary>))]
[JsonSerializable(typeof(OperatorAccountTokenSummary))]
[JsonSerializable(typeof(List<OperatorAccountTokenSummary>))]
[JsonSerializable(typeof(OperatorAccountListResponse))]
[JsonSerializable(typeof(OperatorAccountDetailResponse))]
[JsonSerializable(typeof(OperatorAccountCreateRequest))]
[JsonSerializable(typeof(OperatorAccountUpdateRequest))]
[JsonSerializable(typeof(OperatorAccountTokenCreateRequest))]
[JsonSerializable(typeof(OperatorAccountTokenCreateResponse))]
[JsonSerializable(typeof(OrganizationPolicySnapshot))]
[JsonSerializable(typeof(OrganizationPolicyResponse))]
[JsonSerializable(typeof(SetupArtifactStatusItem))]
[JsonSerializable(typeof(List<SetupArtifactStatusItem>))]
[JsonSerializable(typeof(BrowserToolCapabilitySummary))]
[JsonSerializable(typeof(TailscaleServeStatusResponse))]
[JsonSerializable(typeof(SetupStatusResponse))]
[JsonSerializable(typeof(MaintenanceFinding))]
[JsonSerializable(typeof(List<MaintenanceFinding>))]
[JsonSerializable(typeof(MaintenancePromptBudgetSnapshot))]
[JsonSerializable(typeof(MaintenanceStorageSnapshot))]
[JsonSerializable(typeof(MaintenanceDriftSnapshot))]
[JsonSerializable(typeof(MaintenanceReportResponse))]
[JsonSerializable(typeof(MaintenanceFixRequest))]
[JsonSerializable(typeof(MaintenanceFixAction))]
[JsonSerializable(typeof(List<MaintenanceFixAction>))]
[JsonSerializable(typeof(MaintenanceFixResponse))]
[JsonSerializable(typeof(ReliabilityFactor))]
[JsonSerializable(typeof(List<ReliabilityFactor>))]
[JsonSerializable(typeof(ReliabilityRecommendation))]
[JsonSerializable(typeof(List<ReliabilityRecommendation>))]
[JsonSerializable(typeof(ReliabilitySnapshot))]
[JsonSerializable(typeof(MaintenanceHistorySnapshot))]
[JsonSerializable(typeof(List<MaintenanceHistorySnapshot>))]
[JsonSerializable(typeof(SetupVerificationCheck))]
[JsonSerializable(typeof(List<SetupVerificationCheck>))]
[JsonSerializable(typeof(SetupVerificationResponse))]
[JsonSerializable(typeof(SetupVerificationSnapshot))]
[JsonSerializable(typeof(UpgradeRollbackSnapshotArtifact))]
[JsonSerializable(typeof(List<UpgradeRollbackSnapshotArtifact>))]
[JsonSerializable(typeof(UpgradeRollbackSnapshot))]
[JsonSerializable(typeof(DoctorCheckItem))]
[JsonSerializable(typeof(List<DoctorCheckItem>))]
[JsonSerializable(typeof(DoctorReportResponse))]
[JsonSerializable(typeof(ObservabilityMetricPoint))]
[JsonSerializable(typeof(List<ObservabilityMetricPoint>))]
[JsonSerializable(typeof(ObservabilitySummaryCard))]
[JsonSerializable(typeof(List<ObservabilitySummaryCard>))]
[JsonSerializable(typeof(ObservabilitySummaryResponse))]
[JsonSerializable(typeof(OperatorInsightsResponse))]
[JsonSerializable(typeof(OperatorInsightsTotals))]
[JsonSerializable(typeof(OperatorInsightsSessionCounts))]
[JsonSerializable(typeof(OperatorInsightsProviderUsage))]
[JsonSerializable(typeof(List<OperatorInsightsProviderUsage>))]
[JsonSerializable(typeof(OperatorInsightsToolFrequency))]
[JsonSerializable(typeof(List<OperatorInsightsToolFrequency>))]
[JsonSerializable(typeof(ObservabilitySeriesResponse))]
[JsonSerializable(typeof(AuditExportManifest))]
[JsonSerializable(typeof(TrajectoryExportRecord))]
[JsonSerializable(typeof(UpstreamMigrationCompatibilityItem))]
[JsonSerializable(typeof(List<UpstreamMigrationCompatibilityItem>))]
[JsonSerializable(typeof(UpstreamMigrationSkillItem))]
[JsonSerializable(typeof(List<UpstreamMigrationSkillItem>))]
[JsonSerializable(typeof(UpstreamMigrationPluginItem))]
[JsonSerializable(typeof(List<UpstreamMigrationPluginItem>))]
[JsonSerializable(typeof(UpstreamMigrationReport))]
[JsonSerializable(typeof(MemoryNoteItem))]
[JsonSerializable(typeof(List<MemoryNoteItem>))]
[JsonSerializable(typeof(MemoryNoteListResponse))]
[JsonSerializable(typeof(MemoryNoteDetailResponse))]
[JsonSerializable(typeof(MemoryNoteUpsertRequest))]
[JsonSerializable(typeof(MemoryConsoleExportBundle))]
[JsonSerializable(typeof(MemoryConsoleImportResponse))]
[JsonSerializable(typeof(ManagedSkillBundleItem))]
[JsonSerializable(typeof(List<ManagedSkillBundleItem>))]
[JsonSerializable(typeof(AgentBundleExportBundle))]
[JsonSerializable(typeof(AgentBundleImportResponse))]
[JsonSerializable(typeof(LearningProposalProvenance))]
[JsonSerializable(typeof(ProfileDiffEntry))]
[JsonSerializable(typeof(List<ProfileDiffEntry>))]
[JsonSerializable(typeof(LearningProposalDetailResponse))]
[JsonSerializable(typeof(ProfileExportBundle))]
[JsonSerializable(typeof(ProfileImportResponse))]
[JsonSerializable(typeof(SessionMetadataSnapshot))]
[JsonSerializable(typeof(List<SessionMetadataSnapshot>))]
[JsonSerializable(typeof(SessionTodoItem))]
[JsonSerializable(typeof(List<SessionTodoItem>))]
[JsonSerializable(typeof(SessionMetadataUpdateRequest))]
[JsonSerializable(typeof(SessionPromotionRequest))]
[JsonSerializable(typeof(SessionPromotionResponse))]
[JsonSerializable(typeof(SessionDiffResponse))]
[JsonSerializable(typeof(SessionRecoveryExplanation))]
[JsonSerializable(typeof(SessionTimelineResponse))]
[JsonSerializable(typeof(SessionExportItem))]
[JsonSerializable(typeof(List<SessionExportItem>))]
[JsonSerializable(typeof(SessionExportResponse))]
[JsonSerializable(typeof(WebhookDeadLetterEntry))]
[JsonSerializable(typeof(WebhookDeadLetterRecord))]
[JsonSerializable(typeof(List<WebhookDeadLetterEntry>))]
[JsonSerializable(typeof(WebhookDeadLetterResponse))]
[JsonSerializable(typeof(ActorRateLimitPolicy))]
[JsonSerializable(typeof(List<ActorRateLimitPolicy>))]
[JsonSerializable(typeof(ActorRateLimitStatus))]
[JsonSerializable(typeof(List<ActorRateLimitStatus>))]
[JsonSerializable(typeof(ActorRateLimitResponse))]
[JsonSerializable(typeof(SecurityPostureResponse))]
[JsonSerializable(typeof(ApprovalSimulationRequest))]
[JsonSerializable(typeof(ApprovalSimulationResponse))]
[JsonSerializable(typeof(IncidentBundleResponse))]
[JsonSerializable(typeof(RetentionStatusResponse))]
[JsonSerializable(typeof(RetentionSweepResponse))]
[JsonSerializable(typeof(RetentionSweepErrorResponse))]
[JsonSerializable(typeof(BranchRestoreResponse))]
[JsonSerializable(typeof(ContractPolicy))]
[JsonSerializable(typeof(ScopedCapability))]
[JsonSerializable(typeof(ScopedCapability[]))]
[JsonSerializable(typeof(ContractValidationResult))]
[JsonSerializable(typeof(ContractExecutionSnapshot))]
[JsonSerializable(typeof(ContractCreateRequest))]
[JsonSerializable(typeof(ContractCreateResponse))]
[JsonSerializable(typeof(ContractValidateRequest))]
[JsonSerializable(typeof(ContractStatusResponse))]
[JsonSerializable(typeof(ContractListResponse))]
[JsonSerializable(typeof(Dictionary<string, decimal>))]
[JsonSerializable(typeof(VerificationPolicy))]
[JsonSerializable(typeof(VerificationCheckDefinition))]
[JsonSerializable(typeof(VerificationCheckDefinition[]))]
[JsonSerializable(typeof(VerificationCheckResult))]
[JsonSerializable(typeof(List<VerificationCheckResult>))]
[JsonSerializable(typeof(ToolUsageSnapshot))]
[JsonSerializable(typeof(List<ToolUsageSnapshot>))]
[JsonSerializable(typeof(OpenClaw.Core.Observability.ToolAuditEntry))]
[JsonSerializable(typeof(IReadOnlyList<OpenClaw.Core.Observability.ToolAuditEntry>))]
[JsonSerializable(typeof(OpenClaw.Core.Plugins.BridgeMediaAttachment))]
[JsonSerializable(typeof(OpenClaw.Core.Plugins.BridgeMediaAttachment[]))]
[JsonSerializable(typeof(OpenClaw.Core.Plugins.BridgeChannelTypingRequest))]
[JsonSerializable(typeof(OpenClaw.Core.Plugins.BridgeChannelReceiptRequest))]
[JsonSerializable(typeof(OpenClaw.Core.Plugins.BridgeChannelReactionRequest))]
[JsonSerializable(typeof(OpenClaw.Core.Plugins.BridgeChannelAuthEvent))]
[JsonSerializable(typeof(ChannelAuthStatusResponse))]
[JsonSerializable(typeof(ChannelAuthStatusItem))]
[JsonSerializable(typeof(WhatsAppSetupRequest))]
[JsonSerializable(typeof(WhatsAppSetupResponse))]
[JsonSerializable(typeof(SlackChannelConfig))]
[JsonSerializable(typeof(DiscordChannelConfig))]
[JsonSerializable(typeof(SignalChannelConfig))]
[JsonSerializable(typeof(FeishuChannelConfig))]
[JsonSerializable(typeof(Dictionary<string, FeishuChannelConfig>))]
[JsonSerializable(typeof(DingTalkChannelConfig))]
[JsonSerializable(typeof(WeComChannelConfig))]
[JsonSerializable(typeof(RoutingConfig))]
[JsonSerializable(typeof(TokenUsageConfig))]
[JsonSerializable(typeof(DigitalEmployeeUploadResponse))]
[JsonSerializable(typeof(WorkspaceUploadResponse))]
[JsonSerializable(typeof(WorkspaceTreeEntry))]
[JsonSerializable(typeof(WorkspaceTreeResponse))]
[JsonSerializable(typeof(WorkspaceBrowseEntry))]
[JsonSerializable(typeof(WorkspaceBrowseResponse))]
[JsonSerializable(typeof(AgentRouteConfig))]
[JsonSerializable(typeof(TailscaleConfig))]
[JsonSerializable(typeof(GmailPubSubConfig))]
[JsonSerializable(typeof(MdnsConfig))]
[JsonSerializable(typeof(List<ToolDescriptor>))]
[JsonSerializable(typeof(SkillArtifact))]
[JsonSerializable(typeof(SkillStageGateEvent))]
[JsonSerializable(typeof(HarnessSnapshot))]
[JsonSerializable(typeof(HarnessSnapshotInput))]
[JsonSerializable(typeof(HarnessTurnAttribution))]
[JsonSerializable(typeof(HarnessEvidenceManifest))]
[JsonSerializable(typeof(List<HarnessEvidenceManifest>))]
[JsonSerializable(typeof(HarnessEvidenceRun))]
[JsonSerializable(typeof(HarnessReadComparison))]
[JsonSerializable(typeof(HarnessEvidenceTrace))]
[JsonSerializable(typeof(List<HarnessEvidenceOutcome>))]
[JsonSerializable(typeof(HarnessEvidenceOutcome))]
[JsonSerializable(typeof(CaptureHarnessEvidenceRequest))]
[JsonSerializable(typeof(AppendHarnessFeedbackRequest))]
[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    WriteIndented = false)]
public partial class CoreJsonContext : JsonSerializerContext;
