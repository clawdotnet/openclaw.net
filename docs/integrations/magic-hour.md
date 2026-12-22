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
- `OpenClaw:Tooling:ToolTimeoutSeconds` stops every tool call after 30 seconds by default, while the `wait_for_*_project` tools wait for several minutes by default. Tell the agent to pass `timeout_seconds: 20` and to wait again with the same id until the project is done. Raising `ToolTimeoutSeconds` above 300 also works, but it applies to every tool in the gateway.

## Approvals and credentials

- Generation tools spend Magic Hour credits. Before exposing them, set `OpenClaw:Tooling:RequireToolApproval` to `true` and **append** each one's agent-visible name to `OpenClaw:Tooling:ApprovalRequiredTools`. With `?profile=core` these are `magic_hour_generate_image`, `magic_hour_edit_image`, `magic_hour_create_video_from_text`, `magic_hour_create_video_from_image`, `magic_hour_create_lip_sync_video`, `magic_hour_swap_face_in_video`, `magic_hour_translate_video`, and `magic_hour_ai_voice_generator_create_audio`. Keep your existing approval entries. The default supervised list does not automatically cover Magic Hour tools.
- `magic_hour_create_credit_checkout` opens a credit purchase. Require approval for it as well.
- If you remove `?profile=core`, review the complete tool list and add the other generation tools and `magic_hour_delete_video_project`, `magic_hour_delete_image_project`, and `magic_hour_delete_audio_project`.
- The static header represents one Magic Hour account for every permitted caller. It is not a per-user credential.

After configuring approvals, restart the gateway and check its tool list. OpenClaw.NET discovers the server's tools and prefixes their agent-visible names with `magic_hour_` for this configuration. For example, look for `magic_hour_get_account_info`, `magic_hour_generate_image`, and `magic_hour_wait_for_image_project`.

## Example prompts

- "Check my Magic Hour plan and credit balance."
- "Generate a square product photo of a ceramic mug on a walnut desk in morning light. Tell me the project id, wait for it in steps of 20 seconds up to five times, then give me the download link. If it is still running after the fifth wait, stop and give me the project id."
- "Continue waiting for Magic Hour image project `PROJECT_ID`. Do not generate a new one."
- "Animate this photo into a 5-second vertical clip with a slow push-in: https://example.com/photo.jpg"

## Limitations

- This page is an example configuration. OpenClaw.NET has no compatibility tests for Magic Hour.
- Generation tools return a project id right away. The agent gets the result from the matching `wait_for_*_project` tool. If a wait times out or OpenClaw.NET stops it, the job is still running, so wait again with the same id instead of generating again.
- The native runtime allows ten tool iterations per turn by default, so a long video can outlast the turn. When the limit is reached, the runtime ends the turn with a fixed message and the agent cannot reply again. Ask it to stop after about five waits and give you the project id, then ask the agent in your next message to continue waiting for that project. Do not ask it to generate again.
- The server lists its tools even when the key is wrong. If every tool call returns "Authentication required", check `MAGIC_HOUR_AUTHORIZATION`.
- The server entry must not enable `DelegatedCredentials` for this setup: delegation replaces the static `Authorization` header, so leave it disabled (the default) when using a Magic Hour API key.
- If `MAGIC_HOUR_AUTHORIZATION` is unset, header resolution fails at startup for this server; set the variable before starting the gateway.
