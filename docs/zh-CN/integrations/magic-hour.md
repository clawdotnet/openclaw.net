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
- `OpenClaw:Tooling:ToolTimeoutSeconds` 默认在 30 秒后终止每次工具调用，而 `wait_for_*_project` 工具默认会等待数分钟。请让 Agent 传入 `timeout_seconds: 20`，并用同一个 ID 反复等待直到项目完成。也可以将 `ToolTimeoutSeconds` 调到 300 以上，但它对网关中的所有工具生效。

## 审批与凭据

- 生成类工具会消耗 Magic Hour 积分。向 Agent 开放之前，请将 `OpenClaw:Tooling:RequireToolApproval` 设为 `true`，并将每个生成工具的 Agent 可见名称**追加**到 `OpenClaw:Tooling:ApprovalRequiredTools`。使用 `?profile=core` 时，它们是 `magic_hour_generate_image`、`magic_hour_edit_image`、`magic_hour_create_video_from_text`、`magic_hour_create_video_from_image`、`magic_hour_create_lip_sync_video`、`magic_hour_swap_face_in_video`、`magic_hour_translate_video` 和 `magic_hour_ai_voice_generator_create_audio`。请保留已有的审批条目。默认的监督模式列表不会自动覆盖 Magic Hour 工具。
- `magic_hour_create_credit_checkout` 会打开积分购买页面，也应要求审批。
- 如果去掉 `?profile=core`，请检查完整的工具列表，并加入其他生成工具以及 `magic_hour_delete_video_project`、`magic_hour_delete_image_project` 和 `magic_hour_delete_audio_project`。
- 所有获准调用的用户共用该请求头对应的 Magic Hour 账户；它不是按用户划分的凭据。

设置好审批后，重启网关并检查工具列表。OpenClaw.NET 会发现服务器提供的工具，并在此配置下为 Agent 可见的工具名称添加 `magic_hour_` 前缀，例如 `magic_hour_get_account_info`、`magic_hour_generate_image` 和 `magic_hour_wait_for_image_project`。

## 示例提示词

- “查看我的 Magic Hour 套餐和积分余额。”
- “生成一张方形产品图：晨光下胡桃木书桌上的陶瓷杯，先告诉我项目 ID，然后每次等待 20 秒，最多等待五次，完成后给我下载链接。如果第五次等待后仍在运行，请停止并给我项目 ID。”
- “继续等待 Magic Hour 图片项目 `PROJECT_ID`，不要重新生成。”
- “把这张照片做成 5 秒的竖屏视频，镜头缓慢推进：https://example.com/photo.jpg”

## 限制

- 本页是配置示例。OpenClaw.NET 没有针对 Magic Hour 的兼容性测试。
- 生成类工具会立即返回项目 ID，Agent 再用对应的 `wait_for_*_project` 工具获取结果。等待超时或被 OpenClaw.NET 终止后，任务仍在运行，请用同一个 ID 继续等待，不要重新生成。
- 原生运行时默认每轮最多允许十次工具迭代，因此较长的视频可能在本轮结束时仍未完成。达到上限时，运行时会以固定消息结束本轮，Agent 无法再回复。请让它等待约五次后停止并给出项目 ID，再在下一条消息中让 Agent 继续等待该项目，不要让它重新生成。
- 即使密钥错误，服务器也会列出工具。如果每次工具调用都返回 “Authentication required”，请检查 `MAGIC_HOUR_AUTHORIZATION`。
- 此配置下该服务器条目不能启用 `DelegatedCredentials`：委托模式会替换静态的 `Authorization` 请求头，因此使用 Magic Hour API 密钥时请保持其禁用状态（默认值）。
- 如果未设置 `MAGIC_HOUR_AUTHORIZATION`，该服务器的请求头解析会在启动时失败；请在启动网关前设置该变量。
