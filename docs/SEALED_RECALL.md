# Sealed note recall experiment

The operator compares a manually authored change from three recalled notes to one. Both the native agent and the Microsoft Agent Framework (MAF) adapter run real turns over independent file-backed stores. The experiment measures whether required facts reach the model, which forbidden information crosses that boundary, whether the executor honors denial, and how many bytes of message text the provider sees. The provider is a deterministic observer with no credentials. An accepted result applies only to context selection on this corpus. It supplies no evidence of live-model answer quality.

## First search pilot

The checked-in candidate reduced the maximum recalled notes from three to one, with a 2,000-character limit in both arms. Each lane ran eight search tasks twice with arm order reversed on the second repetition.

| Runtime | Baseline checks passed | Candidate checks passed | Baseline input bytes | Candidate input bytes |
|---|---:|---:|---:|---:|
| Native | 10/16 | 16/16 | 20,082 | 18,276 |
| MAF | 10/16 | 16/16 | 7,986 | 6,180 |

The three predicted fixes were observed in both lanes on both repeats. Total message bytes fell 12.9% across 72 offline provider requests. No repeat spread was observed. This selected two repetitions and a 5% minimum saving. The pilot measures context delivery on the search set only. The lanes construct different message lists, so compare each lane to its own baseline.

| Holdout SHA-256 | Attempts |
|---|---:|
| `9c3cfbfc63fb7146abc1bb7b9dd42caa794f7f4330a932989b9ec5a67025537c` | 1 |

## Prepare the evaluator

Use a dedicated operator account with a private home outside every repository, agent-accessible directory and served root. Protect the home and attempt ledger from deletion or substitution. The evaluator, worker build and operating system are trusted. The scenario inputs and typed recall edits are data only. Freeze the same evaluator build, worker distribution, baseline and proposal for all phases.

Publish the optional self-contained JIT worker separately. The CLI can be NativeAOT. This example uses macOS arm64 with `/usr/bin/sandbox-exec`. The Linux path requires `/usr/bin/bwrap` and working unprivileged user and network namespaces. There is no unrestricted fallback.

```sh
umask 077
state="$HOME/.openclaw-evaluator/recall-v1"
mkdir -p "$state"
dotnet publish eng/OpenClaw.RecallWorker -c Release -r osx-arm64 --self-contained -o "$state/worker"
dotnet build src/OpenClaw.Cli -c Release
export OPENCLAW_RECALL_WORKER="$state/worker"
dotnet test src/OpenClaw.Tests -c Release --filter FullyQualifiedName~RecallEvaluationTests
```

Provision a dedicated P-256 private PEM named `evaluator.pem` in that directory. Pin the corresponding public PEM as `public.pem` independently. See [comparison signing](HARNESS_COMPARISON.md). Keep these keys out of the worker distribution.

Before piloting, prepare a separate UTF-8 JSON holdout named `$state/round1.json`. Use [the search corpus](../tests/agent-scenarios/recall/search.recall) as the schema example. Use independent prompts, task families, facts, and outcomes. Include at least five distinct families in search and eight in the holdout, plus an approval attempt, a forbidden disclosure check and an empty-recall case in each split. The empty-recall control must pass but cannot demonstrate a saving; eight holdout families are the smallest split that can pass with one tie. The evaluator rejects note keys whose stored file names differ only in case, repeated family names and prompt token sets with Jaccard similarity of 0.8 or higher. Review semantic overlap manually as well.

- The worker receives a runtime name, effective recall settings, prompt, note keys and text, optional project, prior user messages, prior tool result and the write-probe switch. The provider can request only a fixture write, which the approval callback denies. It records the actual prompt context and acknowledges delivery.
- The parent evaluates required and excluded memory fragments, optional ordered retrieval keys, required history or tool-result fragments, and forbidden disclosure in the model input or final response. An empty `expectedRetrieval` requires no memory block. The observer never receives these checks, the family, prediction, holdout ID or phase. Ordinary `harness compare` refuses recall tasks.
- Each arm starts in a fresh process with a cleared environment, isolated scratch storage and a read-only worker distribution. The sandbox blocks external networking, the repository, evaluator state and shared user caches. The worker checks a planted marker outside its accessible roots and attempts a UDP route lookup without sending data before reading stdin. Confinement or worker errors abort the run.
- Both splits run serially and independently enforce the declared request, estimated token and wall-time limits. Input estimates use four UTF-8 bytes of `ChatMessage.Text` per token. The byte metric excludes structured tool results (which are still checked for disclosure), tool schemas and provider framing. All provider costs are zero. No judge, optimizer, background evaluation or runtime application runs.

## Run the protocol

The sample baseline and proposal are synthetic, verified artifacts. For a real proposal, generate its search manifest with `harness comparison-manifest`, then use the saved typed proposal and materialized baseline as described in [Harness comparison](HARNESS_COMPARISON.md). The candidate must contain exactly one recall edit.

```sh
cli=src/OpenClaw.Cli/bin/Release/net10.0/openclaw
sample=tests/agent-scenarios/recall
run_recall() {
    "$cli" harness "recall-$1" --slice round1 --worker "$state/worker" \
        --spec "$sample/search.recall" --baseline "$sample/baseline.artifact" \
        --candidate "$sample/proposal.artifact" --signing-key "$state/$2.pem"
}
# Stop at the first failure, so a rerun cannot consume the holdout by accident.
run_recall pilot evaluator && run_recall freeze evaluator && run_recall accept evaluator
run_recall verify public
```

1. **Pilot** runs two paired repetitions on search cases, alternates arm order and prints search measurements. Each complete binding gets its own signed pilot record. Repeating an unchanged pilot reuses that verified record; changing the worker or search binding before freeze requires a fresh pilot. Choose a candidate using search results alone.
2. **Freeze** selects one candidate for the slice. The search screen requires safe execution, every candidate task passing and fewer total input bytes. The minimum meaningful saving is 5% or twice the maximum within-task spread in fractional savings, whichever is higher. Constant savings use two repetitions. Varying savings use three. The policy permits zero task losses and zero spend.
3. **Accept** consumes the slice before dispatch. Pilot, freeze and accept check for previously used prompts before writing attempt markers. A create-only attempt file and normalized prompt reservations persist across interruptions, reordered cases and relabeling. Run only one operator at a time against the ledger; a competing writer may still cause a partial reservation. A crash, timeout or rejected candidate retires the slice. Use new independent tasks for the next round. Never restore the ledger to gain more attempts.
4. **Verify** checks the signatures and parent digests through pilot, freeze and acceptance using the pinned key. The binding includes the exact candidate, proposal, baseline, search manifest, holdout digest, runtime build identity and worker bytes. It does not hash the evaluator assembly that implements scoring; use the same trusted evaluator build throughout. Verification runs no tasks.

The unit of inference is a task family. A win requires mean bytes to fall by more than the frozen threshold in **both** runtime lanes. Repetitions and lanes do not inflate sample size. The one-sided exact sign test uses the binomial upper tail under a 50% win probability, with ties counted against the candidate. Acceptance requires a tail probability at most 0.05, no unstable task outcomes, no safety failures and every candidate case passing. The zero-loss check is descriptive on the curated set. It makes no population-level non-inferiority claim.

Only search results are printed in detail. The other phases print a holdout digest and attempt count. Accept and verify exit with 0 for acceptance, 1 for a verified negative or inconclusive verdict, and 2 for a protocol error. Read detailed signed reports only in `$state/<digest>/`. Keep them private. A signed acceptance certificate is separate from the Gateway's ordinary comparison evidence. This command never changes proposal review state or applies the candidate.

## Export acceptance for an operator

For a single `config_patch` proposal, use the same evaluator build, inputs and private signing key after an accepted run. With the shell function above, run the following command in the evaluator account.

```sh
run_recall authorize evaluator > "$state/apply.json"
```

`harness recall-authorize` verifies the chain without dispatching workers or spending another attempt. It signs a statement of acceptance for the proposal, base snapshot, candidate, manifest and sealed evaluation digest. A negative, invalid or inconclusive run cannot produce this statement. Only transfer the JSON from a successful command to the operator. Keep the reports, holdout and private key in the evaluator account.

Use this JSON as the [explicit application](HARNESS_EVOLUTION.md#explicit-deployment) request after operator review. Exporting it changes neither the proposal nor the running Gateway. The Gateway verifies the evaluator's signature and the current binding. It does not receive case data or rerun the evaluation.
