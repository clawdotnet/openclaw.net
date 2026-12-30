# Harness evidence archive

The Gateway can preserve a private copy of the retained evidence for a Native or Microsoft Agent Framework turn. The archive joins persisted history, tool audits, and provider usage using runtime-generated IDs. It can also include attributed compaction and meta-skill child turns.

Enable both `OpenClaw:Learning:HarnessIdentityEnabled` and `OpenClaw:Learning:HarnessEvidenceArchiveEnabled` and restart the Gateway. Both settings default to false. Enabling the archive without identity capture is a startup configuration error. The runtime adds bounded metadata to the existing usage and audit records during chat. The Gateway assembles the private archive on operator request outside chat execution. It uses the existing recent audit buffers and scans at most the last 8 MiB of each on-disk audit stream. No additional model or tool calls occur.

## Operator API

| Method and path | Purpose |
| --- | --- |
| `POST /admin/harness/archive` | Capture retained evidence using JSON with `sessionId` and `turnId`. Use the runtime turn ID from authorized session detail or private telemetry. |
| `GET /admin/harness/archive` | List current run manifests, newest first. |
| `GET /admin/harness/archive/{id}` | Read a manifest, sanitized detailed trace, and outcome labels by archive run ID. |
| `GET /admin/harness/archive/{id}/compare/{otherId}` | Compare two ordered read timelines and locate the first difference. |
| `POST /admin/harness/archive/{id}/feedback` | Append operator feedback using JSON with a `note` of up to 2,000 characters. |

The routes use trajectory-export authorization. Writes also require operator mutation access and the existing CSRF check for browser sessions. A turn with no retained terminal record or history returns `404` without using an archive slot. Archive responses use `Cache-Control: no-store`. The ordinary trajectory endpoint and replay fixtures retain their existing schemas.

History preserves its retained positions. Model usage preserves call order within each tracked turn and carries the selected provider and model for each call. Tool audit entries retain their sequence and invocation IDs. Correlation IDs are kept for diagnostics. Elapsed turn time, model time, and per-invocation tool duration are separate measurements. Usage retains its estimated or measured status. Cost is unavailable in this archive.

A manifest lists missing terminal records, unavailable snapshots, mixed generations, missing or compacted history, usage gaps, and incomplete tool evidence. Legacy turns can lack expected counts. Resumed turns and meta-skills require evidence from the earlier execution; meta-skill script dispatches lack a corresponding tool audit and mark evidence incomplete. A turn that ran a sub-agent through `delegate_agent` reports `delegated_run_not_captured`, because the sub-agent's model calls and tools are not archived. A tool that started but was cut off before its audit, for example by a meta-skill step timeout, reports `tool_dispatch_not_audited`. `evidenceComplete` reports whether the retained evidence met these capture checks. Evaluation also needs to establish that all changed inputs and material invariants are attributable or independently pinned. A stored snapshot can still have incomplete definition coverage.

The initial outcome is `unknown` unless the runtime observed cancellation. The feedback endpoint records the authenticated operator's feedback with the server timestamp. Verified success, verified failure, infrastructure error, and judge opinion require a source that can establish them. Feedback appends a label and preserves the trace digest.

## Per-call evidence

For OpenAI-compatible chat requests that need later inspection, use a stable `X-OpenClaw-Session-Id` across the session. One-shot sessions can disappear when the request ends. Use the stored session ID and runtime turn ID when capturing evidence.

In the archive detail response, compare `trace.usage` entries by `harnessTurnId` and `harnessCallOrdinal`. Each optional `harnessExposure` describes the options passed to the model execution layer after routing and audience filtering. Both streaming and non-streaming calls use this boundary. Provider-side transformations and failed attempts without usage records are outside its scope.

| Field | Interpretation |
| --- | --- |
| `toolsetSha256` | Digest of the ordered list of tool declarations. A change in order, name, description or advertised schema changes this value. |
| `trace.toolsets` | Each distinct list is stored once per trace. Find the entry with the same `toolsetSha256`. Its `tools` holds one entry per advertised tool, in order. Compare `nameSha256`, `descriptionSha256`, `parametersSha256` and `returnSha256` to locate the difference. Missing schemas have no digest. |
| `visibleSkillIds` | Ordered name digests from the assembled skill index, after exclusions and per-turn projection. A known empty index is `[]`. An unavailable index, including a meta call without one, is unknown. |
| `reportedModelSha256` | Digest of the model ID returned by the provider. Compare with the digest of the usage record's routed `modelId` to check for an alias. Missing or conflicting stream IDs leave this unknown. |

Digests use lowercase SHA-256 of UTF-8 text. Schema digests use the declaration's raw JSON text, so formatting can change them. The toolset preimage starts with `openclaw-advertised-tools/v1` and a newline. Each declaration adds its four digests in the table order separated by colons, with empty slots for missing schemas and a terminating newline. All newlines are LF. More than 256 tools leaves the exposure unknown. More than 256 visible skills leaves just the skill list unknown.

Compare toolset digests within the same runtime. In particular, MAF's tool adapter does not advertise return schemas that Native can include. A cross-runtime digest mismatch alone does not establish a difference in available tool names.

Use `trace.toolAudits` and the invocation ID to inspect the optional `harnessResult` for a call.

- A successful built-in `load_skill` records the same hashed name as `skillId` and the matched instructions digest as `skillInstructionsSha256`. This identifies the body selected at load time, including across a reload.
- A built-in `read_file` reports `dataCoverage` as `complete` for the whole file or `partial` for a page, including a final page that skipped earlier lines. A page requested past the end of a file leaves coverage unknown.
- A built-in `web_fetch` reports `partial` for ranges or known byte or character truncation. A response exactly at the byte cap with no declared length leaves coverage unknown. Complete coverage describes the source consumed by the formatter. HTML conversion can still omit content.

Treat absent fields, older records, errors, intercepted output that changed, and unsupported tools as **unknown**. The executor takes evidence only from the built-in implementations. Text that looks like a pagination hint or coverage label has no effect. Coverage alone establishes neither answer correctness nor task success. A toolset digest without a matching `trace.toolsets` entry also leaves the per-tool detail unknown. These fields do not change archive completeness, lesson approval or deployment criteria, with one exception. If a trace would exceed the size limit, the archive drops `toolsets` and `visibleSkillIds`, keeps the toolset digests and records the `call_detail_omitted_for_size` gap.

The added fields store digests and coverage labels only. They can still identify known inputs by comparison. The existing private usage and tool audit logs also carry this metadata when capture is enabled. Usage records hold only the toolset digest. The lists go to `audit/harness-toolsets.jsonl` when a Gateway process first uses them. A list is repeated only after about 4 MiB of other lists, because capture reads the last 8 MiB of the file. Ordinary provider usage, integration and tool audit responses omit the added fields. Plan for larger audit records within the existing retention limits.

## Compare read timelines

In lesson review, expand **Compare read timelines** and select two sources. The comparison endpoint also works independently of the analyzer. It requires operator access with `admin.trajectory.export`. Supply two different complete, stable, uncancelled root turns from one session and snapshot. Invalid or repeated IDs return HTTP 400, unavailable runs return 404 and incompatible evidence returns 409.

Each side lists up to 128 audited reads in audit order. Larger inputs are rejected. The one-based `firstDifference` compares the observed audit position, tool, outcome, coverage, local operation number and model call. It points to the first extra read if one list ends early and is null for matching sequences. The comparison excludes retrospective `recoveredBy` annotations. An empty list means there were no supported audited reads.

With capture enabled, built-in `read_file` and `web_fetch` can attach a `readOperation` to the audit. Its ID is a truncated HMAC with a random key that stays in the turn. It covers the resolved file path or the exact requested URL, format and effective language. Paging, length limits and timeouts can change across retries. The ID reveals repeat access within that turn. The comparison and analyzer replace IDs with numbers in first-seen order, independently for each turn. Matching numbers across turns imply no shared resource.

A failure or timeout can show the audit number of a later **complete** read for the same operation after another model call. Parallel calls, unrelated successes, partial or unknown coverage and legacy events without a link cannot establish recovery. A denial interrupts matching for that operation, or for that tool when the operation is unknown. `web_search` and `load_skill` appear without retry links. Recovery describes the read only. Check answer quality independently.

Some denials, such as an operator rejecting a read at its approval prompt, appear only in history. Without an audit ordinal, the comparison and analyzer cannot place that denial safely and reject the timeline, even if the archive is otherwise complete.

## Storage

The private archive is stored at `Memory.StoragePath/harness-archive/` outside Gateway static-file roots. The store keeps up to 200 runs for 30 days with a 4 MiB serialized trace limit and up to 64 outcome labels per run (1 MiB serialized). Manifest, trace, and outcomes expire together. The Gateway prunes expired runs hourly and before new captures. It keeps pruning an existing archive after capture is disabled, as long as the same storage path remains configured. Archive directories and files use owner-only modes on Unix. On Windows, provision a private inherited ACL on the application data directory.

A full or unavailable store fails the archive request and leaves chat available. Unreadable runs and staging directories that cannot be cleaned up still count toward the disk cap; they do not interrupt cleanup of other runs. Inspect or move them out of the archive manually after preserving any needed evidence. Existing redactors and structured credential masking run before evidence is written. Masking also covers credential fields in partial JSON and in JSON stored inside a string. When the end of a credential value is unclear there, the rest of the line or payload is masked too. If the sanitizer rejects a tool payload, the archive replaces it with a placeholder and marks that turn's evidence incomplete. Keep these files private because sanitized transcripts can still contain sensitive context.
