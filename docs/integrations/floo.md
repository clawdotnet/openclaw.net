# Floo

[Floo](https://getfloo.com) lets you build and run production web apps with your agent: hosting, Postgres, sign-in for people and agents, scheduled jobs, file storage, secrets, and logs. Floo exposes those capabilities as a remote MCP server, so an OpenClaw.NET agent can create apps, deploy them, read logs, and set environment variables through Floo's tools instead of a separate dashboard or CLI.

- MCP endpoint: `https://api.getfloo.com/mcp` (Streamable HTTP)
- Authentication for this setup: an `Authorization: Bearer` header with your Floo API key. Although Floo also supports OAuth, this guide does not use an interactive OAuth flow.
- Floo MCP guide: https://getfloo.com/docs/guides/mcp

## Configuration

Floo is a remote HTTP MCP server, so it registers under `OpenClaw:Plugins:Mcp:Servers` with `Transport: "http"`, the same shape as the remote-server example in [TOOLS_GUIDE.md](../TOOLS_GUIDE.md#mcp-delegated-credentials).

Create an API key in [Floo settings](https://app.getfloo.com/settings). Keep it out of config files, shell history, and agent prompts. In a shell, supply the key as `FLOO_KEY` from your secret manager, then construct the full header before launching the gateway:

```bash
export FLOO_AUTHORIZATION="Bearer ${FLOO_KEY:?Set FLOO_KEY to your Floo API key first}"
```

If you run the gateway as a service, inject the full `Bearer <key>` value as `FLOO_AUTHORIZATION` through the service's secret configuration. Reference it with `env:` in the gateway configuration:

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

## Approvals and credentials

- Use a Floo key with only the permissions the gateway needs. The static header represents that key for every permitted caller; it is not a per-user credential.
- Before exposing write tools, set `OpenClaw:Tooling:RequireToolApproval` to `true` and **append** each enabled write tool's agent-visible name to `OpenClaw:Tooling:ApprovalRequiredTools`. Examples include `floo_create_app`, `floo_create_deploy`, `floo_write_files`, `floo_set_env_var`, and `floo_write_api`. Review the complete tool list, including generic write tools, and keep your existing approval entries. The default supervised list does not automatically cover Floo tools.
- Set secrets through the Floo dashboard or your approved secret-management workflow. Do not ask the agent to read secret values from its environment or pass them through a prompt or tool call.

After configuring approvals, restart the gateway and check its tool list. OpenClaw.NET discovers the server's tools and prefixes their agent-visible names with `floo_` for this configuration. For example, look for `floo_list_orgs`, `floo_list_apps`, `floo_list_deploys`, and `floo_get_logs`.

## Example prompts

- "List my Floo apps and show the latest deploy status for each one."
- "Plan a Floo deploy for an internal ticket tracker. Explain the next step without executing it."
- "Read the logs from the last failed deploy and tell me what went wrong."

## Limitations

- The server entry must not enable `DelegatedCredentials` for this setup: delegation replaces the static `Authorization` header, so leave it disabled (the default) when using a Floo API key.
- If `FLOO_AUTHORIZATION` is unset, header resolution fails at startup for this server; set the variable before starting the gateway.
