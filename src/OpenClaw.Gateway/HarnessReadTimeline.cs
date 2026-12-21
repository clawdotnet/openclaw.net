using OpenClaw.Core.Models;
using OpenClaw.Core.Observability;
using OpenClaw.Diagnosis;

namespace OpenClaw.Gateway;

/// <summary>One projection shared by operator comparison and the isolated diagnostic worker.</summary>
internal static class HarnessReadTimeline
{
    internal static DiagnosisTrace? Project(HarnessEvidenceRun run, int ordinal, HarnessSnapshot? snapshot = null)
    {
        var manifest = run.Manifest;
        var turn = manifest.TurnId;
        if (!manifest.EvidenceComplete || !HarnessSnapshotBuilder.IsWellFormedId(manifest.HarnessSnapshotId) ||
            !run.Trace.Turns.Any(t => t.TurnId == turn && t.Kind == "turn" && t.ParentTurnId is null &&
                t.Status == HarnessTurnAttributionStatuses.Stable && t.HarnessSnapshotId == manifest.HarnessSnapshotId &&
                t.Evidence is { CancellationObserved: false }))
            return null;

        var calls = run.Trace.History.Where(h => h.Turn.HarnessTurnId == turn)
            .SelectMany(h => h.Turn.ToolCalls ?? []).ToLookup(c => c.HarnessInvocationId);
        var audits = run.Trace.ToolAudits.Where(a => a.TurnId == turn).OrderBy(a => a.AuditOrdinal).ToArray();
        var auditedIds = audits.Select(a => a.InvocationId).ToHashSet(StringComparer.Ordinal);
        // Approval and hook denials can be present only in history. History has
        // no reliable audit position for those calls, so do not infer recovery
        // across a denial we cannot place in the timeline.
        if (calls.Any(group => group.Any(call =>
            call.ResultStatus == ToolResultStatuses.Blocked && HarnessDiagnosis.Supported(call.ToolName) &&
            (call.HarnessInvocationId is not { } id || !auditedIds.Contains(id)))))
            return null;

        var modelCalls = run.Trace.Usage.Where(u => u.HarnessTurnId == turn && u.HarnessSnapshotId == manifest.HarnessSnapshotId)
            .Select(u => u.HarnessCallOrdinal).ToHashSet();
        var operations = new Dictionary<(string Tool, string Id), int>();
        var events = new List<DiagnosisEvent>();
        var expected = 0;
        foreach (var audit in audits)
        {
            if (audit.AuditOrdinal != ++expected)
                return null;
            if (!HarnessDiagnosis.Supported(audit.ToolName))
                continue;
            if (events.Count >= 128 || audit.HarnessSnapshotId != manifest.HarnessSnapshotId ||
                snapshot is not null && !snapshot.Inputs.Any(i => i.Kind == HarnessSnapshotInputKinds.Tool && i.Name == audit.ToolName) ||
                audit.ReportedOutcome is not (null or ToolReadReport.Failure or ToolReadReport.Timeout or ToolReadReport.Denied) ||
                calls[audit.InvocationId].ToArray() is not [var call] || call.HarnessTurnId != turn ||
                call.HarnessSnapshotId != manifest.HarnessSnapshotId || call.ToolName != audit.ToolName)
                return null;

            var blocked = audit.Failed && call.ResultStatus == ToolResultStatuses.Blocked;
            if (!blocked && (call.HarnessAuditOrdinal != expected ||
                call.ResultStatus != (audit.Failed ? ToolResultStatuses.Failed : ToolResultStatuses.Completed) ||
                (call.FailureCode == ToolFailureCodes.Timeout) != audit.TimedOut))
                return null;

            var outcome = blocked || audit.ReportedOutcome == ToolReadReport.Denied ? "denied" :
                audit.TimedOut ? "timeout" : audit.Failed ? "failure" : audit.ReportedOutcome ?? "completed";
            var coverage = outcome == "completed" && audit.HarnessResult is { } result && result.IsValidFor(audit.ToolName)
                ? result.DataCoverage : null;
            int? operation = null;
            int? modelCall = null;
            if (audit.ReadOperation is { } op)
            {
                if (!op.IsValidFor(audit.ToolName) || !modelCalls.Contains(op.CallOrdinal))
                    return null;
                // Remap independently in each trace. The worker never receives even the opaque audit IDs.
                var key = (audit.ToolName, op.Id);
                operations.TryAdd(key, operations.Count + 1);
                operation = operations[key];
                modelCall = op.CallOrdinal;
            }
            events.Add(new(expected, audit.ToolName, outcome, coverage, operation, modelCall));
        }
        return new(ordinal, events.ToArray());
    }

    internal static HarnessReadComparison? Compare(HarnessEvidenceRun left, HarnessEvidenceRun right)
    {
        if (left.Manifest.SessionId != right.Manifest.SessionId || left.Manifest.TurnId == right.Manifest.TurnId ||
            left.Manifest.HarnessSnapshotId != right.Manifest.HarnessSnapshotId ||
            Project(left, 0) is not { } a || Project(right, 1) is not { } b)
            return null;

        // Compare observations at the time they happened, before annotating earlier failures with future recoveries.
        var i = 0;
        while (i < a.Events.Length && i < b.Events.Length && a.Events[i] == b.Events[i])
            i++;
        return new(HarnessDiagnosis.Timeline(a), HarnessDiagnosis.Timeline(b),
            i == a.Events.Length && i == b.Events.Length ? null : i + 1);
    }
}
