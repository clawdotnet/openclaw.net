using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using OpenClaw.Core.Abstractions;
using OpenClaw.Core.Models;
using OpenClaw.Core.Observability;
using OpenClaw.Core.Security;

namespace OpenClaw.Gateway;

internal sealed class HarnessEvidenceSourceUnavailableException : Exception;

internal sealed class HarnessEvidenceArchiveService(
    HarnessEvidenceArchiveStore store,
    IHarnessSnapshotStore snapshots,
    ProviderUsageTracker providerUsage,
    ToolAuditLog toolAudit,
    GatewayConfig config,
    IRedactionPipeline redaction)
{
    private const int MaxAuditTailBytes = 8 * 1024 * 1024;
    private readonly string _auditDirectory = Path.Join(Path.GetFullPath(config.Memory.StoragePath), "audit");

    public async Task<HarnessEvidenceManifest?> CaptureAsync(Session session, string rootId, CancellationToken ct)
    {
        var turns = session.HarnessTurnAttributions ?? [];
        var children = turns.ToLookup(static turn => turn.ParentTurnId, StringComparer.Ordinal);
        var ids = new HashSet<string>(StringComparer.Ordinal) { rootId };
        var pending = new Stack<string>();
        pending.Push(rootId);
        while (pending.TryPop(out var current))
        {
            foreach (var child in children[current])
            {
                if (ids.Add(child.TurnId))
                    pending.Push(child.TurnId);
            }
        }

        var history = session.History.Select((turn, index) => new HarnessEvidenceHistory(index, turn))
            .Where(item => item.Turn.HarnessTurnId is { } id && ids.Contains(id))
            .ToArray();
        var root = turns.FirstOrDefault(turn => turn.TurnId == rootId);
        if (root is null && history.Length == 0)
            throw new HarnessEvidenceSourceUnavailableException();

        var historyCharacters = history.Sum(static item => (long)item.Turn.Content.Length +
            (item.Turn.ToolCalls?.Sum(static call => (long)call.Arguments.Length + (call.Result?.Length ?? 0)) ?? 0));
        if (historyCharacters > HarnessEvidenceArchiveStore.MaxTraceBytes)
            throw new HarnessEvidenceCapacityException("The evidence exceeds the archive size limit.");

        bool HasRunRecord(string sessionId, string? turnId) => sessionId == session.Id && turnId is not null && ids.Contains(turnId);
        var diskUsage = await ReadAuditTailAsync("turn-token-usage.jsonl", TurnTokenUsageJsonContext.Default.TurnTokenUsageRecord,
            item => HasRunRecord(item.SessionId, item.HarnessTurnId), ct);
        var memoryUsage = providerUsage.RecentHarnessTurns(session.Id, limit: 256)
            .Where(item => HasRunRecord(item.SessionId, item.HarnessTurnId)).ToArray();
        var legacyDiskTurns = diskUsage.Where(static item => item.HarnessCallOrdinal is null)
            .Select(static item => item.HarnessTurnId).ToHashSet(StringComparer.Ordinal);
        var usageKeys = new HashSet<(string?, int)>();
        var toolsets = new Dictionary<string, HarnessToolset>(StringComparer.Ordinal);
        void AddToolset(HarnessToolset toolset)
        {
            if (toolset.ToolsetSha256 is not null && !toolsets.ContainsKey(toolset.ToolsetSha256) && toolset.IsValid())
                toolsets.Add(toolset.ToolsetSha256, toolset);
        }

        var usage = diskUsage.Concat(memoryUsage.Reverse()
                .Where(item => item.HarnessCallOrdinal is not null || !legacyDiskTurns.Contains(item.HarnessTurnId)))
            .Where(item => item.HarnessCallOrdinal is not { } ordinal || usageKeys.Add((item.HarnessTurnId, ordinal)))
            .OrderBy(static item => item.HarnessTurnId, StringComparer.Ordinal)
            .ThenBy(static item => item.HarnessCallOrdinal)
            .Select(SanitizeUsage)
            .ToArray();
        foreach (var exposure in diskUsage.Concat(memoryUsage).Select(static item => item.HarnessExposure))
        {
            if (exposure?.Tools is { } tools)
                AddToolset(new(exposure.ToolsetSha256, tools));
        }
        // An entry that cannot be resolved here stays a bare digest, which readers treat as unknown detail.
        var usedToolsets = usage.Select(static item => item.HarnessExposure?.ToolsetSha256).OfType<string>()
            .ToHashSet(StringComparer.Ordinal);
        if (!usedToolsets.IsSubsetOf(toolsets.Keys))
        {
            foreach (var toolset in await ReadAuditTailAsync(TurnTokenUsageAuditLog.ToolsetFileName,
                TurnTokenUsageJsonContext.Default.HarnessToolset, item => item.ToolsetSha256 is { } id && usedToolsets.Contains(id), ct))
                AddToolset(toolset);
        }
        var usedDetail = toolsets.Where(item => usedToolsets.Contains(item.Key)).OrderBy(static item => item.Key, StringComparer.Ordinal)
            .Select(static item => item.Value).ToArray();
        var diskAudits = await ReadAuditTailAsync("tool-audit.jsonl", ToolAuditJsonContext.Default.ToolAuditEntry,
            item => HasRunRecord(item.SessionId, item.HarnessTurnId), ct);
        var audits = diskAudits.Concat(toolAudit.SnapshotRecent(256).Where(item => HasRunRecord(item.SessionId, item.HarnessTurnId)))
            .Where(static audit => audit.HarnessInvocationId is not null)
            .DistinctBy(static audit => audit.HarnessInvocationId)
            .OrderBy(static audit => audit.HarnessTurnId, StringComparer.Ordinal)
            .ThenBy(static audit => audit.HarnessAuditOrdinal)
            .Select(SanitizeAudit)
            .ToArray();
        var sanitationGaps = new HashSet<string>(StringComparer.Ordinal);
        var trace = new HarnessEvidenceTrace
        {
            Turns = turns.Where(turn => ids.Contains(turn.TurnId)).ToArray(),
            History = history.Select(item => item with { Turn = SanitizeHistory(item.Turn, sanitationGaps) }).ToArray(),
            Usage = usage,
            Toolsets = usedDetail.Length == 0 ? null : usedDetail,
            ToolAudits = audits
        };
        var gaps = (await FindGapsAsync(rootId, trace, ct)).Concat(sanitationGaps).Order(StringComparer.Ordinal).ToArray();
        var outcome = new HarnessEvidenceOutcome
        {
            Kind = root?.Evidence?.CancellationObserved == true ? HarnessEvidenceOutcomeKinds.Cancellation : HarnessEvidenceOutcomeKinds.Unknown,
            Source = "runtime",
            ObservedAtUtc = root?.CompletedAtUtc ?? DateTimeOffset.UtcNow,
            Provenance = rootId
        };
        try
        {
            return await store.SaveAsync(session.Id, rootId, root?.HarnessSnapshotId, gaps, trace, outcome, ct);
        }
        catch (HarnessEvidenceCapacityException) when (usage.Any(static item => item.HarnessExposure is not null))
        {
            // Give up the per-tool and per-skill detail before refusing the whole turn. The toolset digests stay.
            var reduced = trace with
            {
                Toolsets = null,
                Usage = usage.Select(static item => item.HarnessExposure is { } exposure
                    ? item with { HarnessExposure = exposure with { VisibleSkillIds = null } } : item).ToArray()
            };
            return await store.SaveAsync(session.Id, rootId, root?.HarnessSnapshotId,
                gaps.Append("call_detail_omitted_for_size:" + rootId).Order(StringComparer.Ordinal).ToArray(), reduced, outcome, ct);
        }
    }

    public Task<HarnessEvidenceOutcome?> AppendFeedbackAsync(string id, string actor, string note, CancellationToken ct)
        => store.AppendAsync(id, new HarnessEvidenceOutcome
        {
            Kind = HarnessEvidenceOutcomeKinds.OperatorFeedback,
            Source = "operator",
            ObservedAtUtc = DateTimeOffset.UtcNow,
            Provenance = TrajectorySanitizer.Redact(actor, redaction),
            Note = TrajectorySanitizer.Redact(note, redaction)
        }, ct);

    private async Task<string[]> FindGapsAsync(string rootId, HarnessEvidenceTrace trace, CancellationToken ct)
    {
        var gaps = new SortedSet<string>(StringComparer.Ordinal);
        if (!trace.Turns.Any(turn => turn.TurnId == rootId))
            gaps.Add("terminal_record_missing:" + rootId);

        var snapshotsChecked = new Dictionary<string, bool>(StringComparer.Ordinal);
        foreach (var turn in trace.Turns)
        {
            var id = turn.TurnId;
            if (turn.Status != HarnessTurnAttributionStatuses.Stable)
                gaps.Add("turn_attribution_unstable:" + id);
            if (turn.HarnessSnapshotId is not { } snapshotId ||
                !await SnapshotAvailableAsync(snapshotId, snapshotsChecked, ct))
            {
                gaps.Add("snapshot_unavailable:" + id);
            }

            if (turn.Evidence is not { } expected)
            {
                gaps.Add("expected_record_counts_unavailable:" + id);
                continue;
            }

            var ownedHistory = trace.History.Where(item => item.Turn.HarnessTurnId == id).ToArray();
            if (ownedHistory.Length != expected.History)
                gaps.Add("history_missing_or_compacted:" + id);
            if (turn.Kind == "turn" && (!ownedHistory.Any(item => item.Turn.Role == "user") ||
                !ownedHistory.Any(item => item.Turn.Role == "assistant" && item.Turn.Content != "[tool_use]")))
            {
                gaps.Add("exchange_boundary_missing:" + id);
            }
            if (turn.ResumeCheckpointId is not null || turn.ResumedFromMetaCheckpoint)
                gaps.Add("prior_checkpoint_exchange_required:" + id);
            if (expected.HasUnauditedSkillExecution)
                gaps.Add("skill_execution_not_audited:" + id);
            if (expected.HasUnauditedToolDispatch)
                gaps.Add("tool_dispatch_not_audited:" + id);
            if (expected.HasDelegatedRun)
                gaps.Add("delegated_run_not_captured:" + id);

            var ownedUsage = trace.Usage.Where(item => item.HarnessTurnId == id).ToArray();
            if (ownedUsage.Length != expected.Usage ||
                ownedUsage.Where((item, index) => item.HarnessCallOrdinal != index + 1).Any())
                gaps.Add("usage_missing_or_partial:" + id);
            var ownedAudits = trace.ToolAudits.Where(item => item.TurnId == id).ToArray();
            if (ownedAudits.Length != expected.ToolAudits ||
                ownedAudits.Where((item, index) => item.AuditOrdinal != index + 1).Any())
                gaps.Add("tool_audit_missing_or_partial:" + id);
            if (trace.Turns.Count(child => child.ParentTurnId == id) != expected.Children)
                gaps.Add("child_turn_missing_or_partial:" + id);

            var calls = ownedHistory.SelectMany(item => item.Turn.ToolCalls ?? []).ToArray();
            var invocationIds = calls.Where(call => call.HarnessTurnId == id && call.HarnessInvocationId is not null)
                .Select(call => call.HarnessInvocationId!).ToHashSet(StringComparer.Ordinal);
            var auditIds = ownedAudits.Select(audit => audit.InvocationId).ToHashSet(StringComparer.Ordinal);
            var auditKeys = ownedAudits.Select(audit => (audit.InvocationId, audit.AuditOrdinal)).ToHashSet();
            if (invocationIds.Count != calls.Length || !auditIds.IsSubsetOf(invocationIds) ||
                calls.Any(call => call.HarnessAuditOrdinal is { } ordinal &&
                    (call.HarnessInvocationId is not { } invocationId || !auditKeys.Contains((invocationId, ordinal)))))
                gaps.Add("tool_payload_or_audit_unavailable:" + id);
            if (ownedHistory.Any(item => item.Turn.HarnessSnapshotId != turn.HarnessSnapshotId ||
                    (item.Turn.ToolCalls?.Any(call => call.HarnessSnapshotId != turn.HarnessSnapshotId) ?? false)) ||
                ownedAudits.Any(item => item.HarnessSnapshotId != turn.HarnessSnapshotId) ||
                ownedUsage.Any(item => item.HarnessSnapshotId != turn.HarnessSnapshotId))
            {
                gaps.Add("record_attribution_mismatch:" + id);
            }
        }
        return gaps.ToArray();
    }

    private async Task<bool> SnapshotAvailableAsync(string id, Dictionary<string, bool> checkedIds, CancellationToken ct)
    {
        if (checkedIds.TryGetValue(id, out var available))
            return available;

        if (HarnessSnapshotBuilder.IsWellFormedId(id))
        {
            try
            {
                available = await snapshots.GetAsync(id, ct) is not null;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
            {
                available = false;
            }
        }

        checkedIds[id] = available;
        return available;
    }

    private async Task<List<T>> ReadAuditTailAsync<T>(string name, JsonTypeInfo<T> type, Func<T, bool> include, CancellationToken ct)
        where T : class
    {
        var records = new List<T>();
        try
        {
            var path = Path.Join(_auditDirectory, name);
            if (!File.Exists(path) || (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
                return records;
            await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete,
                bufferSize: 4096, useAsync: true);
            var length = stream.Length;
            var start = Math.Max(0, length - MaxAuditTailBytes);
            var skipPartialLine = false;
            if (start > 0)
            {
                stream.Position = start - 1;
                skipPartialLine = stream.ReadByte() != '\n';
                stream.Position = start;
            }
            var bytes = new byte[(int)(length - start)];
            await stream.ReadExactlyAsync(bytes, ct);
            using var reader = new StringReader(Encoding.UTF8.GetString(bytes));
            if (skipPartialLine)
                reader.ReadLine();

            while (reader.ReadLine() is { } line)
            {
                ct.ThrowIfCancellationRequested();
                try
                {
                    var item = JsonSerializer.Deserialize(line, type);
                    if (item is not null && include(item))
                        records.Add(item);
                }
                catch (JsonException)
                {
                    // The final line may still be in flight. Expected counts make loss explicit.
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // The bounded in-memory sources still provide any available records.
        }
        return records;
    }

    private string Clean(string value) => TrajectorySanitizer.Redact(value, redaction);
    private string? CleanOptional(string? value) => value is null ? null : Clean(value);

    private string SanitizePayload(string value, string? turnId, HashSet<string> sanitationGaps)
    {
        try
        {
            return TrajectorySanitizer.RedactPayload(value, redaction);
        }
        catch (Exception ex) when (ex is InvalidDataException or InvalidOperationException)
        {
            // Do not persist unsanitized payloads or mark the resulting trace complete.
            sanitationGaps.Add("tool_payload_redaction_failed:" + turnId);
            return "[REDACTED: payload unavailable]";
        }
    }

    private ChatTurn SanitizeHistory(ChatTurn turn, HashSet<string> sanitationGaps) => turn with
    {
        Role = Clean(turn.Role),
        Content = Clean(turn.Content),
        ToolCalls = turn.ToolCalls?.Select(call => call with
        {
            Arguments = SanitizePayload(call.Arguments, turn.HarnessTurnId, sanitationGaps),
            Result = call.Result is null ? null : SanitizePayload(call.Result, turn.HarnessTurnId, sanitationGaps),
            ToolName = Clean(call.ToolName),
            CallId = CleanOptional(call.CallId),
            FailureCode = CleanOptional(call.FailureCode),
            FailureMessage = CleanOptional(call.FailureMessage),
            NextStep = CleanOptional(call.NextStep),
            GovernanceAction = CleanOptional(call.GovernanceAction),
            GovernanceReason = CleanOptional(call.GovernanceReason),
            GovernancePolicyId = CleanOptional(call.GovernancePolicyId),
            GovernanceRuleId = CleanOptional(call.GovernanceRuleId)
        }).ToList()
    };

    private TurnTokenUsageRecord SanitizeUsage(TurnTokenUsageRecord usage) => usage with
    {
        HarnessExposure = usage.HarnessExposure is { } exposure && exposure.IsValid() ? exposure with { Tools = null } : null,
        ChannelId = Clean(usage.ChannelId),
        CorrelationId = CleanOptional(usage.CorrelationId),
        ProviderId = Clean(usage.ProviderId),
        ModelId = Clean(usage.ModelId)
    };

    private HarnessEvidenceToolAudit SanitizeAudit(ToolAuditEntry audit) => new()
    {
        InvocationId = audit.HarnessInvocationId!,
        TurnId = audit.HarnessTurnId!,
        HarnessSnapshotId = audit.HarnessSnapshotId,
        ToolName = Clean(audit.ToolName),
        AuditOrdinal = audit.HarnessAuditOrdinal,
        ReadOperation = audit.ReadOperation is { } op && op.IsValidFor(audit.ToolName) ? op : null,
        HarnessResult = !audit.Failed && !audit.TimedOut && audit.HarnessResult is { } result &&
            result.IsValidFor(audit.ToolName) ? result : null,
        TimestampUtc = audit.TimestampUtc,
        DurationMs = audit.DurationMs,
        Failed = audit.Failed,
        TimedOut = audit.TimedOut,
        ReportedOutcome = CleanOptional(audit.ReportedOutcome),
        ArgumentsBytes = audit.ArgumentsBytes,
        ResultBytes = audit.ResultBytes,
        GovernanceAction = CleanOptional(audit.GovernanceAction),
        GovernanceReason = CleanOptional(audit.GovernanceReason)
    };
}
