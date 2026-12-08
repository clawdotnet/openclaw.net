# Floo

[Floo](https://getfloo.com) 让你与自己的 Agent 一起构建并运行生产级 Web 应用：托管、Postgres、面向用户和 Agent 的登录、定时任务、文件存储、密钥与日志。Floo 将这些能力以远程 MCP 服务器的形式提供，因此 OpenClaw.NET Agent 可以通过 Floo 的工具创建应用、部署应用、读取日志并设置环境变量，无需单独的控制台或 CLI。

- MCP 端点：`https://api.getfloo.com/mcp`（Streamable HTTP）
- 身份验证：OAuth，或使用 Floo API 密钥的 `Authorization: Bearer` 请求头
- Floo MCP 指南：https://getfloo.com/docs/guides/mcp

## 配置

Floo 是一个远程 HTTP MCP 服务器，因此它以 `Transport: "http"` 注册在 `OpenClaw:Plugins:Mcp:Servers` 下，其结构与 [TOOLS_GUIDE.md](../TOOLS_GUIDE.md#mcp-delegated-credentials) 中的远程服务器示例相同。

不要把密钥写进配置文件。请求头的值会经过网关的密钥解析器，因此请将完整的请求头值存放在环境变量中，并用 `env:` 引用它：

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

修改配置后重启网关。随后网关会从该服务器发现 Floo 的工具（例如 `list_orgs`、`list_apps`、`create_app`、`plan_deploy`、`list_deploys`、`get_logs` 和 `set_env_var`），Agent 可以像使用其他 MCP 服务器的工具一样使用它们。

## 示例提示词

- “列出我的 Floo 应用，并显示每个应用最近一次部署的状态。”
- “为内部工单跟踪系统创建一个新的 Floo 应用，然后规划第一次部署。”
- “读取最近一次失败部署的日志，并告诉我出了什么问题。”
- “把我本地环境中的 `STRIPE_API_KEY` 设置为 Floo 应用的环境变量。”

## 限制

- 此配置下该服务器条目不能启用 `DelegatedCredentials`：委托模式会替换静态的 `Authorization` 请求头，因此使用 Floo API 密钥时请保持其禁用状态（默认值）。
- 写操作工具会变更生产应用。对部署和环境变量变更，请保留网关原有的工具审批设置。
- 如果未设置 `FLOO_AUTHORIZATION`，该服务器的请求头解析会在启动时失败；请在启动网关前设置该变量。
