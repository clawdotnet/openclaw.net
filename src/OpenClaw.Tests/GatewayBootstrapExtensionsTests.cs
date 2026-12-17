using System.Text.Json;
using Microsoft.Extensions.Configuration;
using OpenClaw.Gateway.Bootstrap;
using OpenClaw.Gateway.Extensions;
using Xunit;

namespace OpenClaw.Tests;

public sealed class GatewayBootstrapExtensionsTests
{
    [Fact]
    public void LoadGatewayConfig_WhenHarnessEvaluationManifestIsConfigured_ShouldBindManifest()
    {
        const string prefix = "OpenClaw:Learning:HarnessCandidateEvaluation:";
        var corpusDigest = new string('a', 64);
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                [prefix + "Id"] = "recall-v1",
                [prefix + "EvaluatorVersion"] = "1",
                [prefix + "CorpusSha256"] = corpusDigest,
                [prefix + "ScenarioIds:0"] = "note-budget",
                [prefix + "ScenarioIds:1"] = "recall-fact"
            })
            .Build();

        var manifest = GatewayBootstrapExtensions.LoadGatewayConfig(configuration, loadPersistedSettings: false)
            .Learning.HarnessCandidateEvaluation;

        Assert.NotNull(manifest);
        Assert.Equal("recall-v1", manifest.Id);
        Assert.Equal("1", manifest.EvaluatorVersion);
        Assert.Equal(corpusDigest, manifest.CorpusSha256);
        Assert.Equal(["note-budget", "recall-fact"], manifest.ScenarioIds);
    }

    [Theory]
    [InlineData("AllowViewerAgentExecution", "true")]
    [InlineData("AllowViewerAgentExecution", "false")]
    [InlineData("AllowViewerAgentExecution", "")]
    [InlineData("AllowViewerAgentExecution", null)]
    [InlineData("allowvieweragentexecution", "true")]
    [InlineData("AllowViewerAgentExecution", "invalid-setting-value")]
    public void LoadGatewayConfig_RemovedViewerExecutionSetting_ThrowsWithMigrationInstructions(string key, string? value)
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                [$"OpenClaw:Security:{key}"] = value
            })
            .Build();

        var error = Assert.Throws<InvalidOperationException>(() => GatewayBootstrapExtensions.LoadGatewayConfig(configuration));

        Assert.Contains("OpenClaw:Security:AllowViewerAgentExecution has been removed", error.Message, StringComparison.Ordinal);
        Assert.Contains("Remove this key", error.Message, StringComparison.Ordinal);
        Assert.Contains("grant the operator role", error.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("invalid-setting-value", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void LoadGatewayConfig_RemovedViewerExecutionEnvironmentVariable_Throws()
    {
        var prefix = $"OPENCLAW_TEST_{Guid.NewGuid():N}_";
        var variable = prefix + "OpenClaw__Security__AllowViewerAgentExecution";
        Environment.SetEnvironmentVariable(variable, "true");
        try
        {
            var configuration = new ConfigurationBuilder().AddEnvironmentVariables(prefix).Build();

            var error = Assert.Throws<InvalidOperationException>(() => GatewayBootstrapExtensions.LoadGatewayConfig(configuration));

            Assert.Contains("OpenClaw:Security:AllowViewerAgentExecution has been removed", error.Message, StringComparison.Ordinal);
        }
        finally
        {
            Environment.SetEnvironmentVariable(variable, null);
        }
    }

    [Fact]
    public void LoadGatewayConfig_LegacyTelegramConfigWithoutUpdateMode_DefaultsToWebhook()
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["OpenClaw:Channels:Telegram:Enabled"] = "true",
                ["OpenClaw:Channels:Telegram:BotTokenRef"] = "env:TELEGRAM_BOT_TOKEN",
                ["OpenClaw:Channels:Telegram:WebhookPath"] = "/telegram/custom-inbound",
                ["OpenClaw:Channels:Telegram:WebhookPublicBaseUrl"] = "https://bot.example.com",
                ["OpenClaw:Channels:Telegram:ValidateSignature"] = "true",
                ["OpenClaw:Channels:Telegram:WebhookSecretTokenRef"] = "env:TELEGRAM_WEBHOOK_SECRET"
            })
            .Build();

        var telegram = GatewayBootstrapExtensions.LoadGatewayConfig(configuration).Channels.Telegram;

        Assert.Equal("webhook", telegram.UpdateMode);
        Assert.Equal("/telegram/custom-inbound", telegram.WebhookPath);
        Assert.Equal("https://bot.example.com", telegram.WebhookPublicBaseUrl);
        Assert.True(telegram.ValidateSignature);
        Assert.Equal("env:TELEGRAM_WEBHOOK_SECRET", telegram.WebhookSecretTokenRef);
    }

    [Fact]
    public void LoadGatewayConfig_ConfiguredTelegramPollingSettings_AreBound()
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["OpenClaw:Channels:Telegram:UpdateMode"] = " Long-Polling ",
                ["OpenClaw:Channels:Telegram:PollingTimeoutSeconds"] = "45",
                ["OpenClaw:Channels:Telegram:PollingRetryDelaySeconds"] = "12",
                ["OpenClaw:Channels:Telegram:DropPendingUpdatesOnStart"] = "true"
            })
            .Build();

        var telegram = GatewayBootstrapExtensions.LoadGatewayConfig(configuration).Channels.Telegram;

        Assert.True(telegram.UsesLongPolling());
        Assert.False(telegram.UsesWebhook());
        Assert.Equal(45, telegram.PollingTimeoutSeconds);
        Assert.Equal(12, telegram.PollingRetryDelaySeconds);
        Assert.True(telegram.DropPendingUpdatesOnStart);
    }

    [Fact]
    public void LoadGatewayConfig_ConfiguredToolRootsReplaceWildcardDefaults()
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["OpenClaw:BindAddress"] = "0.0.0.0",
                ["OpenClaw:Tooling:AllowShell"] = "false",
                ["OpenClaw:Tooling:AllowedReadRoots:0"] = "/app/workspace",
                ["OpenClaw:Tooling:AllowedWriteRoots:0"] = "/app/workspace",
                ["OpenClaw:Plugins:Enabled"] = "false",
                ["OpenClaw:Canvas:Enabled"] = "false"
            })
            .Build();

        var config = GatewayBootstrapExtensions.LoadGatewayConfig(configuration);

        Assert.Equal(["/app/workspace"], config.Tooling.AllowedReadRoots);
        Assert.Equal(["/app/workspace"], config.Tooling.AllowedWriteRoots);
        GatewaySecurityExtensions.EnforcePublicBindHardening(config, isNonLoopbackBind: true);
    }

    [Fact]
    public void LoadGatewayConfig_HydratesPluginEntryConfigJson()
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["OpenClaw:Plugins:Entries:bridge-plugin:Enabled"] = "true",
                ["OpenClaw:Plugins:Entries:bridge-plugin:Config:apiKey"] = "secret",
                ["OpenClaw:Plugins:Entries:bridge-plugin:Config:retries"] = "3"
            })
            .Build();

        var config = GatewayBootstrapExtensions.LoadGatewayConfig(configuration);

        Assert.True(config.Plugins.Entries.TryGetValue("bridge-plugin", out var entry));
        Assert.NotNull(entry!.Config);
        var element = entry.Config!.Value;
        Assert.Equal("secret", element.GetProperty("apiKey").GetString());
        Assert.Equal(3, element.GetProperty("retries").GetInt32());
    }

    [Fact]
    public void LoadGatewayConfig_HydratesDynamicNativePluginEntryConfigJson()
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["OpenClaw:Plugins:DynamicNative:Enabled"] = "true",
                ["OpenClaw:Plugins:DynamicNative:Entries:native-plugin:Enabled"] = "true",
                ["OpenClaw:Plugins:DynamicNative:Entries:native-plugin:Config:endpoint"] = "https://example.com",
                ["OpenClaw:Plugins:DynamicNative:Entries:native-plugin:Config:maxItems"] = "42"
            })
            .Build();

        var config = GatewayBootstrapExtensions.LoadGatewayConfig(configuration);

        Assert.True(config.Plugins.DynamicNative.Entries.TryGetValue("native-plugin", out var entry));
        Assert.True(entry!.Enabled);
        Assert.NotNull(entry.Config);
        var element = entry.Config!.Value;
        Assert.Equal(JsonValueKind.Object, element.ValueKind);
        Assert.Equal("https://example.com", element.GetProperty("endpoint").GetString());
        Assert.Equal(42, element.GetProperty("maxItems").GetInt32());
    }

    [Fact]
    public void ValidateOptionalFeatureCompatibility_OpenSandboxProviderConfigured_MatchesBuildFlag()
    {
        var config = new OpenClaw.Core.Models.GatewayConfig
        {
            Sandbox = new OpenClaw.Core.Models.SandboxConfig
            {
                Provider = OpenClaw.Core.Models.SandboxProviderNames.OpenSandbox,
                Endpoint = "http://127.0.0.1:5000"
            }
        };

        var errors = GatewayBootstrapExtensions.ValidateOptionalFeatureCompatibility(config);

        if (OptionalFeatureSupport.OpenSandboxEnabled)
        {
            Assert.Empty(errors);
        }
        else
        {
            Assert.Contains(errors, error => error.Contains("OpenClawEnableOpenSandbox", StringComparison.Ordinal));
            Assert.Contains(errors, error => error.Contains("Sandbox.Provider='None'", StringComparison.Ordinal));
        }
    }

    [Fact]
    public void ValidateOptionalFeatureCompatibility_SandboxDisabled_ReturnsNoError()
    {
        var config = new OpenClaw.Core.Models.GatewayConfig
        {
            Sandbox = new OpenClaw.Core.Models.SandboxConfig
            {
                Provider = OpenClaw.Core.Models.SandboxProviderNames.None
            }
        };

        var errors = GatewayBootstrapExtensions.ValidateOptionalFeatureCompatibility(config);

        Assert.Empty(errors);
    }

    [Fact]
    public void CheckedInGatewayConfigs_DisableSandboxByDefault()
    {
        var repoRoot = FindRepositoryRoot();
        var appSettings = File.ReadAllText(Path.Combine(repoRoot, "src", "OpenClaw.Gateway", "appsettings.json"));
        var productionSettings = File.ReadAllText(Path.Combine(repoRoot, "src", "OpenClaw.Gateway", "appsettings.Production.json"));

        Assert.Contains(@"""Provider"": ""None""", appSettings, StringComparison.Ordinal);
        Assert.Contains(@"""Provider"": ""None""", productionSettings, StringComparison.Ordinal);
    }

    private static string FindRepositoryRoot()
    {
        var current = new DirectoryInfo(AppContext.BaseDirectory);
        while (current is not null)
        {
            if (File.Exists(Path.Combine(current.FullName, "README.md")) &&
                Directory.Exists(Path.Combine(current.FullName, "src")))
            {
                return current.FullName;
            }

            current = current.Parent;
        }

        throw new InvalidOperationException("Could not locate repository root from test output directory.");
    }
}
