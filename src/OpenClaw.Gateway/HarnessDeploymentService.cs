using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using OpenClaw.Agent;
using OpenClaw.Core.Features;
using OpenClaw.Core.Models;
using OpenClaw.Core.Observability;
using OpenClaw.Core.Skills;
using static OpenClaw.Core.Models.HarnessApplicationStates;

namespace OpenClaw.Gateway;

internal sealed class HarnessDeploymentConflictException(string message) : Exception(message)
{
    /// <summary>The evidence could not be read, which says nothing about whether it is still valid.</summary>
    internal bool EvidenceUnreadable { get; init; }
}

/// <summary>Persist operator intent separately from activation. Only cold startup installs a version.</summary>
internal sealed class HarnessDeploymentService(
    GatewayConfig config, LearningService learning, HarnessCandidateValidationService validation,
    EvidenceBundleService evidence, GovernanceLedgerService ledger, ILogger<HarnessDeploymentService>? logger = null,
    HarnessLessonService? lessons = null)
{
    private readonly HarnessDeploymentJournal _journal = new(config.Memory.StoragePath);
    private static readonly SemaphoreSlim Gate = new(1, 1);
    internal static readonly TimeSpan ReviewLifetime = TimeSpan.FromHours(24);
    // An applied lesson whose evidence could not be read at this startup. The original harness is running.
    private string? _suspendedId;

    internal GatewayConfig RuntimeConfig { get; } = config.Learning.HarnessApplyEnabled
        ? config.CopyForHarnessDeployment() : config;

    private bool Enabled => config.Learning is
        { Enabled: true, HarnessEvolutionEnabled: true, HarnessIdentityEnabled: true, HarnessApplyEnabled: true };

    internal async Task<LearningProposal> ChangeAsync(string id, HarnessApplyRequest? approval, bool rollback,
        IAgentRuntime runtime, string? actor, CancellationToken ct, string? reason = null)
    {
        if (!Enabled)
            throw new HarnessDeploymentConflictException("Harness deployment is disabled.");
        await Gate.WaitAsync(ct);
        try
        {
            using var lease = _journal.Lock();
            var versions = _journal.Read().ToArray();
            var current = versions.SingleOrDefault(v => v.ProposalId == id);
            if (rollback && current is not null && (current.Application.State != Applied || current.ProposalId == _suspendedId))
                return await CancelAsync(current, runtime, actor, reason, ct);

            var proposal = await ApprovedAsync(id, ct);
            if (current is not null)
            {
                if (!rollback && (current.Application.Approval != approval || current.Application.State is Reverting or RolledBack or Retired))
                    throw new HarnessDeploymentConflictException("A different deployment decision already exists.");
                if (rollback)
                {
                    var edit = BoundEdit(proposal, current.Application.Approval);
                    CheckActivated(edit, current, runtime);
                    if (await ReadSourceAsync(edit, ct) != current.Before)
                        throw new HarnessDeploymentConflictException("The underlying artifact changed. Resolve the conflict before rollback.");
                    var ledgerId = await RecordAsync(id, current.Application.Approval, actor, true, ct, reason);
                    current = current with { Application = current.Application with
                    {
                        State = Reverting, RestoredSnapshotId = null, RollbackLedgerId = ledgerId
                    }};
                    _journal.Commit(current);
                }
                return await learning.SaveApplicationAsync(proposal, current.Application, ct);
            }

            if (rollback || approval is null || proposal.HarnessApplication is not null ||
                versions.Any(v => v.Application.State is not (RolledBack or Retired)))
                throw new HarnessDeploymentConflictException("Expected one new deployment and no other active version.");

            var target = BoundEdit(proposal, approval);
            CheckReviewAge(proposal);
            await VerifyAsync(proposal, approval, runtime, ct);
            var before = await ReadSourceAsync(target, ct);
            if (proposal.HarnessEvolution!.Lesson is not null && before is not null)
                throw new HarnessDeploymentConflictException("Lessons require an unclaimed skill name.");
            var after = Materialize(target);
            if (runtime.CurrentHarnessSnapshotId != approval.BaseSnapshotId)
                throw new HarnessDeploymentConflictException("The active harness changed during validation.");
            var receipt = new HarnessApplication(Staged, approval, DateTimeOffset.UtcNow,
                await RecordAsync(id, approval, actor, false, ct),
                HarnessDeploymentJournal.Digest(before), HarnessDeploymentJournal.Digest(after));
            _journal.Commit(new(id, receipt, before, after));
            return await learning.SaveApplicationAsync(proposal, receipt, ct);
        }
        finally
        {
            Gate.Release();
        }
    }

    // Staged, blocked and suspended versions are not part of the running harness. The journal alone is enough to cancel one,
    // so a missing or damaged proposal cannot leave it open.
    private async Task<LearningProposal> CancelAsync(HarnessVersion version, IAgentRuntime runtime, string? actor,
        string? reason, CancellationToken ct)
    {
        var receipt = version.Application;
        if (receipt.State is Staged or Blocked or Applied)
        {
            receipt = receipt with
            {
                State = RolledBack, RestoredSnapshotId = runtime.CurrentHarnessSnapshotId,
                RollbackLedgerId = await RecordAsync(version.ProposalId, receipt.Approval, actor, true, ct, reason)
            };
            _journal.Commit(version with { Application = receipt });
        }
        return await learning.GetAsync(version.ProposalId, ct) is { } proposal
            ? await learning.SaveApplicationAsync(proposal, receipt, ct)
            : new LearningProposal
            {
                Id = version.ProposalId, Kind = LearningProposalKind.HarnessChange, Status = LearningProposalStatus.Approved,
                Summary = "The proposal file is unavailable. This state comes from the deployment journal.",
                HarnessApplication = receipt
            };
    }

    /// <summary>True if the journal holds this proposal, or cannot be read and the change request should report why.</summary>
    internal async Task<bool> MayHaveVersionAsync(string id, CancellationToken ct)
    {
        if (!_journal.Exists)
            return false;
        await Gate.WaitAsync(ct);
        try
        {
            using var lease = _journal.Lock();
            return _journal.Read().Any(v => v.ProposalId == id);
        }
        catch (Exception ex) when (IsJournalFault(ex))
        {
            return true;
        }
        finally
        {
            Gate.Release();
        }
    }

    private static bool IsJournalFault(Exception ex) => ex is IOException or UnauthorizedAccessException or InvalidDataException;

    /// <summary>
    /// True while a version is staged, active or awaiting rollback at the next startup. False if the journal cannot be
    /// read, because activation then keeps the original harness.
    /// </summary>
    internal bool HasOpenVersion()
    {
        if (!_journal.Exists)
            return false;
        try
        {
            using var lease = _journal.Lock();
            return _journal.Read().Any(v => v.Application.State is not (RolledBack or Retired));
        }
        catch (Exception ex) when (IsJournalFault(ex))
        {
            return false;
        }
    }

    // Executed before accepting turns. A failed check or unreadable journal keeps the original harness running.
    // A failed reload aborts startup because the runtime may be partly changed.
    internal async Task ActivateAsync(IAgentRuntime runtime, CancellationToken ct)
    {
        if (!_journal.Exists)
            return;

        FileStream? opened = null;
        HarnessVersion[] versions;
        try
        {
            opened = _journal.Lock();
            versions = _journal.Read().ToArray();
        }
        catch (Exception ex) when (IsJournalFault(ex))
        {
            opened?.Dispose();
            logger?.LogError(ex, "The harness deployment journal cannot be read. Running the original harness. Deployments are refused until it is repaired.");
            return;
        }

        using var lease = opened;
        foreach (var finished in versions.Where(v => v.Application.State is RolledBack or Retired))
        {
            if (await learning.GetAsync(finished.ProposalId, ct) is { } old && old.HarnessApplication != finished.Application)
                await learning.SaveApplicationAsync(old, finished.Application, ct);
        }
        if (versions.SingleOrDefault(v => v.Application.State is not (RolledBack or Retired)) is not { } version)
            return;
        if (!Enabled)
            throw new HarnessDeploymentConflictException("Roll back the staged or active deployment before disabling harness application.");

        var receipt = version.Application;
        if (receipt.State == Reverting)
        {
            await FinishRollbackAsync(version, runtime, ct);
            return;
        }

        // Without the analyzer the lesson cannot be verified, and retiring it would be permanent.
        if (receipt.State == Applied && (lessons is null || !config.Learning.HarnessAnalyzerEnabled) &&
            await learning.GetAsync(version.ProposalId, ct) is { HarnessEvolution.Lesson: { } applied } &&
            applied.ExpiresAtUtc > DateTimeOffset.UtcNow)
            throw new HarnessDeploymentConflictException("Roll back the applied lesson before disabling harness analysis.");

        LearningProposal? proposal = null;
        HarnessCandidateEdit edit;
        Func<bool>? lessonIsValid = null;
        try
        {
            proposal = await ApprovedAsync(version.ProposalId, ct);
            edit = BoundEdit(proposal, receipt.Approval);
            if (receipt.State is not (Staged or Applied or Blocked))
                throw new HarnessDeploymentConflictException("Invalid deployment state.");
            if (proposal.HarnessEvolution!.Lesson is { } lesson)
            {
                if (receipt.State == Blocked)
                    throw new HarnessDeploymentConflictException("A lesson that failed verification cannot be restored.");
                lessonIsValid = lessons?.Watch(lesson, receipt.ApplyLedgerId);
            }
            if (receipt.State == Staged)
                CheckReviewAge(proposal);
            await CheckDecisionAsync(proposal.Id, receipt.ApplyLedgerId, receipt.Approval, false, ct);
            await VerifyAsync(proposal, receipt.Approval, runtime, ct);
            await CheckSourceAsync(edit, version, ct);
        }
        catch (HarnessDeploymentConflictException ex)
        {
            // No mutation has started. Keep the original runtime available for cancellation or rollback.
            if (receipt.State == Staged)
                logger?.LogWarning("Harness application blocked for {ProposalId}: {Reason}", version.ProposalId, ex.Message);
            else
                logger?.LogError("Harness version {ProposalId} could not be verified in state {State}. Running the original harness: {Reason}",
                    version.ProposalId, receipt.State, ex.Message);
            // Do not record a final state for evidence that may be readable at the next startup.
            if (ex.EvidenceUnreadable && receipt.State == Applied)
                _suspendedId = version.ProposalId;
            else if (receipt.State is Applied or Blocked && proposal is not null && await CanRetireLessonAsync(proposal, version, runtime, ct))
            {
                receipt = receipt with { State = Retired, RestoredSnapshotId = runtime.CurrentHarnessSnapshotId };
                _journal.Commit(version with { Application = receipt });
            }
            else if (receipt.State == Applied)
            {
                receipt = receipt with { State = Blocked };
                _journal.Commit(version with { Application = receipt });
            }
            if (proposal is not null)
                await learning.SaveApplicationAsync(proposal, receipt, ct);
            return;
        }

        config.Skills.LessonIsValid = lessonIsValid;
        Install(edit);
        await runtime.ReloadSkillsAsync(ct);
        CheckActivated(edit, version, runtime);
        if (runtime.CurrentHarnessSnapshotId == receipt.Approval.BaseSnapshotId)
            throw new HarnessDeploymentConflictException("No new runtime identity after activation.");
        receipt = receipt with { State = Applied, ActivatedSnapshotId = runtime.CurrentHarnessSnapshotId };
        if (receipt != version.Application)
            _journal.Commit(version with { Application = receipt });
        await learning.SaveApplicationAsync(proposal, receipt, ct);
    }

    // The overlay is already gone after a restart. Finishing depends only on the journal, the rollback decision and the
    // restored harness, so a later change to the evaluation spec or proposal cannot leave the rollback open.
    private async Task FinishRollbackAsync(HarnessVersion version, IAgentRuntime runtime, CancellationToken ct)
    {
        var receipt = version.Application;
        try
        {
            await CheckDecisionAsync(version.ProposalId, receipt.RollbackLedgerId, receipt.Approval, true, ct);
            CheckRestored(version, runtime);
            receipt = receipt with { State = RolledBack, RestoredSnapshotId = runtime.CurrentHarnessSnapshotId };
            _journal.Commit(version with { Application = receipt });
        }
        catch (HarnessDeploymentConflictException ex)
        {
            logger?.LogError("Harness rollback {ProposalId} could not be verified. The original harness is running: {Reason}",
                version.ProposalId, ex.Message);
        }
        if (await learning.GetAsync(version.ProposalId, ct) is { } proposal)
            await learning.SaveApplicationAsync(proposal, receipt, ct);
    }

    // Never restore a lesson after its evidence, authority, base or lifetime has lapsed.
    private async Task<bool> CanRetireLessonAsync(LearningProposal proposal, HarnessVersion version, IAgentRuntime runtime, CancellationToken ct)
    {
        if (proposal.HarnessEvolution is not { Lesson: not null, Candidate.Payload.Edits: [{ } edit] })
            return false;
        try
        {
            await CheckSourceAsync(edit, version, ct);
            CheckRestored(version, runtime);
            return true;
        }
        catch (HarnessDeploymentConflictException)
        {
            return false;
        }
    }

    private async Task CheckSourceAsync(HarnessCandidateEdit edit, HarnessVersion version, CancellationToken ct)
    {
        if (await ReadSourceAsync(edit, ct) != version.Before || Materialize(edit) != version.After)
            throw new HarnessDeploymentConflictException("The deployment source or candidate changed.");
    }

    private async Task<LearningProposal> ApprovedAsync(string id, CancellationToken ct)
    {
        var proposal = await learning.GetAsync(id, ct);
        if (proposal is not { Kind: LearningProposalKind.HarnessChange, Status: LearningProposalStatus.Approved,
            HarnessEvolution: { IsAutoApplicable: false, Candidate: not null } } || proposal.Id != id)
            throw new HarnessDeploymentConflictException("An approved typed harness change is required.");
        return proposal;
    }

    private static void CheckReviewAge(LearningProposal proposal)
    {
        var now = DateTimeOffset.UtcNow;
        if (proposal.ReviewedAtUtc is not { } reviewed || reviewed > now || now - reviewed > ReviewLifetime)
            throw new HarnessDeploymentConflictException("Review is missing or expired. A new proposal is required.");
    }

    private HarnessCandidateEdit BoundEdit(LearningProposal proposal, HarnessApplyRequest approval)
    {
        var harness = proposal.HarnessEvolution!;
        var candidate = harness.Candidate!;
        if (HarnessCandidateValidator.Validate(candidate.Payload, config.Learning.HarnessCandidateEvaluation).Candidate is not { } canonical ||
            canonical.PayloadDigest != candidate.PayloadDigest || canonical.Payload.Edits is not [{ } edit] || edit.ApplyMode != harness.ApplyMode ||
            edit.Component != harness.Component || harness.ApplyMode is not (HarnessEvolutionApplyModes.SkillUpdate or HarnessEvolutionApplyModes.ConfigPatch) ||
            edit.Skill is not null && approval.RecallAcceptanceSignature is not null ||
            proposal.RiskLevel is "high" or "critical" || harness.RiskLevel is "high" or "critical" ||
            candidate.PayloadDigest != approval.CandidateDigest || candidate.Payload.BaseSnapshotId != approval.BaseSnapshotId ||
            approval.EvaluationDigest is not { Length: 64 } || !approval.EvaluationDigest.All(char.IsAsciiHexDigitLower))
            throw new HarnessDeploymentConflictException("Deployment scope or approval binding does not match the proposal.");
        return edit;
    }

    private async Task VerifyAsync(LearningProposal proposal, HarnessApplyRequest approval, IAgentRuntime runtime, CancellationToken ct)
    {
        var candidate = proposal.HarnessEvolution!.Candidate!;
        if (!(await validation.RevalidateAsync(candidate, runtime, ct)).IsValid ||
            config.Learning.HarnessCandidateEvaluation is not { } spec ||
            string.IsNullOrWhiteSpace(config.Learning.HarnessEvaluatorPublicKey))
            throw new HarnessDeploymentConflictException("Candidate, evaluator or active base cannot be verified.");

        using var key = ECDsa.Create();
        try
        {
            var bytes = Convert.FromBase64String(config.Learning.HarnessEvaluatorPublicKey);
            key.ImportSubjectPublicKeyInfo(bytes, out var read);
            if (read != bytes.Length || key.KeySize != 256)
                throw new HarnessDeploymentConflictException("Invalid evaluator key.");
        }
        catch (Exception ex) when (ex is FormatException or CryptographicException)
        {
            throw new HarnessDeploymentConflictException("Invalid evaluator key.");
        }

        if (candidate.Payload.Edits is [{ Recall: not null }])
        {
            if (!HarnessRecallAcceptance.Verify(proposal.Id, candidate, approval, key))
                throw new HarnessDeploymentConflictException("A signed, accepted sealed evaluation is required.");
            return;
        }

        if (proposal.HarnessEvolution.Lesson is not null)
        {
            if (lessons is null)
                throw new HarnessDeploymentConflictException("Lesson verification is disabled.");
            await lessons.VerifyAsync(proposal, approval, runtime, key, ct);
        }
        else if (candidate.Payload.Edits[0].Skill!.Name.StartsWith(Diagnosis.HarnessDiagnosis.Prefix, StringComparison.Ordinal))
            throw new HarnessDeploymentConflictException("Missing managed lesson evidence.");

        var snapshot = await validation.LoadSnapshotAsync(approval.BaseSnapshotId, ct);
        if (snapshot is null || !HarnessCandidateValidationService.ContainsInput(snapshot,
                HarnessSnapshotInputKinds.Setting, "runtime.require_tool_approval", "true"))
            throw new HarnessDeploymentConflictException("Managed instructions require verified tool approval.");

        var bundle = await evidence.GetAsync("evb_" + approval.EvaluationDigest, ct);
        if (bundle is null || bundle.LearningProposalId != proposal.Id || !HarnessComparisonImport.StoredReports(bundle).Any(envelope =>
            envelope.Digest == approval.EvaluationDigest && HarnessComparison.Verify(envelope, proposal.Id, candidate, spec, key) &&
            envelope.Report.Verdict == "improved" &&
            envelope.Report.Scenarios.All(pair => pair.Candidate.Outcome is "pass" or "compatible")) ||
            await ledger.GetAsync("gov_" + approval.EvaluationDigest, ct) is not
                { ActionType: "harness_comparison_import", Status: "active", Decision: "approved" } import ||
            import.EvidenceBundleId != bundle.Id || import.LearningProposalId != proposal.Id)
            throw new HarnessDeploymentConflictException("An imported, signed, improved skill comparison is required.");
    }

    private async Task<string> RecordAsync(string id, HarnessApplyRequest approval, string? actor, bool rollback, CancellationToken ct, string? reason = null)
    {
        var action = rollback ? "harness_rollback" : "harness_apply";
        var decisionId = "gov_" + HarnessDeploymentJournal.Digest($"{action}\n{id}\n{approval.CandidateDigest}\n{approval.EvaluationDigest}");
        if (await ledger.GetAsync(decisionId, ct) is null)
        {
            var fields = new Dictionary<string, string>
            {
                ["baseSnapshotId"] = approval.BaseSnapshotId, ["candidateDigest"] = approval.CandidateDigest,
                ["evaluationDigest"] = approval.EvaluationDigest
            };
            if (!string.IsNullOrWhiteSpace(reason))
                fields["reason"] = reason.Trim();
            await ledger.CreateAsync(new GovernanceLedgerEntry
            {
                Id = decisionId, Source = GovernanceLedgerSources.LearningProposal, Decision = GovernanceDecisions.Approved,
                ActionType = action, ActionSummary = rollback ? "Authorize harness rollback" : "Authorize harness application",
                Scope = GovernanceScopes.Once, LearningProposalId = id, ActorId = actor,
                Metadata = new GovernanceLedgerMetadata
                {
                    CreatedBy = "admin.learning",
                    Properties = fields
                }
            }, ct);
        }
        await CheckDecisionAsync(id, decisionId, approval, rollback, ct);
        return decisionId;
    }

    private async Task CheckDecisionAsync(string id, string? ledgerId, HarnessApplyRequest approval, bool rollback, CancellationToken ct)
    {
        if (ledgerId is null || await ledger.GetAsync(ledgerId, ct) is not
                { Decision: "approved", Status: "active", Metadata.Properties: { } fields } decision ||
            decision.ActionType != (rollback ? "harness_rollback" : "harness_apply") ||
            decision.LearningProposalId != id || decision.ExpiresAtUtc <= DateTimeOffset.UtcNow ||
            fields.GetValueOrDefault("baseSnapshotId") != approval.BaseSnapshotId ||
            fields.GetValueOrDefault("candidateDigest") != approval.CandidateDigest ||
            fields.GetValueOrDefault("evaluationDigest") != approval.EvaluationDigest)
            throw new HarnessDeploymentConflictException("The deployment decision cannot be verified.");
    }

    private string SkillPath(string name) => Path.Join(Path.GetFullPath(
        SkillLoader.ResolveManagedRoot(config.Skills.Load, NullLogger.Instance) ??
            throw new HarnessDeploymentConflictException("Managed root unavailable.")), name);

    private async Task<string?> ReadSourceAsync(HarnessCandidateEdit edit, CancellationToken ct)
    {
        if (edit.Recall is not null)
            return RecallJson(config.Memory.Recall);
        var name = edit.Skill!.Name;
        var directory = SkillPath(name);
        if (config.Skills.Entries.ContainsKey(name) || new DirectoryInfo(directory).LinkTarget is not null ||
            new DirectoryInfo(Path.GetDirectoryName(directory)!).LinkTarget is not null || File.Exists(directory))
            throw new HarnessDeploymentConflictException("Managed skills with overrides or links require manual deployment.");
        if (!Directory.Exists(directory))
            return null;

        string text, metadata;
        ManagedLearningSkillMetadata? stored;
        try
        {
            var files = new DirectoryInfo(directory).GetFileSystemInfos();
            if (files.Length != 2 || files.Any(f => f is not FileInfo file || file.LinkTarget is not null ||
                file.Length > 128_000 || file.Name is not ("SKILL.md" or ".openclaw-learning.json")))
                throw new HarnessDeploymentConflictException("Target must be an exclusively learning-managed text skill.");
            text = await File.ReadAllTextAsync(Path.Join(directory, "SKILL.md"), ct);
            metadata = await File.ReadAllTextAsync(Path.Join(directory, ".openclaw-learning.json"), ct);
            stored = JsonSerializer.Deserialize(metadata, CoreJsonContext.Default.ManagedLearningSkillMetadata);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            // Startup handles a conflict by running the original harness. Any other exception would stop the Gateway.
            throw new HarnessDeploymentConflictException("The existing skill files are damaged or cannot be read.");
        }
        if (stored is not
                { ManagedByLearning: true, CreatedByProposalId: { Length: > 0 } owner } info ||
            await learning.GetAsync(owner, ct) is not { Kind: LearningProposalKind.SkillDraft, Status: LearningProposalStatus.Approved } draft ||
            draft.Id != owner || draft.ManagedSkillPath != directory || info.SkillName != draft.SkillName ||
            info.OriginalDraftHash != LearningService.ComputeDraftHash(text) || draft.DraftContentHash != info.OriginalDraftHash ||
            !HarnessCandidateValidator.HasTextOnlyFrontmatter(text))
            throw new HarnessDeploymentConflictException("Existing skill ownership or content changed.");
        return metadata + "\n" + text;
    }

    private static string RecallJson(MemoryRecallConfig recall) =>
        JsonSerializer.Serialize(recall, CoreJsonContext.Default.MemoryRecallConfig);

    private string Materialize(HarnessCandidateEdit edit)
    {
        if (edit.Recall is not { } patch)
            return edit.Skill!.Markdown;
        return RecallJson(new MemoryRecallConfig
        {
            Enabled = config.Memory.Recall.Enabled,
            MaxNotes = patch.MaxNotes ?? config.Memory.Recall.MaxNotes,
            MaxChars = patch.MaxChars ?? config.Memory.Recall.MaxChars
        });
    }

    private void Install(HarnessCandidateEdit edit)
    {
        if (edit.Recall is { } patch)
        {
            var recall = RuntimeConfig.Memory.Recall;
            recall.MaxNotes = patch.MaxNotes ?? recall.MaxNotes;
            recall.MaxChars = patch.MaxChars ?? recall.MaxChars;
            return;
        }
        var skill = edit.Skill!;
        config.Skills.DeployedSkill = SkillLoader.PreviewTextManagedSkill(skill.Markdown, SkillPath(skill.Name),
            config.Skills, NullLogger.Instance) ?? throw new HarnessDeploymentConflictException("Cannot install managed skill.");
    }

    private void CheckActivated(HarnessCandidateEdit edit, HarnessVersion version, IAgentRuntime runtime)
    {
        if (edit.Recall is not null)
        {
            if (!HarnessSnapshotBuilder.IsWellFormedId(runtime.CurrentHarnessSnapshotId) ||
                RecallJson(RuntimeConfig.Memory.Recall) != version.After)
                throw new HarnessDeploymentConflictException("The active recall settings do not match the deployment.");
            return;
        }
        if (!HarnessSnapshotBuilder.IsWellFormedId(runtime.CurrentHarnessSnapshotId) ||
            config.Skills.DeployedSkill is not { } deployed || deployed.Name != edit.Skill!.Name ||
            (!runtime.LoadedSkills.Contains(deployed) &&
             !(version.Application.State == Applied && config.Skills.InactiveLesson() == deployed &&
               !runtime.LoadedSkills.Any(s => s.Name == deployed.Name))) || version.After != edit.Skill.Markdown)
            throw new HarnessDeploymentConflictException("The deployed skill is no longer active.");
    }

    private void CheckRestored(HarnessVersion version, IAgentRuntime runtime)
    {
        // The journal stores either recall settings as a JSON object or skill Markdown, which starts with frontmatter.
        if (version.After.StartsWith('{'))
        {
            if (!HarnessSnapshotBuilder.IsWellFormedId(runtime.CurrentHarnessSnapshotId) ||
                RecallJson(RuntimeConfig.Memory.Recall) != version.Before)
                throw new HarnessDeploymentConflictException("The active recall settings do not match the deployment.");
            return;
        }
        var name = SkillLoader.ParseSkillContent(version.After, "", SkillSource.Managed, discoverAttachments: false)?.Name ??
            throw new HarnessDeploymentConflictException("The journaled skill cannot be identified.");
        var skill = runtime.LoadedSkills.SingleOrDefault(s => string.Equals(s.Name, name, StringComparison.OrdinalIgnoreCase));
        if (!HarnessSnapshotBuilder.IsWellFormedId(runtime.CurrentHarnessSnapshotId) ||
            (version.Before is null ? skill is not null : skill is null || skill.Source != SkillSource.Managed ||
                skill.Location != SkillPath(name)))
            throw new HarnessDeploymentConflictException("The restored skill identity cannot be verified.");
    }
}
