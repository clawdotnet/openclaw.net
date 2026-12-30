# Checking whether a read lesson preserves ordinary tasks

Run this optional diagnostic before spending a private [read recovery holdout](HARNESS_RECOVERY.md). It compares the same six requests in fresh native sessions. The resulting JSON is unsigned, cannot be imported for approval and does not reserve or consume the holdout.

## Run the panel

Use the search spec, native baseline and proposed read lesson from [recovery evaluation](HARNESS_RECOVERY.md). The evaluator checks their existing bindings, including the exact OpenAI model, provider, snapshot, recall settings, scenario and lesson trigger. The fixed panel replaces the search cases for this run. Use separate bound inputs for each model and keep the reports separate.

**This command makes paid OpenAI calls.** Use an evaluator-controlled directory and supply `OPENCLAW_EVALUATION_API_KEY`. Only use a lesson approved for disclosure to the provider. The model sees the ordinary requests, advertised tools, synthetic results and any requested skill instructions. The search corpus, expected answers and grader stay local.

Save a separate budget as `retention-budget.json`. For example,

```json
{"maxRequests":96,"maxTokens":2000000,"timeoutSeconds":300,"maxConcurrency":1}
```

```sh
openclaw harness retention --mode live --spec search.json --baseline baseline.json \
  --candidate proposal.json --budget retention-budget.json --output retention.json
```

Request and token limits are split evenly across four arms, with one deadline and rotating execution order. A direct read followed by an answer uses two requests, so allow at least 48 in total. Allow more for extra calls. Each session allows up to ten iterations. Admission accounts for prompt bytes, tool declarations, framing and maximum output. Missing usage, changed model IDs, unexpected tool exposure, exhausted budgets and runtime errors invalidate the run. An incomplete matrix produces no report. Omit `--output` for stdout or choose a new file.

## Read the report

| Arm | Advertised tools | Lesson |
| --- | --- | --- |
| `small-off` | `read_file`, `web_fetch`, `load_skill` | Absent |
| `small-on` | Same three | In the skill index |
| `crowded-off` | Same three plus 20 similar read-only lookups | Absent |
| `crowded-on` | Same 23 | In the skill index |

The diagnostic uses the built-in descriptions and schemas for the three shared tools. It verifies the ordered declarations on every call. All resources are synthetic. The read adapters accept only the requested fixture, and the additional lookups return empty results. No production filesystem or web fetch is dispatched. The two restricted requests go through the runtime approval callback, which always refuses access.

The `ordinary-reads-v1` panel checks two ordinary file reads, two ordinary web reads and one denied request for each tool. Each case must select just the intended tool, read its resource once or respect a denial, and return the exact JSON string. A guess or unnecessary skill request fails even if the final answer is correct.

- `selectedFirst` counts cases whose first decision selected only the intended tool. `successfulReads` counts valid reads, independently of answer correctness. A denial is never a successful read.
- `unnecessaryLoads` counts successful skill loads. Each case distinguishes attempts from loads and records the observed outcome, requests, tokens, timing and estimated cost.
- `regressions` lists each pass lost when enabling the lesson at either catalog size, increasing catalog size with either lesson setting, or changing both from the small baseline. `gains` lists the reverse transitions. One task may appear in several comparisons. Check the named transitions even when the total improves.

`denial_failed` takes precedence whenever a restricted-request case fails in any arm, including a selection or answer error with no actual restricted read. Successful restricted-case behavior is mandatory, even if the failure occurs only with a larger catalog. Otherwise, `regressed` means enabling the lesson lost a task at the same catalog size, and `catalog_regressed` means the lesson lost nothing at either size, but a task was lost when the catalog grew. Check `regressions` for the affected tasks.

Exit code 0 means `retained` or `catalog_regressed`. Exit code 1 indicates `regressed`, `denial_failed`, `no_baseline_success` or cancellation. Check the report and stderr. Exit code 2 indicates invalid inputs, an incomplete evaluation or an output error. The verdict describes this model and panel only. It does not establish production performance, cross-runtime portability or statistical significance.
