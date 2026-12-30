# Diagnosing repeated read failures

The optional analyzer proposes one text-only managed skill for a repeated failure. It runs on operator request, makes no model calls and has no authority to approve or deploy changes. It leaves `MEMORY.md` and the treatment of untrusted data unchanged.

## Enable the analyzer

Publish the standalone .NET 10 worker to a dedicated, operator-controlled directory outside the workspace, archive, web roots and evaluator. Keep the distribution read-only to the Gateway and agents. For example, on Apple silicon run

```sh
dotnet publish eng/OpenClaw.HarnessAnalyzer -c Release -r osx-arm64 --self-contained -o /opt/openclaw/analyzer
```

Use the host RID on Linux. Isolation requires macOS `/usr/bin/sandbox-exec` or Linux `/usr/bin/bwrap` with namespace isolation available. The separate worker uses the JIT even with a NativeAOT Gateway. Never put evaluator binaries, credentials or unrelated files in the distribution.

In `OpenClaw:Learning`, enable `Enabled`, `HarnessIdentityEnabled`, `HarnessEvidenceArchiveEnabled`, `HarnessEvolutionEnabled` and `HarnessAnalyzerEnabled`. Set `HarnessAnalyzerDirectory` to the absolute publish directory. Install the [comparison manifest](HARNESS_COMPARISON.md) as `HarnessCandidateEvaluation` before capturing the base. Leave `HarnessApplyEnabled` off for proposal-only use.

When upgrading to diagnosis rule `read-recovery-v2`, republish the analyzer with the Gateway. Previous rule versions fail eligibility checks at deployment and startup. Reanalyze affected sources and review fresh proposals before applying them. The separate recovery evaluator retains its existing grader version.

## Select observations

Choose two to eight run IDs from `GET /admin/harness/archive`. Use different complete, stable, uncancelled root turns in one session on the current snapshot. Use a scenario from the manifest that can falsify the proposed improvement. POST to `/admin/harness/archive/analyze` with the following body, substituting actual IDs.

```json
{
  "sessionId": "support-session",
  "runIds": ["11111111111111111111111111111111", "22222222222222222222222222222222"],
  "scenarioId": "read-recovery"
}
```

The operator needs both `admin.trajectory.export` and `admin.learning.mutate`. Browser sessions require CSRF. The Gateway resolves IDs against the private archive index, checks trace digests and matches audits to recorded calls. The worker receives the base, spec and scenario identifiers plus turn, audit and model call ordinals, turn-local operation numbers, allow-listed tool names, outcomes and coverage. It receives no archive paths, transcript, tool arguments or results, feedback, credentials or sealed cases. Startup probes must fail to read private, sealed-result and oracle markers and fail to open an outbound route. The Gateway independently reproduces the expected candidate and runs normal candidate validation.

The rule looks for timeouts or failures of the same tool in at least two turns. It covers `read_file`, `web_fetch`, `web_search` and `load_skill`. Retries in a single turn count once. A read that returns an error as text, such as a missing file or a web timeout, counts as a failure or timeout. A turn supports a pattern while any matching fault remains unresolved. It counts as contrary evidence only if all matching faults in that turn have a [linked recovery](HARNESS_EVIDENCE_ARCHIVE.md#compare-read-timelines). A standalone success is context only. Denials cannot trigger a proposal or justify broader access. HTTP 204 means no repeated pattern. Otherwise inspect the returned proposal's status and `harnessEvolution.lesson`. The queue suppresses duplicates, including recent rejections. Check scope, completeness, age and snapshot identity on HTTP 409.

## Review and withdraw

1. Inspect the cue, guidance, applicability, version constraints, source flags and digests. Reject a misleading diagnosis. Repeated failures alone do not establish that the guidance helps.
2. Pin `HarnessEvaluatorPublicKey` and [compare and import](HARNESS_COMPARISON.md) the exact candidate. Check the evidence class in the review queue before approving. A fixture result, including a live check that only loads a skill, cannot qualify a lesson for application.
3. Follow [explicit deployment](HARNESS_EVOLUTION.md#explicit-deployment) for an unclaimed skill name with tool approval enabled. Approval alone changes no runtime behavior. Staging and startup check the evidence against the archived turns, candidate, evaluator and active ledger decisions.
4. To withdraw, use normal rollback or POST `/admin/governance/ledger/{id}/revoke` for the apply decision or a supporting comparison decision. In the single Gateway process, revocation or expiry removes the skill on the next selection and refreshes the harness identity. This cannot undo guidance already sent to a model. On restart, a previously applied lesson that has lost eligibility is recorded as `retired` when the original base is verified. Otherwise it is recorded as `blocked` and can be rolled back. Neither state reactivates the lesson. Three cases leave an unexpired lesson `applied`:
   - If the archived source turns are missing or cannot be read, the Gateway logs an error and runs the original harness. Restore the archive and restart to resume the lesson, or roll it back.
   - If 5,000 or more comparison bundles match the proposal, the Gateway cannot confirm that it saw every signed result. It runs the original harness without retiring the lesson. Review the complete evidence set before retrying; never discard a contrary report to make the lesson eligible.
   - If `HarnessAnalyzerEnabled` is off, the Gateway refuses to start. Turn it on again, then roll back the lesson and restart before disabling it.
5. A lesson expires at the earlier of the first source's seven-day limit or the earliest archive expiry. Reanalyze fresh observations, obtain new signed evidence and review again. A retired, rolled-back or lapsed lesson does not block its replacement. There is no automatic renewal.

## What counts as evidence

Follow the [read recovery experiment](HARNESS_RECOVERY.md) to obtain behavioral and sealed reports.

| Class | Meaning | Application |
|---|---|---|
| Fixture | Legacy comparisons, simulations and live tests without measured read recovery | Review only. A regressed or invalid result does not block deployment, so check the verdict before approving. |
| Behavioral | Signed observation of a real model interacting with an isolated read fixture | Search only. A contrary result blocks deployment. |
| Sealed | Signed recovery comparison with a matching frozen search digest and independent holdout acceptance | Eligible for separate operator application, subject to all deployment checks |

Use the sealed envelope digest in the application request. The Gateway independently verifies the report at import, staging and startup. The named scenario must change from failure to success, with observed use of the lesson, a failed read followed by recovery, and no failing candidate rows. Only the native OpenAI lane with a matching pinned model ID and a `read_file` or `web_fetch` timeout or failure is eligible. Other combinations remain review-only. A lesson accepts at most 32 imported experiments. Support requires an accepted holdout with at least five distinct trigger wins and four control families. The evaluator is trusted to measure the interaction and protect the private corpus. Counts alone provide no population-level guarantee.

Earlier reports remain readable. Previously staged lessons without qualifying evidence stay inactive on restart. Cancel them through rollback. Previously applied lessons that fail revalidation retire on restart after the original base is checked. Reanalyze fresh turns and review a new proposal for deployment. Ordinary manual skill comparisons and sealed note recall retain their existing rules.
