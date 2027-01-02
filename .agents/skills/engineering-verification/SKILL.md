---
name: engineering-verification
description: "Use for recall, ranking, context budgets and memory changes in OpenClaw.NET."
---

# Memory and retrieval evaluation

1. Compare the existing retriever and candidate on the same synthetic corpus and query set. Include absent answers, revoked access, two sessions with similar text and stale data. Enforce access before content reaches a model, trace or cache.
2. Measure hit rate at a fixed cutoff, wrong-source rate, context bytes, latency and allocations. Record sample size, seed, budget, versions and variance. Use BenchmarkDotNet for a repeatable in-process hot path. Use end-to-end replay for retrieval and tool workloads.
3. Keep storage adapters optional. A new index needs a measured gap, exact-search baseline, filtered recall, memory and build cost, plus rollback. Never require a database service for the default runtime to satisfy a benchmark.
4. Report deterministic replay separately from live model evaluation. Fixtures can establish visibility and isolation. Only representative approved evaluations can support answer-quality claims.

## Verification

Use the [repository gate](../quality-gate/SKILL.md) for commands and evidence. Include the affected boundary, the failure case exercised and any untested environments.
