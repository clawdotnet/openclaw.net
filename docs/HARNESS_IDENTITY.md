# Harness snapshot identity

**Status:** The Core contracts and file store are available. Runtime capture is planned for PR 1b.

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

## Private storage

Use one store instance for writes to a dedicated application-owned directory. Each manifest is capped at 1 MiB and validated on load. The inventory lists only manifests that pass read validation. The default capacity is 1,000 manifest filenames: unrelated files are ignored, but corrupt manifests still occupy space until an operator removes them. On Unix, new directories and files use owner-only permissions, and the store refuses a shared directory. On Windows, the caller must provision an application data location with a private inherited ACL; the store neither sets nor validates Windows ACLs. A manifest contains labels and hashes, so keep it private and exclude credentials, endpoint URLs, filesystem paths, and raw input content. Hashes can retain identifying information.

## Runtime input inventory for PR 1b

All rows are planned. PR 1b should claim captured inputs only after tests verify the applicable activation path.

| Input | Kind / name | Planned coverage | Notes |
| --- | --- | --- | --- |
| Assembled system prompt | `system_prompt` / `assembled` | Definition | Hash the cached prompt built when skills are applied, including the workspace text and skill index it uses. |
| Each loaded skill body | `skill` / skill name | Definition | Use `SkillDefinition.Instructions`. |
| Skill resources and scripts | — | Missing when present | Report `skill_resources`. |
| Registered tools | `tool` / tool name | Definition | Use descriptions and parameter/output schemas where available. |
| Compiled tool hooks | `hook` / `order` | Definition | Type names in registration order. |
| Runtime build | `setting` / `runtime.version` | Definition when available | Record gaps in build provenance. |
| Provider, model, fallbacks, max tokens and temperature | `setting` / `llm.*` | Definition | Exclude credentials, endpoints, and headers. Record actual provider and model used as turn provenance. |
| History, iteration, compaction, approval, parallelism and tool timeout settings | `setting` / `runtime.*` | Definition | Effective scalar values. |
| Memory recall configuration | `setting` / `memory.recall` | Definition | Canonical JSON of the typed recall settings. |
| Turn routing policy | — | Missing | Report `routing_policy`. |
| Tool presets and per-session toolsets | — | Missing | Report `tool_presets`. |
| Delegation profiles and sub-agent runtimes | — | Missing | Report `delegation_profiles` and mark delegated runs unattributed. |
| Dynamic plugin hooks | — | Missing | Report `plugin_hooks`. |
| Route prompt override, response mode, audience prompt, skill projection and advertised toolset | — | Turn provenance | Record separately from the definition hash. |
| Credentials, endpoints, filesystem paths, timestamps and counters | — | Excluded from the hash | Keep secrets out of structured inputs. |
