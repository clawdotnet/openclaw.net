using System.Security.Cryptography;
using System.Text.Json;
using OpenClaw.Agent;
using OpenClaw.Core.Abstractions;
using OpenClaw.Core.Features;
using OpenClaw.Core.Models;

namespace OpenClaw.Gateway;

internal static class HarnessComparisonImport
{
    private const string SignedReportTitle = "Signed evaluation report";
    private const string ImportActionType = "harness_comparison_import";
    private static readonly SemaphoreSlim ImportLock = new(1, 1);

    internal static IEnumerable<HarnessComparisonEnvelope> StoredReports(EvidenceBundle bundle)
    {
        foreach (var item in bundle.Items)
        {
            if (item is not { Kind: EvidenceItemKinds.TestResult, Title: SignedReportTitle, RedactedPayload: { } payload })
                continue;
            HarnessComparisonEnvelope? report;
            try
            {
                report = JsonSerializer.Deserialize(payload, CoreJsonContext.Default.HarnessComparisonEnvelope);
            }
            catch (JsonException)
            {
                continue;
            }
            if (report is not null)
                yield return report;
        }
    }

    /// <summary>Saves imported proposals without replacing a candidate while its signed report is being linked.</summary>
    internal static async Task<int> SaveProposalsAsync(ILearningProposalStore store, IEnumerable<LearningProposal> proposals,
        CancellationToken ct)
    {
        var saved = 0;
        await ImportLock.WaitAsync(ct);
        try
        {
            foreach (var proposal in proposals.Where(static proposal => !string.IsNullOrWhiteSpace(proposal.Id)))
            {
                await store.SaveProposalAsync(proposal, ct);
                saved++;
            }
        }
        finally
        {
            ImportLock.Release();
        }
        return saved;
    }

    internal static async Task<EvidenceBundle?> ImportAsync(string id, HarnessComparisonEnvelope envelope,
        LearningConfig config, LearningService learning, IAgentRuntime runtime, EvidenceBundleService evidence,
        GovernanceLedgerService ledger, string? actor, CancellationToken ct)
    {
        if (!config.Enabled || !config.HarnessEvolutionEnabled ||
            config.HarnessCandidateEvaluation is not { } spec || string.IsNullOrWhiteSpace(config.HarnessEvaluatorPublicKey))
            return null;

        using var verifier = ECDsa.Create();
        var key = Convert.FromBase64String(config.HarnessEvaluatorPublicKey);
        verifier.ImportSubjectPublicKeyInfo(key, out var read);
        if (read != key.Length || verifier.KeySize != 256)
            return null;

        await ImportLock.WaitAsync(ct);
        try
        {
            // Read under the lock so a proposal import cannot replace the candidate this report was verified against.
            var proposal = await learning.GetAsync(id, ct);
            if (proposal is not { Kind: LearningProposalKind.HarnessChange, HarnessEvolution.Candidate: { } candidate } ||
                proposal.Id != id || !HarnessComparison.Verify(envelope, id, candidate, spec, verifier))
                return null;

            if (await learning.RevalidateHarnessCandidateAsync(id, runtime, ct) is not { IsValid: true })
                return null;

            var bundleId = "evb_" + envelope.Digest;
            var ledgerId = "gov_" + envelope.Digest;
            // The ledger API accepts caller-supplied IDs, so an entry with this ID may belong to something else.
            var entry = await ledger.GetAsync(ledgerId, ct);
            if (entry is not null && (entry.LearningProposalId != id || entry.EvidenceBundleId != bundleId ||
                entry.Source != GovernanceLedgerSources.EvidenceReview || entry.ActionType != ImportActionType))
                return null;

            var report = envelope.Report;
            if (report.Recovery is not null && (proposal.HarnessEvolution.Lesson is not { } lesson ||
                !await learning.MatchesLessonAsync(report, lesson, ct)))
                return null;
            // Imports cannot be removed, and deployment needs every one of them. Refuse before anything is saved.
            if ((await learning.GetAsync(id, ct))?.HarnessEvolution?.Lesson?.Experiments is { } linked &&
                linked.Length >= HarnessLessonService.MaxExperiments && !linked.Any(e => e.Digest == envelope.Digest))
                throw new HarnessDeploymentConflictException(
                    $"This lesson already has {HarnessLessonService.MaxExperiments} experiments, the most a deployable lesson can have.");
            var summary = $"{HarnessRecoveryGate.Classify(report)} {report.Mode} comparison: {report.Verdict} ({report.Completion}).";
            var bundle = await evidence.GetAsync(bundleId, ct);
            if (bundle is not null)
            {
                // A caller-supplied evidence ID alone cannot authenticate a previous import.
                if (bundle.LearningProposalId != id || !StoredReports(bundle).Any(previous =>
                    previous.Digest == envelope.Digest && HarnessComparison.Verify(previous, id, candidate, spec, verifier)))
                    return null;
            }
            else
            {
                bundle = await evidence.CreateAsync(new EvidenceBundle
                {
                    Id = bundleId, LearningProposalId = id, ActorId = actor,
                    Title = "Harness comparison", Summary = summary, Tags = ["harness_comparison", report.Mode],
                    Items = [new EvidenceItem
                    {
                        Kind = EvidenceItemKinds.TestResult, Title = SignedReportTitle, Summary = summary,
                        RedactedPayload = JsonSerializer.Serialize(envelope, CoreJsonContext.Default.HarnessComparisonEnvelope)
                    }]
                }, ct);
            }

            // A retry after a failed ledger write completes the linkage without duplicating evidence.
            if (entry is null)
            {
                await ledger.CreateAsync(new GovernanceLedgerEntry
                {
                    Id = ledgerId, Source = GovernanceLedgerSources.EvidenceReview, Decision = GovernanceDecisions.Approved,
                    ActionType = ImportActionType, ActionSummary = "Import signed comparison evidence",
                    DecisionReason = summary, LearningProposalId = id, EvidenceBundleId = bundleId, ActorId = actor,
                    Tags = ["harness_comparison", report.Mode]
                }, ct);
            }
            if (proposal.HarnessEvolution.Lesson is not null)
                await learning.LinkLessonExperimentAsync(id, envelope, ct);
            return bundle;
        }
        finally
        {
            ImportLock.Release();
        }
    }
}
