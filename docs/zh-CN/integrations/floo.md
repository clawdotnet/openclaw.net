# Floo

[Floo](https://getfloo.com) 让你与自己的 Agent 一起构建并运行生产级 Web 应用：托管、Postgres、面向用户和 Agent 的登录、定时任务、文件存储、密钥与日志。Floo 将这些能力以远程 MCP 服务器的形式提供，因此 OpenClaw.NET Agent 可以通过 Floo 的工具创建应用、部署应用、读取日志并设置环境变量，无需单独的控制台或 CLI。

- MCP 端点：`https://api.getfloo.com/mcp`（Streamable HTTP）
- 此配置使用 Floo API 密钥作为 `Authorization: Bearer` 请求头。Floo 也支持 OAuth，但本指南不使用交互式 OAuth 流程。
- Floo MCP 指南：https://getfloo.com/docs/guides/mcp

## 配置

Floo 是一个远程 HTTP MCP 服务器，因此它以 `Transport: "http"` 注册在 `OpenClaw:Plugins:Mcp:Servers` 下，其结构与[工具指南](../TOOLS_GUIDE.md#mcp-委托凭据)中的远程服务器示例相同。

在 [Floo 设置](https://app.getfloo.com/settings)中创建 API 密钥。不要将密钥写入配置文件、Shell 历史记录或 Agent 提示词。如果从 Shell 启动网关，请先从密钥管理器将密钥提供为 `FLOO_KEY`，再构造完整的请求头值：

```bash
export FLOO_AUTHORIZATION="Bearer ${FLOO_KEY:?Set FLOO_KEY to your Floo API key first}"
```

如果网关作为服务运行，请通过服务的密钥配置将完整的 `Bearer <key>` 值注入 `FLOO_AUTHORIZATION`。在网关配置中使用 `env:` 引用它：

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

## 审批与凭据

- 为网关使用仅具备必要权限的 Floo 密钥。所有获准调用的用户共用该请求头中的密钥；它不是按用户划分的凭据。
- 向 Agent 开放写入工具之前，请将 `OpenClaw:Tooling:RequireToolApproval` 设为 `true`，并将每个已启用的写入工具的 Agent 可见名称**追加**到 `OpenClaw:Tooling:ApprovalRequiredTools`。例如：`floo_create_app`、`floo_create_deploy`、`floo_write_files`、`floo_set_env_var` 和 `floo_write_api`。检查完整的工具列表，包括通用写入工具，并保留已有的审批条目。默认的监督模式列表不会自动覆盖 Floo 工具。
- 请通过 Floo 控制台或已批准的密钥管理流程设置密钥。不要让 Agent 从环境中读取密钥值，也不要通过提示词或工具调用传递这些值。

设置好审批后，重启网关并检查工具列表。OpenClaw.NET 会发现服务器提供的工具，并在此配置下为 Agent 可见的工具名称添加 `floo_` 前缀，例如 `floo_list_orgs`、`floo_list_apps`、`floo_list_deploys` 和 `floo_get_logs`。

## 示例提示词

- “列出我的 Floo 应用，并显示每个应用最近一次部署的状态。”
- “为内部工单跟踪系统规划 Floo 部署。说明下一步，但不要执行。”
- “读取最近一次失败部署的日志，并告诉我出了什么问题。”

## 限制

- 此配置下该服务器条目不能启用 `DelegatedCredentials`：委托模式会替换静态的 `Authorization` 请求头，因此使用 Floo API 密钥时请保持其禁用状态（默认值）。
- 如果未设置 `FLOO_AUTHORIZATION`，该服务器的请求头解析会在启动时失败；请在启动网关前设置该变量。
