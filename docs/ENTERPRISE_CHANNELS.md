# Enterprise IM Channels

OpenClaw.NET supports first-class enterprise IM channel adapters for Feishu (Lark), DingTalk, and WeCom (WeChat Work). Each adapter is registered in gateway composition and supports hot-reloadable runtime configuration through admin channel config endpoints.

## Overview

| Channel | Adapter Class | Dedup | Media |
|---------|-------------|-------|-------|
| Feishu (飞书/Lark) | `FeishuChannel` | ✅ message dedup store | ✅ |
| DingTalk (钉钉) | `DingTalkChannel` | — | — |
| WeCom (企业微信) | `WeComChannel` | — | — |

All enterprise channels share the same operator model: DM policy, allowlists, and signature validation. Channel-specific configuration overrides are persisted via `ChannelConfigStore` and survive gateway restarts.

## Quick Start

### Feishu (Lark)

```jsonc
// In appsettings.json or equivalent config
{
  "Channels": {
    "Feishu": {
      "Enabled": true,
      "AppId": "<your-feishu-app-id>",
      "AppSecret": "<your-feishu-app-secret>",
      "VerificationToken": "<verification-token>",
      "EncryptKey": "<encrypt-key-if-used>",
      // When true (default), Gateway adds/removes a Feishu Typing reaction on the inbound message
      // while the agent turn is running (thinking icon).
      "TypingIndicator": true
    }
  }
}
```

Environment variables:
- `OPENCLAW_FEISHU_APP_ID`
- `OPENCLAW_FEISHU_APP_SECRET`
- `OPENCLAW_FEISHU_VERIFICATION_TOKEN`

#### Typing indicator (thinking icon)

When `TypingIndicator` is enabled, Gateway typing start/stop hooks call Feishu reaction APIs on the inbound `message_id`:

1. Start → `POST /im/v1/messages/{message_id}/reactions` with `emoji_type: Typing`
2. Stop / restart / dispose → `DELETE /im/v1/messages/{message_id}/reactions/{reaction_id}`

Requires the inbound message ID and an app with permission to send and delete message reactions (for example, `im:message.reactions:write_only`). Without the ID the hook is a no-op. Failures are logged without failing the agent turn. Failed deletions can be retried while the same app ID is configured. When changing app IDs, the adapter attempts cleanup with the old credentials, then discards any remaining tracking entries and logs a warning.

#### Multi-account (`Accounts` map)

Feishu supports the official account map. `ChannelId` remains `feishu`; inbound/outbound messages carry `AccountId`.

```json
"Feishu": {
  "Enabled": true,
  "AppIdRef": "env:FEISHU_APP_ID",
  "AppSecretRef": "env:FEISHU_APP_SECRET",
  "GroupPolicy": "open",
  "TypingIndicator": true,
  "Accounts": {
    "default": {},
    "team-bot": {
      "AppIdRef": "env:FEISHU_APP_ID_team-bot",
      "AppSecretRef": "env:FEISHU_APP_SECRET_team-bot"
    }
  }
}
```

- `"default": {}` reuses the root AppId/AppSecret/refs and root policy (`GroupPolicy`, allowlists, `MaxInboundChars`, mention/media/typing flags).
- Named accounts inherit **policy** from root when a field is omitted (or left at the type default). They do **not** inherit root credentials: supply direct AppId/AppSecret, explicit refs, or keyed env vars (`env:FEISHU_APP_ID_{key}` / `env:FEISHU_APP_SECRET_{key}`; key kept as-is, including hyphens).
- An empty `Accounts` map starts only `default` (single-bot root config).
- **Inheritance (non-nullable config):** there is no per-field “explicitly unset” marker. For `default`, JSON `{}` means credentials and policy from root. For other keys, `{}` means policy from root plus keyed env credentials (not the root AppId/Secret).
- **Disable an account:** remove its key from `Accounts` (do not rely on `Enabled: false` alone when the entry still has credentials or non-default policy — those stay treated as active). To disable the final root/`default` bot, set root `Enabled` to `false` — removing `default` from an otherwise empty map recreates `default`.
- **Session identity:** `default` (and empty-map single-bot) keep Gateway’s legacy key `feishu:{peer}` (`peer` = group chat ID or DM open ID), so existing default-bot history stays. Named accounts use `feishu:{accountId}:{peer}` with a lower-case, escaped account key, so different bots do not share a session.
- **Admin editor:** the web channel form does not edit `Accounts`. Saves omitting the map, or passing an empty map, preserve the server’s current accounts. To switch to the root/default bot only, send the full Feishu configuration with `"Accounts": {"default": {}}`. DELETE override instead restores appsettings, which may itself specify named accounts.
- Runtime composition uses `FeishuChannel` as a multi-account facade over N× `FeishuClient`.
- Typing reactions are routed to the child client for the resolved `AccountId`.

### DingTalk

```jsonc
{
  "Channels": {
    "DingTalk": {
      "Enabled": true,
      "AppKey": "<your-dingtalk-app-key>",
      "AppSecret": "<your-dingtalk-app-secret>",
      "CorpId": "<corp-id>"
    }
  }
}
```

### WeCom

```jsonc
{
  "Channels": {
    "WeCom": {
      "Enabled": true,
      "CorpId": "<corp-id>",
      "AgentId": "<agent-id>",
      "Secret": "<agent-secret>",
      "Token": "<callback-token>",
      "EncodingAesKey": "<encoding-aes-key>"
    }
  }
}
```

## Admin Channel Config

Channel configuration can be managed at runtime through admin endpoints without editing config files directly:

| Method | Endpoint | Purpose |
|--------|----------|---------|
| `GET` | `/admin/channels/{channelId}` | Get channel config |
| `POST` | `/admin/channels/{channelId}/update` | Update channel config |
| `DELETE` | `/admin/channels/{channelId}/override` | Remove channel config override |

Reading and modifying these channel configurations require the admin role. Feishu returns configured secret references to its editor. Resolved reference values remain inside the channel runtime.

Overrides written through the admin API are persisted in `ChannelConfigStore` and take precedence over file-based configuration. They survive gateway restarts.

## Feishu Message Deduplication

The Feishu channel includes a built-in message deduplication store (`FeishuMessageDedup`) to prevent duplicate message processing caused by Feishu's callback retry mechanism. Dedup entries are keyed by message ID and have a configurable TTL.

## Security

All enterprise channels follow the same security model as existing channels:
- DM policy controls who can interact with the agent
- Allowlists restrict sender access
- Signature validation verifies inbound webhook authenticity
- Tokens and secrets are resolved through the standard `SecretResolver` pipeline

## Related Docs

- [Capability Matrix](CAPABILITY_MATRIX.md) — channel capability lanes
- [Glossary](GLOSSARY.md) — enterprise channel definitions
- [Security](../SECURITY.md) — overall security posture
- [Teams Setup](TEAMS_SETUP.md) — Microsoft Teams channel
- [WhatsApp Setup](WHATSAPP_SETUP.md) — WhatsApp channel

## Delivery outcomes

See [Channel delivery outcomes](CHANNEL_DELIVERY.md) for provider acceptance, policy suppression, partial sends, cancellation, uncertain outcomes, and retry behavior across adapters.
