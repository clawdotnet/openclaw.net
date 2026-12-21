# Health Vietnam

[Health Vietnam](https://healthvietnam.com) 是一个开放访问的临床医学参考、WHO 亚太临床计算器套件与 15 语言医疗服务目录（[healthvietnam/healthvietnam.com](https://github.com/healthvietnam/healthvietnam.com)，`CC-BY-4.0`）。其公开远程 MCP 服务器使 OpenClaw.NET Agent 无需 API 密钥或 OAuth 流程即可检索医学指南、查询 ICD-10 疾病与 ATC 药物词条、查看临床计算器方法学以及检索越南医疗机构目录。

- MCP 端点：`https://healthvietnam.com/mcp`（Streamable HTTP）
- 身份验证：零鉴权只读访问（无需 API 密钥或 OAuth；请在 `Headers` 中设置标准自定义 `User-Agent` 请求头，因为上游 CDN/WAF 会对默认爬虫请求头返回 `403`）
- 配套资源：`skills/` 下的 `5` 个可安装 `SKILL.md` 技能模块、`60` 个浏览器端隐私计算的临床计算器（60/60 均可通过 MCP 调用）、`52` 套循证健康自测问卷，以及 15 语言医学指南

## 配置

Health Vietnam 是一个远程 HTTP MCP 服务器，因此以 `Transport: "http"` 注册在 `OpenClaw:Plugins:Mcp:Servers` 下，配置结构对应[工具指南](../TOOLS_GUIDE.md#mcp-delegated-credentials)。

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

其暴露的全部 12 个 MCP 工具均标记为 `readOnlyHint: true`（无写入或状态修改操作）：

- 医学知识检索：`search_medical_guides`、`get_medical_knowledge_graph`、`search_medical_hubs`、`list_health_topics`
- 临床计算器与方法学：`recommend_clinical_tools`、`calculate_health_metric`、`get_clinical_methodology`、`get_health_quiz_methodology`、`calculate_vn_salary_benefits`
- 医疗机构与职业目录：`search_medical_directory`、`search_healthcare_jobs`、`get_career_knowledge_graph`

重启网关后，OpenClaw.NET 会自动发现这些工具，并在 Agent 可见的工具名称前添加 `healthvietnam_` 前缀（例如 `healthvietnam_search_medical_guides`、`healthvietnam_get_clinical_methodology`）。由于所有工具均为只读且无需鉴权，不需要启用 `DelegatedCredentials`。

## 示例提示词

- “使用 `healthvietnam_recommend_clinical_tools` 查找 WHO 亚太 BMI 计算器，并用 `healthvietnam_get_clinical_methodology` 说明其计算公式与参考阈值。”
- “使用 `healthvietnam_search_medical_hubs` 查询登革热的 ICD-10 疾病词条。”
- “使用 `healthvietnam_search_medical_directory` 检索胡志明市的公立医院。”

## 限制

- 请保持 `DelegatedCredentials` 禁用（默认值）：委托模式会替换静态请求头，而该公开端点只需要标准的 HTTP `User-Agent` 请求头。
- 请勿在 MCP 工具查询中传入患者姓名、身份证号或其他敏感个人健康信息（PHI）。
