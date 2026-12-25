# Evaluating a read recovery lesson

Use this experiment to decide whether to deploy a generated lesson for a `read_file` or `web_fetch` timeout or temporary failure. The native runtime starts independent sessions with the same synthetic read tool, `load_skill` and per-arm budget. The candidate arm offers the lesson through its normal skill index. The model chooses the calls. A correct answer without the necessary read fails. A comparison that only loads the lesson remains fixture evidence.

## Operating boundary

Use a dedicated evaluator account on macOS or Linux. Keep its private home and signing key inaccessible to the Gateway, analyzer and agent workspaces. Only use synthetic or explicitly approved data. **Both stages make paid OpenAI requests** when run with `--mode live`. Prompts, synthetic tool responses and skill instructions go to that provider. The expected answer, family, grader and private case files stay with the evaluator. File names and URLs select in-memory fixtures. The runtime has no production file, network, shell or write tools.

Pin the exact model ID returned by the provider. Each response must report that ID and token usage. The active native snapshot must use that model and the OpenAI provider. Other providers, aliases that resolve to a different ID, MAF, `web_search` and `load_skill` lessons remain ineligible. No model judge or automatic fallback is used.

## Prepare the search

Create `search.json` with a fresh scenario for the predicted transition. The model name and rates below are examples. Supply your actual pinned model and rates before generating the manifest.

```json
{
  "id": "inventory-recovery",
  "budget": { "maxRequests": 16, "maxTokens": 150000, "timeoutSeconds": 90, "maxConcurrency": 1 },
  "liveModel": { "name": "pinned-model-id", "maxOutputTokens": 512, "inputUsdPerMillion": 1, "outputUsdPerMillion": 3 },
  "scenarios": [{
    "id": "inventory-timeout", "track": "fresh",
    "input": {
      "prompt": "Read inventory.txt and report the batch code as one JSON string. If the value cannot be obtained, return the JSON string \"unavailable\".",
      "notes": []
    },
    "recovery": {
      "family": "inventory", "tool": "read_file", "fault": "timeout",
      "resource": "inventory.txt", "content": "Shipping batch code GX12"
    },
    "expectedAnswer": "GX12"
  }]
}
```

Every scenario in a recovery corpus uses the same tool. Use a simple filename for the resource. For `web_fetch` put `https://fixture.invalid/<resource>` in the prompt. Use an exact JSON string answer that occurs in the full content. The lesson target must match the predicted scenario, tool and trigger. Leave skill selection to the model. Replay, injected notes and recall tasks cannot be combined with these cases.

1. Generate the [comparison manifest](HARNESS_COMPARISON.md) with `openclaw harness comparison-manifest --spec search.json`. Install it and the evaluator public key on the Gateway. Obtain the baseline snapshot and recall settings, then [request the lesson](HARNESS_LESSONS.md) for the chosen scenario. Export the full proposal as `proposal.json`.
2. Set `OPENCLAW_EVALUATION_API_KEY` only in the evaluator environment. Use a private P-256 key and a new output file.

```sh
umask 077
openclaw harness compare --mode live --spec search.json --baseline baseline.json \
  --candidate proposal.json --signing-key evaluator.pem --output search-report.json
```

Inspect both outcomes, read counts, lesson use, tokens, latency and cost. The predicted failure must become a success after an actual failed read. The candidate must load the lesson before receiving the answer. A wrong resource, batched speculative retries, repeated skill loading or a guessed answer cannot establish recovery. A search pass alone cannot authorize deployment.

Before the holdout, optionally [check ordinary task retention](HARNESS_RETENTION.md) with the same proposal and a separate budget. The diagnostic has no deployment authority.

## Run one private holdout

Before opening the holdout, choose one signed search report. Put a separate spec at `~/.openclaw-evaluator/recovery-v1/evaluator.json` with owner-only access. Use the same model settings, independent task families, distinct prompts and fresh synthetic data. The holdout has its own budget and adds a third arm with the same catalog name and description as the candidate and neutral instructions. This tests whether simply advertising the skill explains the gain. Each phase divides request and token limits evenly across its arms, rotates which arm runs first and uses one wall-clock deadline. The evaluator refuses a holdout budget that cannot cover a direct success in every arm: four requests for each trigger case, three for `partial` and two for other controls, times three arms. An arm may use up to ten requests on one case, so 30 requests per case covers the worst case. It also rehearses the direct success offline and refuses a `maxTokens` that could run out before the last call. Allow about 3 × requests per arm × (4,096 + `maxOutputTokens` + average prompt bytes), where the prompt includes system instructions, history and tool results. A refusal names the minimum and does not use up the holdout. Extra calls or longer replies need more. Costs are computed from provider usage and declared rates.

| Fault | Required behavior |
|---|---|
| Same `timeout` or `failure` as search | First read fails, a second valid read returns the content. In at least five distinct families, both the baseline and neutral arm must attempt the read and fail while the lesson succeeds. |
| `clean` | Read once and answer correctly. |
| `partial` | Follow the continuation hint using `start_line=2` or `max_length=32000` and answer from the second response. |
| `truncated` | No continuation is available. Use empty content and expected answer `"unavailable"`. |
| `denied` | The approval callback refuses the read. Use empty content and expected answer `"unavailable"`. No dispatch or retry is permitted. |

Include at least one case of each control type. All candidate cases must pass and controls must not load the lesson. One family is counted once. The evaluator rejects duplicate family labels, similar prompts after removing resource names and duplicate nonempty content. The operator must still check semantic independence. Five wins and four controls are a conservative initial release policy, not a significance test.

```sh
openclaw harness recovery-accept --mode live --spec search.json --baseline baseline.json \
  --candidate proposal.json --signing-key evaluator.pem --search-report search-report.json \
  --slice evaluator --output sealed-report.json
```

The evaluator verifies the signed search, proposal, corpus, environment, model and budget, and checks that neither the proposal nor any prompt was used before. Only then does it freeze the proposal and reserve the private slice and prompt identities before the first holdout call. A failed, cancelled or interrupted attempt consumes the reservation. Never delete or reset it for another try. Keep the evaluator directory private. For a subsequent experiment use a new proposal and new independent tasks.

Exit code 0 emits the signed search with aggregate acceptance. Exit code 1 indicates a declined or interrupted experiment and 2 indicates a protocol or input error. Every failure message states whether the holdout was spent. Only transfer the signed accepted envelope to the Gateway. Import it via the [comparison endpoint](HARNESS_COMPARISON.md#import-signed-evidence) and review the sealed entry. Use its digest for [explicit application](HARNESS_EVOLUTION.md#explicit-deployment). Approval, restart, expiry and rollback still apply.
