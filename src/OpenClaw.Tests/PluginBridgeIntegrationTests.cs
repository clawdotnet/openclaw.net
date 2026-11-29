using System.Diagnostics;
using System.Text.Json;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;
using NSubstitute;
using OpenClaw.Agent.Plugins;
using OpenClaw.Core.Abstractions;
using OpenClaw.Core.Models;
using OpenClaw.Core.Observability;
using OpenClaw.Core.Pipeline;
using OpenClaw.Core.Plugins;
using OpenClaw.Core.Sessions;
using OpenClaw.Core.Skills;
using OpenClaw.Gateway.Extensions;
using Xunit; 

namespace OpenClaw.Tests;

[Collection(DynamicProviderRegistryCollection.Name)]
public sealed class PluginBridgeIntegrationTests : IDisposable
{
    private readonly string _tempDir;
    private readonly ITestOutputHelper _output;

    public PluginBridgeIntegrationTests(ITestOutputHelper output)
    {
        _output = output;
        _tempDir = Path.Combine(Path.GetTempPath(), "openclaw-plugin-tests", Guid.NewGuid().ToString("n"));
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        try { Directory.Delete(_tempDir, recursive: true); } catch { }
    }

    [Fact]
    public async Task MemoryProfile_ReportsBaselineVsCompatiblePlugins()
    {
        if (!HasNode()) return;

        var jsPluginDir = CreatePlugin(
            "memory-js-tool",
            "index.js",
            """
            module.exports = function(api) {
              api.registerTool({
                name: "memory_js_echo",
                description: "JS echo",
                parameters: { type: "object", properties: {} },
                execute: async () => "ok"
              });
            };
            """);

        var tsPluginDir = CreatePlugin(
            "memory-ts-tool",
            "index.ts",
            """
            export default function(api) {
              api.registerTool({
                name: "memory_ts_echo",
                description: "TS echo",
                parameters: { type: "object", properties: {} },
                execute: async () => "ok"
              });
            }
            """);
        CreateFakeJiti(tsPluginDir);

        ForceGc();
        var baselineHost = CaptureHostMemory();

        var jsMeasurement = await MeasureBridgeMemoryAsync(jsPluginDir, "memory-js-tool");
        var tsMeasurement = await MeasureBridgeMemoryAsync(tsPluginDir, "memory-ts-tool");

        _output.WriteLine(
            $"Baseline host: working_set={ToMb(baselineHost.WorkingSetBytes):F1} MB private={ToMb(baselineHost.PrivateMemoryBytes):F1} MB");
        _output.WriteLine(
            $"JS plugin: host_delta_ws={ToMb(jsMeasurement.Host.WorkingSetBytes - baselineHost.WorkingSetBytes):F1} MB host_delta_private={ToMb(jsMeasurement.Host.PrivateMemoryBytes - baselineHost.PrivateMemoryBytes):F1} MB child_ws={ToMb(jsMeasurement.Child.WorkingSetBytes):F1} MB child_private={ToMb(jsMeasurement.Child.PrivateMemoryBytes):F1} MB");
        _output.WriteLine(
            $"TS plugin: host_delta_ws={ToMb(tsMeasurement.Host.WorkingSetBytes - baselineHost.WorkingSetBytes):F1} MB host_delta_private={ToMb(tsMeasurement.Host.PrivateMemoryBytes - baselineHost.PrivateMemoryBytes):F1} MB child_ws={ToMb(tsMeasurement.Child.WorkingSetBytes):F1} MB child_private={ToMb(tsMeasurement.Child.PrivateMemoryBytes):F1} MB");

        Assert.True(jsMeasurement.Child.WorkingSetBytes > 1_000_000, "Expected JS bridge child process memory usage to be measurable.");
        Assert.True(tsMeasurement.Child.WorkingSetBytes > 1_000_000, "Expected TS bridge child process memory usage to be measurable.");
        Assert.InRange(jsMeasurement.Child.WorkingSetBytes, 1_000_000, 256L * 1024 * 1024);
        Assert.InRange(tsMeasurement.Child.WorkingSetBytes, 1_000_000, 256L * 1024 * 1024);
        var jsHostDelta = jsMeasurement.Host.WorkingSetBytes - baselineHost.WorkingSetBytes;
        var tsHostDelta = tsMeasurement.Host.WorkingSetBytes - baselineHost.WorkingSetBytes;
        Assert.True(jsHostDelta <= 128L * 1024 * 1024, $"JS host working set grew too much: {ToMb(jsHostDelta):F1} MB");
        Assert.True(tsHostDelta <= 128L * 1024 * 1024, $"TS host working set grew too much: {ToMb(tsHostDelta):F1} MB");
    }

    [Fact]
    public async Task LoadAsync_JsPlugin_RegistersToolAndExecutes()
    {
        if (!HasNode()) return;

        var pluginDir = CreatePlugin(
            "js-tool",
            "index.js",
            """
            module.exports = function(api) {
              api.registerTool({
                name: "js_echo",
                description: "JS echo",
                parameters: { type: "object", properties: { text: { type: "string" } }, required: ["text"] },
                execute: async (_pluginId, params) => ({ content: [{ type: "text", text: `JS:${params.text}` }] })
              });
            };
            """);

        await using var host = CreateHost(new PluginsConfig
        {
            Enabled = true,
            Load = new PluginLoadConfig { Paths = [pluginDir] }
        });

        var tools = await host.LoadAsync(null, TestContext.Current.CancellationToken);

        var tool = Assert.Single(tools);
        var result = await tool.ExecuteAsync("""{"text":"hello"}""", TestContext.Current.CancellationToken);
        Assert.Equal("JS:hello", result);
        Assert.Single(host.Reports, r => r.PluginId == "js-tool" && r.Loaded);
    }

    [Fact]
    public async Task LoadAsync_StructuredTool_PreservesOutputSchemaAndDetails()
    {
        if (!HasNode()) return;

        var pluginDir = CreatePlugin(
            "structured-js-tool",
            "index.js",
            """
            module.exports = function(api) {
              api.registerTool({
                name: "structured_echo",
                description: "Structured echo",
                parameters: { type: "object", properties: { text: { type: "string" } } },
                outputSchema: { type: "object", properties: { echoed: { type: "string" } }, required: ["echoed"] },
                execute: async (_pluginId, params) => ({
                  details: { echoed: params.text }
                })
              });
            };
            """);

        await using var host = CreateHost(new PluginsConfig
        {
            Enabled = true,
            Load = new PluginLoadConfig { Paths = [pluginDir] }
        });

        var tool = Assert.IsType<BridgedPluginTool>(Assert.Single(await host.LoadAsync(null, TestContext.Current.CancellationToken)));
        Assert.Contains("\"echoed\"", tool.OutputSchema, StringComparison.Ordinal);
        Assert.Equal("{\"echoed\":\"hello\"}", await tool.ExecuteAsync("""{"text":"hello"}""", TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task LoadAsync_StandaloneMjsPlugin_IsDiscoveredFromWorkspaceExtensions()
    {
        if (!HasNode()) return;

        var workspace = Path.Combine(_tempDir, "workspace");
        var extensionsDir = Path.Combine(workspace, ".openclaw", "extensions");
        Directory.CreateDirectory(extensionsDir);
        File.WriteAllText(Path.Combine(extensionsDir, "hello.mjs"),
            """
            export default function(api) {
              api.registerTool({
                name: "mjs_echo",
                description: "MJS echo",
                parameters: { type: "object", properties: { text: { type: "string" } }, required: ["text"] },
                execute: async (_pluginId, params) => `MJS:${params.text}`
              });
            }
            """);

        await using var host = CreateHost(new PluginsConfig { Enabled = true });

        var tools = await host.LoadAsync(workspace, TestContext.Current.CancellationToken);

        var tool = Assert.Single(tools);
        var result = await tool.ExecuteAsync("""{"text":"hello"}""", TestContext.Current.CancellationToken);
        Assert.Equal("MJS:hello", result);
    }

    [Fact]
    public async Task LoadAsync_TsPluginWithLocalJiti_LoadsSuccessfully()
    {
        if (!HasNode()) return;

        var pluginDir = CreatePlugin(
            "ts-tool",
            "index.ts",
            """
            export default function(api) {
              api.registerTool({
                name: "ts_echo",
                description: "TS echo",
                parameters: { type: "object", properties: { text: { type: "string" } }, required: ["text"] },
                execute: async (_pluginId, params) => ({ text: `TS:${params.text}` })
              });
            }
            """);
        CreateFakeJiti(pluginDir);

        await using var host = CreateHost(new PluginsConfig
        {
            Enabled = true,
            Load = new PluginLoadConfig { Paths = [pluginDir] }
        });

        var tools = await host.LoadAsync(null, TestContext.Current.CancellationToken);

        var tool = Assert.Single(tools);
        var result = await tool.ExecuteAsync("""{"text":"hello"}""", TestContext.Current.CancellationToken);
        Assert.Equal("TS:hello", result);
    }

    [Fact]
    public async Task LoadAsync_TsPluginWithLocalJiti_PassesFileUrlToJiti()
    {
        if (!HasNode()) return;

        var pluginDir = CreatePlugin(
            "ts-tool-file-url",
            "index.ts",
            """
            export default function(api) {
              api.registerTool({
                name: "ts_echo_file_url",
                description: "TS echo requiring file URL",
                parameters: { type: "object", properties: { text: { type: "string" } }, required: ["text"] },
                execute: async (_pluginId, params) => ({ text: `TSFILE:${params.text}` })
              });
            }
            """);
        CreateFakeJiti(pluginDir, requireFileUrl: true);

        await using var host = CreateHost(new PluginsConfig
        {
            Enabled = true,
            Load = new PluginLoadConfig { Paths = [pluginDir] }
        });

        var tools = await host.LoadAsync(null, TestContext.Current.CancellationToken);

        var tool = Assert.Single(tools);
        var result = await tool.ExecuteAsync("""{"text":"hello"}""", TestContext.Current.CancellationToken);
        Assert.Equal("TSFILE:hello", result);
    }

    [Fact]
    public async Task LoadAsync_TsPluginWithLocalJiti_WindowsAbsolutePath_LoadsSuccessfully()
    {
        if (!OperatingSystem.IsWindows() || !HasNode()) return;

        var pluginDir = CreatePlugin(
            "ts-tool-win-path",
            "index.ts",
            """
            export default function(api) {
              api.registerTool({
                name: "ts_echo_win_path",
                description: "TS echo on Windows absolute path",
                parameters: { type: "object", properties: { text: { type: "string" } }, required: ["text"] },
                execute: async (_pluginId, params) => ({ text: `TSWIN:${params.text}` })
              });
            }
            """);
        CreateFakeJiti(pluginDir);

        Assert.True(Path.IsPathFullyQualified(pluginDir));
        Assert.Contains(":\\", pluginDir, StringComparison.Ordinal);

        await using var host = CreateHost(new PluginsConfig
        {
            Enabled = true,
            Load = new PluginLoadConfig { Paths = [pluginDir] }
        });

        var tools = await host.LoadAsync(null, TestContext.Current.CancellationToken);

        var tool = Assert.Single(tools);
        var result = await tool.ExecuteAsync("""{"text":"hello"}""", TestContext.Current.CancellationToken);
        Assert.Equal("TSWIN:hello", result);
    }

    [Fact]
    public async Task LoadAsync_TsPluginWithoutJiti_FailsWithActionableError()
    {
        if (!HasNode()) return;

        var pluginDir = CreatePlugin(
            "ts-no-jiti",
            "index.ts",
            """
            export default function(api) {
              api.registerTool({
                name: "ts_missing_jiti",
                description: "TS tool",
                parameters: { type: "object", properties: {} },
                execute: async () => "nope"
              });
            }
            """);

        await using var host = CreateHost(new PluginsConfig
        {
            Enabled = true,
            Load = new PluginLoadConfig { Paths = [pluginDir] }
        });

        var tools = await host.LoadAsync(null, TestContext.Current.CancellationToken);

        Assert.Empty(tools);
        var report = Assert.Single(host.Reports, r => r.PluginId == "ts-no-jiti" && !r.Loaded);
        Assert.Contains("npm install jiti", report.Error ?? "", StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SendAsync_WhenPluginSendMissingOrThrows_ShouldNotReportAcceptance(bool throws)
    {
        if (!HasNode()) return;
        var send = throws ? "send: async () => { throw new Error('provider failed'); }," : "";
        var pluginDir = CreatePlugin("failed-channel", "index.js", $$"""
            module.exports = function(api) {
              api.registerChannel({ id: "failed-channel", {{send}} start: async () => {}, stop: async () => {} });
            };
            """);
        await using var host = CreateHost(new PluginsConfig
        {
            Enabled = true, Load = new PluginLoadConfig { Paths = [pluginDir] }
        });
        _ = await host.LoadAsync(null, TestContext.Current.CancellationToken);
        var adapter = Assert.Single(host.ChannelAdapters);
        var error = await Assert.ThrowsAsync<OpenClaw.Core.Abstractions.ChannelDeliveryException>(() =>
            adapter.SendAsync(new OutboundMessage { ChannelId = "failed-channel", RecipientId = "fixture", Text = "hello" },
                TestContext.Current.CancellationToken).AsTask());
        Assert.False(error.CanRetry);
        Assert.True(error.OutcomeUnknown);
    }

    [Fact]
    public async Task LoadAsync_RegisterService_StartsAndStopsService()
    {
        if (!HasNode()) return;

        var startPath = Path.Combine(_tempDir, "service.start");
        var stopPath = Path.Combine(_tempDir, "service.stop");
        var pluginDir = CreatePlugin(
            "service-plugin",
            "index.js",
            $$"""
            const { writeFileSync } = require("node:fs");

            module.exports = function(api) {
              api.registerService({
                id: "svc",
                start: async () => writeFileSync({{ToJsString(startPath)}}, "started"),
                stop: async () => writeFileSync({{ToJsString(stopPath)}}, "stopped")
              });
              api.registerTool({
                name: "service_echo",
                description: "Service echo",
                parameters: { type: "object", properties: {} },
                execute: async () => "ok"
              });
            };
            """);

        await using (var host = CreateHost(new PluginsConfig
        {
            Enabled = true,
            Load = new PluginLoadConfig { Paths = [pluginDir] }
        }))
        {
            var tools = await host.LoadAsync(null, TestContext.Current.CancellationToken);
            Assert.Single(tools);
            Assert.True(File.Exists(startPath));
        }

        Assert.True(File.Exists(stopPath));
    }

    [Fact]
    public async Task LoadAsync_PluginSkills_AreLoadedAndWorkspaceWinsOnCollision()
    {
        if (!HasNode()) return;

        var pluginDir = CreatePlugin(
            "plugin-with-skills",
            "index.js",
            """
            module.exports = function(api) {
              api.registerTool({
                name: "plugin_skill_echo",
                description: "Echo",
                parameters: { type: "object", properties: {} },
                execute: async () => "ok"
              });
            };
            """,
            manifestExtras: """
              ,
              "skills": ["skills"]
            """);
        var pluginSkillDir = Path.Combine(pluginDir, "skills", "shared-skill");
        Directory.CreateDirectory(pluginSkillDir);
        File.WriteAllText(Path.Combine(pluginSkillDir, "SKILL.md"),
            """
            ---
            name: shared-skill
            description: Plugin skill
            ---
            Use the plugin implementation.
            """);

        var workspaceDir = Path.Combine(_tempDir, "workspace");
        var workspaceSkillDir = Path.Combine(workspaceDir, "skills", "shared-skill");
        Directory.CreateDirectory(workspaceSkillDir);
        File.WriteAllText(Path.Combine(workspaceSkillDir, "SKILL.md"),
            """
            ---
            name: shared-skill
            description: Workspace skill
            ---
            Use the workspace implementation.
            """);

        await using var host = CreateHost(new PluginsConfig
        {
            Enabled = true,
            Load = new PluginLoadConfig { Paths = [pluginDir] }
        });
        _ = await host.LoadAsync(workspaceDir, TestContext.Current.CancellationToken);

        var skillConfig = new SkillsConfig
        {
            Enabled = true,
            Load = new SkillLoadConfig { IncludeBundled = false, IncludeManaged = false }
        };
        var logger = new TestLogger();
        var skills = SkillLoader.LoadAll(skillConfig, workspaceDir, logger, host.SkillRoots);

        var skill = Assert.Single(skills);
        Assert.Equal("shared-skill", skill.Name);
        Assert.Equal("Workspace skill", skill.Description);
        Assert.Equal(SkillSource.Workspace, skill.Source);
    }

    [Fact]
    public async Task LoadAsync_ConfigSchema_ValidatesBeforeBridgeStartup()
    {
        if (!HasNode()) return;

        var pluginDir = CreatePlugin(
            "schema-plugin",
            "index.js",
            """
            module.exports = function(api) {
              api.registerTool({
                name: "schema_echo",
                description: "Schema echo",
                parameters: { type: "object", properties: {} },
                execute: async (_pluginId, params) => api.config.mode
              });
            };
            """,
            manifestExtras: """
              ,
              "configSchema": {
                "type": "object",
                "properties": {
                  "mode": { "type": "string", "enum": ["safe", "fast"] }
                },
                "required": ["mode"],
                "additionalProperties": false
              }
            """);

        await using var validHost = CreateHost(new PluginsConfig
        {
            Enabled = true,
            Load = new PluginLoadConfig { Paths = [pluginDir] },
            Entries = new(StringComparer.Ordinal)
            {
                ["schema-plugin"] = new PluginEntryConfig
                {
                    Config = JsonDocument.Parse("""{"mode":"safe"}""").RootElement.Clone()
                }
            }
        });

        var validTools = await validHost.LoadAsync(null, TestContext.Current.CancellationToken);
        var validTool = Assert.Single(validTools);
        Assert.Equal("safe", await validTool.ExecuteAsync("{}", TestContext.Current.CancellationToken));

        await using var invalidHost = CreateHost(new PluginsConfig
        {
            Enabled = true,
            Load = new PluginLoadConfig { Paths = [pluginDir] },
            Entries = new(StringComparer.Ordinal)
            {
                ["schema-plugin"] = new PluginEntryConfig
                {
                    Config = JsonDocument.Parse("""{"mode":"invalid"}""").RootElement.Clone()
                }
            }
        });

        var invalidTools = await invalidHost.LoadAsync(null, TestContext.Current.CancellationToken);
        Assert.Empty(invalidTools);
        var report = Assert.Single(invalidHost.Reports, r => r.PluginId == "schema-plugin" && !r.Loaded);
        Assert.Contains(report.Diagnostics, d => d.Code == "config_enum_mismatch");
    }

    [Fact]
    public async Task LoadAsync_UndefinedJsonElementConfig_IsTreatedAsMissing()
    {
        if (!HasNode()) return;

        var pluginDir = CreatePlugin(
            "undefined-config-plugin",
            "index.js",
            """
            module.exports = function(api) {
              api.registerTool({
                name: "undefined_config_echo",
                description: "Undefined config echo",
                parameters: { type: "object", properties: {} },
                execute: async () => String(api.config.mode ?? "unset")
              });
            };
            """);

        await using var host = CreateHost(new PluginsConfig
        {
            Enabled = true,
            Load = new PluginLoadConfig { Paths = [pluginDir] },
            Entries = new(StringComparer.Ordinal)
            {
                ["undefined-config-plugin"] = new PluginEntryConfig
                {
                    Config = default
                }
            }
        });

        var tools = await host.LoadAsync(null, TestContext.Current.CancellationToken);

        var tool = Assert.Single(tools);
        Assert.Equal("unset", await tool.ExecuteAsync("{}", TestContext.Current.CancellationToken));
        Assert.Single(host.Reports, r => r.PluginId == "undefined-config-plugin" && r.Loaded);
    }

    [Fact]
    public async Task LoadAsync_ConfigSchemaOneOf_AndPluginConfigAlias_AreSupported()
    {
        if (!HasNode()) return;

        var pluginDir = CreatePlugin(
            "oneof-plugin",
            "index.js",
            """
            module.exports = {
              register(api) {
                api.registerTool({
                  name: "oneof_echo",
                  description: "OneOf echo",
                  parameters: { type: "object", properties: {} },
                  execute: async () => api.pluginConfig.answerMode
                });
              }
            };
            """,
            manifestExtras: """
              ,
              "configSchema": {
                "type": "object",
                "properties": {
                  "answerMode": {
                    "oneOf": [
                      { "type": "boolean" },
                      { "type": "string", "enum": ["basic", "advanced"] }
                    ]
                  }
                },
                "required": ["answerMode"],
                "additionalProperties": false
              }
            """);

        await using var validHost = CreateHost(new PluginsConfig
        {
            Enabled = true,
            Load = new PluginLoadConfig { Paths = [pluginDir] },
            Entries = new(StringComparer.Ordinal)
            {
                ["oneof-plugin"] = new PluginEntryConfig
                {
                    Config = JsonDocument.Parse("""{"answerMode":"advanced"}""").RootElement.Clone()
                }
            }
        });

        var validTools = await validHost.LoadAsync(null, TestContext.Current.CancellationToken);
        var validTool = Assert.Single(validTools);
        Assert.Equal("advanced", await validTool.ExecuteAsync("{}", TestContext.Current.CancellationToken));

        await using var invalidHost = CreateHost(new PluginsConfig
        {
            Enabled = true,
            Load = new PluginLoadConfig { Paths = [pluginDir] },
            Entries = new(StringComparer.Ordinal)
            {
                ["oneof-plugin"] = new PluginEntryConfig
                {
                    Config = JsonDocument.Parse("""{"answerMode":123}""").RootElement.Clone()
                }
            }
        });

        var invalidTools = await invalidHost.LoadAsync(null, TestContext.Current.CancellationToken);
        Assert.Empty(invalidTools);
        var report = Assert.Single(invalidHost.Reports, r => r.PluginId == "oneof-plugin" && !r.Loaded);
        Assert.Contains(report.Diagnostics, d => d.Code == "config_one_of_mismatch");
    }

    [Fact]
    public async Task LoadAsync_UnsupportedRegistration_FailsWithStructuredDiagnostics()
    {
        if (!HasNode()) return;

        var pluginDir = CreatePlugin(
            "unsupported-plugin",
            "index.js",
            """
            module.exports = function(api) {
              api.registerGatewayMethod("custom", () => {});
              api.registerTool({
                name: "unsupported_echo",
                description: "Should never load",
                parameters: { type: "object", properties: {} },
                execute: async () => "bad"
              });
            };
            """);

        await using var host = CreateHost(new PluginsConfig
        {
            Enabled = true,
            Load = new PluginLoadConfig { Paths = [pluginDir] }
        });

        var tools = await host.LoadAsync(null, TestContext.Current.CancellationToken);

        Assert.Empty(tools);
        var report = Assert.Single(host.Reports, r => r.PluginId == "unsupported-plugin" && !r.Loaded);
        Assert.Contains(report.Diagnostics, d => d.Code == "unsupported_gateway_method");
    }

    [Fact]
    public async Task LoadAsync_DuplicateToolNames_AreReportedDeterministically()
    {
        if (!HasNode()) return;

        var root = Path.Combine(_tempDir, "plugins");
        Directory.CreateDirectory(root);
        CreatePlugin(
            "alpha",
            "index.js",
            """
            module.exports = function(api) {
              api.registerTool({
                name: "duplicate_tool",
                description: "Alpha",
                parameters: { type: "object", properties: {} },
                execute: async () => "alpha"
              });
            };
            """,
            rootOverride: Path.Combine(root, "alpha"));
        CreatePlugin(
            "beta",
            "index.js",
            """
            module.exports = function(api) {
              api.registerTool({
                name: "duplicate_tool",
                description: "Beta",
                parameters: { type: "object", properties: {} },
                execute: async () => "beta"
              });
            };
            """,
            rootOverride: Path.Combine(root, "beta"));

        await using var host = CreateHost(new PluginsConfig
        {
            Enabled = true,
            Load = new PluginLoadConfig { Paths = [root] }
        });

        var tools = await host.LoadAsync(null, TestContext.Current.CancellationToken);

        Assert.Single(tools);
        Assert.Contains(host.Reports, r => r.Diagnostics.Any(d => d.Code == "duplicate_tool_name"));
    }

    [Fact]
    public void DiscoverWithDiagnostics_ManifestWithoutEntry_ProducesStructuredFailure()
    {
        var pluginDir = Path.Combine(_tempDir, "broken-plugin");
        Directory.CreateDirectory(pluginDir);
        File.WriteAllText(Path.Combine(pluginDir, "openclaw.plugin.json"),
            """{"id":"broken-plugin","name":"Broken"}""");

        var result = PluginDiscovery.DiscoverWithDiagnostics(new PluginsConfig
        {
            Load = new PluginLoadConfig { Paths = [pluginDir] }
        });

        Assert.Empty(result.Plugins);
        var report = Assert.Single(result.Reports);
        Assert.Equal("broken-plugin", report.PluginId);
        Assert.Contains(report.Diagnostics, d => d.Code == "entry_not_found");
    }

    private PluginHost CreateHost(PluginsConfig config, GatewayRuntimeState? runtimeState = null)
        => new(config, GetBridgeScriptPath(), new TestLogger(), runtimeState);

    private string CreatePlugin(
        string id,
        string entryFileName,
        string entryContent,
        string manifestExtras = "",
        string? rootOverride = null)
    {
        var pluginDir = rootOverride ?? Path.Combine(_tempDir, id);
        Directory.CreateDirectory(pluginDir);
        File.WriteAllText(Path.Combine(pluginDir, "openclaw.plugin.json"),
            $$"""
            {
              "id": "{{id}}",
              "name": "{{id}}",
              "version": "1.0.0"{{manifestExtras}}
            }
            """);
        File.WriteAllText(Path.Combine(pluginDir, entryFileName), entryContent);
        return pluginDir;
    }

    private static void CreateFakeJiti(string pluginDir, bool requireFileUrl = false)
    {
        var jitiDir = Path.Combine(pluginDir, "node_modules", "jiti", "dist");
        Directory.CreateDirectory(jitiDir);
        File.WriteAllText(Path.Combine(jitiDir, "jiti.mjs"),
            $$"""
            import { readFileSync } from "node:fs";
            import { fileURLToPath } from "node:url";

            export default function createJiti(base) {
              if ({{requireFileUrl.ToString().ToLowerInvariant()}} && (typeof base !== "string" || !base.startsWith("file://"))) {
                throw new Error(`Expected file:// base URL but received ${base}`);
              }

              return async function(file) {
                if ({{requireFileUrl.ToString().ToLowerInvariant()}} && (typeof file !== "string" || !file.startsWith("file://"))) {
                  throw new Error(`Expected file:// plugin URL but received ${file}`);
                }

                const resolvedFile = typeof file === "string" && file.startsWith("file:")
                  ? fileURLToPath(file)
                  : file;
                const source = readFileSync(resolvedFile, "utf8");
                const encoded = Buffer.from(source, "utf8").toString("base64");
                const mod = await import(`data:text/javascript;base64,${encoded}`);
                return mod.default ?? mod;
              };
            }
            """);
    }

    private static bool HasNode()
    {
        try
        {
            var startInfo = new ProcessStartInfo
            {
                FileName = "node",
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true
            };
            startInfo.ArgumentList.Add("--version");

            using var process = Process.Start(startInfo);
            if (process is null)
                return false;

            return process.WaitForExit(2000) && process.ExitCode == 0;
        }
        catch
        {
            return false;
        }
    }

    private static string GetBridgeScriptPath()
    {
        var path = Path.GetFullPath(Path.Combine(
            AppContext.BaseDirectory,
            "..", "..", "..", "..",
            "OpenClaw.Agent", "Plugins", "plugin-bridge.mjs"));
        Assert.True(File.Exists(path), $"Bridge script not found at {path}");
        return path;
    }

    private static string ToJsString(string value)
        => JsonSerializer.Serialize(value);

    private static async Task<string> WaitForFileTextAsync(string path, TimeSpan timeout)
    {
        var sw = Stopwatch.StartNew();
        while (sw.Elapsed < timeout)
        {
            if (File.Exists(path))
                return await File.ReadAllTextAsync(path);

            await Task.Delay(25);
        }

        throw new TimeoutException($"Timed out waiting for file '{path}'.");
    }

    private async Task<BridgeMemoryMeasurement> MeasureBridgeMemoryAsync(string pluginDir, string pluginId)
    {
        await using var bridge = new PluginBridgeProcess(GetBridgeScriptPath(), new TestLogger());
        var entryFile = Directory.EnumerateFiles(pluginDir)
            .Select(Path.GetFileName)
            .FirstOrDefault(f => f is "index.js" or "index.ts");
        Assert.False(string.IsNullOrWhiteSpace(entryFile));

        var init = await bridge.StartAsync(Path.Combine(pluginDir, entryFile!), pluginId, null, TestContext.Current.CancellationToken);
        Assert.True(init.Compatible);
        Assert.NotEmpty(init.Tools);

        await Task.Delay(250);
        ForceGc();
        var host = CaptureHostMemory();
        var child = bridge.GetMemorySnapshot();
        Assert.NotNull(child);

        return new BridgeMemoryMeasurement
        {
            Host = host,
            Child = child!
        };
    }

    private static ProcessMemorySnapshot CaptureHostMemory()
    {
        using var process = Process.GetCurrentProcess();
        process.Refresh();
        return new ProcessMemorySnapshot
        {
            WorkingSetBytes = process.WorkingSet64,
            PrivateMemoryBytes = process.PrivateMemorySize64
        };
    }

    private static void ForceGc()
    {
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();
    }

    private static double ToMb(long bytes) => bytes / 1024d / 1024d;

    private sealed class ProcessMemorySnapshot
    {
        public long WorkingSetBytes { get; init; }
        public long PrivateMemoryBytes { get; init; }
    }

    private sealed class BridgeMemoryMeasurement
    {
        public required ProcessMemorySnapshot Host { get; init; }
        public required PluginBridgeMemorySnapshot Child { get; init; }
    }

    [Fact]
    public async Task LoadAsync_RegisterChannel_LoadsSuccessfully()
    {
        if (!HasNode()) return;

        var pluginDir = CreatePlugin(
            "channel-plugin",
            "index.js",
            """
            module.exports = function(api) {
              api.registerChannel({
                id: "test-channel",
                start: async () => {},
                send: async (msg) => {},
                stop: async () => {}
              });
              api.registerTool({
                name: "channel_echo",
                description: "Channel echo",
                parameters: { type: "object", properties: {} },
                execute: async () => "ok"
              });
            };
            """);

        await using var host = CreateHost(new PluginsConfig
        {
            Enabled = true,
            Load = new PluginLoadConfig { Paths = [pluginDir] }
        });

        var tools = await host.LoadAsync(null, TestContext.Current.CancellationToken);

        Assert.Single(tools);
        Assert.Single(host.ChannelAdapters);
        Assert.Equal("test-channel", host.ChannelAdapters[0].ChannelId);
        var report = Assert.Single(host.Reports, r => r.PluginId == "channel-plugin" && r.Loaded);
        Assert.Equal(1, report.ChannelCount);
        Assert.Contains(PluginCapabilityPolicy.Channels, report.RequestedCapabilities);
    }

    [Fact]
    public async Task LoadAsync_RegisterCommand_LoadsSuccessfully()
    {
        if (!HasNode()) return;

        var pluginDir = CreatePlugin(
            "command-plugin",
            "index.js",
            """
            module.exports = function(api) {
              api.registerCommand({
                name: "greet",
                description: "Greet user",
                handler: async (args) => `Hello, ${args || "world"}!`
              });
              api.registerTool({
                name: "command_echo",
                description: "Command echo",
                parameters: { type: "object", properties: {} },
                execute: async () => "ok"
              });
            };
            """);

        await using var host = CreateHost(new PluginsConfig
        {
            Enabled = true,
            Load = new PluginLoadConfig { Paths = [pluginDir] }
        });

        var tools = await host.LoadAsync(null, TestContext.Current.CancellationToken);

        Assert.Single(tools);
        var report = Assert.Single(host.Reports, r => r.PluginId == "command-plugin" && r.Loaded);
        Assert.Equal(1, report.CommandCount);
        Assert.Contains(PluginCapabilityPolicy.Commands, report.RequestedCapabilities);
    }

    [Fact]
    public async Task LoadAsync_RegisterCli_LoadsAndReportsRootDescriptor()
    {
        if (!HasNode()) return;

        var pluginDir = CreatePlugin(
            "cli-plugin",
            "index.js",
            """
            module.exports = function(api) {
              api.registerCli(({ program }) => {
                program.command("fixture")
                  .description("Fixture commands")
                  .command("hello <name>")
                  .option("--loud", "Uppercase the greeting")
                  .action(async () => {});
              }, { commands: ["fixture"] });
            };
            """);

        await using var host = CreateHost(new PluginsConfig
        {
            Enabled = true,
            Load = new PluginLoadConfig { Paths = [pluginDir] }
        });

        _ = await host.LoadAsync(null, TestContext.Current.CancellationToken);

        var report = Assert.Single(host.Reports, r => r.PluginId == "cli-plugin");
        Assert.True(report.Loaded);
        Assert.Equal(1, report.CliCommandCount);
        Assert.Contains(PluginCapabilityPolicy.Cli, report.RequestedCapabilities);
        Assert.DoesNotContain(report.Diagnostics, item => item.Code == "unsupported_cli_registration");
    }

    [Fact]
    public async Task LoadAsync_RegisterProvider_LoadsSuccessfully()
    {
        if (!HasNode()) return;

        var pluginDir = CreatePlugin(
            "provider-plugin",
            "index.js",
            """
            module.exports = function(api) {
              api.registerProvider({
                id: "custom-llm",
                models: ["custom-1"],
                complete: async ({ messages }) => ({ text: "hello from custom" })
              });
              api.registerTool({
                name: "provider_echo",
                description: "Provider echo",
                parameters: { type: "object", properties: {} },
                execute: async () => "ok"
              });
            };
            """);

        await using var host = CreateHost(new PluginsConfig
        {
            Enabled = true,
            Load = new PluginLoadConfig { Paths = [pluginDir] }
        });

        var tools = await host.LoadAsync(null, TestContext.Current.CancellationToken);

        Assert.Single(tools);
        var report = Assert.Single(host.Reports, r => r.PluginId == "provider-plugin" && r.Loaded);
        Assert.Equal(1, report.ProviderCount);
        Assert.Contains(PluginCapabilityPolicy.Providers, report.RequestedCapabilities);
    }

    [Fact]
    public async Task LoadAsync_EventHook_LoadsSuccessfully()
    {
        if (!HasNode()) return;

        var pluginDir = CreatePlugin(
            "hook-plugin",
            "index.js",
            """
            module.exports = function(api) {
              api.on("tool:before", async (ctx) => true);
              api.on("tool:after", async (ctx) => {});
              api.registerTool({
                name: "hook_echo",
                description: "Hook echo",
                parameters: { type: "object", properties: {} },
                execute: async () => "ok"
              });
            };
            """);

        await using var host = CreateHost(new PluginsConfig
        {
            Enabled = true,
            Load = new PluginLoadConfig { Paths = [pluginDir] }
        });

        var tools = await host.LoadAsync(null, TestContext.Current.CancellationToken);

        Assert.Single(tools);
        Assert.Single(host.ToolHooks);
        var report = Assert.Single(host.Reports, r => r.PluginId == "hook-plugin" && r.Loaded);
        Assert.Equal(2, report.EventSubscriptionCount);
        Assert.Contains(PluginCapabilityPolicy.Hooks, report.RequestedCapabilities);
    }

    [Fact]
    public async Task LoadAsync_AotMode_AllowsBridgeCapabilities()
    {
        if (!HasNode()) return;

        var pluginDir = CreatePlugin(
            "aot-bridge-plugin",
            "index.js",
            """
            module.exports = function(api) {
              api.registerChannel({
                id: "jit-channel",
                start: async () => {},
                send: async () => {},
                stop: async () => {}
              });
              api.registerCommand({
                name: "jitcmd",
                description: "jit command",
                handler: async () => "ok"
              });
              api.registerProvider({
                id: "jit-provider",
                models: ["jit-model"],
                complete: async () => ({ text: "provider-ok" })
              });
              api.on("tool:before", async () => true);
              api.on("tool:after", async () => {});
              api.registerService({
                id: "svc",
                start: async () => {},
                stop: async () => {}
              });
              api.registerTool({
                name: "aot_bridge_echo",
                description: "AOT bridge echo",
                parameters: { type: "object", properties: {} },
                execute: async () => "loaded"
              });
            };
            """);

        await using var host = CreateHost(
            new PluginsConfig
            {
                Enabled = true,
                Load = new PluginLoadConfig { Paths = [pluginDir] }
            },
            RuntimeModeResolver.Resolve(new RuntimeConfig { Mode = "aot" }, dynamicCodeSupported: true));

        var tools = await host.LoadAsync(null, TestContext.Current.CancellationToken);

        var tool = Assert.Single(tools);
        Assert.Equal("loaded", await tool.ExecuteAsync("{}", TestContext.Current.CancellationToken));
        Assert.Single(host.ChannelAdapters);
        Assert.Single(host.CommandRegistrations);
        Assert.Single(host.ProviderRegistrations);
        Assert.Single(host.ToolHooks);
        var report = Assert.Single(host.Reports, r => r.PluginId == "aot-bridge-plugin");
        Assert.True(report.Loaded);
        Assert.False(report.BlockedByRuntimeMode);
        Assert.Equal("aot", report.EffectiveRuntimeMode);
        Assert.Contains(PluginCapabilityPolicy.Tools, report.RequestedCapabilities);
        Assert.Contains(PluginCapabilityPolicy.Services, report.RequestedCapabilities);
        Assert.Contains(PluginCapabilityPolicy.Channels, report.RequestedCapabilities);
        Assert.Contains(PluginCapabilityPolicy.Commands, report.RequestedCapabilities);
        Assert.Contains(PluginCapabilityPolicy.Providers, report.RequestedCapabilities);
        Assert.Contains(PluginCapabilityPolicy.Hooks, report.RequestedCapabilities);
    }

    [Fact]
    public async Task LoadAsync_AotMode_AllowsAotSafeBridgeCapabilities()
    {
        if (!HasNode()) return;

        var pluginDir = CreatePlugin(
            "aot-safe-plugin",
            "index.js",
            """
            module.exports = function(api) {
              api.registerService({
                id: "svc",
                start: async () => {},
                stop: async () => {}
              });
              api.registerTool({
                name: "aot_safe_echo",
                description: "AOT safe echo",
                parameters: { type: "object", properties: { text: { type: "string" } } },
                execute: async (_pluginId, params) => `safe:${params.text ?? ""}`
              });
            };
            """);

        await using var host = CreateHost(
            new PluginsConfig
            {
                Enabled = true,
                Load = new PluginLoadConfig { Paths = [pluginDir] }
            },
            RuntimeModeResolver.Resolve(new RuntimeConfig { Mode = "aot" }, dynamicCodeSupported: true));

        var tools = await host.LoadAsync(null, TestContext.Current.CancellationToken);

        var tool = Assert.Single(tools);
        Assert.Equal("safe:hello", await tool.ExecuteAsync("""{"text":"hello"}""", TestContext.Current.CancellationToken));
        var report = Assert.Single(host.Reports, r => r.PluginId == "aot-safe-plugin" && r.Loaded);
        Assert.Contains(PluginCapabilityPolicy.Tools, report.RequestedCapabilities);
        Assert.Contains(PluginCapabilityPolicy.Services, report.RequestedCapabilities);
        Assert.DoesNotContain(report.RequestedCapabilities, capability => capability == PluginCapabilityPolicy.Channels);
    }

    [Theory]
    [InlineData("stdio")]
    [InlineData("socket")]
    [InlineData("hybrid")]
    public async Task BridgeTransportModes_DeliverInboundNotifications_AndExecuteTools(string transportMode)
    {
        if (!HasNode()) return;

        var pluginDir = CreatePlugin(
            $"notify-plugin-{transportMode}",
            "index.js",
            """
            module.exports = function(api) {
              const channel = {
                id: "notify-channel",
                start: async () => {
                  if (channel.receive) {
                    setTimeout(() => {
                      channel.receive({ senderId: "user1", text: "hello from plugin", sessionId: "sess-123" });
                    }, 25);
                  }
                },
                send: async (msg) => {},
                stop: async () => {}
              };
              api.registerChannel(channel);
              api.registerTool({
                name: "notify_echo",
                description: "Notify echo",
                parameters: {
                  type: "object",
                  properties: {
                    text: { type: "string" }
                  }
                },
                execute: async (_pluginId, params) => `echo:${params.text ?? "ok"}`
              });
            };
            """);

        await using var host = CreateHost(new PluginsConfig
        {
            Enabled = true,
            Load = new PluginLoadConfig { Paths = [pluginDir] },
            Transport = new BridgeTransportConfig { Mode = transportMode }
        });

        var tools = await host.LoadAsync(null, TestContext.Current.CancellationToken);
        var tool = Assert.Single(tools);
        var adapter = Assert.Single(host.ChannelAdapters);

        var inboundTcs = new TaskCompletionSource<InboundMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        adapter.OnMessageReceived += (msg, _) =>
        {
            inboundTcs.TrySetResult(msg);
            return ValueTask.CompletedTask;
        };

        await adapter.StartAsync(TestContext.Current.CancellationToken);
        var inbound = await inboundTcs.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);

        Assert.Equal("notify-channel", inbound.ChannelId);
        Assert.Equal("user1", inbound.SenderId);
        Assert.Equal("hello from plugin", inbound.Text);
        Assert.Equal("sess-123", inbound.SessionId);

        var result = await tool.ExecuteAsync("""{"text":"hello"}""", TestContext.Current.CancellationToken);
        Assert.Equal("echo:hello", result);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task BridgeRichChannelProtocol_PropagatesSelfIdAuthMediaAndControlRpc(bool useAotMode)
    {
        if (!HasNode()) return;

        var sendPath = Path.Combine(_tempDir, "whatsapp-send.json");
        var typingPath = Path.Combine(_tempDir, "whatsapp-typing.json");
        var receiptPath = Path.Combine(_tempDir, "whatsapp-receipt.json");
        var reactionPath = Path.Combine(_tempDir, "whatsapp-reaction.json");

        var pluginDir = CreatePlugin(
            "whatsapp-rich-plugin",
            "index.js",
            $$"""
            const { writeFileSync } = require("node:fs");

            module.exports = function(api) {
              const channel = {
                id: "whatsapp",
                start: async () => {
                  channel.emitAuthEvent({ state: "qr_code", data: "qr-payload", accountId: "acc-1" });
                  setTimeout(() => {
                    channel.receive({
                      senderId: "user1@wa",
                      accountId: "acc-1",
                      senderName: "User One",
                      text: "caption",
                      sessionId: "sess-123",
                      messageId: "msg-1",
                      replyToMessageId: "msg-0",
                      isGroup: true,
                      groupId: "group-1@wa",
                      groupName: "Test Group",
                      mentionedIds: ["bot@wa"],
                      mediaType: "video",
                      mediaUrl: "https://cdn.example/video.mp4",
                      mediaMimeType: "video/mp4",
                      mediaFileName: "clip.mp4"
                    });
                  }, 25);
                  return { selfId: "bot@wa" };
                },
                send: async (msg) => writeFileSync({{ToJsString(sendPath)}}, JSON.stringify(msg)),
                typing: async (msg) => writeFileSync({{ToJsString(typingPath)}}, JSON.stringify(msg)),
                readReceipt: async (msg) => writeFileSync({{ToJsString(receiptPath)}}, JSON.stringify(msg)),
                react: async (msg) => writeFileSync({{ToJsString(reactionPath)}}, JSON.stringify(msg)),
                stop: async () => {}
              };
              api.registerChannel(channel);
              api.registerTool({
                name: "whatsapp_bridge_echo",
                description: "Bridge echo",
                parameters: { type: "object", properties: {} },
                execute: async () => "ok"
              });
            };
            """);

        await using var host = CreateHost(
            new PluginsConfig
            {
                Enabled = true,
                Load = new PluginLoadConfig { Paths = [pluginDir] }
            },
            useAotMode
                ? RuntimeModeResolver.Resolve(new RuntimeConfig { Mode = "aot" }, dynamicCodeSupported: true)
                : null);

        _ = await host.LoadAsync(null, TestContext.Current.CancellationToken);
        var adapter = Assert.IsType<BridgedChannelAdapter>(Assert.Single(host.ChannelAdapters));

        var authTcs = new TaskCompletionSource<BridgeChannelAuthEvent>(TaskCreationOptions.RunContinuationsAsynchronously);
        var inboundTcs = new TaskCompletionSource<InboundMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        adapter.OnAuthEvent += evt => authTcs.TrySetResult(evt);
        adapter.OnMessageReceived += (msg, _) =>
        {
            inboundTcs.TrySetResult(msg);
            return ValueTask.CompletedTask;
        };

        await adapter.StartAsync(TestContext.Current.CancellationToken);

        var authEvt = await authTcs.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        var inbound = await inboundTcs.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);

        Assert.Equal("bot@wa", adapter.SelfId);
        Assert.Equal("qr_code", authEvt.State);
        Assert.Equal("qr-payload", authEvt.Data);
        Assert.Equal("acc-1", authEvt.AccountId);
        Assert.True(authEvt.UpdatedAtUtc > DateTimeOffset.UtcNow.AddMinutes(-1));

        Assert.Equal("user1@wa", inbound.SenderId);
        Assert.Equal("acc-1", inbound.AccountId);
        Assert.True(inbound.IsGroup);
        Assert.Equal("group-1@wa", inbound.GroupId);
        Assert.Equal("Test Group", inbound.GroupName);
        Assert.Equal("video", inbound.MediaType);
        Assert.Equal("https://cdn.example/video.mp4", inbound.MediaUrl);
        Assert.Equal("video/mp4", inbound.MediaMimeType);
        Assert.Equal("clip.mp4", inbound.MediaFileName);
        Assert.NotNull(inbound.MentionedIds);
        Assert.Contains("[VIDEO_URL:https://cdn.example/video.mp4]", inbound.Text, StringComparison.Ordinal);

        await adapter.SendAsync(new OutboundMessage
        {
            ChannelId = "whatsapp",
            RecipientId = "group-1@wa",
            AccountId = "acc-1",
            Text = "[IMAGE_URL:https://cdn.example/image.png]\nhello world",
            SessionId = "sess-out",
            ReplyToMessageId = "msg-1",
            Subject = "subject"
        }, TestContext.Current.CancellationToken);
        await adapter.SendTypingAsync("group-1@wa", true, "acc-1", TestContext.Current.CancellationToken);
        await adapter.SendReadReceiptAsync("msg-1", "group-1@wa", "sender@wa", "acc-1", TestContext.Current.CancellationToken);
        await adapter.SendReactionAsync("msg-1", "👍", "group-1@wa", "sender@wa", "acc-1", TestContext.Current.CancellationToken);

        var sendPayload = JsonDocument.Parse(await WaitForFileTextAsync(sendPath, TimeSpan.FromSeconds(5))).RootElement;
        Assert.Equal("group-1@wa", sendPayload.GetProperty("recipientId").GetString());
        Assert.Equal("acc-1", sendPayload.GetProperty("accountId").GetString());
        Assert.Equal("hello world", sendPayload.GetProperty("text").GetString());
        Assert.Equal("sess-out", sendPayload.GetProperty("sessionId").GetString());
        Assert.Equal("msg-1", sendPayload.GetProperty("replyToMessageId").GetString());
        Assert.Equal("subject", sendPayload.GetProperty("subject").GetString());
        var attachment = Assert.Single(sendPayload.GetProperty("attachments").EnumerateArray());
        Assert.Equal("image", attachment.GetProperty("type").GetString());
        Assert.Equal("https://cdn.example/image.png", attachment.GetProperty("url").GetString());

        File.Delete(sendPath);
        await adapter.SendAsync(new OutboundMessage
        {
            ChannelId = "whatsapp",
            RecipientId = "group-1@wa",
            Text = "[DOCUMENT:telegram:file_id=doc123]\nkeep marker as text"
        }, TestContext.Current.CancellationToken);

        sendPayload = JsonDocument.Parse(await WaitForFileTextAsync(sendPath, TimeSpan.FromSeconds(5))).RootElement;
        Assert.Equal("[DOCUMENT:telegram:file_id=doc123]\nkeep marker as text", sendPayload.GetProperty("text").GetString());
        Assert.Equal(JsonValueKind.Null, sendPayload.GetProperty("attachments").ValueKind);

        var typingPayload = JsonDocument.Parse(await WaitForFileTextAsync(typingPath, TimeSpan.FromSeconds(5))).RootElement;
        Assert.Equal("acc-1", typingPayload.GetProperty("accountId").GetString());
        Assert.Equal("group-1@wa", typingPayload.GetProperty("recipientId").GetString());
        Assert.True(typingPayload.GetProperty("isTyping").GetBoolean());
        Assert.False(typingPayload.TryGetProperty("messageId", out _));

        File.Delete(typingPath);
        await adapter.SendTypingAsync("group-1@wa", false, "acc-1", "msg-1", TestContext.Current.CancellationToken);
        using var messageTypingPayload = JsonDocument.Parse(await WaitForFileTextAsync(typingPath, TimeSpan.FromSeconds(5)));
        Assert.Equal("msg-1", messageTypingPayload.RootElement.GetProperty("messageId").GetString());
        Assert.False(messageTypingPayload.RootElement.GetProperty("isTyping").GetBoolean());

        var receiptPayload = JsonDocument.Parse(await WaitForFileTextAsync(receiptPath, TimeSpan.FromSeconds(5))).RootElement;
        Assert.Equal("acc-1", receiptPayload.GetProperty("accountId").GetString());
        Assert.Equal("msg-1", receiptPayload.GetProperty("messageId").GetString());

        var reactionPayload = JsonDocument.Parse(await WaitForFileTextAsync(reactionPath, TimeSpan.FromSeconds(5))).RootElement;
        Assert.Equal("acc-1", reactionPayload.GetProperty("accountId").GetString());
        Assert.Equal("msg-1", reactionPayload.GetProperty("messageId").GetString());
        Assert.Equal("👍", reactionPayload.GetProperty("emoji").GetString());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task BridgedChannelAdapter_RestartAsync_StopsAndRefreshesSelfId(bool useAotMode)
    {
        if (!HasNode()) return;

        var statePath = Path.Combine(_tempDir, "whatsapp-restart-state.json");
        var pluginDir = CreatePlugin(
            "whatsapp-restart-plugin",
            "index.js",
            $$"""
            const { readFileSync, writeFileSync, existsSync } = require("node:fs");

            module.exports = function(api) {
              const loadState = () => existsSync({{ToJsString(statePath)}})
                ? JSON.parse(readFileSync({{ToJsString(statePath)}}, "utf8"))
                : { startCount: 0, stopCount: 0 };
              const saveState = (state) => writeFileSync({{ToJsString(statePath)}}, JSON.stringify(state));
              const channel = {
                id: "whatsapp",
                start: async () => {
                  const state = loadState();
                  state.startCount += 1;
                  saveState(state);
                  return { selfId: `bot-${state.startCount}@wa` };
                },
                send: async () => {},
                stop: async () => {
                  const state = loadState();
                  state.stopCount += 1;
                  saveState(state);
                }
              };
              api.registerChannel(channel);
              api.registerTool({
                name: "whatsapp_restart_echo",
                description: "Bridge echo",
                parameters: { type: "object", properties: {} },
                execute: async () => "ok"
              });
            };
            """);

        await using var host = CreateHost(
            new PluginsConfig
            {
                Enabled = true,
                Load = new PluginLoadConfig { Paths = [pluginDir] }
            },
            useAotMode
                ? RuntimeModeResolver.Resolve(new RuntimeConfig { Mode = "aot" }, dynamicCodeSupported: true)
                : null);

        _ = await host.LoadAsync(null, TestContext.Current.CancellationToken);
        var adapter = Assert.IsType<BridgedChannelAdapter>(Assert.Single(host.ChannelAdapters));

        await adapter.StartAsync(TestContext.Current.CancellationToken);
        Assert.Equal("bot-1@wa", adapter.SelfId);

        await adapter.RestartAsync(TestContext.Current.CancellationToken);
        Assert.Equal("bot-2@wa", adapter.SelfId);

        var state = JsonDocument.Parse(await WaitForFileTextAsync(statePath, TimeSpan.FromSeconds(5))).RootElement;
        Assert.Equal(2, state.GetProperty("startCount").GetInt32());
        Assert.Equal(1, state.GetProperty("stopCount").GetInt32());
    }

    [Theory]
    [InlineData("stdio")]
    [InlineData("socket")]
    [InlineData("hybrid")]
    public async Task BridgeTransportModes_RestartAfterChildExit(string transportMode)
    {
        if (!HasNode()) return;

        var pluginDir = CreatePlugin(
            $"restart-plugin-{transportMode}",
            "index.js",
            """
            module.exports = function(api) {
              api.registerTool({
                name: "restart_echo",
                description: "Restart echo",
                parameters: {
                  type: "object",
                  properties: {
                    text: { type: "string" },
                    kill: { type: "boolean" }
                  }
                },
                execute: async (_pluginId, params) => {
                  if (params.kill) {
                    setTimeout(() => process.exit(0), 20);
                    return `restarting:${process.pid}`;
                  }

                  return `echo:${params.text ?? "ok"}:${process.pid}`;
                }
              });
            };
            """);

        await using var host = CreateHost(new PluginsConfig
        {
            Enabled = true,
            Load = new PluginLoadConfig { Paths = [pluginDir] },
            Transport = new BridgeTransportConfig { Mode = transportMode }
        });

        var tools = await host.LoadAsync(null, TestContext.Current.CancellationToken);
        var tool = Assert.Single(tools);

        Assert.StartsWith("echo:first:", await tool.ExecuteAsync("""{"text":"first"}""", TestContext.Current.CancellationToken), StringComparison.Ordinal);
        for (var attempt = 1; attempt <= 5; attempt++)
        {
            var killed = await tool.ExecuteAsync("""{"kill":true}""", TestContext.Current.CancellationToken);
            Assert.StartsWith("restarting:", killed, StringComparison.Ordinal);
            var killedPid = killed["restarting:".Length..];

            // The dying child can still answer during its last 20 ms, so only a reply from a new process
            // proves the restart. Waiting for one also keeps the next kill from reaching the dying child.
            var expectedPrefix = $"echo:after-{attempt}:";
            var actual = "";
            var deadline = DateTimeOffset.UtcNow.AddSeconds(5);
            while (DateTimeOffset.UtcNow < deadline)
            {
                try
                {
                    actual = await tool.ExecuteAsync(
                        $$"""{"text":"after-{{attempt}}"}""",
                        TestContext.Current.CancellationToken);
                }
                catch (Exception ex) when (ex is IOException or InvalidOperationException)
                {
                    actual = ex.Message;
                }

                if (actual.StartsWith(expectedPrefix, StringComparison.Ordinal) &&
                    !string.Equals(actual[expectedPrefix.Length..], killedPid, StringComparison.Ordinal))
                    break;

                await Task.Delay(50, TestContext.Current.CancellationToken);
            }

            Assert.StartsWith(expectedPrefix, actual, StringComparison.Ordinal);
            Assert.NotEqual(killedPid, actual[expectedPrefix.Length..]);
        }
    }

    [Theory]
    [InlineData("socket")]
    [InlineData("hybrid")]
    public async Task PluginBridgeProcess_Restart_RecordsRuntimeMetrics(string transportMode)
    {
        if (!HasNode()) return;

        var pluginDir = CreatePlugin(
            $"restart-metrics-plugin-{transportMode}",
            "index.js",
            """
            module.exports = function(api) {
              api.registerTool({
                name: "restart_metrics_echo",
                description: "Restart metrics echo",
                parameters: {
                  type: "object",
                  properties: {
                    text: { type: "string" },
                    kill: { type: "boolean" }
                  }
                },
                execute: async (_pluginId, params) => {
                  if (params.kill) {
                    setTimeout(() => process.exit(0), 20);
                    return "restarting";
                  }

                  return `echo:${params.text ?? "ok"}`;
                }
              });
            };
            """);

        var metrics = new RuntimeMetrics();
        await using var bridge = new PluginBridgeProcess(
            GetBridgeScriptPath(),
            new TestLogger(),
            new BridgeTransportConfig { Mode = transportMode },
            runtimeRoot: Path.Combine(_tempDir, "runtime"),
            metrics: metrics);

        var init = await bridge.StartAsync(
            Path.Combine(pluginDir, "index.js"),
            $"restart-metrics-plugin-{transportMode}",
            null,
            TestContext.Current.CancellationToken);
        Assert.True(init.Compatible);

        Assert.Equal("echo:first", await bridge.ExecuteToolAsync("restart_metrics_echo", """{"text":"first"}""", TestContext.Current.CancellationToken));
        Assert.Equal("restarting", await bridge.ExecuteToolAsync("restart_metrics_echo", """{"kill":true}""", TestContext.Current.CancellationToken));
        await Task.Delay(500, TestContext.Current.CancellationToken);
        Assert.Equal("echo:second", await bridge.ExecuteToolAsync("restart_metrics_echo", """{"text":"second"}""", TestContext.Current.CancellationToken));
        Assert.True(metrics.PluginBridgeRestartAttempts >= 1);
        Assert.Equal(0, metrics.PluginBridgeRestartFailures);
    }

    [Fact]
    public async Task RegisterCommand_ExecutesThroughChatCommandProcessor()
    {
        if (!HasNode()) return;

        var pluginDir = CreatePlugin(
            "command-runtime-plugin",
            "index.js",
            """
            module.exports = function(api) {
              api.registerCommand({
                name: "greet",
                description: "Greet user",
                handler: async (args) => `Hello, ${args || "world"}!`
              });
              api.registerTool({
                name: "command_runtime_echo",
                description: "Command runtime echo",
                parameters: { type: "object", properties: {} },
                execute: async () => "ok"
              });
            };
            """);

        await using var host = CreateHost(new PluginsConfig
        {
            Enabled = true,
            Load = new PluginLoadConfig { Paths = [pluginDir] }
        });

        _ = await host.LoadAsync(null, TestContext.Current.CancellationToken);
        var memoryStore = Substitute.For<IMemoryStore>();
        var sessionManager = new SessionManager(memoryStore, new GatewayConfig());
        var processor = new ChatCommandProcessor(sessionManager);
        host.RegisterCommandsWith(processor);

        var session = new Session
        {
            Id = "session-1",
            ChannelId = "test",
            SenderId = "user"
        };

        var (handled, response) = await processor.TryProcessCommandAsync(session, "/greet Codex", TestContext.Current.CancellationToken);

        Assert.True(handled);
        Assert.Equal("Hello, Codex!", response);
    }

    [Fact]
    public async Task RegisterProvider_ReceivesSerializedChatOptions()
    {
        if (!HasNode()) return;

        var pluginDir = CreatePlugin(
            "provider-runtime-plugin",
            "index.js",
            """
            module.exports = function(api) {
              api.registerProvider({
                id: "custom-llm",
                models: ["custom-1", "custom-2"],
                complete: async ({ messages, options }) => ({
                  text: JSON.stringify({
                    modelId: options?.modelId ?? null,
                    temperature: options?.temperature ?? null,
                    maxOutputTokens: options?.maxOutputTokens ?? null,
                    responseFormatKind: options?.responseFormat?.kind ?? null,
                    responseFormatSchemaName: options?.responseFormat?.schemaName ?? null,
                    toolModeKind: options?.toolMode?.kind ?? null,
                    toolModeFunctionName: options?.toolMode?.functionName ?? null,
                    toolCount: options?.tools?.length ?? 0,
                    firstToolName: options?.tools?.[0]?.name ?? null,
                    firstToolHasSchema: !!options?.tools?.[0]?.inputSchema,
                    stopSequences: options?.stopSequences ?? [],
                    reasoningEffort: options?.reasoning?.effort ?? null,
                    additionalFoo: options?.additionalProperties?.foo ?? null,
                    messageCount: messages?.length ?? 0
                  })
                })
              });
              api.registerTool({
                name: "provider_runtime_echo",
                description: "Provider runtime echo",
                parameters: { type: "object", properties: {} },
                execute: async () => "ok"
              });
            };
            """);

        await using var host = CreateHost(new PluginsConfig
        {
            Enabled = true,
            Load = new PluginLoadConfig { Paths = [pluginDir] }
        });

        _ = await host.LoadAsync(null, TestContext.Current.CancellationToken);
        var registration = Assert.Single(host.ProviderRegistrations);
        var provider = new BridgedLlmProvider(registration.Bridge, registration.ProviderId, new TestLogger());

        using var toolSchema = JsonDocument.Parse("""{"type":"object","properties":{"x":{"type":"number"}}}""");
        using var responseSchema = JsonDocument.Parse("""{"type":"object","properties":{"answer":{"type":"string"}}}""");

        var options = new ChatOptions
        {
            ModelId = "custom-2",
            Temperature = 0.25f,
            MaxOutputTokens = 321,
            ResponseFormat = ChatResponseFormat.ForJsonSchema(responseSchema.RootElement.Clone(), "provider_response"),
            ToolMode = ChatToolMode.RequireSpecific("math_tool"),
            Tools =
            [
                AIFunctionFactory.CreateDeclaration(
                    "math_tool",
                    "Math tool",
                    toolSchema.RootElement.Clone(),
                    returnJsonSchema: responseSchema.RootElement.Clone())
            ],
            StopSequences = ["END"],
            Reasoning = new ReasoningOptions
            {
                Effort = ReasoningEffort.High,
                Output = ReasoningOutput.Summary
            }
        };
        options.AdditionalProperties = new AdditionalPropertiesDictionary { ["foo"] = "bar" };

        var response = await provider.GetResponseAsync(
            [new ChatMessage(ChatRole.User, "hello")],
            options,
            TestContext.Current.CancellationToken);

        var payload = JsonDocument.Parse(response.Text ?? "{}").RootElement;
        Assert.Equal("custom-2", payload.GetProperty("modelId").GetString());
        Assert.Equal(0.25, payload.GetProperty("temperature").GetDouble(), 3);
        Assert.Equal(321, payload.GetProperty("maxOutputTokens").GetInt32());
        Assert.Equal("json", payload.GetProperty("responseFormatKind").GetString());
        Assert.Equal("provider_response", payload.GetProperty("responseFormatSchemaName").GetString());
        Assert.Equal("requireSpecific", payload.GetProperty("toolModeKind").GetString());
        Assert.Equal("math_tool", payload.GetProperty("toolModeFunctionName").GetString());
        Assert.Equal(1, payload.GetProperty("toolCount").GetInt32());
        Assert.Equal("math_tool", payload.GetProperty("firstToolName").GetString());
        Assert.True(payload.GetProperty("firstToolHasSchema").GetBoolean());
        Assert.Equal("END", payload.GetProperty("stopSequences")[0].GetString());
        Assert.Equal("High", payload.GetProperty("reasoningEffort").GetString());
        Assert.Equal("bar", payload.GetProperty("additionalFoo").GetString());
        Assert.Equal(1, payload.GetProperty("messageCount").GetInt32());
    }

    [Fact]
    public async Task EventHooks_ForwardTypedRuntimePayloads()
    {
        if (!HasNode()) return;

        var beforePath = Path.Combine(_tempDir, "hook.before.json");
        var afterPath = Path.Combine(_tempDir, "hook.after.json");
        var pluginDir = CreatePlugin(
            "hook-runtime-plugin",
            "index.js",
            $$"""
            const { writeFileSync } = require("node:fs");

            module.exports = function(api) {
              api.on("tool:before", async (ctx) => {
                writeFileSync({{ToJsString(beforePath)}}, JSON.stringify(ctx));
                return { allow: false };
              });
              api.on("tool:after", async (ctx) => {
                writeFileSync({{ToJsString(afterPath)}}, JSON.stringify({
                  durationType: typeof ctx.duration,
                  failedType: typeof ctx.failed,
                  failed: ctx.failed,
                  duration: ctx.duration
                }));
              });
              api.registerTool({
                name: "hook_runtime_echo",
                description: "Hook runtime echo",
                parameters: { type: "object", properties: {} },
                execute: async () => "ok"
              });
            };
            """);

        await using var host = CreateHost(new PluginsConfig
        {
            Enabled = true,
            Load = new PluginLoadConfig { Paths = [pluginDir] }
        });

        _ = await host.LoadAsync(null, TestContext.Current.CancellationToken);
        var hook = Assert.Single(host.ToolHooks);

        var allowed = await hook.BeforeExecuteAsync("shell_exec", """{"cmd":"ls"}""", TestContext.Current.CancellationToken);
        await hook.AfterExecuteAsync("shell_exec", """{"cmd":"ls"}""", "done", TimeSpan.FromMilliseconds(123), failed: true, TestContext.Current.CancellationToken);

        Assert.False(allowed);

        var beforePayload = JsonDocument.Parse(await File.ReadAllTextAsync(beforePath, TestContext.Current.CancellationToken)).RootElement;
        Assert.Equal("shell_exec", beforePayload.GetProperty("toolName").GetString());
        Assert.Equal("before", beforePayload.GetProperty("phase").GetString());

        var afterPayload = JsonDocument.Parse(await File.ReadAllTextAsync(afterPath, TestContext.Current.CancellationToken)).RootElement;
        Assert.Equal("number", afterPayload.GetProperty("durationType").GetString());
        Assert.Equal("boolean", afterPayload.GetProperty("failedType").GetString());
        Assert.True(afterPayload.GetProperty("failed").GetBoolean());
        Assert.InRange(afterPayload.GetProperty("duration").GetDouble(), 100, 200);
    }

    [Theory]
    [InlineData("stdio")]
    [InlineData("socket")]
    [InlineData("hybrid")]
    public async Task ChannelShutdown_InvokesStopOnDispose(string transportMode)
    {
        if (!HasNode()) return;

        var stopPath = Path.Combine(_tempDir, $"channel-stop-{transportMode}.txt");
        var pluginDir = CreatePlugin(
            $"channel-stop-plugin-{transportMode}",
            "index.js",
            $$"""
            const { writeFileSync } = require("node:fs");

            module.exports = function(api) {
              const channel = {
                id: "stop-channel",
                start: async () => {},
                send: async () => {},
                stop: async () => writeFileSync({{ToJsString(stopPath)}}, "stopped")
              };
              api.registerChannel(channel);
              api.registerTool({
                name: "channel_stop_echo",
                description: "Channel stop echo",
                parameters: { type: "object", properties: {} },
                execute: async () => "ok"
              });
            };
            """);

        await using (var host = CreateHost(new PluginsConfig
        {
            Enabled = true,
            Load = new PluginLoadConfig { Paths = [pluginDir] },
            Transport = new BridgeTransportConfig { Mode = transportMode }
        }))
        {
            _ = await host.LoadAsync(null, TestContext.Current.CancellationToken);
            var adapter = Assert.Single(host.ChannelAdapters);
            await adapter.StartAsync(TestContext.Current.CancellationToken);
        }

        Assert.True(File.Exists(stopPath));
    }

    [Fact]
    public async Task LoadAsync_SupportedSurfacesMixedWithUnsupported_OnlyUnsupportedFails()
    {
        if (!HasNode()) return;

        // A plugin that uses registerChannel (supported) AND registerGatewayMethod (unsupported)
        // should still fail because of the unsupported surface
        var pluginDir = CreatePlugin(
            "mixed-plugin",
            "index.js",
            """
            module.exports = function(api) {
              api.registerChannel({ id: "ok-channel" });
              api.registerGatewayMethod("bad", () => {});
              api.registerTool({
                name: "mixed_echo",
                description: "Mixed",
                parameters: { type: "object", properties: {} },
                execute: async () => "bad"
              });
            };
            """);

        await using var host = CreateHost(new PluginsConfig
        {
            Enabled = true,
            Load = new PluginLoadConfig { Paths = [pluginDir] }
        });

        var tools = await host.LoadAsync(null, TestContext.Current.CancellationToken);

        Assert.Empty(tools);
        var report = Assert.Single(host.Reports, r => r.PluginId == "mixed-plugin" && !r.Loaded);
        Assert.Contains(report.Diagnostics, d => d.Code == "unsupported_gateway_method");
    }

    [Fact]
    public async Task HybridTransport_AfterSocketSwitch_NotificationsAreNotDuplicated()
    {
        if (!HasNode()) return;

        var pluginDir = CreatePlugin(
            "hybrid-dedup-plugin",
            "index.js",
            """
            module.exports = function(api) {
              const channel = {
                id: "dedup-channel",
                start: async () => {
                  if (channel.receive) {
                    setTimeout(() => {
                      channel.receive({ senderId: "u1", text: "ping", sessionId: "s1" });
                    }, 50);
                  }
                },
                send: async () => {},
                stop: async () => {}
              };
              api.registerChannel(channel);
              api.registerTool({
                name: "hybrid_dedup_echo",
                description: "Hybrid dedup echo",
                parameters: { type: "object", properties: {} },
                execute: async () => "ok"
              });
            };
            """);

        await using var host = CreateHost(new PluginsConfig
        {
            Enabled = true,
            Load = new PluginLoadConfig { Paths = [pluginDir] },
            Transport = new BridgeTransportConfig { Mode = "hybrid" }
        });

        var tools = await host.LoadAsync(null, TestContext.Current.CancellationToken);
        Assert.Single(tools);
        var adapter = Assert.Single(host.ChannelAdapters);

        var receivedCount = 0;
        var inboundTcs = new TaskCompletionSource<InboundMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        adapter.OnMessageReceived += (msg, _) =>
        {
            Interlocked.Increment(ref receivedCount);
            inboundTcs.TrySetResult(msg);
            return ValueTask.CompletedTask;
        };

        await adapter.StartAsync(TestContext.Current.CancellationToken);
        var inbound = await inboundTcs.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);

        // Wait a bit to ensure no duplicate arrives
        await Task.Delay(200, TestContext.Current.CancellationToken);

        Assert.Equal("ping", inbound.Text);
        Assert.Equal(1, receivedCount);
    }

    [Fact]
    public async Task HookTimeout_DefaultsToAllow_WhenPluginExceedsTimeout()
    {
        if (!HasNode()) return;

        var pluginDir = CreatePlugin(
            "slow-hook-plugin",
            "index.js",
            """
            module.exports = function(api) {
              api.on("tool:before", async (ctx) => {
                await new Promise(resolve => setTimeout(resolve, 10000));
                return { allow: false };
              });
              api.registerTool({
                name: "slow_hook_echo",
                description: "Slow hook echo",
                parameters: { type: "object", properties: {} },
                execute: async () => "ok"
              });
            };
            """);

        await using var host = CreateHost(new PluginsConfig
        {
            Enabled = true,
            Load = new PluginLoadConfig { Paths = [pluginDir] }
        });

        _ = await host.LoadAsync(null, TestContext.Current.CancellationToken);
        var hook = Assert.Single(host.ToolHooks);

        var sw = System.Diagnostics.Stopwatch.StartNew();
        var allowed = await hook.BeforeExecuteAsync("shell_exec", """{"cmd":"ls"}""", TestContext.Current.CancellationToken);
        sw.Stop();

        Assert.True(allowed, "Hook should default to allow on timeout");
        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(8), $"Hook should time out within ~5s, took {sw.Elapsed.TotalSeconds:F1}s");
    }

    [Fact]
    public void ProviderOrdering_PluginRegisteredProvider_IsResolvedByFactory()
    {
        LlmClientFactory.ResetDynamicProviders();
        var providerName = $"test-provider-{Guid.NewGuid():N}";
        var mockClient = Substitute.For<IChatClient>();

        LlmClientFactory.RegisterProvider(providerName, mockClient);

        var resolved = LlmClientFactory.CreateChatClient(new LlmProviderConfig
        {
            Provider = providerName,
            Model = "test-model"
        });

        Assert.Same(mockClient, resolved);
    }

    private sealed class TestLogger : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => false;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        { }
    }
}
