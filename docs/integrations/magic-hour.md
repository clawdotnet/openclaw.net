# Magic Hour

[Magic Hour](https://magichour.ai) generates and edits images, video, and audio. It runs a remote MCP server, so an OpenClaw.NET agent can create an image, animate a photo, lip sync a clip, or translate a video through Magic Hour's tools.

- MCP endpoint: `https://mcp.magichour.ai/` (Streamable HTTP)
- Authentication for this setup: an `Authorization: Bearer` header with your Magic Hour API key. Magic Hour also supports OAuth, but this guide does not use an interactive OAuth flow.
- Magic Hour MCP guide: https://docs.magichour.ai/integration/model-context-protocol

## Configuration

Magic Hour is a remote HTTP MCP server, so it registers under `OpenClaw:Plugins:Mcp:Servers` with `Transport: "http"`, the same shape as the remote-server example in [TOOLS_GUIDE.md](../TOOLS_GUIDE.md#mcp-delegated-credentials).

Create an API key on the [Magic Hour developer page](https://magichour.ai/developer). Keep it out of config files, shell history, and agent prompts. In a shell, supply the key as `MAGIC_HOUR_API_KEY` from your secret manager, then construct the full header before launching the gateway:

```bash
export MAGIC_HOUR_AUTHORIZATION="Bearer ${MAGIC_HOUR_API_KEY:?Set MAGIC_HOUR_API_KEY to your Magic Hour API key first}"
```

If you run the gateway as a service, inject the full `Bearer <key>` value as `MAGIC_HOUR_AUTHORIZATION` through the service's secret configuration. Reference it with `env:` in the gateway configuration:

```json
{
  "OpenClaw": {
    "Plugins": {
      "Mcp": {
        "Enabled": true,
        "Servers": {
          "magic_hour": {
            "Enabled": true,
            "Transport": "http",
            "Url": "https://mcp.magichour.ai/?profile=core",
            "Headers": {
              "Authorization": "env:MAGIC_HOUR_AUTHORIZATION"
            }
          }
        }
      }
    }
  }
}
```

- `?profile=core` lists a smaller set of common tools. Remove it to list every Magic Hour tool, including film assembly, face swap, upscaling, and project deletion.
- `OpenClaw:Tooling:ToolTimeoutSeconds` limits a tool call to 30 seconds by default, while the `wait_for_*_project` tools may wait considerably longer. Tell the agent to pass `timeout_seconds: 20` and repeat with the same project ID only as needed. Increasing the gateway limit affects all tools and does not override independent HTTP or server timeouts.

## Approvals and credentials

- Generation tools spend Magic Hour credits. Before exposing them, set `OpenClaw:Tooling:RequireToolApproval` to `true` and **append** each one's agent-visible name to `OpenClaw:Tooling:ApprovalRequiredTools`. With `?profile=core` these are `magic_hour_generate_image`, `magic_hour_edit_image`, `magic_hour_create_video_from_text`, `magic_hour_create_video_from_image`, `magic_hour_create_lip_sync_video`, `magic_hour_swap_face_in_video`, `magic_hour_translate_video`, and `magic_hour_ai_voice_generator_create_audio`. Keep your existing approval entries. The default supervised list does not automatically cover Magic Hour tools.
- `magic_hour_create_credit_checkout` opens a credit purchase. Require approval for it as well.
- If you remove `?profile=core`, review the complete tool list and add the other generation tools and `magic_hour_delete_video_project`, `magic_hour_delete_image_project`, and `magic_hour_delete_audio_project`.
- The static header represents one Magic Hour account for every permitted caller. It is not a per-user credential. Restrict access to authorized users; account information, media and credits may be shared across sessions.

Keep agent access restricted during discovery and whenever the server changes. After setting approvals, restart the gateway and check the actual tool list. OpenClaw.NET prefixes agent-visible names with `magic_hour_` for this configuration. For example, look for `magic_hour_get_account_info`, `magic_hour_generate_image`, and `magic_hour_wait_for_image_project`. Review the provider's [tool and credit documentation](https://docs.magichour.ai/integration/model-context-protocol) and cover all spending and state-changing tools, including newly discovered names, before permitting agent use. Restart again after editing approval settings.

If every paid action or deletion needs a fresh prompt, review saved tool approvals and revoke matching grants for the session or channel and sender. Starting a new session alone does not clear a grant tied to the channel and sender.

## Example prompts

- "Check my Magic Hour plan and credit balance."
- "Generate a square product photo of a ceramic mug on a walnut desk in morning light. Do not wait for it. Give me the project id."
- "Wait for Magic Hour image project `PROJECT_ID` in steps of 20 seconds, up to five times, then give me the download link. Do not generate a new one."
- "Animate this photo into a 5-second vertical clip with a slow push-in: https://example.com/photo.jpg"

## Limitations

- This page is an example configuration. OpenClaw.NET has no compatibility tests for Magic Hour.
- Generation tools normally return a project ID. The agent gets the result from the matching `wait_for_*_project` tool. A local timeout does not establish whether a remote job is still running, completed or failed. Check the existing project using its ID rather than starting another generation. If a generation request times out before returning an ID, check the account's existing projects first to avoid duplicate jobs and charges.
- The native runtime allows ten tool iterations per turn by default, so a long video can outlast the turn. When the limit is reached, the runtime ends the turn with a fixed message and the agent cannot reply again. Ask for the project id in one message, then ask the agent to wait for that project in the next. Limit each message to about five waits and send it again if the project is still running. Do not ask it to generate again.
- The server lists its tools even when the key is wrong. If every tool call returns "Authentication required", check `MAGIC_HOUR_AUTHORIZATION`.
- Prompts, tool arguments and supplied media or media URLs go to the external service. In session calls OpenClaw.NET also sends `userId` (authenticated user ID or sender ID) and `sessionId` in MCP `_meta`, even without delegated credentials. Only send content and media you have permission to share and use, including consent for face or voice transformations. Obtain approval for paid actions and avoid submitting confidential inputs.
- The server entry must not enable `DelegatedCredentials` for this setup: delegation replaces the static `Authorization` header, so leave it disabled (the default) when using a Magic Hour API key.
- If `MAGIC_HOUR_AUTHORIZATION` is unset, header resolution fails at startup for this server; set the variable before starting the gateway.
