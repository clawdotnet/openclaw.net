# Harness Evolution Proposals

OpenClaw.NET can propose improvements to its own harness, but durable runtime behavior remains review-first.

A Harness Evolution Proposal is a `learning_proposal` with kind `harness_change`. It describes a possible change to policies, routing, memory retrieval, verification rules, context budgets, pulse behavior, tool governance, or related harness behavior. Operators approve or reject the proposal. Approval records acceptance for manual application; it does not silently mutate runtime configuration.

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

Approving a `manual_only` proposal:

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
- No automatic rollback.
