# MartLLM

[MartLLM](https://martllm.com/?ref=agent:openclaw-net) makes pictures, videos, music, speech and 3D models from one account and one key, across many models. It exposes them as a remote MCP server, so an OpenClaw.NET agent can price a request, start it, wait for the job and get the file through MartLLM's tools.

- MCP endpoint: `https://api.martllm.com/mcp` (Streamable HTTP)
- Authentication for this setup: an `Authorization: Bearer` header with your MartLLM API key. MartLLM also supports OAuth at `https://api.martllm.com/mcp/connect`; this guide does not use an interactive OAuth flow.
- Keyless endpoint for prices only: `https://api.martllm.com/mcp/public` (`list_models`, `get_model`, `quote`; it makes nothing and charges nothing)
- MartLLM MCP guide: https://martllm.com/docs/mcp

## Configuration

MartLLM is a remote HTTP MCP server, so it registers under `OpenClaw:Plugins:Mcp:Servers` with `Transport: "http"`, the same shape as the remote-server example in [TOOLS_GUIDE.md](../TOOLS_GUIDE.md#mcp-delegated-credentials).

Create an API key on the [MartLLM keys page](https://martllm.com/signup?ref=agent:openclaw-net&next=/dashboard/keys). Keep it out of config files, shell history, and agent prompts. In a shell, supply the key as `MARTLLM_API_KEY` from your secret manager, then construct the full header before launching the gateway:

```bash
export MARTLLM_AUTHORIZATION="Bearer ${MARTLLM_API_KEY:?Set MARTLLM_API_KEY to your MartLLM API key first}"
```

If you run the gateway as a service, inject the full `Bearer <key>` value as `MARTLLM_AUTHORIZATION` through the service's secret configuration. Reference it with `env:` in the gateway configuration:

```json
{
  "OpenClaw": {
    "Plugins": {
      "Mcp": {
        "Enabled": true,
        "Servers": {
          "martllm": {
            "Enabled": true,
            "Transport": "http",
            "Url": "https://api.martllm.com/mcp",
            "Headers": {
              "Authorization": "env:MARTLLM_AUTHORIZATION"
            }
          }
        }
      }
    }
  }
}
```

To let an agent look up models and prices without a key, add a second server with `"Url": "https://api.martllm.com/mcp/public"` and no `Headers`.

For keyless-only use, disable the `martllm` entry (or leave it out) and keep only the public server. An enabled server whose `env:` header names an unset variable makes the gateway fail to start (the MCP registry rethrows the error and runtime initialization does not catch it), so the keyed entry must not stay enabled without `MARTLLM_AUTHORIZATION`:

```json
{
  "OpenClaw": {
    "Plugins": {
      "Mcp": {
        "Enabled": true,
        "Servers": {
          "martllm": { "Enabled": false },
          "martllm_public": {
            "Enabled": true,
            "Transport": "http",
            "Url": "https://api.martllm.com/mcp/public"
          }
        }
      }
    }
  }
}
```

With this configuration the agent-visible names come from the `martllm_public` server ID: `martllm_public_list_models`, `martllm_public_get_model` and `martllm_public_quote`. Balance and job tools exist only on the keyed `martllm` entry.

## Approvals and spending

- MartLLM balances are prepaid. Tools that make something spend from the balance of the key's account. Give the gateway its own key and set a spending limit and a daily cap on it (Dashboard > Keys > Limits); a request over the cap is refused and nothing is charged.
- The static header represents that key for every permitted caller; it is not a per-user credential.
- Before exposing spending tools, set `OpenClaw:Tooling:RequireToolApproval` to `true` and **append** each enabled spending tool's agent-visible name to `OpenClaw:Tooling:ApprovalRequiredTools`. Examples include `martllm_generate_image`, `martllm_edit_image`, `martllm_image_to_video`, `martllm_start_video`, `martllm_start_videos`, `martllm_start_music`, `martllm_make_speech`, and `martllm_start_3d`. Tools that post or send outside MartLLM (for example `martllm_publish_to` and `martllm_vault_call`) also belong on the list. Review the complete tool list and keep your existing approval entries. The default supervised list does not automatically cover MartLLM tools.
- Saved dashboard settings override `RequireToolApproval` and `AutonomyMode` at startup. If you have saved settings, update them on the Settings page too and check the effective values before enabling paid tools. Supervised mode also enables approval checks, but you still need to list the paid tools.
- If every purchase or publication needs confirmation, revoke any matching reusable grants and approve one call at a time. A session or timed sender grant can approve another call to the same tool without a new prompt, even if the arguments or price change.
- Ask the agent to call `martllm_quote` first: it returns the corrected request and its price in US dollars without making anything.

After configuring approvals, restart the gateway and check its tool list. OpenClaw.NET discovers the server's tools and prefixes their agent-visible names with `martllm_` for this configuration. For example, look for `martllm_list_models`, `martllm_quote`, `martllm_balance`, and `martllm_get_job`. In the keyless-only setup above, look for the `martllm_public_` names instead.

Videos, music and 3D models are jobs: the start tool returns a job id, and `martllm_wait_job` or `martllm_get_job` returns the file link when the job ends.

## Example prompts

- "Which video models can make a 5-second 1080p clip, and what does each one cost? Don't start anything."
- "Quote a 6-second video of a glass bottle on a beach at sunset, then start it once I say yes and wait for the file."
- "What is my MartLLM balance?"

## Limitations

- In a session, the gateway sends tool arguments to MartLLM along with `userId` (authenticated user ID or sender ID) and `sessionId` in MCP `_meta`. This also applies to the keyless endpoint. Keep confidential material out of quote requests.
- The server entry must not enable `DelegatedCredentials` for this setup: delegation replaces the static `Authorization` header, so leave it disabled (the default) when using a MartLLM API key.
- If `MARTLLM_AUTHORIZATION` is unset while the `martllm` entry is enabled, header resolution throws and the gateway fails to start; set the variable before starting the gateway, or disable the entry as shown above.

## Verification

This guide was checked against MartLLM's live MCP server (`tools/list`, and a keyless `quote` on `/mcp/public` that made nothing) and against OpenClaw.NET's MCP and admin settings code (`McpServerToolRegistry`, `AdminSettingsService`, `RuntimeInitializationExtensions`). It has not yet been run end to end through an OpenClaw.NET gateway, so treat the setup as unverified until it has.
