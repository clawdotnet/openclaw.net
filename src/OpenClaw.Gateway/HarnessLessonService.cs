using System.Security.Cryptography;
using System.Text.Json;
using OpenClaw.Agent;
using OpenClaw.Core.Features;
using OpenClaw.Core.Models;
using OpenClaw.Core.Observability;
using OpenClaw.Diagnosis;
using OpenClaw.Isolation;

namespace OpenClaw.Gateway;

/// <summary>The worker could not start or run. The archive itself is not at fault.</summary>
internal sealed class HarnessAnalyzerUnavailableException(Exception inner) : Exception("Isolated analyzer unavailable.", inner);

/// <summary>Only this trusted side resolves archive IDs, evidence, the active base and the review queue.</summary>
internal sealed class HarnessLessonService(
    GatewayConfig config, HarnessEvidenceArchiveStore archive, HarnessCandidateValidationService validation,
    LearningService learning, EvidenceBundleService evidence, GovernanceLedgerService ledger, TimeProvider? clock = null)
{
    private static readonly SemaphoreSlim AnalysisGate = new(1, 1);
    private readonly TimeProvider _clock = clock ?? TimeProvider.System;
    private const int MaxRuns = 8;
    internal const int MaxExperiments = 32;
    internal Func<string, DiagnosisInput, CancellationToken, Task<string?>> Worker { get; init; } = RunWorkerAsync;

    internal async Task<LearningProposal?> AnalyzeAsync(HarnessAnalysisRequest scope, IAgentRuntime runtime, CancellationToken ct)
    {
        if (!config.Learning.HarnessAnalyzerEnabled || config.Learning.HarnessAnalyzerDirectory is not { Length: > 0 } directory)
            throw Conflict();
        if (!await AnalysisGate.WaitAsync(0, ct))
            throw new HarnessDeploymentConflictException("A diagnosis is already in progress.");
        try
        {
            var (input, manifests) = await ResolveAsync(scope, runtime, ct);
            string? candidate;
            try
            {
                candidate = await Worker(directory, input, ct);
            }
            catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException)
            {
                throw new HarnessAnalyzerUnavailableException(ex);
            }
            var diagnosis = HarnessDiagnosis.Analyze(input);
            if (diagnosis is null && candidate is null)
                return null;
            if (diagnosis is null || candidate != Serialize(diagnosis.Candidate))
                throw Conflict();

            var lesson = Describe(input, manifests, diagnosis);
            return await learning.CreateHarnessChangeProposalAsync(new HarnessEvolutionProposalCreateRequest
            {
                ActorId = "operator:harness-analyzer", Component = HarnessEvolutionComponents.Skills,
                ChangeType = "read_recovery_lesson", ApplyMode = HarnessEvolutionApplyModes.SkillUpdate,
                Title = lesson.Cue, FailureMode = $"Repeated {diagnosis.Tool} {diagnosis.Outcome} in distinct turns.",
                ProposedChange = diagnosis.Guidance, PredictedImprovement = $"Pass {scope.ScenarioId} after loading the lesson.",
                FalsificationTests = [scope.ScenarioId], InvariantsToPreserve = ["Respect denials and approval requirements."],
                RequiresRegression = true, RegressionCategories = ["tools"], RollbackPlan = "Withdraw the managed lesson.",
                Candidate = diagnosis.Candidate, SourceSessionIds = [scope.SessionId]
            }, ct, runtime, lesson);
        }
        finally
        {
            AnalysisGate.Release();
        }
    }

    internal static async Task<string?> RunWorkerAsync(string directory, DiagnosisInput input, CancellationToken ct)
    {
        using var sandbox = new OfflineWorkerSandbox(directory, "OpenClaw.HarnessAnalyzer");
        var output = (await sandbox.RunAsync(JsonSerializer.Serialize(input, DiagnosisJson.Default.DiagnosisInput), ct)).Trim();
        return output == "null" ? null : output;
    }

    private static string Serialize(HarnessCandidateRequest candidate) =>
        JsonSerializer.Serialize(candidate, CoreJsonContext.Default.HarnessCandidateRequest);

    private async Task<(DiagnosisInput Input, HarnessEvidenceManifest[] Manifests)> ResolveAsync(
        HarnessAnalysisRequest scope, IAgentRuntime runtime, CancellationToken ct)
    {
        if (config.Learning is not { Enabled: true, HarnessAnalyzerEnabled: true, HarnessIdentityEnabled: true,
                HarnessEvolutionEnabled: true, HarnessEvidenceArchiveEnabled: true,
                HarnessCandidateEvaluation: { Id: { Length: > 0 } specId } spec } ||
            runtime.CurrentHarnessSnapshotId is not { } snapshotId || string.IsNullOrWhiteSpace(scope.SessionId) ||
            !spec.ScenarioIds.Contains(scope.ScenarioId, StringComparer.Ordinal) ||
            scope.RunIds is not { Length: >= 2 and <= MaxRuns } ||
            scope.RunIds.Any(id => !HarnessEvidenceArchiveStore.IsId(id)) ||
            scope.RunIds.Distinct(StringComparer.Ordinal).Count() != scope.RunIds.Length ||
            await validation.LoadSnapshotAsync(snapshotId, ct) is not { } snapshot)
            throw Conflict();

        var allowed = scope.RunIds.ToHashSet(StringComparer.Ordinal);
        var manifests = (await archive.ListAsync(ct)).Where(m => allowed.Contains(m.Id) && m.SessionId == scope.SessionId &&
            m.EvidenceComplete && m.HarnessSnapshotId == snapshotId).OrderBy(m => m.Id, StringComparer.Ordinal).ToArray();
        if (manifests.Length != allowed.Count || manifests.Select(m => m.TurnId).Distinct().Count() != manifests.Length ||
            manifests.Any(m => Expiry(m) <= _clock.GetUtcNow()))
            throw Conflict();

        var traces = new List<DiagnosisTrace>();
        foreach (var manifest in manifests)
        {
            var run = await archive.ReadAsync(manifest.Id, ct);
            if (run is null || run.Manifest.TraceSha256 != manifest.TraceSha256 || !run.Manifest.EvidenceComplete ||
                run.Manifest.HarnessSnapshotId != snapshotId || run.Manifest.SessionId != scope.SessionId ||
                run.Manifest.TurnId != manifest.TurnId || !run.Trace.Turns.Any(t => t.TurnId == manifest.TurnId &&
                    t.Status == HarnessTurnAttributionStatuses.Stable && t.HarnessSnapshotId == snapshotId &&
                    t.Evidence is { CancellationObserved: false }))
                throw Conflict();

            var events = new List<DiagnosisEvent>();
            var calls = run.Trace.History.Where(h => h.Turn.HarnessTurnId == manifest.TurnId)
                .SelectMany(h => h.Turn.ToolCalls ?? []).ToArray();
            foreach (var audit in run.Trace.ToolAudits.Where(a => a.TurnId == manifest.TurnId))
            {
                if (!HarnessDiagnosis.Supported(audit.ToolName))
                    continue;
                // A refused read is neither a recoverable failure nor a successful read.
                if (audit.ReportedOutcome == ToolReadReport.Denied || audit.Failed && calls.Any(c =>
                        c.HarnessInvocationId == audit.InvocationId && c.HarnessTurnId == manifest.TurnId &&
                        c.ToolName == audit.ToolName && c.ResultStatus == ToolResultStatuses.Blocked))
                    continue;
                if (events.Count >= 128 || audit.AuditOrdinal is null || audit.HarnessSnapshotId != snapshotId ||
                    !snapshot.Inputs.Any(i => i.Kind == HarnessSnapshotInputKinds.Tool && i.Name == audit.ToolName) ||
                    !calls.Any(c => c.HarnessInvocationId == audit.InvocationId && c.HarnessAuditOrdinal == audit.AuditOrdinal &&
                        c.HarnessTurnId == manifest.TurnId && c.HarnessSnapshotId == snapshotId && c.ToolName == audit.ToolName &&
                        c.ResultStatus == (audit.Failed ? ToolResultStatuses.Failed : ToolResultStatuses.Completed) &&
                        (c.FailureCode == ToolFailureCodes.Timeout) == audit.TimedOut))
                    throw Conflict();
                events.Add(new(audit.ToolName, audit.TimedOut ? "timeout" : audit.Failed ? "failure" :
                    audit.ReportedOutcome ?? "completed"));
            }
            traces.Add(new(traces.Count, events.ToArray()));
        }
        return (new(snapshotId, specId, scope.ScenarioId, traces.ToArray()), manifests);
    }

    private static DateTimeOffset Expiry(HarnessEvidenceManifest manifest)
    {
        var limit = manifest.CapturedAtUtc.AddDays(7);
        return limit < manifest.ExpiresAtUtc ? limit : manifest.ExpiresAtUtc;
    }

    private HarnessLesson Describe(DiagnosisInput input, HarnessEvidenceManifest[] manifests, ReadDiagnosis diagnosis)
    {
        var expires = manifests.Min(Expiry);
        if (expires <= _clock.GetUtcNow())
            throw Conflict();
        return new(diagnosis.Cue, diagnosis.Guidance, $"Only after {diagnosis.Tool} reports {diagnosis.Outcome}.",
            HarnessDiagnosis.Version, input.SnapshotId, config.Learning.HarnessCandidateEvaluation!.EvaluatorVersion!,
            input.ScenarioId, expires, "Reanalyze fresh independent turns, repeat comparison and obtain new review.",
            manifests.Select((m, i) => new HarnessLessonSource(m.Id, m.TraceSha256,
                diagnosis.Supporting.Contains(i), diagnosis.Contrary.Contains(i))).ToArray(),
            [], []);
    }

    internal static bool MatchesBase(HarnessComparisonReport report, HarnessLesson lesson, HarnessSnapshot? snapshot)
    {
        if (report.Recovery is not { } proof)
            return true;
        var row = report.Scenarios.Single(p => p.ScenarioId == proof.ScenarioId);
        return snapshot is not null && snapshot.Runtime == proof.Runtime && snapshot.Id == report.BaseSnapshotId &&
            lesson.ScenarioId == proof.ScenarioId && lesson.RuleVersion == HarnessDiagnosis.Version &&
            HarnessCandidateValidationService.ContainsInput(snapshot, HarnessSnapshotInputKinds.Setting, "llm.provider", "openai") &&
            HarnessCandidateValidationService.ContainsInput(snapshot, HarnessSnapshotInputKinds.Setting, "llm.model", row.Candidate.ActualModel!);
    }

    internal static HarnessLessonExperiment Summary(HarnessComparisonEnvelope signed, HarnessLesson lesson)
    {
        var report = signed.Report;
        var row = report.Scenarios.FirstOrDefault(s => s.ScenarioId == lesson.ScenarioId);
        var proof = report.Recovery;
        decimal? cost = proof?.Holdout?.CostUsd ?? 0;
        foreach (var pair in report.Scenarios)
            cost += pair.Baseline.CostUsd + pair.Candidate.CostUsd;
        return new(signed.Digest, HarnessRecoveryGate.Classify(report), report.Verdict, proof?.Runtime,
            row?.Candidate.ActualModel, proof?.Family, proof?.Tool, proof?.Fault, cost);
    }

    internal async Task VerifyAsync(LearningProposal proposal, HarnessApplyRequest approval,
        IAgentRuntime runtime, ECDsa verifier, CancellationToken ct)
    {
        var lesson = proposal.HarnessEvolution!.Lesson!;
        var candidate = proposal.HarnessEvolution.Candidate!;
        if (proposal.SourceSessionIds is not [{ } session] || lesson.Sources is null ||
            lesson.SupportingExperimentIds is not { Length: > 0 and <= 32 } ||
            !lesson.SupportingExperimentIds.Contains(approval.EvaluationDigest, StringComparer.Ordinal) ||
            lesson.ContraryExperimentIds is not { Length: 0 })
            throw Conflict();
        DiagnosisInput input;
        HarnessEvidenceManifest[] manifests;
        try
        {
            // Sources are kept until the lesson expires, so a missing one means that the archive is unavailable or damaged.
            if (_clock.GetUtcNow() < lesson.ExpiresAtUtc)
            {
                var retained = (await archive.ListAsync(ct)).Select(m => m.Id).ToHashSet(StringComparer.Ordinal);
                if (!lesson.Sources.All(source => retained.Contains(source.RunId)))
                    throw Unreadable();
            }
            (input, manifests) = await ResolveAsync(new(session, lesson.Sources.Select(m => m.RunId).ToArray(),
                lesson.ScenarioId), runtime, ct);
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or JsonException or UnauthorizedAccessException)
        {
            throw Unreadable();
        }
        var diagnosis = HarnessDiagnosis.Analyze(input) ?? throw Conflict();
        var expected = Describe(input, manifests, diagnosis) with
        {
            SupportingExperimentIds = lesson.SupportingExperimentIds, Experiments = lesson.Experiments
        };
        if (Serialize(diagnosis.Candidate) != Serialize(candidate.Payload) ||
            JsonSerializer.Serialize(lesson, CoreJsonContext.Default.HarnessLesson) !=
            JsonSerializer.Serialize(expected, CoreJsonContext.Default.HarnessLesson))
            throw Conflict();

        // Recompute from the complete set of signed imports. A retry after a partial import cannot hide a loss.
        // Operators can add bundles with this tag and append items. Only the signed report a bundle was created for counts.
        const int comparisonLimit = 5000;
        var bundles = await evidence.ListAsync(new()
        {
            LearningProposalId = proposal.Id, Tag = "harness_comparison", Limit = comparisonLimit
        }, ct);
        // The store returns the newest entries first without a continuation token. A full page may
        // hide an older signed loss, so suspend verification rather than apply or permanently retire.
        if (bundles.Count >= comparisonLimit)
            throw new HarnessDeploymentConflictException("The comparison evidence list may be incomplete.") { EvidenceUnreadable = true };

        var imports = bundles.Select(bundle => (Bundle: bundle, Signed: HarnessComparisonImport.StoredReports(bundle).FirstOrDefault(report =>
            bundle.Id == "evb_" + report.Digest &&
            HarnessComparison.Verify(report, proposal.Id, candidate, config.Learning.HarnessCandidateEvaluation!, verifier))))
            .Where(import => import.Signed is not null).ToArray();
        var snapshot = await validation.LoadSnapshotAsync(input.SnapshotId, ct);
        if (lesson.Experiments is not { Length: > 0 and <= MaxExperiments } || imports.Length != lesson.Experiments.Length ||
            lesson.SupportingExperimentIds.Distinct().Count() != lesson.SupportingExperimentIds.Length ||
            lesson.Experiments.Count(e => e.EvidenceClass == "sealed") != lesson.SupportingExperimentIds.Length)
            throw Conflict();
        foreach (var (bundle, report) in imports)
        {
            var signed = report!;
            if (!MatchesBase(signed.Report, lesson, snapshot) ||
                !lesson.Experiments.Contains(Summary(signed, lesson)) ||
                (signed.Report.Recovery?.Holdout is not null) != lesson.SupportingExperimentIds.Contains(signed.Digest) ||
                signed.Report.Recovery is not null && !HarnessRecoveryGate.Supports(signed.Report, lesson.ScenarioId) ||
                signed.Digest == approval.EvaluationDigest && signed.Report.Recovery?.Holdout is null)
                throw Conflict();
            if (signed.Report.Recovery?.Holdout is not null && (
                await ledger.GetAsync("gov_" + signed.Digest, ct) is not { Status: "active", Decision: "approved",
                    ActionType: "harness_comparison_import" } decision ||
                decision.EvidenceBundleId != bundle.Id || decision.LearningProposalId != proposal.Id))
                throw Conflict();
        }
    }

    internal Func<bool> Watch(HarnessLesson lesson, string applyLedgerId)
    {
        var decisions = lesson.SupportingExperimentIds.Select(d => "gov_" + d).Append(applyLedgerId)
            .ToHashSet(StringComparer.Ordinal);
        var revoked = false;
        ledger.Revoked += id =>
        {
            if (decisions.Contains(id))
                Volatile.Write(ref revoked, true);
        };
        return () => config.Learning.HarnessAnalyzerEnabled && !Volatile.Read(ref revoked) && _clock.GetUtcNow() < lesson.ExpiresAtUtc;
    }

    private static HarnessDeploymentConflictException Unreadable() =>
        new("The archived evidence for the lesson cannot be read.") { EvidenceUnreadable = true };

    private static HarnessDeploymentConflictException Conflict() =>
        new("Lesson requires complete, current, matching archive evidence and sealed recovery evidence without contrary experiments.");
}
