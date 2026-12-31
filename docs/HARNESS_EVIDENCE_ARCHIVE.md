# Harness evidence archive

The Gateway can preserve a private copy of the retained evidence for a Native or Microsoft Agent Framework turn. The archive joins persisted history, tool audits, and provider usage using runtime-generated IDs. It can also include attributed compaction and meta-skill child turns.

Enable both `OpenClaw:Learning:HarnessIdentityEnabled` and `OpenClaw:Learning:HarnessEvidenceArchiveEnabled` and restart the Gateway. Both settings default to false. Enabling the archive without identity capture is a startup configuration error. Capture runs on operator request outside chat execution. It uses the existing recent audit buffers and scans at most the last 8 MiB of each on-disk audit stream. No additional model or tool calls occur.

## Operator API

| Method and path | Purpose |
| --- | --- |
| `POST /admin/harness/archive` | Capture retained evidence using JSON with `sessionId` and `turnId`. Use the runtime turn ID from authorized session detail or private telemetry. |
| `GET /admin/harness/archive` | List current run manifests, newest first. |
| `GET /admin/harness/archive/{id}` | Read a manifest, sanitized detailed trace, and outcome labels by archive run ID. |
| `POST /admin/harness/archive/{id}/feedback` | Append operator feedback using JSON with a `note` of up to 2,000 characters. |

The routes use trajectory-export authorization. Writes also require operator mutation access and the existing CSRF check for browser sessions. A turn with no retained terminal record or history returns `404` without using an archive slot. Archive responses use `Cache-Control: no-store`. The ordinary trajectory endpoint and replay fixtures retain their existing schemas.

History preserves its retained positions. Model usage preserves call order within each tracked turn and carries the actual provider and model for each call. Tool audit entries retain their sequence and invocation IDs. Correlation IDs are kept for diagnostics. Elapsed turn time, model time, and per-invocation tool duration are separate measurements. Usage retains its estimated or measured status. Cost is unavailable in this archive.

A manifest lists missing terminal records, unavailable snapshots, mixed generations, missing or compacted history, usage gaps, and incomplete tool evidence. Legacy turns can lack expected counts. Resumed turns and meta-skills require evidence from the earlier execution; meta-skill script dispatches lack a corresponding tool audit and mark evidence incomplete. A turn that ran a sub-agent through `delegate_agent` reports `delegated_run_not_captured`, because the sub-agent's model calls and tools are not archived. A tool that started but was cut off before its audit, for example by a meta-skill step timeout, reports `tool_dispatch_not_audited`. `evidenceComplete` reports whether the retained evidence met these capture checks. Evaluation also needs to establish that all changed inputs and material invariants are attributable or independently pinned. A stored snapshot can still have incomplete definition coverage.

The initial outcome is `unknown` unless the runtime observed cancellation. The feedback endpoint records the authenticated operator's feedback with the server timestamp. Verified success, verified failure, infrastructure error, and judge opinion require a source that can establish them. Feedback appends a label and preserves the trace digest.

## Storage

The private archive is stored at `Memory.StoragePath/harness-archive/` outside Gateway static-file roots. The store keeps up to 200 runs for 30 days with a 4 MiB serialized trace limit and up to 64 outcome labels per run (1 MiB serialized). Manifest, trace, and outcomes expire together. The Gateway prunes expired runs hourly and before new captures. It keeps pruning an existing archive after capture is disabled, as long as the same storage path remains configured. Archive directories and files use owner-only modes on Unix. On Windows, provision a private inherited ACL on the application data directory.

A full or unavailable store fails the archive request and leaves chat available. Unreadable runs and staging directories that cannot be cleaned up still count toward the disk cap; they do not interrupt cleanup of other runs. Inspect or move them out of the archive manually after preserving any needed evidence. Existing redactors and structured credential masking run before evidence is written. Masking also covers credential fields in partial JSON and in JSON stored inside a string. When the end of a credential value is unclear there, the rest of the line or payload is masked too. If the sanitizer rejects a tool payload, the archive replaces it with a placeholder and marks that turn's evidence incomplete. Keep these files private because sanitized transcripts can still contain sensitive context.
