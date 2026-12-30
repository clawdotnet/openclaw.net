# Changelog

All notable changes to this project are tracked in this file.

## [Unreleased]

### Harness evaluation

- Add [read lesson retention testing](docs/HARNESS_RETENTION.md) across small and crowded tool catalogs with explicit per-task regressions and gains.

- Compare [read timelines](docs/HARNESS_EVIDENCE_ARCHIVE.md#compare-read-timelines) and distinguish linked retries from unrelated successes in lesson diagnosis. Republish the analyzer and reanalyze older lessons for the new rule.

- Record [per-call tool and skill exposure](docs/HARNESS_EVIDENCE_ARCHIVE.md#per-call-evidence), loaded skill versions and built-in read coverage when the harness evidence archive is enabled.

- Add [read recovery evaluation](docs/HARNESS_RECOVERY.md) with synthetic faults, paired live search and single-use holdout acceptance.

- Require signed, sealed read recovery evidence for analyzer-generated lessons. The review queue distinguishes fixture, behavioral and sealed results.

- Added opt-in [read failure diagnosis](docs/HARNESS_LESSONS.md) and reviewed managed lessons with signed evidence, expiry and revocation.

- Added opt-in [explicit application and rollback](docs/HARNESS_EVOLUTION.md#explicit-deployment) for one reviewed managed skill or sealed recall patch at a time. Changes activate on a controlled Gateway restart.

- Added an [offline sealed recall experiment](docs/SEALED_RECALL.md) with isolated native and MAF turns, signed pilot and freeze records, a single-use holdout and paired context measurements.

- Added isolated baseline and candidate comparisons, scenario prediction verdicts, and signed evidence import for typed harness proposals. See [Harness comparison](docs/HARNESS_COMPARISON.md).

### Release Engineering

- Standardized the desktop product name as AgentQi Companion while preserving OpenClaw.NET runtime, package, protocol, and storage identities.
- Added a release-blocking desktop first-success contract covering Companion preset persistence, shared preset capabilities, sequential multi-tool selection, and an Ollama-compatible tool round trip.
- Added a release documentation gate that rejects tags still described as future or unavailable work, and updated v0.3.0 availability guidance.
- Made the deterministic pinned public-plugin compatibility smoke run on pull requests and `main` pushes, while keeping the moving latest-package canary scheduled/manual and non-blocking.
- Added the pinned public-plugin compatibility smoke as a prerequisite for release asset builds.
- Pinned Supermemory's complete plugin/peer test set and kept a separate latest-peer canary so release verification is reproducible while upstream drift remains visible.
- Clarified exact-head merge checks, v0.2.0 verification scope, main-only reliability features, and the OpenClaw.NET/AgentQi/AgentQiX product boundary.

### Observability

- Added Core harness snapshot contracts, deterministic hashing, and a local manifest store for runtime attribution.
- Added opt-in Native and MAF harness attribution for history, tool audit, and usage records, with private manifest persistence and optional IDs in operator trajectory exports.
- Native meta-skill model calls now count toward session and contract budgets and provider usage totals, even when harness attribution is disabled.
- Added an opt-in private archive that joins retained harness history, usage, and tool audits, records missing evidence, and accepts append-only operator feedback.
- Added typed, review-only harness candidates for managed skill text and memory-recall limits, with deterministic snapshot and scenario manifest validation.

### MCP v2 Upgrade

- Upgraded MCP integration surfaces to C# SDK `2.0.0` behavior across gateway, MCP App, and client-facing SDK helpers.
- Enforced stricter MCP App tool schema handling: tools with missing/defaulted `inputSchema` are skipped during enumeration instead of silently normalizing to `{}`.
- Added MCP App regression coverage for missing schema tool descriptors and preserved structured-content suppression behavior.
- Added `OpenClawHttpClient.DiscoverMcpAsync` and MCP discover models with protocol-aware fallback to initialize-first servers.
- Added `McpCallToolResult.StructuredContent` to `OpenClaw.Client` models for v2 response parity.
- Registered MCP Tasks extension on gateway MCP server via `ModelContextProtocol.Extensions.Tasks` with in-memory task store.
- Added gateway MCP proxy regression test to validate MCP server availability after Tasks extension enablement.

### Integration API, MCP, and SDK

- Added a gateway-hosted typed integration API under `/api/integration` for operational reads and inbound message enqueueing.
- Added typed integration read models for dashboard snapshots, approvals, approval history, providers, plugins, operator audit, session detail, and session timelines.
- Added a gateway-hosted MCP JSON-RPC facade at `/mcp` over the shared integration/runtime surface.
- Added starter MCP contracts for initialize, tool listing/calling, resource listing/reading, resource templates, and prompt listing/retrieval.
- Added a reusable `IntegrationApiFacade` so the integration API, MCP facade, and operator dashboard share the same gateway-side read logic.
- Added a shared `OpenClaw.Client` package and expanded `OpenClawHttpClient` with typed integration API methods plus MCP helpers such as `InitializeMcpAsync`, `ListMcpToolsAsync`, `ReadMcpResourceAsync`, `GetMcpPromptAsync`, and `CallMcpToolAsync`.
- Repointed the operator dashboard read paths to the typed integration API while keeping the existing admin mutation flows intact.

### Security

- Required the `operator` role wherever a request runs the agent or mutates state, matching `POST /api/integration/messages`. Previously any authenticated identity, including viewer account tokens, viewer browser sessions, and OIDC users without an operator role claim, could run the agent with tools through these surfaces. New operator accounts default to `viewer`, so grant `operator` to accounts used for Companion, CLI/TUI chat, and API clients.
  - `/ws`: closed with code 1008, which web chat reports as an authorization failure.
  - `/ws/live`: closed with code 1008. The live model bridge runs no tools but spends provider credentials.
  - `POST /v1/chat/completions` and `POST /v1/responses`: 403 with an OpenAI-style `permission_error` body.
  - A2A execution paths: 403. Discovery stays public.
  - `POST /apps/chat`: 403.
  - `tools/call` through the `/apps/mcp/{appId}` MCP App proxy: tool error result. Listing and reading App tools and resources stay available to any authenticated role.
  - MCP `openclaw.send_message`, `openclaw.run_workflow`, and `openclaw.respond_workflow`: tool error result. Read-only MCP tools stay available to viewers.
  - Each denial is logged under `OpenClaw.Gateway.Authorization` with the surface, account, and role, so admins can find accounts to promote.
- Removed the temporary `OpenClaw:Security:AllowViewerAgentExecution` migration switch and its posture risk flag. Viewer credentials remain read-only on every agent-execution surface. Grant `operator` to accounts that need to chat or run the agent, and remove the retired key from configuration (including environment variables), even if it is `false`; the gateway now refuses to start while the key is present.
- Stopped trusting a loopback client IP on `/apps/health`, `/apps/chat`, and `/apps/mcp/{appId}`. Behind a same-host reverse proxy without `TrustForwardedHeaders`, every caller has a loopback IP, so these routes answered unauthenticated requests, including agent runs and MCP App tool calls, and ignored `AlwaysRequireAuth`. They now follow the gateway's bind-based rule: open only on a loopback-bound gateway without `AlwaysRequireAuth`.
- Turns now run as the signed-in account instead of a caller-supplied sender id. `Session.AuthenticatedUserId` scopes per-user capability bindings and is passed to MCP servers as `_meta.userId`. Previously only `/ws` set it, so REST messages, MCP `send_message`, A2A, `/v1/*`, and `/apps/chat` turns ran as whatever `senderId` or `contextId` the caller supplied. MCP servers that read `_meta.userId` now receive account ids for those turns.
- A turn from an external sender without an account no longer inherits the previous writer's account. Previously, after an operator posted into a Telegram session, the Telegram user's next turns ran as that operator. System, scheduled, automation, and background-continuation turns keep the session's identity.
- Sessions record the account that created them as `ownerAccountId`, and only the owner or an admin can post to an owned session. Every surface refuses other accounts: REST (403), MCP `send_message` (tool error), `/apps/chat` (403), `/v1/*` stable sessions (403, `session_forbidden`), A2A (error event), and pipeline turns including `/ws` (reply). Session management follows the same rule: delete, metadata, abort, branch restore, and guided recovery return 403 for other non-admin accounts. `/ws` now resolves its caller like the other surfaces, so loopback-bound gateways with `AlwaysRequireAuth` or OIDC record and enforce owners. Previously any operator could post into any session whose id it knew. Unowned sessions (channels, cron, sessions created before this change) stay open and are never claimed by writing to them. Reading is unchanged. `GET /api/integration/sessions?owner=me` lists the caller's own sessions.
- `POST /apps/chat` now holds the session lock for the whole turn and saves the session afterwards, like the other turn surfaces. Previously two requests for the same `sessionId` ran concurrently against one history, and a turn was saved only if its session later expired or was evicted, so a gateway restart could lose it.
- Added `OpenClawWebSocketClient.OnClosed`, raised with the gateway's close status and reason. Companion now marks itself disconnected and shows the reason instead of appearing connected after the gateway closes the socket. It also asks the gateway before connecting: `GET /auth/session` now reports `canExecuteAgent` from the authorization and role check, and when it is `false` Companion explains the missing `operator` role instead of opening chat. The read-only status views stay available. Against a gateway that does not report the field, Companion connects and the gateway decides.
- Bound tool-approval decisions to the original requester (`channelId` + `senderId`) for non-loopback/public binds.
- Kept `POST /tools/approve` as an explicit admin override path.
- Added WhatsApp official webhook signature validation support (`ValidateSignature`, `WebhookAppSecret`/`WebhookAppSecretRef`).
- Added WhatsApp bridge inbound auth validation via `Authorization: Bearer <BridgeToken>` or `X-Bridge-Token`.
- Enforced additional non-loopback startup hardening:
  - WhatsApp official mode requires signature validation + app secret.
  - WhatsApp bridge mode requires a bridge token.
- Hardened generic webhook HMAC verification:
  - `ValidateHmac=true` now requires a secret at config validation time.
  - Signature checks now use constant-time byte comparison and support `sha256=<hex>` header format.
- Hardened SQL write detection in `database` tool by tokenizing SQL and detecting write/admin keywords beyond naive prefix checks.
- Hardened `inbox_zero` IMAP command construction:
  - Quoted IMAP credentials and folders.
  - Sanitized user-provided folder names for analyze/cleanup/trash-sender actions.
- Added Vault / OpenBao secret resolver backend (`OpenClaw.Security.Vault`): KV v2 read with token auth, TTL cache with single-flight and refresh-ahead, startup pre-warm via `IHostedService`, and `vault:<mount>/data/<path>#<key>` reference syntax. See `docs/security/vault.md`.
- Added `Security.Vault.Tls.CaCertPath` support: load a custom CA bundle (PEM file or directory) for Vault TLS validation; mutually exclusive with `Tls.SkipVerify`.
- Made `vault:` references fail closed: resolving a `vault:` ref while the Vault backend is disabled now throws `VaultNotConfiguredException` instead of silently falling back to the literal string.
- Account tokens now run PBKDF2 only on their first use in each gateway process, cutting a repeat verification from about 18 ms under the account store's global lock to microseconds. Later uses match the token by SHA-256 digest and still re-check revocation, expiry, the account's enabled state, and its role. Token use updates `lastLoginAtUtc` at most once a minute instead of rewriting the accounts file on every request.

### Memory Retention and Hardening

- Added opt-in memory retention configuration at `OpenClaw:Memory:Retention`:
  - `Enabled` (default `false`)
  - `RunOnStartup` (default `true`)
  - `SweepIntervalMinutes` (default `30`)
  - `SessionTtlDays` (default `30`)
  - `BranchTtlDays` (default `14`)
  - `ArchiveEnabled` (default `true`)
  - `ArchivePath` (default `./memory/archive`)
  - `ArchiveRetentionDays` (default `30`)
  - `MaxItemsPerSweep` (default `1000`)
- Added retention store abstraction (`IMemoryRetentionStore`) and new retention models:
  - `RetentionSweepRequest`
  - `RetentionSweepResult`
  - `RetentionStoreStats`
  - `RetentionRunStatus`
- Implemented retention sweep support in both file and sqlite memory stores.
- Added archive-before-delete behavior for expired sessions/branches with raw JSON archive envelopes.
- Added archive TTL purge behavior for old archive files.
- Added sqlite indexes to improve retention candidate queries:
  - `idx_sessions_updated_at`
  - `idx_branches_updated_at`
- Added proactive in-memory active-session expiry sweep (`SessionManager.SweepExpiredActiveSessions`) and wired it into periodic cleanup.
- Added background retention sweeper service (`PeriodicTimer`, overlap-safe with semaphore).
- Added retention admin endpoints:
  - `GET /memory/retention/status`
  - `POST /memory/retention/sweep` (supports `dryRun=true`)
- Extended doctor outputs (`/doctor`, `/doctor/text`) with retention config/status/stats and disabled-retention warnings for large persisted counts.
- Extended runtime metrics with retention counters and last-run status gauges.
- Corrected compaction validation semantics: when compaction is enabled, `CompactionThreshold` must be greater than `MaxHistoryTurns`.

### Usability/Safety Balance

- WebChat token persistence now defaults to session-only storage (`sessionStorage`).
- Added a `Remember` toggle to opt into persistent token storage (`localStorage`).

### Plugin Bridge

- A request outstanding when a plugin's Node.js process exits now fails with "The plugin bridge connection closed before the request completed." Previously it was reported as a cancellation, so the tool executor recorded a crashed plugin as a tool timeout and advised raising `Tooling.ToolTimeoutSeconds`, and a crash during the restart handshake stopped the restart retries. It is deliberately not an `IOException`, so the hybrid transport does not resend a request the child may already have run.
- Fixed a race in `BridgeTransportModes_RestartAfterChildExit`: it now waits for a reply from the replacement process before the next kill, instead of accepting a reply from the child that was about to exit.

### Tests

- Added `ToolApprovalServiceTests` for requester-bound approvals and admin override behavior.
- Added `GatewaySecurityHardeningTests` for public-bind hardening checks (WhatsApp and raw refs).
- Expanded `GatewaySecurityTests` for HMAC signature validation.
- Expanded `ConfigValidatorTests` for webhook-HMAC-secret and WhatsApp-app-secret validation.
- Added retention validation coverage in `ConfigValidatorTests`.
- Added `FileMemoryStoreRetentionTests` (archive/delete, protected sessions, archive failure handling, archive purge).
- Added `SqliteMemoryStoreRetentionTests` (archive/delete, protected sessions, max item cap, index creation, archive failure handling).
- Added `MemoryRetentionSweeperServiceTests` (manual sweep status/metrics and overlap prevention).
- Added proactive expiry coverage in `SessionManagerTests` (`SweepExpiredActiveSessions`).
- Expanded `NativePluginTests` with SQL write-bypass regression cases.
- Expanded `SecurityTests` with InboxZero folder-sanitization coverage.
- Added focused gateway/admin endpoint coverage for the typed integration API, MCP facade, route exposure, and the shared `OpenClaw.Client` MCP surface.

### Documentation

- Updated:
  - `README.md`
  - `QUICKSTART.md`
  - `USER_GUIDE.md`
  - `SECURITY.md`
  - `CHANGELOG.md`
  - `TOOLS_GUIDE.md`
- Updated dynamic routing docs to state current limitations, experimental maturity, and the need to avoid OpenSquilla-equivalent accuracy claims.

### Docker

- Fixed Docker runtime env var binding to use `OpenClaw__...` (ASP.NET configuration) for gateway bind/port/memory settings.
- Docker defaults now disable the JS plugin bridge on non-loopback binds (`OpenClaw__Plugins__Enabled=false`) unless explicitly enabled.
- Standardized default image name to `openclaw.net` for local builds and compose.
- Re-pushed Docker Hub images without provenance/SBOM to improve Docker Hub UI compatibility.
- Added `DOCKERHUB.md` as paste-ready repository overview content for Docker Hub.
