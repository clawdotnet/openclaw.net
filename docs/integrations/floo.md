# Floo

[Floo](https://getfloo.com) lets you build and run production web apps with your agent: hosting, Postgres, sign-in for people and agents, scheduled jobs, file storage, secrets, and logs. Floo exposes those capabilities as a remote MCP server, so an OpenClaw.NET agent can create apps, deploy them, read logs, and set environment variables through Floo's tools instead of a separate dashboard or CLI.

- MCP endpoint: `https://api.getfloo.com/mcp` (Streamable HTTP)
- Authentication: OAuth, or an `Authorization: Bearer` header with your Floo API key
- Floo MCP guide: https://getfloo.com/docs/guides/mcp

## Configuration

Floo is a remote HTTP MCP server, so it registers under `OpenClaw:Plugins:Mcp:Servers` with `Transport: "http"`, the same shape as the remote-server example in [TOOLS_GUIDE.md](../TOOLS_GUIDE.md#mcp-delegated-credentials).

Keep the key out of the config file. Header values pass through the gateway's secret resolver, so store the full header value in an environment variable and reference it with `env:`:

```bash
export FLOO_AUTHORIZATION="Bearer $FLOO_KEY"
```

```json
{
  "OpenClaw": {
    "Plugins": {
      "Mcp": {
        "Enabled": true,
        "Servers": {
          "floo": {
            "Enabled": true,
            "Transport": "http",
            "Url": "https://api.getfloo.com/mcp",
            "Headers": {
              "Authorization": "env:FLOO_AUTHORIZATION"
            }
          }
        }
      }
    }
  }
}
```

Restart the gateway after changing the configuration. Floo's tools (for example `list_orgs`, `list_apps`, `create_app`, `plan_deploy`, `list_deploys`, `get_logs`, and `set_env_var`) are then discovered from the server and available to the agent like any other MCP server's tools.

## Example prompts

- "List my Floo apps and show the latest deploy status for each one."
- "Create a new Floo app for an internal ticket tracker, then plan the first deploy."
- "Read the logs from the last failed deploy and tell me what went wrong."
- "Set the `STRIPE_API_KEY` environment variable on my Floo app from my local environment."

## Limitations

- The server entry must not enable `DelegatedCredentials` for this setup: delegation replaces the static `Authorization` header, so leave it disabled (the default) when using a Floo API key.
- Write tools change production apps. Keep the gateway's normal tool-approval settings in place for deploy and environment-variable changes.
- If `FLOO_AUTHORIZATION` is unset, header resolution fails at startup for this server; set the variable before starting the gateway.
