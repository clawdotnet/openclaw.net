# Health Vietnam

[Health Vietnam](https://healthvietnam.com) is a third-party medical reference, calculator suite, and multilingual healthcare directory. Its public remote MCP server is documented to provide medical guide searches, condition and drug references, calculator methodology, and healthcare directory queries without an API key or OAuth flow. See the provider's [MCP guide](https://github.com/healthvietnam/healthvietnam.com/blob/main/mcp/README.md) for the current inventory.

- MCP endpoint: `https://healthvietnam.com/mcp` (Streamable HTTP)
- Authentication: the provider documents public access without an API key or OAuth. The example supplies a normal client-identifying `User-Agent` header.
- Companion resources: the provider also lists installable skills, clinical calculators and health quizzes in its [resource repository](https://github.com/healthvietnam/healthvietnam.com), licensed CC-BY-4.0. Browser-local calculators and remote MCP calls have different data-handling boundaries.

## Configuration

Health Vietnam is a remote HTTP MCP server, so it registers under `OpenClaw:Plugins:Mcp:Servers` with `Transport: "http"`, matching the configuration fields in [TOOLS_GUIDE.md](../TOOLS_GUIDE.md#mcp-delegated-credentials).

```json
{
  "OpenClaw": {
    "Plugins": {
      "Mcp": {
        "Enabled": true,
        "Servers": {
          "healthvietnam": {
            "Enabled": true,
            "Transport": "http",
            "Url": "https://healthvietnam.com/mcp",
            "Headers": {
              "User-Agent": "OpenClaw.NET/1.0"
            }
          }
        }
      }
    }
  }
}
```

## Tools and safety posture

The provider documents 12 tools and reports that they advertise `readOnlyHint: true`:

- Medical knowledge: `search_medical_guides`, `get_medical_knowledge_graph`, `search_medical_hubs`, `list_health_topics`
- Clinical calculators & methodology: `recommend_clinical_tools`, `calculate_health_metric`, `get_clinical_methodology`, `get_health_quiz_methodology`, `calculate_vn_salary_benefits`
- Healthcare directory & careers: `search_medical_directory`, `search_healthcare_jobs`, `get_career_knowledge_graph`

After restarting the gateway, inspect the discovered tool list. For this configuration, OpenClaw.NET prefixes the agent-visible names with `healthvietnam_` (for example `healthvietnam_search_medical_guides` and `healthvietnam_get_clinical_methodology`). Public access does not require `DelegatedCredentials`; keep it disabled.

`readOnlyHint` is a server-supplied annotation, not a write restriction enforced by OpenClaw.NET ([MCP tool specification](https://modelcontextprotocol.io/specification/2025-11-25/server/tools#tool)). The endpoint can change its tools or behavior. Only connect to servers you trust. Restrict agent access during initial discovery and whenever the server changes. Set `OpenClaw:Tooling:RequireToolApproval` to `true` and append all discovered `healthvietnam_` tool names to `OpenClaw:Tooling:ApprovalRequiredTools` without removing existing entries. Restart the gateway after changing approvals; Native captures the list when the executor starts. Check that every discovered tool is covered before allowing agent use, and use a session that supports approval prompts.

Before testing, review the gateway’s tool approval policies and revoke any grants for the test tool that match the session or the channel and sender. A grant from an earlier session can bypass the prompt, so starting a new session alone is not enough. Test with a non-sensitive request, confirming that approval is requested before execution; cancel at the approval prompt if you do not need to contact the service.

## Example prompts

- "Use `healthvietnam_recommend_clinical_tools` to find the WHO Asia-Pacific BMI calculator and summarize its methodology with `healthvietnam_get_clinical_methodology`."
- "Look up the ICD-10 medical hub for dengue fever using `healthvietnam_search_medical_hubs`."
- "Search for public hospitals in Ho Chi Minh City using `healthvietnam_search_medical_directory`."

## Limitations

- Keep `DelegatedCredentials` disabled (the default): delegation replaces static headers, whereas this endpoint only expects a standard HTTP `User-Agent` header.
- Tool arguments are sent to the third-party server. For ordinary session calls, OpenClaw.NET also sends `userId` (the authenticated user ID, or the sender ID if unauthenticated) and `sessionId` in MCP `_meta`, including when credential delegation is disabled. Assess the privacy implications of sending these identifiers before enabling the server.
- Use public information and synthetic, non-identifying examples only. Do not submit patient names, IDs, medical records or other sensitive health information. Remote calls are not browser-local calculations.
- This integration is for reference and education. Its clinical content and calculator results have not been independently validated by OpenClaw.NET and should not be relied on for diagnosis or treatment decisions.
