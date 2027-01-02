---
name: dotnet-ai
description: "Use for tool execution, agent sessions, provider adapters and streaming in OpenClaw.NET."
---

# Runtime and provider review

1. Trace a request from gateway to runtime, policy, tool execution and returned event. Use the existing runtime. When a new optional provider needs a portable chat or embedding interface, evaluate Microsoft.Extensions.AI against streaming, cancellation and tool-call fidelity. Consider Microsoft Agent Framework only at an optional interoperability boundary with a demonstrated workflow or handoff requirement. Keep the default dependency graph unchanged.
2. Scope tool IDs and approvals to the requesting principal, session and validated arguments. Exercise malformed arguments, an untrusted instruction in a tool result, a duplicate call ID and resumption after cancellation. Assert that denial prevents execution and that resumed runs cannot repeat a committed effect.
3. Keep one retry owner. Disable unsafe retries and never replay a partially streamed tool call. Use a fake client or WireMock.Net for rate limits, partial responses and disconnects. Bound time, steps and tokens. Redact tool payloads and prompts from telemetry.
4. Verify optional adapters disabled and enabled. Check unsupported capabilities fail explicitly. Preserve trim-safe serialization and compare actual published behavior before claiming compatibility.

## Verification

Use the [repository gate](../quality-gate/SKILL.md) for commands and evidence. Include the affected boundary, the failure case exercised and any untested environments.
