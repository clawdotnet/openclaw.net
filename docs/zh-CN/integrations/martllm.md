# MartLLM

[MartLLM](https://martllm.com/?ref=agent:openclaw-net) 用一个账户和一个密钥，在多个模型上生成图片、视频、音乐、语音和 3D 模型。MartLLM 将这些能力以远程 MCP 服务器的形式提供，因此 OpenClaw.NET Agent 可以通过 MartLLM 的工具为请求报价、启动请求、等待任务完成并取得文件。

- MCP 端点：`https://api.martllm.com/mcp`（Streamable HTTP）
- 此配置使用 MartLLM API 密钥作为 `Authorization: Bearer` 请求头。MartLLM 也在 `https://api.martllm.com/mcp/connect` 支持 OAuth，但本指南不使用交互式 OAuth 流程。
- 仅查询价格的免密钥端点：`https://api.martllm.com/mcp/public`（`list_models`、`get_model`、`quote`；不生成任何内容，也不收费）
- MartLLM MCP 指南：https://martllm.com/docs/mcp

## 配置

MartLLM 是一个远程 HTTP MCP 服务器，因此它以 `Transport: "http"` 注册在 `OpenClaw:Plugins:Mcp:Servers` 下，其结构与[工具指南](../TOOLS_GUIDE.md#mcp-委托凭据)中的远程服务器示例相同。

在 [MartLLM 密钥页面](https://martllm.com/signup?ref=agent:openclaw-net&next=/dashboard/keys)创建 API 密钥。不要将密钥写入配置文件、Shell 历史记录或 Agent 提示词。如果从 Shell 启动网关，请先从密钥管理器将密钥提供为 `MARTLLM_API_KEY`，再构造完整的请求头值：

```bash
export MARTLLM_AUTHORIZATION="Bearer ${MARTLLM_API_KEY:?Set MARTLLM_API_KEY to your MartLLM API key first}"
```

如果网关作为服务运行，请通过服务的密钥配置将完整的 `Bearer <key>` 值注入 `MARTLLM_AUTHORIZATION`。在网关配置中使用 `env:` 引用它：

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

如果希望 Agent 无需密钥即可查询模型和价格，可再添加一个服务器，使用 `"Url": "https://api.martllm.com/mcp/public"`，且不设置 `Headers`。

如果只使用免密钥端点，请禁用 `martllm` 条目（或不添加它），只保留公共服务器。已启用的服务器若在 `env:` 请求头中引用了未设置的变量，会导致网关无法启动（MCP 注册表会重新抛出该错误，运行时初始化不会捕获它），因此在未设置 `MARTLLM_AUTHORIZATION` 时，不要让带密钥的条目保持启用：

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

在此配置下，Agent 可见名称来自 `martllm_public` 服务器 ID：`martllm_public_list_models`、`martllm_public_get_model` 和 `martllm_public_quote`。余额和任务类工具只存在于带密钥的 `martllm` 条目中。

## 审批与花费

- MartLLM 余额为预付费。生成内容的工具会从该密钥所属账户的余额中扣费。请为网关单独创建一个密钥，并为它设置花费上限和每日上限（Dashboard > Keys > Limits）；超出上限的请求会被拒绝，且不会扣费。
- 静态请求头代表该密钥服务于所有被允许的调用方，它不是按用户区分的凭据。
- 在开放会花费余额的工具之前，请将 `OpenClaw:Tooling:RequireToolApproval` 设为 `true`，并将每个已启用的花费类工具的 Agent 可见名称**追加**到 `OpenClaw:Tooling:ApprovalRequiredTools`。例如 `martllm_generate_image`、`martllm_edit_image`、`martllm_image_to_video`、`martllm_start_video`、`martllm_start_videos`、`martllm_start_music`、`martllm_make_speech` 和 `martllm_start_3d`。向 MartLLM 以外发布或发送内容的工具（例如 `martllm_publish_to` 和 `martllm_vault_call`）也应加入该列表。请检查完整的工具列表，并保留现有的审批条目。默认的受监督列表不会自动覆盖 MartLLM 工具。
- 保存的管理设置会在网关启动时覆盖配置文件中的 `RequireToolApproval` 和 `AutonomyMode`。如果之前保存过设置，请在控制台的 Settings 页面同步更新审批设置，并在开放付费工具前确认实际生效的值。 受监督模式也会启用工具审批，但仍需将付费工具加入审批列表。
- 如果每次付费或发布都需要单独确认，请使用一次性审批，并先撤销适用于该工具的可复用授权。会话授权或针对特定发送者的限时授权可能会自动批准同一工具的后续调用，即使参数或价格发生变化。
- 让 Agent 先调用 `martllm_quote`：它返回修正后的请求及其美元价格，不会生成任何内容。

配置好审批后，重启网关并检查其工具列表。在此配置下，OpenClaw.NET 会发现该服务器的工具，并为其 Agent 可见名称加上 `martllm_` 前缀。例如，可以查找 `martllm_list_models`、`martllm_quote`、`martllm_balance` 和 `martllm_get_job`。如果使用上文的仅免密钥配置，请改为查找 `martllm_public_` 开头的名称。

视频、音乐和 3D 模型以任务方式运行：启动工具返回任务 id，任务结束时 `martllm_wait_job` 或 `martllm_get_job` 会返回文件链接。

## 示例提示词

- "哪些视频模型可以生成 5 秒的 1080p 短片？每个要多少钱？先不要启动任何任务。"
- "为一段 6 秒的视频报价：日落时海滩上的一个玻璃瓶。我同意后再启动，并等待文件生成。"
- "我的 MartLLM 余额是多少？"

## 限制

- 在会话中调用工具时，网关会向 MartLLM 发送工具参数，并在 MCP `_meta` 中附带 `userId`（已认证的用户 ID 或发送者 ID）和 `sessionId`。免密钥端点也会收到这些信息。请勿在询价时提交机密内容。
- 此配置中的服务器条目不得启用 `DelegatedCredentials`：委托会替换静态的 `Authorization` 请求头，因此使用 MartLLM API 密钥时请保持禁用（默认值）。
- 如果在 `martllm` 条目启用时未设置 `MARTLLM_AUTHORIZATION`，请求头解析会抛出异常，网关将无法启动；请在启动网关前设置该变量，或按上文所示禁用该条目。

## 验证

本指南已对照 MartLLM 的在线 MCP 服务器（`tools/list`，以及在 `/mcp/public` 上一次不生成任何内容的免密钥 `quote`）和 OpenClaw.NET 的 MCP 与管理设置代码（`McpServerToolRegistry`、`AdminSettingsService`、`RuntimeInitializationExtensions`）进行检查。尚未通过 OpenClaw.NET 网关进行端到端运行，在完成之前请将此配置视为未经验证。
