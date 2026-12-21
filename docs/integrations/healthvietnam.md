# Health Vietnam

[Health Vietnam](https://healthvietnam.com) is an open-access clinical reference, WHO Asia-Pacific calculator suite, and 15-language healthcare directory ([healthvietnam/healthvietnam.com](https://github.com/healthvietnam/healthvietnam.com), `CC-BY-4.0`). Its public remote MCP server lets an OpenClaw.NET agent search medical guides, look up ICD-10 condition and ATC drug hubs, inspect deterministic clinical calculator methodology, and query Vietnam's healthcare directory without requiring an API key or OAuth flow.

- MCP endpoint: `https://healthvietnam.com/mcp` (Streamable HTTP)
- Authentication: zero-auth read-only access (no API key or OAuth required; send a non-default `User-Agent` header in `Headers` because the upstream CDN/WAF returns `403` to default scraper user-agents)
- Companion resources: `5` installable `SKILL.md` modules under `skills/`, `60` browser-private clinical calculators (60/60 via MCP), `52` interactive health quizzes, and 15-language medical guides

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

All 12 exposed MCP tools declare `readOnlyHint: true` (no state mutation or write operations):

- Medical knowledge: `search_medical_guides`, `get_medical_knowledge_graph`, `search_medical_hubs`, `list_health_topics`
- Clinical calculators & methodology: `recommend_clinical_tools`, `calculate_health_metric`, `get_clinical_methodology`, `get_health_quiz_methodology`, `calculate_vn_salary_benefits`
- Healthcare directory & careers: `search_medical_directory`, `search_healthcare_jobs`, `get_career_knowledge_graph`

After restarting the gateway, OpenClaw.NET discovers these tools and prefixes their agent-visible names with `healthvietnam_` (for example `healthvietnam_search_medical_guides` and `healthvietnam_get_clinical_methodology`). Because every tool is read-only and unauthenticated, `DelegatedCredentials` is not needed and should remain disabled.

## Example prompts

- "Use `healthvietnam_recommend_clinical_tools` to find the WHO Asia-Pacific BMI calculator and summarize its methodology with `healthvietnam_get_clinical_methodology`."
- "Look up the ICD-10 medical hub for dengue fever using `healthvietnam_search_medical_hubs`."
- "Search verified public hospitals in Ho Chi Minh City using `healthvietnam_search_medical_directory`."

## Limitations

- Keep `DelegatedCredentials` disabled (the default): delegation replaces static headers, whereas this endpoint only expects a standard HTTP `User-Agent` header.
- Do not pass patient names, national IDs, or sensitive PHI in MCP tool queries.
