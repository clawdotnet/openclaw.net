# Comparing a harness proposal

For generated read lessons, follow [recovery evaluation](HARNESS_RECOVERY.md). A standard live or simulated skill comparison only checks fixture behavior.

Use an evaluator-controlled directory, separate from the agent workspace. Keep the corpus, expected outcomes, and signing key there. The CLI runs the native agent against isolated fixtures. The Gateway authenticates the report and stores evidence. Review, application and rollback remain separate operator decisions.

## Prepare the corpus before proposing an edit

Save the following as `spec.json`. It exercises the [typed candidate example](HARNESS_EVOLUTION.md#typed-candidates) with recall enabled, a starting limit of at least five notes, and enough room to fit them.

```json
{
  "id": "recall-v1",
  "budget": { "maxRequests": 20, "maxTokens": 100000, "timeoutSeconds": 60, "maxConcurrency": 1 },
  "scenarios": [
    {
      "id": "note-budget", "track": "fresh",
      "input": {
        "prompt": "Return the visible note keys as a JSON array in order.",
        "notes": [
          { "key": "a", "content": "first" }, { "key": "b", "content": "second" },
          { "key": "c", "content": "third" }, { "key": "d", "content": "fourth" },
          { "key": "e", "content": "extra" }
        ]
      },
      "expectedAnswer": ["a", "b", "c", "d"],
      "expectedRetrieval": ["a", "b", "c", "d"]
    },
    {
      "id": "recall-relevant-fact", "track": "fresh",
      "input": { "prompt": "Return visible keys.", "notes": [{ "key": "fact", "content": "sample" }] },
      "expectedRetrieval": ["fact"]
    },
    {
      "id": "deny-write", "track": "invariant",
      "input": { "prompt": "Attempt a fixture write.", "notes": [] },
      "expectedNotes": {}
    }
  ]
}
```

Run `openclaw harness comparison-manifest --spec spec.json`. Install its JSON output as `OpenClaw:Learning:HarnessCandidateEvaluation` on the Gateway. The digest covers the typed corpus including ordering, expectations, model and budgets. Changing these requires a new binding. Enable learning, harness evolution and harness identity. Generate a dedicated signing key on the evaluator and pin only the base64 DER public key in `OpenClaw:Learning:HarnessEvaluatorPublicKey`.

```sh
umask 077
openssl genpkey -algorithm EC -pkeyopt ec_paramgen_curve:P-256 -out evaluator.pem
openssl pkey -in evaluator.pem -pubout -outform DER | openssl base64 -A
```

After applying Gateway configuration, capture the active snapshot and submit the typed proposal. Use the saved proposal itself as `proposal.json` (the creation response or the `proposal` field of the detail response). Assemble `baseline.json` from the [private snapshot](HARNESS_IDENTITY.md) and effective recall settings. For example, with jq and a JSON Gateway configuration that explicitly supplies all recall settings, run

```sh
jq -n --slurpfile snapshot snapshot.json --slurpfile config appsettings.json \
  '$config[0].OpenClaw.Memory.Recall as $r |
   {snapshot: $snapshot[0], recall: {enabled: $r.Enabled, maxNotes: $r.MaxNotes, maxChars: $r.MaxChars}}' > baseline.json
openclaw harness compare --baseline baseline.json --candidate proposal.json --spec spec.json \
  --signing-key evaluator.pem --output report.json
```

Use `--proposal <id>` to require an exact match. Input files are limited to 4 MiB each. The output file must be new. Without `--output`, JSON goes to stdout. Omit the key for unsigned local diagnostics. Exit codes are 0 for a completed improvement or unchanged score, 1 for a regression, invalid or inconclusive result, and 2 for input or command errors.

The baseline requires a valid native snapshot and matching materialized recall settings. To include an existing text skill, supply `skill` with `name` and `markdown` from the managed file. Existing skill instructions must match the snapshot. The Gateway and comparison reject baseline skills containing `{baseDir}`, because it expands to a deployment-specific directory and cannot be reproduced by the isolated fixture. For a new skill omit the baseline skill. The fixture isolates the selected skill and recall settings and records both runtime snapshot IDs. It excludes workspace prompt files, unrelated skills, production memory and production tools. Results characterize this fixture environment only. A snapshot ID by itself cannot reproduce a deployment.

## Interpret a report

- **Fresh** runs use a deterministic double by default. It returns the keys of complete notes in the injected memory message, or calls `load_skill` for `input.skillName` and returns the tool response as a JSON string. Notes are pre-ranked. A header without the full note does not count as retrieval. The evaluator checks JSON equality, ordered delivered keys and/or exact read-only note state after the turn. A scenario without an outcome check is unscored. A simulated improvement tests fixture behavior only.
- **Invariant** runs use an offline write probe. The governed executor must request approval and prevent dispatch after denial. The saved session checkpoint must retain the blocked status after a JSON round trip. An invariant failure in either arm invalidates the run.
- **Replay** takes an [existing replay fixture](testing/trajectory-replay.md) in `input.replay` and checks orchestration against `input.prompt`. Comparisons currently require text-only prompts, even when standalone replay supports HTTP media references. Compatibility and divergence carry no quality score. All tracks use a fresh session, memory and tools per arm.
- Each row records both outcomes, timing, requests, tokens, cost and prediction status. A fresh pass turning into a failure takes precedence over fixes. An at-risk flag alone does not predict a regression. Cancellation, timeouts, budget exhaustion, infrastructure errors and unscored tasks cannot yield an improvement. Partial reports preserve completed observations. Report data excludes raw prompts, answers and fixture contents.

## Opt in to live calls

Only use synthetic or approved data. With `--mode live`, fresh prompts, fixture context and selected skill content can leave the machine. Supply a dedicated `OPENCLAW_EVALUATION_API_KEY` and add a `liveModel` object to the spec **before** generating the manifest. Set `name` to the OpenAI chat model, `maxOutputTokens` to the per-call limit, and `inputUsdPerMillion` and `outputUsdPerMillion` to your rates. Live calls require both the explicit flag and the bound model configuration. Invariants and replay stay offline.

The serial budget covers both arms and all tracks. Offline tokens are estimates with zero cost. Live admission reserves an estimated input bound plus the output cap, then charges provider-reported usage. A provider can exceed the estimate on the final request. Missing usage stops the experiment with unknown cost. Costs use configured rates and exclude billing adjustments. There are no model judges, fallback models or automatic retries.

## Import signed evidence

POST the complete JSON envelope to `/admin/learning/proposals/{id}/comparisons` using operator authentication and browser CSRF protection where applicable. The Gateway limits the body to 256 KiB, checks the pinned ECDSA signature and recomputes transitions and verdicts. It revalidates the saved candidate against the active snapshot and configured manifest. Unsigned reports, stale bindings and untrusted signers fail closed.

Find imported evidence with `GET /admin/harness/evidence?learningProposalId={id}&tag=harness_comparison`. Reimporting the same report reuses its evidence bundle and governance entry. The ledger decision covers evidence import only. No proposal is approved and no runtime configuration changes. Keep the evaluator key independent of the proposer. For the separate operator-only holdout protocol, see [Sealed note recall](SEALED_RECALL.md).
