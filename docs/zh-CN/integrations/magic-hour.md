# Magic Hour

[Magic Hour](https://magichour.ai) 用于生成和编辑图片、视频与音频。它提供远程 MCP 服务器，因此 OpenClaw.NET Agent 可以通过 Magic Hour 的工具生成图片、让照片动起来、为视频对口型或翻译视频。

- MCP 端点：`https://mcp.magichour.ai/`（Streamable HTTP）
- 此配置使用 Magic Hour API 密钥作为 `Authorization: Bearer` 请求头。Magic Hour 也支持 OAuth，但本指南不使用交互式 OAuth 流程。
- Magic Hour MCP 指南：https://docs.magichour.ai/integration/model-context-protocol

## 配置

Magic Hour 是一个远程 HTTP MCP 服务器，因此它以 `Transport: "http"` 注册在 `OpenClaw:Plugins:Mcp:Servers` 下，其结构与[工具指南](../TOOLS_GUIDE.md#mcp-委托凭据)中的远程服务器示例相同。

在 [Magic Hour 开发者页面](https://magichour.ai/developer)创建 API 密钥。不要将密钥写入配置文件、Shell 历史记录或 Agent 提示词。如果从 Shell 启动网关，请先从密钥管理器将密钥提供为 `MAGIC_HOUR_API_KEY`，再构造完整的请求头值：

```bash
export MAGIC_HOUR_AUTHORIZATION="Bearer ${MAGIC_HOUR_API_KEY:?Set MAGIC_HOUR_API_KEY to your Magic Hour API key first}"
```

如果网关作为服务运行，请通过服务的密钥配置将完整的 `Bearer <key>` 值注入 `MAGIC_HOUR_AUTHORIZATION`。在网关配置中使用 `env:` 引用它：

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

- `?profile=core` 只列出一组常用工具。去掉该参数会列出 Magic Hour 的全部工具，包括影片合成、换脸、放大和删除项目。
- `OpenClaw:Tooling:ToolTimeoutSeconds` 默认将工具调用限制在 30 秒内，而 `wait_for_*_project` 工具的等待时间可能更长。请让 Agent 传入 `timeout_seconds: 20`，并仅在需要时使用同一项目 ID 再次等待。提高网关限制会影响所有工具，但不会覆盖独立的 HTTP 或服务器超时限制。

## 审批与凭据

- 生成类工具会消耗 Magic Hour 积分。向 Agent 开放之前，请将 `OpenClaw:Tooling:RequireToolApproval` 设为 `true`，并将每个生成工具的 Agent 可见名称**追加**到 `OpenClaw:Tooling:ApprovalRequiredTools`。使用 `?profile=core` 时，它们是 `magic_hour_generate_image`、`magic_hour_edit_image`、`magic_hour_create_video_from_text`、`magic_hour_create_video_from_image`、`magic_hour_create_lip_sync_video`、`magic_hour_swap_face_in_video`、`magic_hour_translate_video` 和 `magic_hour_ai_voice_generator_create_audio`。请保留已有的审批条目。默认的监督模式列表不会自动覆盖 Magic Hour 工具。
- `magic_hour_create_credit_checkout` 会打开积分购买页面，也应要求审批。
- 如果去掉 `?profile=core`，请检查完整的工具列表，并加入其他生成工具以及 `magic_hour_delete_video_project`、`magic_hour_delete_image_project` 和 `magic_hour_delete_audio_project`。
- 所有获准调用的用户共用该请求头对应的 Magic Hour 账户；它不是按用户划分的凭据。请仅允许获授权的用户访问；账户信息、媒体及积分可能在会话之间共享。

在发现工具及服务器发生变化时，限制 Agent 访问。设置好审批后，重启网关并检查实际工具列表。在此配置下，OpenClaw.NET 会为 Agent 可见的工具名称添加 `magic_hour_` 前缀，例如 `magic_hour_get_account_info`、`magic_hour_generate_image` 和 `magic_hour_wait_for_image_project`。参阅服务提供方的[工具与积分文档](https://docs.magichour.ai/integration/model-context-protocol)，确认所有消耗积分或更改状态的工具（包括新发现的工具）均已纳入审批后再允许 Agent 使用。修改审批设置后需再次重启。

如果每次付费或删除操作都必须单独确认，请检查网关中已保存的工具授权，并撤销与该工具及当前会话或渠道和发送者匹配的授权。即使新建会话，之前授予同一渠道和发送者的权限也可能跳过审批提示。

## 示例提示词

- “查看我的 Magic Hour 套餐和积分余额。”
- “生成一张方形产品图：晨光下胡桃木书桌上的陶瓷杯，不要等待结果，请给我项目 ID。”
- “等待 Magic Hour 图片项目 `PROJECT_ID`，每次等待 20 秒，最多等待五次，完成后给我下载链接。不要重新生成。”
- “把这张照片做成 5 秒的竖屏视频，镜头缓慢推进：https://example.com/photo.jpg”

## 限制

- 本页是配置示例。OpenClaw.NET 没有针对 Magic Hour 的兼容性测试。
- 生成类工具通常会返回项目 ID，Agent 再用对应的 `wait_for_*_project` 工具获取结果。本地超时无法确定远程任务是否仍在运行、已完成或已失败。请使用项目 ID 检查现有项目，不要重新生成。如果生成请求在返回 ID 前超时，请先检查该账户中的现有项目，避免重复任务和扣费。
- 原生运行时默认每轮最多允许十次工具迭代，因此较长的视频可能在本轮结束时仍未完成。达到上限时，运行时会以固定消息结束本轮，Agent 无法再回复。请先用一条消息取得项目 ID，再在下一条消息中让 Agent 等待该项目。每条消息最多等待约五次，如果仍在运行，请再次发送。不要让它重新生成。
- 即使密钥错误，服务器也会列出工具。如果每次工具调用都返回 “Authentication required”，请检查 `MAGIC_HOUR_AUTHORIZATION`。
- 提示词、工具参数及提供的媒体或媒体 URL 会发送到外部服务。对于有会话上下文的调用，即使未启用委托凭据，OpenClaw.NET 还会在 MCP `_meta` 中发送 `userId`（已认证用户 ID，或未认证时的发送者 ID）及 `sessionId`。仅发送有权共享和使用的内容与媒体；涉及人脸或声音的变换须获得相关人员同意。付费操作应获得审批，并避免提交机密内容。
- 此配置下该服务器条目不能启用 `DelegatedCredentials`：委托模式会替换静态的 `Authorization` 请求头，因此使用 Magic Hour API 密钥时请保持其禁用状态（默认值）。
- 如果未设置 `MAGIC_HOUR_AUTHORIZATION`，该服务器的请求头解析会在启动时失败；请在启动网关前设置该变量。
