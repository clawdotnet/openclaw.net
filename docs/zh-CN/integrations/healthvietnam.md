# Health Vietnam

[Health Vietnam](https://healthvietnam.com) 是第三方医学参考、临床计算器与多语言医疗服务目录。据服务提供方文档，其公开远程 MCP 服务器无需 API 密钥或 OAuth 即可检索医学指南、疾病与药物资料、计算器方法学以及越南医疗机构目录。当前的工具清单请参阅服务提供方的 [MCP 指南](https://github.com/healthvietnam/healthvietnam.com/blob/main/mcp/README.md)。

- MCP 端点：`https://healthvietnam.com/mcp`（Streamable HTTP）
- 身份验证：服务提供方文档说明公开访问无需 API 密钥或 OAuth。以下示例提供用于标识客户端的标准 `User-Agent` 请求头。
- 配套资源：服务提供方还在采用 CC-BY-4.0 许可的[资源仓库](https://github.com/healthvietnam/healthvietnam.com)中列出可安装技能、临床计算器及健康自测问卷。浏览器本地计算与远程 MCP 调用的数据处理边界并不相同。

## 配置

Health Vietnam 是一个远程 HTTP MCP 服务器，因此以 `Transport: "http"` 注册在 `OpenClaw:Plugins:Mcp:Servers` 下，配置结构对应[工具指南](../TOOLS_GUIDE.md#mcp-委托凭据)。

```json
{
  "OpenClaw": {
    "Plugins": {
      "Mcp": {
        "Enabled": true,
        "Servers": {
          "healthvietnam": {
            "Enabled": true,
            "Transport": "http",
            "Url": "https://healthvietnam.com/mcp",
            "Headers": {
              "User-Agent": "OpenClaw.NET/1.0"
            }
          }
        }
      }
    }
  }
}
```

## 工具与安全说明

服务提供方文档列出了 12 个工具，并说明它们标记为 `readOnlyHint: true`：

- 医学知识检索：`search_medical_guides`、`get_medical_knowledge_graph`、`search_medical_hubs`、`list_health_topics`
- 临床计算器与方法学：`recommend_clinical_tools`、`calculate_health_metric`、`get_clinical_methodology`、`get_health_quiz_methodology`、`calculate_vn_salary_benefits`
- 医疗机构与职业目录：`search_medical_directory`、`search_healthcare_jobs`、`get_career_knowledge_graph`

重启网关后，请检查发现的工具清单。对于此配置，OpenClaw.NET 会在 Agent 可见的工具名称前添加 `healthvietnam_` 前缀（例如 `healthvietnam_search_medical_guides`、`healthvietnam_get_clinical_methodology`）。公开访问不需要启用 `DelegatedCredentials`，请保持禁用。

`readOnlyHint` 是服务器提供的注解，并不是 OpenClaw.NET 强制执行的写入限制（参见 [MCP 工具规范](https://modelcontextprotocol.io/specification/2025-11-25/server/tools#tool)）。端点可能更改工具或行为，请仅连接可信的服务器。在初次发现工具及服务器发生变化时，限制 Agent 访问。将 `OpenClaw:Tooling:RequireToolApproval` 设置为 `true`，并将所有发现的 `healthvietnam_` 工具名称追加到 `OpenClaw:Tooling:ApprovalRequiredTools`，保留原有条目。更改审批配置后重启网关；Native 运行时在执行器启动时获取审批列表。确认所有发现的工具均已纳入审批后再允许 Agent 使用，并使用支持审批提示的会话。

测试前，请检查网关的工具审批策略，撤销与测试工具及当前会话或当前渠道和发送者匹配的授权。之前会话中的授权可能会跳过审批提示，因此仅新建会话并不足够。使用非敏感请求进行测试，确认执行前会请求审批；如果不需要联系服务，可在审批提示处取消。

## 示例提示词

- “使用 `healthvietnam_recommend_clinical_tools` 查找 WHO 亚太 BMI 计算器，并用 `healthvietnam_get_clinical_methodology` 说明其计算公式与参考阈值。”
- “使用 `healthvietnam_search_medical_hubs` 查询登革热的 ICD-10 疾病词条。”
- “使用 `healthvietnam_search_medical_directory` 检索胡志明市的公立医院。”

## 限制

- 请保持 `DelegatedCredentials` 禁用（默认值）：委托模式会替换静态请求头，而该公开端点只需要标准的 HTTP `User-Agent` 请求头。
- 工具参数会发送至第三方服务器。对于有会话上下文的调用，OpenClaw.NET 还会在 MCP `_meta` 中发送 `userId`（已认证用户 ID，或未认证时的发送者 ID）及 `sessionId`，即使未启用委托凭据。启用前，请评估发送这些标识符的隐私影响。
- 仅使用公开信息或无身份标识的合成示例，不要提交患者姓名、身份证号、医疗记录或其他敏感健康信息。远程调用不是浏览器本地计算。
- 此集成仅用于查阅资料与教育。OpenClaw.NET 未独立验证其临床内容和计算结果，请勿将其作为诊断或治疗决策的依据。
