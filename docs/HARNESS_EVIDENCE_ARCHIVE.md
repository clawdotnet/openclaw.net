# Harness evidence archive

The Gateway can preserve a private copy of the retained evidence for a Native or Microsoft Agent Framework turn. The archive joins persisted history, tool audits, and provider usage using runtime-generated IDs. It can also include attributed compaction and meta-skill child turns.

Enable both `OpenClaw:Learning:HarnessIdentityEnabled` and `OpenClaw:Learning:HarnessEvidenceArchiveEnabled` and restart the Gateway. Both settings default to false. Enabling the archive without identity capture is a startup configuration error. The runtime adds bounded metadata to the existing usage and audit records during chat. The Gateway assembles the private archive on operator request outside chat execution. It uses the existing recent audit buffers and scans at most the last 8 MiB of each on-disk audit stream. No additional model or tool calls occur.

## Operator API

| Method and path | Purpose |
| --- | --- |
| `POST /admin/harness/archive` | Capture retained evidence using JSON with `sessionId` and `turnId`. Use the runtime turn ID from authorized session detail or private telemetry. |
| `GET /admin/harness/archive` | List current run manifests, newest first. |
| `GET /admin/harness/archive/{id}` | Read a manifest, sanitized detailed trace, and outcome labels by archive run ID. |
| `POST /admin/harness/archive/{id}/feedback` | Append operator feedback using JSON with a `note` of up to 2,000 characters. |

The routes use trajectory-export authorization. Writes also require operator mutation access and the existing CSRF check for browser sessions. A turn with no retained terminal record or history returns `404` without using an archive slot. Archive responses use `Cache-Control: no-store`. The ordinary trajectory endpoint and replay fixtures retain their existing schemas.

History preserves its retained positions. Model usage preserves call order within each tracked turn and carries the selected provider and model for each call. Tool audit entries retain their sequence and invocation IDs. Correlation IDs are kept for diagnostics. Elapsed turn time, model time, and per-invocation tool duration are separate measurements. Usage retains its estimated or measured status. Cost is unavailable in this archive.

A manifest lists missing terminal records, unavailable snapshots, mixed generations, missing or compacted history, usage gaps, and incomplete tool evidence. Legacy turns can lack expected counts. Checkpoint resume can require evidence from the earlier execution. `evidenceComplete` reports whether the retained evidence met these capture checks. Evaluation also needs to establish that all changed inputs and material invariants are attributable or independently pinned. A stored snapshot can still have incomplete definition coverage.

The initial outcome is `unknown` unless the runtime observed cancellation. The feedback endpoint records the authenticated operator's feedback with the server timestamp. Verified success, verified failure, infrastructure error, and judge opinion require a source that can establish them. Feedback appends a label and preserves the trace digest.

## Per-call evidence

For OpenAI-compatible chat requests that need later inspection, use a stable `X-OpenClaw-Session-Id` across the session. One-shot sessions can disappear when the request ends. Use the stored session ID and runtime turn ID when capturing evidence.

In the archive detail response, compare `trace.usage` entries by `harnessTurnId` and `harnessCallOrdinal`. Each optional `harnessExposure` describes the options passed to the model execution layer after routing and audience filtering. Both streaming and non-streaming calls use this boundary. Provider-side transformations and failed attempts without usage records are outside its scope.

| Field | Interpretation |
| --- | --- |
| `toolsetSha256` | Digest of the ordered list of tool declarations. A change in order, name, description or advertised schema changes this value. |
| `tools` | One entry per advertised tool, in order. Compare `nameSha256`, `descriptionSha256`, `parametersSha256` and `returnSha256` to locate the difference. Missing schemas have no digest. |
| `visibleSkillIds` | Ordered name digests from the assembled skill index, after exclusions and per-turn projection. A known empty index is `[]`. An unavailable index, including a meta call without one, is unknown. |
| `reportedModelSha256` | Digest of the model ID returned by the provider. Compare with the digest of the usage record's routed `modelId` to check for an alias. Missing or conflicting stream IDs leave this unknown. |

Digests use lowercase SHA-256 of UTF-8 text. Schema digests use the declaration's raw JSON text, so formatting can change them. The toolset preimage starts with `openclaw-advertised-tools/v1` and a newline. Each declaration adds its four digests in the table order separated by colons, with empty slots for missing schemas and a terminating newline. All newlines are LF. More than 256 tools leaves the exposure unknown. More than 256 visible skills leaves just the skill list unknown.

Compare toolset digests within the same runtime. In particular, MAF's tool adapter does not advertise return schemas that Native can include. A cross-runtime digest mismatch alone does not establish a difference in available tool names.

Use `trace.toolAudits` and the invocation ID to inspect the optional `harnessResult` for a call.

- A successful built-in `load_skill` records the same hashed name as `skillId` and the matched instructions digest as `skillInstructionsSha256`. This identifies the body selected at load time, including across a reload.
- A built-in `read_file` reports `dataCoverage` as `complete` for the whole file or `partial` for a page, including a final page that skipped earlier lines. A page requested past the end of a file leaves coverage unknown.
- A built-in `web_fetch` reports `partial` for ranges or known byte or character truncation. A response exactly at the byte cap with no declared length leaves coverage unknown. Complete coverage describes the source consumed by the formatter. HTML conversion can still omit content.

Treat absent fields, older records, errors, intercepted output that changed, and unsupported tools as **unknown**. The executor takes evidence only from the built-in implementations. Text that looks like a pagination hint or coverage label has no effect. Coverage alone establishes neither answer correctness nor task success. These fields do not change archive completeness, lesson approval or deployment criteria.

The added fields store digests and coverage labels only. They can still identify known inputs by comparison. The existing private usage and tool audit logs also carry this metadata when capture is enabled. Ordinary provider usage, integration and tool audit responses omit the added fields. Plan for larger audit records within the existing retention limits.

## Storage

The private archive is stored at `Memory.StoragePath/harness-archive/` outside Gateway static-file roots. The store keeps up to 200 runs for 30 days with a 4 MiB serialized trace limit and up to 64 outcome labels per run. Manifest, trace, and outcomes expire together. The Gateway prunes expired runs hourly and before new captures. Archive directories and files use owner-only modes on Unix. On Windows, provision a private inherited ACL on the application data directory.

A full or unavailable store fails the archive request and leaves chat available. Unreadable runs still count toward the disk cap. Inspect or move them out of the archive manually after preserving any needed evidence; the Gateway does not silently delete them. Existing redactors and structured credential masking run before evidence is written. Keep these files private because sanitized transcripts can still contain sensitive context.
