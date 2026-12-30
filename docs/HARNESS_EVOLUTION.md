# Harness Evolution Proposals

The [optional analyzer](HARNESS_LESSONS.md) can propose a managed lesson from selected archived tool failures. Lessons require signed comparison evidence and expire automatically.

OpenClaw.NET can propose improvements to its own harness, but durable runtime behavior remains review-first.

A Harness Evolution Proposal is a `learning_proposal` with kind `harness_change`. It describes a possible change to policies, routing, memory retrieval, verification rules, context budgets, pulse behavior, tool governance, or related harness behavior. Operators approve or reject the proposal. Approval records a review decision. Runtime changes require a separate operator action.

Harness Evolution Proposals are designed for:

- maintainers
- operators
- CI and release preparation
- review-first harness changes
- future Harness Evolution Proposal workflows
- future Plan-Execute-Verify and regression review loops

They help answer:

- What failed or could improve?
- What component is affected?
- What change is proposed?
- What evidence supports the change?
- What invariants must stay true?
- What regression checks should run?
- How would an operator roll back the change?

## Proposal Shape

The harness-specific body includes:

- `component`: `memory`, `retrieval`, `skills`, `tools`, `approvals`, `verification`, `routing`, `prompt`, `model_profile`, `pulse`, `security`, `governance`, `context_budget`, `channel`, `sandbox`, or `unknown`
- `failureMode`
- `proposedChange`
- `predictedImprovement`
- `invariantsToPreserve`
- `falsificationTests`
- `evaluationPlan`
- `canaryPlan`
- `rollbackPlan`
- related Harness Contract, Evidence Bundle, Governance Ledger, regression report, runtime event, and session IDs
- `riskLevel`
- `applyMode`
- `requiresRegression`
- `regressionCategories`
- optional `candidate` with a typed edit and predictions

Example:

```json
{
  "kind": "harness_change",
  "harnessEvolution": {
    "component": "memory",
    "failureMode": "Pulse runs include too much session history",
    "proposedChange": "Use compact memory export for pulse context",
    "predictedImprovement": "Lower token use and reduce context overload",
    "invariantsToPreserve": [
      "Do not include secrets",
      "Do not auto-write memory",
      "Keep durable changes review-first"
    ],
    "falsificationTests": [
      "harness regression: memory",
      "pulse test: compact context under budget"
    ],
    "rollbackPlan": "Disable compact pulse context mode",
    "applyMode": "manual_only",
    "requiresRegression": true,
    "regressionCategories": ["memory"]
  }
}
```

## Review Flow

Harness Evolution Proposals use the existing Learning Proposal review queue:

- `GET /admin/learning/proposals?kind=harness_change`
- `GET /admin/learning/proposals/{id}`
- `POST /admin/learning/proposals/{id}/approve`
- `POST /admin/learning/proposals/{id}/reject`

Additional operator endpoints:

- `POST /admin/learning/proposals/harness-change`
- `POST /admin/learning/proposals/harness-change/detect`
- `GET /admin/learning/proposals/{id}/candidate-validation`

Creation and detection are gated by `Learning.HarnessEvolutionEnabled`. The default is `false`, so existing deployments do not expose harness-change proposal generation until an operator enables it. Listing and inspecting existing learning proposals remains available through the normal Learning Queue.

The detection endpoint is explicit. It scans recent warning/error runtime events, groups repeated signals, and creates review-first proposals only when an operator invokes it.

Approving any harness proposal, including `manual_only`, has these effects.

- marks the learning proposal approved
- records a Governance Ledger decision
- links the ledger entry back to the proposal
- does not mutate config, memory, skills, tools, routing, approvals, or provider behavior

Rejecting a proposal records the rejection and linked Governance Ledger decision.

## Typed Candidates

To accept typed candidates, enable `Learning.HarnessEvolutionEnabled` and [harness identity](HARNESS_IDENTITY.md). Configure `Learning.HarnessCandidateEvaluation` in the Gateway configuration with the operator's evaluation spec ID, evaluator version `1`, the corpus's lowercase SHA-256 digest, and its scenario IDs.

```json
{
  "id": "recall-v1",
  "evaluatorVersion": "1",
  "corpusSha256": "<64 lowercase hex characters>",
  "scenarioIds": ["note-budget", "recall-relevant-fact"]
}
```

Use the active snapshot ID from a recent operator trajectory export from the same Gateway. This example body goes to `POST /admin/learning/proposals/harness-change`.

```json
{
  "component": "memory",
  "proposedChange": "Reduce the maximum number of recalled notes to four.",
  "predictedImprovement": "The note budget scenario fits within the context budget.",
  "rollbackPlan": "Restore the previous recall note limit.",
  "falsificationTests": ["note-budget", "recall-relevant-fact"],
  "applyMode": "manual_only",
  "candidate": {
    "baseSnapshotId": "<active hs_ ID>",
    "evaluationSpecId": "recall-v1",
    "edits": [{ "applyMode": "config_patch", "component": "memory", "recall": { "maxNotes": 4 } }],
    "expectedTransitions": [{ "scenarioId": "note-budget", "baseline": "fail", "candidate": "pass" }],
    "atRiskScenarioIds": ["recall-relevant-fact"]
  }
}
```

The supported edits are:

- `config_patch` for `memory`, `retrieval`, or `context_budget`. Set `recall.maxNotes` (1–32), `recall.maxChars` (256–100,000), or both. Recall must already be enabled and the configured memory store must support note search.
- `skill_update` for `skills`. Supply `skill.name` as a lowercase slug and `skill.markdown` with matching `name` and a nonempty `description` in `SKILL.md` frontmatter, followed by the instructions. The skill must appear in the configured skill index. Workspace, plugin and other managed directories can claim the name even when their skills fail eligibility checks. The managed skill directory may contain only `SKILL.md` and OpenClaw.NET's learning metadata; reserved names and symlinks are rejected. Validation rejects common explicit resource references, including Markdown links, URLs, absolute paths, and paths beginning with `./` or `../`. A single word such as `/help` is treated as a command. This is a text check, not a guarantee that the prose has no external dependencies; operator review remains required. The size limit is the smaller of `Learning.MaxDraftChars` and 16,000 characters.

A proposal normally carries one edit. To combine one recall edit and one skill edit, set `isMultiComponent` to `true`. Each candidate requires at least one `pass` to `fail` or `fail` to `pass` prediction. Use scenario IDs from the configured manifest for both the predictions and the optional at-risk list.

The Gateway saves the canonical payload, its digest, and the evaluation spec digest with the proposal. The candidate-validation endpoint rechecks these bindings against the current Gateway and returns `isValid` with a list of issues. When updating a managed skill, its existing `SKILL.md` must be at most 64,000 characters, contain only `name` and `description` in its frontmatter, and still match the loaded skill name, description, and instructions. A skill with other frontmatter keys cannot be updated by a candidate. Reload the skill and create a candidate against the new snapshot if the file has changed. For legacy narrative proposals the endpoint returns HTTP 404. Validation checks the declared scenario manifest. Use the [comparison workflow](HARNESS_COMPARISON.md) to generate the manifest, evaluate predictions and import signed evidence. All proposals continue through manual review.

## Independent recall evaluation

Use the [sealed recall protocol](SEALED_RECALL.md) to pilot an ordinary memory limit edit and freeze one candidate before opening a private holdout. The evidence remains with the evaluator. Approval stays manual.

## Explicit deployment

Use a single Gateway with a private, persistent memory storage directory. Enable `Learning.Enabled`, `Learning.HarnessEvolutionEnabled`, `Learning.HarnessIdentityEnabled` and `Learning.HarnessApplyEnabled` (off by default). Configure the manifest and [pinned evaluator public key](HARNESS_COMPARISON.md). Keep the deployment directory outside served roots and agent-writable workspaces. On Windows restrict the directory ACL to the Gateway account.

1. Create a proposal whose outer `applyMode` and component match its single typed edit. Use `skill_update` for a text-only managed skill or `config_patch` for the two recall limits described above. Manual, multi-edit, high-risk, critical, policy, memory-write and auto-apply proposals cannot deploy.
2. For an [analyzer lesson](HARNESS_LESSONS.md#what-counts-as-evidence), use a sealed recovery report. For a manually authored skill, import a signed, improved comparison with every candidate check passing or compatible. A simulated skill test covers fixture behavior only. Review the instructions and the effective tool authority of agents that could load them. The Gateway requires tool approval in the active snapshot, no skill entry overrides and either an unclaimed target or a matching approved learning draft, ownership metadata and original hash.
   For a recall patch, run [sealed evaluation](SEALED_RECALL.md) and obtain the signed authorization with `harness recall-authorize`. Use the entire resulting JSON as the apply body. The Gateway checks the signature against the proposal ID, base, candidate, configured evaluation spec and sealed report digest. Ordinary comparisons and search results cannot authorize recall. The runtime uses a private copy of the recall settings, leaving the source configuration unchanged.
3. Review the candidate, then POST `/admin/learning/proposals/{id}/approve`. Within 24 hours POST `/admin/learning/proposals/{id}/apply` with the exact binding below for skills or the signed JSON for recall. Both calls require `admin.learning.mutate` and browser sessions require CSRF. The apply call is the deployment authorization and records the three identifiers in the Governance Ledger.

```json
{
  "baseSnapshotId": "<candidate.payload.baseSnapshotId>",
  "candidateDigest": "<candidate.payloadDigest>",
  "evaluationDigest": "<signed comparison digest>"
}
```

4. Check `proposal.harnessApplication.state` on the detail endpoint. `restart_required` means the version is staged. Drain in-flight turns and restart the Gateway with the same build and base within the review window. Before serving turns, startup checks the binding, source and signed evidence again. Only a successful reload and new runtime identity produce `applied` and `activatedSnapshotId`. If any check fails, the Gateway logs the reason and starts with the original harness. A staged version stays pending and can be cancelled. A previously applied version becomes `blocked`: resolve the reported conflict and restart to activate it again, or roll it back. A failed reload stops startup. If the journal itself is damaged, inaccessible or not private to the Gateway account, the Gateway logs an error, runs the original harness and refuses new deployments and rollbacks until the journal is repaired. Restart after the repair to restore an applied version.
5. POST `/admin/learning/proposals/{id}/rollback` with `{}` under the same scope and CSRF rules. An unactivated or blocked version is cancelled immediately, even if its proposal file is lost. For an active version, verify `rollback_restart_required`, drain and restart, then check `rolled_back` and `restoredSnapshotId`. A pending rollback finishes at restart even if the evaluation spec or evaluator key has changed. The review remains `approved`. Rollback has its own ledger decision, which records the optional `reason`, and is available after the review window. Roll back a deployment before rolling back the learning draft that owns its skill.

Only one version can be staged or active at a time. The private `<Memory.StoragePath>/harness-deployments` journal stores the before and after artifacts and the receipt in one atomic replacement. The Gateway overlays the approved version at startup and leaves source files intact. Ordinary skill reloads retain the pinned version. Rollback removes the overlay, preserving unrelated edits. Source conflicts require reconciliation. If another skill takes the deployed name, reloads keep the active set until that skill is removed. Repeating the same request returns its receipt. A rolled-back proposal, or one whose review window has passed, cannot be reapplied. Submit the candidate again to get a new proposal. Complete rollback before disabling the feature or upgrading the base. Keep the journal, proposals, private snapshots and evidence together when backing up.

## Risk And Validation

Risk defaults are conservative:

- `security`: critical
- `approvals`, `tools`, `sandbox`, `governance`, `unknown`: high
- `memory`, `retrieval`, `skills`, `verification`, `routing`, `prompt`, `model_profile`, `context_budget`, `channel`: medium
- `pulse`: low unless it affects notification or channel scope

Validation blocks missing components, missing proposed changes, unsupported apply modes, and auto-apply requests. Warnings surface missing rollback plans, missing falsification tests, vague predicted improvements, security/approval impact, and high-risk proposals without regression categories.

## Relationship To Other Harness Primitives

- Learning Proposals provide the review queue and approve/reject workflow.
- Harness Contracts describe intended governed work that may support a proposal.
- Evidence Bundles can link supporting evidence and untested areas.
- Governance Ledger records human review decisions.
- Harness Regression Suite supplies recommended checks before applying a proposal.
- Plan-Execute-Verify Mode can create contracts, evidence, and verification results that later support proposals.

## What This Does Not Do

- No silent self-modification by default.
- No automatic high-risk config mutation.
- No replacement for human review.
- No guarantee that every proposal is correct.
- No automatic regression run when a proposal is approved.
- No automatic rollback. Restoring a harness cannot undo previously sent messages, tool effects or data writes.
