---
name: quality-gate
description: "Use when verifying OpenClaw.NET changes or preparing a PR handoff with local checks, Quality Pass and optional PrQi."
---

# OpenClaw.NET verification

Read [AGENTS.md](../../../AGENTS.md) and the diff first. Identify affected consumers, permissions and failure paths. Capture a baseline before edits when feasible. For instructions-only changes check links, skill metadata and gate parsing. For behavior changes exercise the regression and the relevant checks below.

## Run from repository root

Follow the root restore, Release build, test and HelloAgent instructions. The example includes the build (with restore) and tests. Run the sample separately in a disposable environment with no provider credentials. Use focused xUnit regressions and report skipped integrations.

For package changes run all three central-package checks in AGENTS.md. For a changed tool, exercise a denied action, an allowed call and a cancelled invocation. For publish-sensitive paths verify the relevant trimmed or NativeAOT artifact and published workflow tests on the affected target. A managed build does not establish those claims.

The [Quality Pass profile](references/gates.example.json) is an **opt-in** Release build and solution test check. For a local run in an isolated checkout, inspect the commands, then copy it to `.quality-pass/gates.json` only if neither gate file exists. With the installed Quality Pass script, preview using `python <path-to-gate.py> --dir . --print`, then omit `--print` to run. Keep the example copy and generated state out of commits. Existing configuration and required CI take precedence. Do not weaken checks to use the example.

## Evidence and PR state

Use a focused Quality Pass review when available. Verify findings against callers. Retain finding IDs, distinguish existing failures from regressions using comparable evidence, and rerun affected checks after edits. Record commands, working directories, exit codes, counts, skips, redacted report locations and base/head. Missing tools, zero tests and stale results are gaps. Keep private logs out of source control.

PrQi is optional. Verify the installed CLI supports the 0.1.1 commands below. Replace placeholders with the PR number, current full head SHA and a fresh manifest exported by a compatible adapter. Status alone reports remote state. Only run import and gate with authentic current evidence for this repository and PR.

```text
prqi pr status <number> --repo clawdotnet/openclaw.net --json
prqi evidence import <manifest> --repo clawdotnet/openclaw.net --pr <number> --head <sha> --json
prqi pr gate <number> --repo clawdotnet/openclaw.net --expect-head <sha> --evidence <manifest> --json
```

If import fails, stop. Never reuse older success. Recheck scope and regenerate evidence when the base or head changes. If tooling, required checks or approvals are unavailable, report the gap as unverified. Leave merge and deployment to a separately authorized decision.
