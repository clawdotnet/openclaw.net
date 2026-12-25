# Harness snapshot identity

A harness snapshot identifies captured behavioral inputs for a runtime. It records a digest for each input and explicitly lists missing inputs. A snapshot ID has the form `hs_` followed by 32 lowercase hexadecimal characters. A snapshot does not contain the material needed to recreate a run, such as mutable memory, the user input, external service state, or the exact provider build.

`HarnessEvolutionProposal.ProposalFingerprint` deduplicates review proposals. `HarnessVersionDependency` represents shared-state resource versions. Harness snapshot IDs serve a separate purpose and should be stored separately.

## Version 1 digest

Compute each content digest as lowercase SHA-256 of the input's UTF-8 text. Sort input records by kind and then by name using ordinal comparison. Sort and deduplicate missing input names using the same comparison. Hash the following UTF-8 preimage, with a newline after each line.

```text
openclaw-harness-snapshot/v1
<runtime>
input
<kind>
<name>
<full content SHA-256>
...repeat for each input...
missing
<missing name>
...repeat for each missing input...
```

The first 32 hexadecimal characters of that hash form the ID suffix. Runtime is `native` or `maf`. Coverage is derived from the missing-input list. Creation time and UTF-16 content length are descriptive hints outside the digest. Verification does not authenticate these fields; use independent trusted data for retention and audit attribution. `HarnessCanonicalJson` sorts object keys before hashing a typed configuration value, preserving array order and numeric spelling. Duplicate object keys are rejected.

## Enable runtime attribution

Set `OpenClaw:Learning:HarnessIdentityEnabled` to `true` in Gateway configuration and restart. The setting defaults to `false`. The Native and Microsoft Agent Framework (MAF) runtimes publish definitions on startup and when skills or the workspace MCP tool catalog reload. Existing captures keep their original attribution.

The runtimes attach the opening definition ID and a runtime-generated turn ID to supported history and usage records. Tool invocations and their audit entries also share a runtime-generated invocation ID. Ordinary, streaming, compaction, and meta-skill execution use these keys where the runtime records an event. A delegated sub-agent runs without capture. Checkpoint resume creates a new turn ID and preserves earlier attribution. Native runtime resumes also reference the checkpoint ID.

The session retains up to 128 terminal attribution records. `stable` means the observed definition stayed at one generation. `mixed` means the active generation changed before the turn closed, even when the definition returned to the same ID. `incomplete` means the turn opened without a definition ID. This status tracks changes to the captured inputs. Snapshot coverage is separately incomplete for the missing inputs listed below. Treat a mixed turn, a missing terminal record, or an unresolved manifest as ineligible for comparison.

In both runtimes, a nonblank request that uses private context rebuilds the prompt if any loaded skill has projection contracts. This can reread workspace prompt files such as `AGENTS.md`. An edit to those files without a skill reload can change the prompt sent to the model while the cached definition and `stable` status remain unchanged. Without projection, the ordinary private-context prompt uses the cached workspace text.

The authenticated `/admin/trajectory/export` endpoint includes recorded snapshot IDs when requested with `includeHarnessIdentity=true`. Anonymized exports omit them, and trajectory exports do not include turn IDs, invocation IDs, or terminal attribution statuses. Other authorized session, usage, and diagnostic views may expose the correlation IDs carried by their underlying records. A failed definition reload leaves subsequent attribution incomplete and logs a warning until the next successful capture; it does not reuse an ID for a potentially changed definition.

Enable the optional [harness evidence archive](HARNESS_EVIDENCE_ARCHIVE.md) to retain a private, joined copy of evidence for a turn and inspect gaps in its capture. Two calls with the same definition can see different tools or skills. Use the [per-call evidence](HARNESS_EVIDENCE_ARCHIVE.md#per-call-evidence) to compare what the runtime advertised after filtering.

## Private storage

The Gateway writes manifests asynchronously under `Memory.StoragePath/harness-snapshots/`. A full queue or a failed save leaves the ID unresolved until a later publication succeeds. Turns can complete while writes are pending or the store is unavailable.

Use one store instance for writes to a dedicated application-owned directory. Each manifest is capped at 1 MiB and validated on load. The inventory lists only manifests that pass read validation. The default capacity is 1,000 manifest filenames: unrelated files are ignored, but corrupt manifests still occupy space until an operator removes them. On Unix, new directories and files use owner-only permissions, and the store refuses a shared directory. On Windows, the caller must provision an application data location with a private inherited ACL; the store neither sets nor validates Windows ACLs. A manifest contains labels and hashes, so keep it private and exclude credentials, endpoint URLs, filesystem paths, and raw input content. Hashes can retain identifying information.

## Runtime input inventory

| Input | Kind / name | Coverage | Notes |
| --- | --- | --- | --- |
| Assembled system prompt | `system_prompt` / `assembled` | Definition | Hash the cached prompt built when skills are applied, including workspace text and skill index metadata. The definition omits generated skill and resource paths and does not hash the rebuilt prompt for a projection turn. |
| Each loaded skill body | `skill` / skill name | Definition | Use `SkillDefinition.Instructions`. |
| Skill resources and scripts | — | Missing when present | Report `skill_resources`. |
| Registered tools | `tool` / tool name | Definition | Use descriptions and parameter/output schemas where available. |
| Compiled tool hooks | `hook` / `order` | Definition | Type names in registration order. |
| Runtime build | `setting` / `runtime.version` | Definition when available | Record gaps in build provenance. |
| Base provider, model, fallbacks, maximum tokens and temperature | `setting` / `llm.*` | Definition | These are base defaults, not selected profile settings. Both runtimes take base maximum tokens and temperature at startup; admin changes to those defaults require a restart. Exclude credentials, endpoints, and headers. |
| Model profiles and their overrides | — | Missing | Report `model_profiles`. Use actual provider and model from turn usage as separate provenance; a snapshot alone does not verify the effective profile. |
| History, iteration, compaction, approval, parallelism and tool timeout settings | `setting` / `runtime.*` | Definition | Effective scalar values. The MAF manifest marks runtime parallelism as missing. |
| Memory recall configuration | `setting` / `memory.recall` | Definition | Canonical JSON of the typed recall settings. |
| Turn routing policy | — | Missing | Report `routing_policy`. |
| Tool presets and per-session toolsets | — | Missing | Report `tool_presets`. |
| Delegation profiles and sub-agent runtimes | — | Missing | Report `delegation_profiles` and mark delegated runs unattributed. |
| Dynamic plugin hooks | — | Missing | Report `plugin_hooks`. |
| Route prompt override, response mode, audience prompt, skill projection and advertised toolset | — | Missing | Report `turn_overrides`. The optional evidence archive records the advertised tool declarations and visible skill IDs separately. Prompt overrides, projection text and provider-side changes remain outside this digest. |
| Skill metadata and other runtime settings | — | Missing | Report `skill_runtime_metadata`, `skill_locations` when skills are present, and `other_runtime_settings`. |
| Credentials, endpoints, filesystem paths, timestamps and counters | — | Excluded from the hash | Keep secrets out of structured inputs. |
