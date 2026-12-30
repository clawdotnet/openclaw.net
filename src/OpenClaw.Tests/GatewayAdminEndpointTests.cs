using System.Collections.Concurrent;
using System.Globalization;
using System.IO.Compression;
using System.Net;
using System.Net.Http.Headers;
using System.Net.WebSockets;
using System.Runtime.CompilerServices;
using System.Security.Claims;
using System.Threading.Channels;
using System.Text.RegularExpressions;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using OpenClaw.Client;
using OpenClaw.Companion.Services;
using OpenClaw.Companion.ViewModels;
using OpenClaw.Agent;
using OpenClaw.Agent.Plugins;
using OpenClaw.Channels;
using OpenClaw.Core.Abstractions;
using OpenClaw.Testing;
using OpenClaw.Core.Memory;
using OpenClaw.Core.Middleware;
using OpenClaw.Core.Models;
using OpenClaw.Core.Observability;
using OpenClaw.Core.Pipeline;
using OpenClaw.Core.Features;
using OpenClaw.Core.Plugins;
using OpenClaw.Core.Security;
using OpenClaw.Core.Sessions;
using OpenClaw.Core.Skills;
using OpenClaw.Gateway;
using OpenClaw.Gateway.A2A;
using OpenClaw.Gateway.Backends;
using OpenClaw.Gateway.Bootstrap;
using ModelContextProtocol.AspNetCore;
using OpenClaw.Gateway.Composition;
using OpenClaw.Gateway.Endpoints;
using OpenClaw.Gateway.Extensions;
using OpenClaw.Gateway.Tools;
using OpenClaw.Gateway.Mcp;
using OpenClaw.Gateway.Models;
using OpenClaw.McpApp;
using OpenClaw.MicrosoftAgentFrameworkAdapter;
using OpenClaw.Payments.Core;
using Xunit;

namespace OpenClaw.Tests;

public sealed partial class GatewayAdminEndpointTests
{
    [Fact]
    public async Task DeviceEnrollment_TypedClientRoundTripAndRevocation()
    {
        await using var harness = await CreateHarnessAsync(nonLoopbackBind: true);
        var accounts = harness.App.Services.GetRequiredService<OperatorAccountService>();
        var account = accounts.Create(new OperatorAccountCreateRequest { Username = "device-owner", Password = "test-password", Role = OperatorRoleNames.Operator });
        using var adminHttp = harness.App.GetTestClient(); adminHttp.BaseAddress = new Uri("https://localhost");
        using var client = new OpenClawHttpClient("https://localhost", harness.AuthToken, adminHttp);
        var code = await client.CreateDeviceEnrollmentAsync(new(account.Id, "Test laptop"), TestContext.Current.CancellationToken);
        using var exchangeHttp = harness.App.GetTestClient(); exchangeHttp.BaseAddress = new Uri("https://localhost");
        using var anonymousClient = new OpenClawHttpClient("https://localhost", null, exchangeHttp);
        var result = await anonymousClient.ExchangeDeviceEnrollmentAsync(code.Code, TestContext.Current.CancellationToken);
        Assert.True(accounts.TryAuthenticateToken(result.Token, out var identity));
        Assert.Equal(OperatorRoleNames.Operator, identity!.Role);
        Assert.True(accounts.RevokeToken(account.Id, result.TokenInfo!.Id));
        Assert.False(accounts.TryAuthenticateToken(result.Token, out _));
        await Assert.ThrowsAsync<HttpRequestException>(() => anonymousClient.ExchangeDeviceEnrollmentAsync(code.Code, TestContext.Current.CancellationToken));

        var operatorToken = CreateOperatorToken(harness, OperatorRoleNames.Operator, "enrollment-operator");
        using var operatorRequest = new HttpRequestMessage(HttpMethod.Post, "https://localhost/auth/devices/enroll") { Content = JsonContent($$"""{"accountId":"{{account.Id}}","deviceName":"Denied"}""") };
        operatorRequest.Headers.Authorization = new AuthenticationHeaderValue("Bearer", operatorToken);
        using var operatorResponse = await exchangeHttp.SendAsync(operatorRequest);
        Assert.Equal(HttpStatusCode.Forbidden, operatorResponse.StatusCode);

        var (cookie, _) = await LoginAsync(exchangeHttp, harness.AuthToken);
        using var noCsrf = new HttpRequestMessage(HttpMethod.Post, "https://localhost/auth/devices/enroll") { Content = JsonContent($$"""{"accountId":"{{account.Id}}","deviceName":"Denied"}""") };
        noCsrf.Headers.Add("Cookie", cookie);
        using var noCsrfResponse = await exchangeHttp.SendAsync(noCsrf);
        Assert.Equal(HttpStatusCode.Unauthorized, noCsrfResponse.StatusCode);

        using var insecureHttp = harness.App.GetTestClient(); insecureHttp.BaseAddress = new Uri("http://localhost");
        using var insecureRequest = new HttpRequestMessage(HttpMethod.Post, "/auth/devices/exchange") { Content = JsonContent("""{"code":"unused"}""") };
        using var insecureResponse = await insecureHttp.SendAsync(insecureRequest);
        Assert.Equal(HttpStatusCode.Forbidden, insecureResponse.StatusCode);
    }

    [Fact]
    public async Task GuidedRecovery_RequiresOperatorCsrfAndCurrentRevision()
    {
        await using var harness = await CreateHarnessAsync(true, config => config.Tooling.DurableActionJournal = true);
        var session = new Session { Id = "recovery-test", ChannelId = "test", SenderId = "user" };
        await harness.MemoryStore.SaveSessionAsync(session, CancellationToken.None);
        using (var lease = await new OpenClaw.Core.Actions.DurableActionJournal(harness.StoragePath).OpenAsync(session.Id, CancellationToken.None))
            lease.Begin("call", "email", "{}");
        Assert.Equal(HttpStatusCode.Unauthorized, (await harness.Client.GetAsync("/admin/sessions/recovery-test/recovery")).StatusCode);
        var viewer = CreateOperatorToken(harness, OperatorRoleNames.Viewer, "recovery-viewer");
        using var view = new HttpRequestMessage(HttpMethod.Get, "/admin/sessions/recovery-test/recovery");
        view.Headers.Authorization = new AuthenticationHeaderValue("Bearer", viewer);
        using var viewed = await harness.Client.SendAsync(view); Assert.Equal(HttpStatusCode.OK, viewed.StatusCode);
        using var data = await ReadJsonAsync(viewed); Assert.False(data.RootElement.GetProperty("canMutate").GetBoolean());
        var action = data.RootElement.GetProperty("actions")[0];
        var request = new OpenClaw.Core.Recovery.RecoveryRequest { Command = "not_executed", Revision = data.RootElement.GetProperty("revision").GetString()!,
            ActionId = action.GetProperty("id").GetString(), ActionRevision = action.GetProperty("revision").GetInt64(), Evidence = "Provider receipt confirms rejected before dispatch." };
        var json = JsonSerializer.Serialize(request, OpenClaw.Core.Recovery.RecoveryJsonContext.Default.RecoveryRequest);
        using var viewerPost = new HttpRequestMessage(HttpMethod.Post, "/admin/sessions/recovery-test/recovery") { Content = JsonContent(json) };
        viewerPost.Headers.Authorization = new AuthenticationHeaderValue("Bearer", viewer);
        Assert.Equal(HttpStatusCode.Forbidden, (await harness.Client.SendAsync(viewerPost)).StatusCode);
        var (cookie, csrf) = await LoginAsync(harness.Client, harness.AuthToken);
        using var noCsrf = new HttpRequestMessage(HttpMethod.Post, "/admin/sessions/recovery-test/recovery") { Content = JsonContent(json) };
        noCsrf.Headers.Add("Cookie", cookie);
        Assert.Equal(HttpStatusCode.Unauthorized, (await harness.Client.SendAsync(noCsrf)).StatusCode);
        using var update = new HttpRequestMessage(HttpMethod.Post, "/admin/sessions/recovery-test/recovery") { Content = JsonContent(json) };
        update.Headers.Add("Cookie", cookie); update.Headers.Add(BrowserSessionAuthService.CsrfHeaderName, csrf);
        Assert.Equal(HttpStatusCode.OK, (await harness.Client.SendAsync(update)).StatusCode);
        using var stale = new HttpRequestMessage(HttpMethod.Post, "/admin/sessions/recovery-test/recovery") { Content = JsonContent(json) };
        stale.Headers.Add("Cookie", cookie); stale.Headers.Add(BrowserSessionAuthService.CsrfHeaderName, csrf);
        Assert.Equal(HttpStatusCode.Conflict, (await harness.Client.SendAsync(stale)).StatusCode);
        Assert.False(harness.Runtime.Pipeline.InboundReader.TryRead(out _));
    }

    [Fact]
    public async Task WorkspaceMcp_AdminApi_RequiresAuth_AndPersistsConfig()
    {
        await using var harness = await CreateHarnessAsync(nonLoopbackBind: true);

        var anonymous = await harness.Client.GetAsync("/admin/workspace/mcp");
        Assert.Equal(HttpStatusCode.Unauthorized, anonymous.StatusCode);

        using var getRequest = new HttpRequestMessage(HttpMethod.Get, "/admin/workspace/mcp");
        getRequest.Headers.Authorization = new AuthenticationHeaderValue("Bearer", harness.AuthToken);
        var getResponse = await harness.Client.SendAsync(getRequest);
        Assert.Equal(HttpStatusCode.OK, getResponse.StatusCode);
        using var initialPayload = await ReadJsonAsync(getResponse);
        Assert.True(initialPayload.RootElement.TryGetProperty("builtin", out _));
        Assert.True(initialPayload.RootElement.TryGetProperty("user", out var initialUser));
        Assert.Equal(JsonValueKind.Null, initialUser.ValueKind);
        Assert.False(initialPayload.RootElement.TryGetProperty("builtIn", out _));
        Assert.False(initialPayload.RootElement.TryGetProperty("persistedRaw", out _));

        var (cookie, csrfToken) = await LoginAsync(harness.Client, harness.AuthToken);
        using var putRequest = new HttpRequestMessage(HttpMethod.Put, "/admin/workspace/mcp")
        {
            Content = JsonContent("""{"enabled":true,"servers":{}}""")
        };
        putRequest.Headers.Add("Cookie", cookie);
        putRequest.Headers.Add(BrowserSessionAuthService.CsrfHeaderName, csrfToken);

        var putResponse = await harness.Client.SendAsync(putRequest);
        Assert.Equal(HttpStatusCode.OK, putResponse.StatusCode);
        using var putPayload = await ReadJsonAsync(putResponse);
        Assert.True(putPayload.RootElement.GetProperty("success").GetBoolean());
        Assert.False(putPayload.RootElement.TryGetProperty("message", out _));
        Assert.False(putPayload.RootElement.TryGetProperty("restartRequired", out _));
        using var refreshedGetRequest = new HttpRequestMessage(HttpMethod.Get, "/admin/workspace/mcp");
        refreshedGetRequest.Headers.Authorization = new AuthenticationHeaderValue("Bearer", harness.AuthToken);
        var refreshedGet = await harness.Client.SendAsync(refreshedGetRequest);
        refreshedGet.EnsureSuccessStatusCode();
        using var refreshedPayload = await ReadJsonAsync(refreshedGet);
        Assert.True(refreshedPayload.RootElement.TryGetProperty("builtin", out _));
        Assert.True(refreshedPayload.RootElement.TryGetProperty("user", out var userConfig));
        Assert.Equal(JsonValueKind.Object, userConfig.ValueKind);
        Assert.True(userConfig.GetProperty("enabled").GetBoolean());
        Assert.Empty(userConfig.GetProperty("servers").EnumerateObject());
        Assert.False(refreshedPayload.RootElement.TryGetProperty("builtIn", out _));
        Assert.False(refreshedPayload.RootElement.TryGetProperty("persistedRaw", out _));
    }

    [Fact]
    public async Task DigitalEmployeeUpload_RejectsSkillExtractionThroughWorkspaceSymlink()
    {
        if (OperatingSystem.IsWindows())
            return;

        var workspace = CreateSafeTempDirectory("openclaw-digital-employee-workspace");
        var outside = CreateSafeTempDirectory("openclaw-digital-employee-outside");
        try
        {
            Directory.CreateDirectory(Path.Join(workspace, "skills"));
            var linkedSkill = Path.Join(workspace, "skills", "linked-skill");
            try
            {
                Directory.CreateSymbolicLink(linkedSkill, outside);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or PlatformNotSupportedException)
            {
                return;
            }

            await using var harness = await CreateHarnessAsync(nonLoopbackBind: true, config =>
            {
                config.Tooling.WorkspaceRoot = workspace;
            });
            var (cookie, csrfToken) = await LoginAsync(harness.Client, harness.AuthToken);

            using var archiveStream = new MemoryStream();
            using (var archive = new ZipArchive(archiveStream, ZipArchiveMode.Create, leaveOpen: true))
            {
                var entry = archive.CreateEntry("skills/linked-skill/SKILL.md");
                await using var entryStream = entry.Open();
                await using var writer = new StreamWriter(entryStream, Encoding.UTF8);
                await writer.WriteAsync("# escaped skill");
            }

            using var form = new MultipartFormDataContent();
            using var fileContent = new ByteArrayContent(archiveStream.ToArray());
            fileContent.Headers.ContentType = new MediaTypeHeaderValue("application/zip");
            form.Add(fileContent, "file", "employee.zip");
            using var request = new HttpRequestMessage(HttpMethod.Post, "/admin/digital-employee/upload")
            {
                Content = form
            };
            request.Headers.Add("Cookie", cookie);
            request.Headers.Add(BrowserSessionAuthService.CsrfHeaderName, csrfToken);

            var response = await harness.Client.SendAsync(request);
            Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
            Assert.False(File.Exists(Path.Join(outside, "SKILL.md")));
        }
        finally
        {
            Directory.Delete(workspace, recursive: true);
            Directory.Delete(outside, recursive: true);
        }
    }

    [Fact]
    public async Task AuthSession_BearerAndBrowserSessionFlow_Works()
    {
        await using var harness = await CreateHarnessAsync(nonLoopbackBind: true);

        var anonymousResponse = await harness.Client.GetAsync("/auth/session");
        Assert.Equal(HttpStatusCode.Unauthorized, anonymousResponse.StatusCode);

        using var bearerRequest = new HttpRequestMessage(HttpMethod.Get, "/auth/session");
        bearerRequest.Headers.Authorization = new AuthenticationHeaderValue("Bearer", harness.AuthToken);
        var bearerResponse = await harness.Client.SendAsync(bearerRequest);
        Assert.Equal(HttpStatusCode.OK, bearerResponse.StatusCode);
        var bearerPayload = await ReadJsonAsync(bearerResponse);
        Assert.Equal("bearer", bearerPayload.RootElement.GetProperty("authMode").GetString());
        Assert.Equal("web", bearerPayload.RootElement.GetProperty("effectiveToolPresetId").GetString());
        Assert.True(bearerPayload.RootElement.GetProperty("capabilitySummary").GetArrayLength() >= 1);

        using var loginRequest = new HttpRequestMessage(HttpMethod.Post, "/auth/session")
        {
            Content = JsonContent("""{"remember":true}""")
        };
        loginRequest.Headers.Authorization = new AuthenticationHeaderValue("Bearer", harness.AuthToken);
        var loginResponse = await harness.Client.SendAsync(loginRequest);
        Assert.Equal(HttpStatusCode.OK, loginResponse.StatusCode);
        var loginPayload = await ReadJsonAsync(loginResponse);
        Assert.Equal("browser-session", loginPayload.RootElement.GetProperty("authMode").GetString());
        Assert.Equal("web", loginPayload.RootElement.GetProperty("effectiveToolSurface").GetString());
        var csrfToken = loginPayload.RootElement.GetProperty("csrfToken").GetString();
        Assert.False(string.IsNullOrWhiteSpace(csrfToken));
        var cookie = Assert.Single(loginResponse.Headers.GetValues("Set-Cookie"));

        using var sessionRequest = new HttpRequestMessage(HttpMethod.Get, "/auth/session");
        sessionRequest.Headers.Add("Cookie", cookie);
        var sessionResponse = await harness.Client.SendAsync(sessionRequest);
        Assert.Equal(HttpStatusCode.OK, sessionResponse.StatusCode);
        var sessionPayload = await ReadJsonAsync(sessionResponse);
        Assert.Equal("browser-session", sessionPayload.RootElement.GetProperty("authMode").GetString());

        using var deleteRequest = new HttpRequestMessage(HttpMethod.Delete, "/auth/session");
        deleteRequest.Headers.Add("Cookie", cookie);
        deleteRequest.Headers.Add(BrowserSessionAuthService.CsrfHeaderName, csrfToken);
        var deleteResponse = await harness.Client.SendAsync(deleteRequest);
        Assert.Equal(HttpStatusCode.OK, deleteResponse.StatusCode);
    }

    [Fact]
    public async Task AdminSettings_BrowserSessionMutation_RequiresCsrf()
    {
        await using var harness = await CreateHarnessAsync(nonLoopbackBind: true);
        var (cookie, csrfToken) = await LoginAsync(harness.Client, harness.AuthToken);

        using var currentSettingsRequest = new HttpRequestMessage(HttpMethod.Get, "/admin/settings");
        currentSettingsRequest.Headers.Add("Cookie", cookie);
        var currentSettingsResponse = await harness.Client.SendAsync(currentSettingsRequest);
        currentSettingsResponse.EnsureSuccessStatusCode();
        using var currentSettings = await ReadJsonAsync(currentSettingsResponse);
        var settingsPayload = currentSettings.RootElement.GetProperty("settings").Clone();
        var settingsDict = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(settingsPayload.GetRawText(), CoreJsonContext.Default.BridgeDictionaryStringJsonElement)!;
        settingsDict["usageFooter"] = JsonSerializer.SerializeToElement("tokens");

        using var forbiddenRequest = new HttpRequestMessage(HttpMethod.Post, "/admin/settings")
        {
            Content = JsonContent(JsonSerializer.Serialize(settingsDict, CoreJsonContext.Default.BridgeDictionaryStringJsonElement))
        };
        forbiddenRequest.Headers.Add("Cookie", cookie);
        var forbiddenResponse = await harness.Client.SendAsync(forbiddenRequest);
        Assert.Equal(HttpStatusCode.Unauthorized, forbiddenResponse.StatusCode);

        using var allowedRequest = new HttpRequestMessage(HttpMethod.Post, "/admin/settings")
        {
            Content = JsonContent(JsonSerializer.Serialize(settingsDict, CoreJsonContext.Default.BridgeDictionaryStringJsonElement))
        };
        allowedRequest.Headers.Add("Cookie", cookie);
        allowedRequest.Headers.Add(BrowserSessionAuthService.CsrfHeaderName, csrfToken);
        var allowedResponse = await harness.Client.SendAsync(allowedRequest);
        Assert.Equal(HttpStatusCode.OK, allowedResponse.StatusCode);
        var payload = await ReadJsonAsync(allowedResponse);
        Assert.Equal("tokens", payload.RootElement.GetProperty("settings").GetProperty("usageFooter").GetString());
    }

    [Fact]
    public async Task AuthSession_AccountTokenFlow_ReportsIdentity()
    {
        await using var harness = await CreateHarnessAsync(nonLoopbackBind: true);
        var operatorAccounts = harness.App.Services.GetRequiredService<OperatorAccountService>();
        var created = operatorAccounts.Create(new OperatorAccountCreateRequest
        {
            Username = "viewer",
            Password = "viewer-pass",
            Role = OperatorRoleNames.Viewer,
            DisplayName = "Viewer One"
        });
        var token = operatorAccounts.CreateToken(created.Id, new OperatorAccountTokenCreateRequest { Label = "cli" });
        Assert.NotNull(token);

        using var bearerRequest = new HttpRequestMessage(HttpMethod.Get, "/auth/session");
        bearerRequest.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token!.Token);
        var bearerResponse = await harness.Client.SendAsync(bearerRequest);
        bearerResponse.EnsureSuccessStatusCode();
        using var bearerPayload = await ReadJsonAsync(bearerResponse);
        Assert.Equal("account_token", bearerPayload.RootElement.GetProperty("authMode").GetString());
        Assert.Equal("viewer", bearerPayload.RootElement.GetProperty("role").GetString());
        Assert.Equal(created.Id, bearerPayload.RootElement.GetProperty("accountId").GetString());
        Assert.Equal("viewer", bearerPayload.RootElement.GetProperty("username").GetString());

        using var loginRequest = new HttpRequestMessage(HttpMethod.Post, "/auth/session")
        {
            Content = JsonContent($$"""{"accountToken":"{{token.Token}}","remember":true}""")
        };
        var loginResponse = await harness.Client.SendAsync(loginRequest);
        loginResponse.EnsureSuccessStatusCode();
        using var loginPayload = await ReadJsonAsync(loginResponse);
        Assert.Equal("browser-session", loginPayload.RootElement.GetProperty("authMode").GetString());
        Assert.Equal("viewer", loginPayload.RootElement.GetProperty("role").GetString());
    }

    [Fact]
    public async Task WebSocketChat_WhenViewerAccountToken_ShouldCloseWithPolicyViolation()
    {
        await using var harness = await CreateHarnessAsync(nonLoopbackBind: true);
        var token = CreateAccountToken(harness, "ws-viewer", OperatorRoleNames.Viewer);

        using var ws = await ConnectWebSocketAsync(harness, token);
        var received = await ReceiveWithinAsync(ws, TimeSpan.FromSeconds(5));

        Assert.NotNull(received);
        Assert.Equal(WebSocketMessageType.Close, received.MessageType);
        Assert.Equal(WebSocketCloseStatus.PolicyViolation, ws.CloseStatus);
        Assert.Contains("operator", ws.CloseStatusDescription, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task WebSocketChat_WhenOperatorAccountToken_ShouldStayOpen()
    {
        await using var harness = await CreateHarnessAsync(nonLoopbackBind: true);
        var token = CreateAccountToken(harness, "ws-operator", OperatorRoleNames.Operator);

        using var ws = await ConnectWebSocketAsync(harness, token);

        Assert.Null(await ReceiveWithinAsync(ws, TimeSpan.FromMilliseconds(500)));
    }

    [Fact]
    public async Task WebSocketChat_WhenOpenLoopbackWithoutCredentials_ShouldStayOpen()
    {
        await using var harness = await CreateHarnessAsync(nonLoopbackBind: false);

        using var ws = await ConnectWebSocketAsync(harness, bearerToken: null);

        Assert.Null(await ReceiveWithinAsync(ws, TimeSpan.FromMilliseconds(500)));
    }

    [Fact]
    public async Task WebSocketLive_WhenViewerAccountToken_ShouldCloseWithPolicyViolation()
    {
        await using var harness = await CreateHarnessAsync(nonLoopbackBind: true);
        var token = CreateAccountToken(harness, "live-viewer", OperatorRoleNames.Viewer);

        using var ws = await ConnectWebSocketAsync(harness, token, "/ws/live");
        var received = await ReceiveWithinAsync(ws, TimeSpan.FromSeconds(5));

        Assert.NotNull(received);
        Assert.Equal(WebSocketMessageType.Close, received.MessageType);
        Assert.Equal(WebSocketCloseStatus.PolicyViolation, ws.CloseStatus);
        Assert.Contains("operator", ws.CloseStatusDescription, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task WebSocketLive_WhenOperatorAccountToken_ShouldStayOpen()
    {
        await using var harness = await CreateHarnessAsync(nonLoopbackBind: true);
        var token = CreateAccountToken(harness, "live-operator", OperatorRoleNames.Operator);

        using var ws = await ConnectWebSocketAsync(harness, token, "/ws/live");

        Assert.Null(await ReceiveWithinAsync(ws, TimeSpan.FromMilliseconds(500)));
    }

    [Theory]
    [InlineData("/v1/chat/completions", """{"messages":[{"role":"user","content":"hello"}]}""")]
    [InlineData("/v1/responses", """{"input":"hello"}""")]
    public async Task OpenAiEndpoints_WhenViewerAccountToken_ShouldReturnForbiddenWithoutRunningAgent(string path, string body)
    {
        await using var harness = await CreateHarnessAsync(nonLoopbackBind: true);
        var token = CreateAccountToken(harness, "openai-viewer", OperatorRoleNames.Viewer);

        using var request = new HttpRequestMessage(HttpMethod.Post, path) { Content = JsonContent(body) };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        var response = await harness.Client.SendAsync(request);

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        using var payload = await ReadJsonAsync(response);
        var error = payload.RootElement.GetProperty("error");
        Assert.Equal("permission_error", error.GetProperty("type").GetString());
        Assert.Contains("operator", error.GetProperty("message").GetString(), StringComparison.OrdinalIgnoreCase);
        await harness.Runtime.AgentRuntime.DidNotReceiveWithAnyArgs().RunAsync(default!, default!, default, default, default);
    }

    [Fact]
    public async Task ChatCompletions_WhenOperatorAccountToken_ShouldRunAgent()
    {
        await using var harness = await CreateHarnessAsync(nonLoopbackBind: true);
        var token = CreateAccountToken(harness, "openai-operator", OperatorRoleNames.Operator);
        harness.Runtime.AgentRuntime.RunAsync(
                Arg.Any<Session>(),
                Arg.Any<string>(),
                Arg.Any<CancellationToken>(),
                Arg.Any<ToolApprovalCallback?>(),
                Arg.Any<JsonElement?>())
            .Returns("operator reply");

        using var request = new HttpRequestMessage(HttpMethod.Post, "/v1/chat/completions")
        {
            Content = JsonContent("""{"messages":[{"role":"user","content":"hello"}]}""")
        };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        var response = await harness.Client.SendAsync(request);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var payload = await ReadJsonAsync(response);
        Assert.Equal("operator reply", payload.RootElement.GetProperty("choices")[0].GetProperty("message").GetProperty("content").GetString());
    }

    [Fact]
    public async Task AppsChat_WhenViewerAccountToken_ShouldReturnForbiddenWithoutRunningAgent()
    {
        await using var harness = await CreateHarnessAsync(nonLoopbackBind: true);
        var token = CreateAccountToken(harness, "apps-viewer", OperatorRoleNames.Viewer);

        using var request = new HttpRequestMessage(HttpMethod.Post, "/apps/chat") { Content = JsonContent("""{"message":"hello"}""") };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        var response = await harness.Client.SendAsync(request);

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        harness.Runtime.AgentRuntime.DidNotReceiveWithAnyArgs().RunStreamingAsync(default!, default!, default);
    }

    [Fact]
    public async Task AppsChat_WhenLoopbackClientReachesNonLoopbackBindWithoutCredentials_ShouldNotRunAgent()
    {
        await using var harness = await CreateHarnessAsync(nonLoopbackBind: true, configureApp: SimulateLoopbackClient);

        var response = await harness.Client.PostAsync("/apps/chat", JsonContent("""{"message":"hello"}"""));

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        harness.Runtime.AgentRuntime.DidNotReceiveWithAnyArgs().RunStreamingAsync(default!, default!, default);
    }

    [Theory]
    [InlineData("GET", "/apps/health")]
    [InlineData("POST", "/apps/mcp/inventory-app")]
    public async Task AppsHostRoutes_WhenLoopbackClientReachesNonLoopbackBindWithoutCredentials_ShouldReturnUnauthorized(string method, string path)
    {
        await using var harness = await CreateHarnessAsync(
            nonLoopbackBind: true,
            configureServices: AddMcpAppServices,
            configureApp: SimulateLoopbackClient);

        var response = await SendAppsHostRequestAsync(harness, method, path, bearerToken: null);

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Theory]
    [InlineData("GET", "/apps/health")]
    [InlineData("POST", "/apps/mcp/inventory-app")]
    public async Task AppsHostRoutes_WhenAlwaysRequireAuthOnLoopbackBindWithoutCredentials_ShouldReturnUnauthorized(string method, string path)
    {
        await using var harness = await CreateHarnessAsync(
            nonLoopbackBind: false,
            configure: config => config.Security.AlwaysRequireAuth = true,
            configureServices: AddMcpAppServices,
            configureApp: SimulateLoopbackClient);

        var response = await SendAppsHostRequestAsync(harness, method, path, bearerToken: null);

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Fact]
    public async Task AppsHealth_WhenNonLoopbackBindWithBearerToken_ShouldSucceed()
    {
        await using var harness = await CreateHarnessAsync(
            nonLoopbackBind: true,
            configureServices: AddMcpAppServices,
            configureApp: SimulateLoopbackClient);

        var response = await SendAppsHostRequestAsync(harness, "GET", "/apps/health", harness.AuthToken);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    [Theory]
    [InlineData("GET", "/apps/health")]
    [InlineData("POST", "/apps/mcp/inventory-app")]
    public async Task AppsHostRoutes_WhenBootstrapDisabled_ShouldRejectBootstrapToken(string method, string path)
    {
        await using var harness = await CreateHarnessAsync(
            nonLoopbackBind: true,
            configureServices: AddMcpAppServices);
        var policy = harness.App.Services.GetRequiredService<OrganizationPolicyService>();
        policy.Update(new OrganizationPolicySnapshot
        {
            BootstrapTokenEnabled = false,
            AllowedAuthModes = [OrganizationAuthModeNames.AccountToken, OrganizationAuthModeNames.BrowserSession]
        });

        var response = await SendAppsHostRequestAsync(harness, method, path, harness.AuthToken);

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    private static void AddMcpAppServices(IServiceCollection services, GatewayConfig config)
        => services.AddOpenClawMcpAppServices(config.McpApps);

    // A same-host reverse proxy without trusted forwarded headers makes every caller look like loopback.
    private static void SimulateLoopbackClient(WebApplication app)
        => app.Use(async (ctx, next) =>
        {
            ctx.Connection.RemoteIpAddress = IPAddress.Loopback;
            await next(ctx);
        });

    private static async Task<HttpResponseMessage> SendAppsHostRequestAsync(GatewayTestHarness harness, string method, string path, string? bearerToken)
    {
        using var request = new HttpRequestMessage(new HttpMethod(method), path);
        if (method == "POST")
        {
            request.Content = JsonContent("""{"jsonrpc":"2.0","id":1,"method":"tools/list","params":{}}""");
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("text/event-stream"));
        }
        if (bearerToken is not null)
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearerToken);
        return await harness.Client.SendAsync(request);
    }

    [Theory]
    [InlineData(OperatorRoleNames.Viewer, HttpStatusCode.Forbidden)]
    [InlineData(OperatorRoleNames.Operator, HttpStatusCode.OK)]
    public async Task A2AExecution_WhenAccountToken_ShouldRequireOperatorRole(string role, HttpStatusCode expected)
    {
        await using var harness = await CreateHarnessAsync(
            nonLoopbackBind: true,
            configureServices: (services, _) => services.Configure<MafOptions>(options => options.EnableA2A = true),
            configureApp: app => app.MapPost("/a2a", () => Results.Ok()));
        var token = CreateAccountToken(harness, "a2a-" + role, role);

        using var request = new HttpRequestMessage(HttpMethod.Post, "/a2a") { Content = JsonContent("{}") };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        var response = await harness.Client.SendAsync(request);

        Assert.Equal(expected, response.StatusCode);
    }

    [Theory]
    [InlineData("openclaw.send_message", """{"text":"hello"}""")]
    [InlineData("openclaw.run_workflow", """{"workflowId":"wf","input":"hello"}""")]
    [InlineData("openclaw.respond_workflow", """{"workflowId":"wf","runId":"run","portId":"port"}""")]
    public async Task McpMutatingTool_WhenViewerAccountToken_ShouldReturnToolError(string toolName, string arguments)
    {
        await using var harness = await CreateHarnessAsync(nonLoopbackBind: true);
        var token = CreateAccountToken(harness, "mcp-viewer", OperatorRoleNames.Viewer);

        using var result = await CallMcpToolAsync(harness, token, toolName, arguments);

        Assert.True(result.RootElement.GetProperty("isError").GetBoolean());
        Assert.Contains("operator", result.RootElement.GetProperty("content")[0].GetProperty("text").GetString(), StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task McpReadOnlyTool_WhenViewerAccountToken_ShouldSucceed()
    {
        await using var harness = await CreateHarnessAsync(nonLoopbackBind: true);
        var token = CreateAccountToken(harness, "mcp-reader", OperatorRoleNames.Viewer);

        using var result = await CallMcpToolAsync(harness, token, "openclaw.get_status", "{}");

        Assert.False(result.RootElement.TryGetProperty("isError", out var isError) && isError.GetBoolean());
        Assert.Contains("activeSessions", result.RootElement.GetProperty("content")[0].GetProperty("text").GetString());
    }

    [Fact]
    public async Task AgentExecution_WhenViewerDenied_ShouldLogAccountAndRoleWithoutToken()
    {
        var logs = new CapturingLoggerProvider();
        await using var harness = await CreateHarnessAsync(
            nonLoopbackBind: true,
            configureServices: (services, _) => services.AddSingleton<ILoggerProvider>(logs));
        var token = CreateAccountToken(harness, "denied-viewer", OperatorRoleNames.Viewer);

        var response = await SendChatCompletionAsync(harness, token);

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        var entry = Assert.Single(logs.Warnings, message => message.Contains("/v1/chat/completions", StringComparison.Ordinal));
        Assert.Contains("denied-viewer", entry, StringComparison.Ordinal);
        Assert.Contains("viewer", entry, StringComparison.Ordinal);
        Assert.DoesNotContain(token, entry, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(OperatorRoleNames.Viewer, false)]
    [InlineData(OperatorRoleNames.Operator, true)]
    [InlineData(OperatorRoleNames.Admin, true)]
    public async Task AuthSession_ShouldReportWhetherTheCallerCanRunTheAgent(string role, bool expected)
    {
        await using var harness = await CreateHarnessAsync(nonLoopbackBind: true);
        var token = CreateAccountToken(harness, $"session-{role}", role);

        using var request = new HttpRequestMessage(HttpMethod.Get, "/auth/session");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        var response = await harness.Client.SendAsync(request);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var payload = await ReadJsonAsync(response);
        Assert.Equal(expected, payload.RootElement.GetProperty("canExecuteAgent").GetBoolean());
    }

    [Fact]
    public async Task AgentExecution_WhenInvalidCredentials_ShouldReject()
    {
        await using var harness = await CreateHarnessAsync(nonLoopbackBind: true);

        var response = await SendChatCompletionAsync(harness, bearerToken: "not-a-real-token");

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    private static async Task<HttpResponseMessage> SendChatCompletionAsync(GatewayTestHarness harness, string bearerToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "/v1/chat/completions")
        {
            Content = JsonContent("""{"messages":[{"role":"user","content":"hello"}]}""")
        };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearerToken);
        return await harness.Client.SendAsync(request);
    }

    private sealed class CapturingLoggerProvider : ILoggerProvider
    {
        private readonly ConcurrentQueue<(LogLevel Level, string Message)> _entries = new();

        public IEnumerable<string> Warnings
            => _entries.Where(static entry => entry.Level == LogLevel.Warning).Select(static entry => entry.Message);

        public IEnumerable<string> Errors
            => _entries.Where(static entry => entry.Level == LogLevel.Error).Select(static entry => entry.Message);

        public ILogger CreateLogger(string categoryName) => new CapturingLogger(_entries);

        public void Dispose()
        {
        }

        private sealed class CapturingLogger(ConcurrentQueue<(LogLevel Level, string Message)> entries) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

            public bool IsEnabled(LogLevel logLevel) => true;

            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
                => entries.Enqueue((logLevel, formatter(state, exception)));
        }
    }

    [Fact]
    public async Task IntegrationMessages_WhenAccountToken_ShouldStampAccountNotClaimedSender()
    {
        await using var harness = await CreateHarnessAsync(nonLoopbackBind: true);
        var (token, accountId) = CreateAccountTokenWithId(harness, "rest-operator", OperatorRoleNames.Operator);

        using var request = new HttpRequestMessage(HttpMethod.Post, "/api/integration/messages")
        {
            Content = JsonContent("""{"text":"hello","senderId":"someone-else","sessionId":"stamp-rest"}""")
        };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        var response = await harness.Client.SendAsync(request);

        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        Assert.True(harness.Runtime.Pipeline.InboundReader.TryRead(out var queued));
        Assert.Equal("someone-else", queued.SenderId);
        Assert.Equal(accountId, queued.AuthenticatedUserId);
    }

    [Fact]
    public async Task IntegrationMessages_WhenOidcBearer_ShouldBindCallerContextToQueuedMessage()
    {
        const string accessToken = "integration-oidc-access-token-marker";
        const string subject = "integration-oidc-subject";
        var expiresAt = DateTimeOffset.UtcNow.AddMinutes(5);
        var principal = new System.Security.Claims.ClaimsPrincipal(new System.Security.Claims.ClaimsIdentity(
        [
            new System.Security.Claims.Claim("sub", subject),
            new System.Security.Claims.Claim("exp", expiresAt.ToUnixTimeSeconds().ToString(System.Globalization.CultureInfo.InvariantCulture)),
            new System.Security.Claims.Claim(System.Security.Claims.ClaimTypes.Role, OperatorRoleNames.Operator)
        ],
        authenticationType: "oidc"));
        await using var harness = await CreateHarnessAsync(
            nonLoopbackBind: true,
            configure: config =>
            {
                config.Security.AuthMode = SecurityAuthModeNames.Oidc;
                config.Security.Oidc.Authority = "https://issuer.example";
            },
            configureBeforeAuth: app => app.Use(async (ctx, next) =>
            {
                ctx.User = principal;
                await next(ctx);
            }));

        using var request = new HttpRequestMessage(HttpMethod.Post, "/api/integration/messages")
        {
            Content = JsonContent("""{"text":"hello","senderId":"oidc-sender"}""")
        };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
        var response = await harness.Client.SendAsync(request);

        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        Assert.True(harness.Runtime.Pipeline.InboundReader.TryRead(out var queued));
        var callerContext = Assert.IsType<OpenClaw.Core.Security.McpCallerCredentialContext>(queued.McpCallerCredentialContext);
        Assert.Equal(accessToken, callerContext.OidcAccessToken);
        Assert.Equal(subject, callerContext.Subject);
        Assert.Equal(expiresAt.ToUnixTimeSeconds(), callerContext.ExpiresAtUtc.ToUnixTimeSeconds());
    }

    [Fact]
    public async Task McpSendMessage_WhenAccountToken_ShouldStampAccountNotClaimedSender()
    {
        await using var harness = await CreateHarnessAsync(nonLoopbackBind: true);
        var (token, accountId) = CreateAccountTokenWithId(harness, "mcp-operator", OperatorRoleNames.Operator);

        using var result = await CallMcpToolAsync(harness, token, "openclaw.send_message", """{"text":"hello","senderId":"someone-else"}""");

        Assert.False(result.RootElement.TryGetProperty("isError", out var isError) && isError.GetBoolean());
        Assert.True(harness.Runtime.Pipeline.InboundReader.TryRead(out var queued));
        Assert.Equal(accountId, queued.AuthenticatedUserId);
    }

    [Fact]
    public async Task McpSendMessage_WhenOidcBearer_ShouldBindCallerContextToQueuedMessage()
    {
        const string accessToken = "mcp-oidc-access-token-marker";
        const string subject = "mcp-oidc-subject";
        var expiresAt = DateTimeOffset.UtcNow.AddMinutes(5);
        var principal = new ClaimsPrincipal(new ClaimsIdentity(
        [
            new Claim("sub", subject),
            new Claim("exp", expiresAt.ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture)),
            new Claim(ClaimTypes.Role, OperatorRoleNames.Operator)
        ],
        authenticationType: "oidc"));
        await using var harness = await CreateHarnessAsync(
            nonLoopbackBind: true,
            configure: config =>
            {
                config.Security.AuthMode = SecurityAuthModeNames.Oidc;
                config.Security.Oidc.Authority = "https://issuer.example";
            },
            configureBeforeAuth: app => app.Use(async (ctx, next) =>
            {
                ctx.User = principal;
                await next(ctx);
            }));

        using var result = await CallMcpToolAsync(
            harness,
            accessToken,
            "openclaw.send_message",
            """{"text":"hello","senderId":"oidc-sender"}""");

        Assert.False(result.RootElement.TryGetProperty("isError", out var isError) && isError.GetBoolean());
        Assert.True(harness.Runtime.Pipeline.InboundReader.TryRead(out var queued));
        var callerContext = Assert.IsType<McpCallerCredentialContext>(queued.McpCallerCredentialContext);
        Assert.Equal(accessToken, callerContext.OidcAccessToken);
        Assert.Equal(subject, callerContext.Subject);
        Assert.Equal(expiresAt.ToUnixTimeSeconds(), callerContext.ExpiresAtUtc.ToUnixTimeSeconds());
    }

    [Fact]
    public async Task ChatCompletions_WhenAccountToken_ShouldRunTurnAsAccount()
    {
        await using var harness = await CreateHarnessAsync(nonLoopbackBind: true);
        var (token, accountId) = CreateAccountTokenWithId(harness, "openai-identity", OperatorRoleNames.Operator);
        Session? ran = null;
        harness.Runtime.AgentRuntime.RunAsync(
                Arg.Any<Session>(),
                Arg.Any<string>(),
                Arg.Any<CancellationToken>(),
                Arg.Any<ToolApprovalCallback?>(),
                Arg.Any<JsonElement?>())
            .Returns(callInfo =>
            {
                ran = callInfo.Arg<Session>();
                return Task.FromResult("ok");
            });

        var response = await SendChatCompletionAsync(harness, token);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(accountId, ran?.AuthenticatedUserId);
    }

    [Fact]
    public async Task AppsChat_WhenAccountToken_ShouldRunTurnAsAccount()
    {
        await using var harness = await CreateHarnessAsync(nonLoopbackBind: true);
        var (token, accountId) = CreateAccountTokenWithId(harness, "apps-identity", OperatorRoleNames.Operator);
        Session? ran = null;
        harness.Runtime.AgentRuntime.RunStreamingAsync(Arg.Any<Session>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(callInfo =>
            {
                ran = callInfo.Arg<Session>();
                return NoAgentEvents();
            });

        using var request = new HttpRequestMessage(HttpMethod.Post, "/apps/chat") { Content = JsonContent("""{"message":"hello","sessionId":"stamp-apps"}""") };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        var response = await harness.Client.SendAsync(request);
        await response.Content.ReadAsStringAsync();

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(accountId, ran?.AuthenticatedUserId);
    }

    [Fact]
    public async Task A2AExecution_WhenAccountToken_ShouldExposeCallerAccountToHandlers()
    {
        await using var harness = await CreateHarnessAsync(
            nonLoopbackBind: true,
            configureServices: (services, _) => services.Configure<MafOptions>(options => options.EnableA2A = true),
            configureApp: app => app.MapPost("/a2a", () => Results.Text(A2ACallerContext.AccountId ?? "")));
        var (token, accountId) = CreateAccountTokenWithId(harness, "a2a-identity", OperatorRoleNames.Operator);

        using var request = new HttpRequestMessage(HttpMethod.Post, "/a2a") { Content = JsonContent("{}") };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        var response = await harness.Client.SendAsync(request);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(accountId, await response.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task A2AExecution_WhenOidcBearer_ShouldExposeCallerCredentialToHandlers()
    {
        const string accessToken = "a2a-oidc-access-token-marker";
        const string subject = "a2a-oidc-subject";
        var expiresAt = DateTimeOffset.UtcNow.AddMinutes(5);
        var principal = new ClaimsPrincipal(new ClaimsIdentity(
        [
            new Claim("sub", subject),
            new Claim("exp", expiresAt.ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture)),
            new Claim(ClaimTypes.Role, OperatorRoleNames.Operator)
        ],
        authenticationType: "oidc"));
        await using var harness = await CreateHarnessAsync(
            nonLoopbackBind: true,
            configure: config =>
            {
                config.Security.AuthMode = SecurityAuthModeNames.Oidc;
                config.Security.Oidc.Authority = "https://issuer.example";
            },
            configureServices: (services, _) => services.Configure<MafOptions>(options => options.EnableA2A = true),
            configureBeforeAuth: app => app.Use(async (ctx, next) =>
            {
                ctx.User = principal;
                await next(ctx);
            }),
            configureApp: app => app.MapPost(
                "/a2a",
                () => Results.Text(A2ACallerContext.McpCallerCredentialContext?.OidcAccessToken ?? "")));

        using var request = new HttpRequestMessage(HttpMethod.Post, "/a2a") { Content = JsonContent("{}") };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
        var response = await harness.Client.SendAsync(request);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(accessToken, await response.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task A2ABridge_WhenCallerAccountKnown_ShouldRunTurnAsAccount()
    {
        await using var harness = await CreateHarnessAsync(nonLoopbackBind: true);
        Session? ran = null;
        McpCallerCredentialContext? receivedCallerContext = null;
        harness.Runtime.AgentRuntime.RunStreamingAsync(
                Arg.Any<Session>(),
                Arg.Any<string>(),
                Arg.Any<CancellationToken>(),
                Arg.Any<ToolApprovalCallback?>(),
                Arg.Any<string?>(),
                Arg.Any<McpCallerCredentialContext?>())
            .Returns(callInfo =>
            {
                ran = callInfo.Arg<Session>();
                receivedCallerContext = callInfo.ArgAt<McpCallerCredentialContext?>(5);
                return NoAgentEvents();
            });
        var bridge = new OpenClawA2AExecutionBridge(new GatewayRuntimeHolder { Runtime = harness.Runtime }, NullLogger<OpenClawA2AExecutionBridge>.Instance);
        var callerCredentialContext = new McpCallerCredentialContext(
            "a2a-bridge-token-marker",
            "a2a-bridge-subject",
            DateTimeOffset.UtcNow.AddMinutes(5));

        A2ACallerContext.AccountId = "acct-a2a";
        A2ACallerContext.McpCallerCredentialContext = callerCredentialContext;
        try
        {
            await bridge.ExecuteStreamingAsync(
                new OpenClaw.MicrosoftAgentFrameworkAdapter.A2A.OpenClawA2AExecutionRequest
                {
                    SessionId = "stamp-a2a",
                    ChannelId = "a2a",
                    SenderId = "claimed-context",
                    UserText = "hello"
                },
                (_, _) => ValueTask.CompletedTask,
                CancellationToken.None);
        }
        finally
        {
            A2ACallerContext.AccountId = null;
            A2ACallerContext.McpCallerCredentialContext = null;
        }

        Assert.Equal("acct-a2a", ran?.AuthenticatedUserId);
        Assert.Same(callerCredentialContext, receivedCallerContext);
    }

    [Fact]
    public async Task IntegrationMessages_WhenSessionOwnedByAnotherAccount_ShouldRejectUnlessAdmin()
    {
        await using var harness = await CreateHarnessAsync(nonLoopbackBind: true);
        var (_, ownerId) = CreateAccountTokenWithId(harness, "rest-owner", OperatorRoleNames.Operator);
        var (otherToken, _) = CreateAccountTokenWithId(harness, "rest-other", OperatorRoleNames.Operator);
        var (adminToken, _) = CreateAccountTokenWithId(harness, "rest-admin", OperatorRoleNames.Admin);
        await harness.Runtime.SessionManager.GetOrCreateByIdAsync("owned-rest", "agentqi-mobile", "owner", CancellationToken.None, ownerAccountId: ownerId);

        async Task<HttpResponseMessage> PostAsync(string token)
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, "/api/integration/messages")
            {
                Content = JsonContent("""{"text":"hello","sessionId":"owned-rest"}""")
            };
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            return await harness.Client.SendAsync(request);
        }

        var denied = await PostAsync(otherToken);
        Assert.Equal(HttpStatusCode.Forbidden, denied.StatusCode);
        Assert.False(harness.Runtime.Pipeline.InboundReader.TryRead(out _));

        var admitted = await PostAsync(adminToken);
        Assert.Equal(HttpStatusCode.Accepted, admitted.StatusCode);
        Assert.True(harness.Runtime.Pipeline.InboundReader.TryRead(out var queued));
        Assert.True(queued.AuthenticatedUserIsAdmin);
    }

    [Fact]
    public async Task MetaInvocationEndpoint_WhenSkillIsNamed_ShouldInvokeRuntimeDirectly()
    {
        await using var harness = await CreateHarnessAsync(nonLoopbackBind: true);
        var (token, accountId) = CreateAccountTokenWithId(harness, "meta-invoke-direct", OperatorRoleNames.Operator);
        const string sessionId = "meta-invoke-direct-session";
        var session = await harness.Runtime.SessionManager.GetOrCreateByIdAsync(
            sessionId, "integration-api", "meta-invoke-direct", CancellationToken.None, ownerAccountId: accountId);
        session.AuthenticatedUserId = "pre-existing-user";
        harness.Runtime.AgentRuntime.InvokeMetaSkillAsync(
                Arg.Any<Session>(), Arg.Any<string>(), Arg.Any<string?>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult("direct DAG result"));

        using var response = await PostMetaInvocationAsync(
            harness, token, "direct-key", "named-skill", "explicit input", sessionId);
        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("direct DAG result", document.RootElement.GetProperty("result").GetString());
        await harness.Runtime.AgentRuntime.Received(1).InvokeMetaSkillAsync(
            Arg.Is<Session>(session => session.Id == sessionId),
            "named-skill",
            "explicit input",
            Arg.Any<CancellationToken>());
        Assert.Equal("pre-existing-user", session.AuthenticatedUserId);
        Assert.False(harness.Runtime.Pipeline.InboundReader.TryRead(out _));
    }

    [Fact]
    public async Task MetaInvocationEndpoint_WhenExecutionCompletes_ShouldPersistRestoredSessionState()
    {
        await using var harness = await CreateHarnessAsync(nonLoopbackBind: true);
        var (token, accountId) = CreateAccountTokenWithId(harness, "meta-invoke-persist", OperatorRoleNames.Operator);
        const string sessionId = "meta-invoke-persist-session";
        var session = await harness.Runtime.SessionManager.GetOrCreateByIdAsync(
            sessionId, "integration-api", "meta-invoke-persist", CancellationToken.None, ownerAccountId: accountId);
        session.AuthenticatedUserId = "pre-existing-user";
        harness.Runtime.AgentRuntime.InvokeMetaSkillAsync(
                Arg.Any<Session>(), Arg.Any<string>(), Arg.Any<string?>(), Arg.Any<CancellationToken>())
            .Returns(callInfo =>
            {
                callInfo.ArgAt<Session>(0).ModelOverride = "persisted-meta-state";
                return Task.FromResult("direct DAG result");
            });

        using var response = await PostMetaInvocationAsync(
            harness, token, "persist-key", "named-skill", "explicit input", sessionId);
        harness.Runtime.SessionManager.RemoveActive(sessionId);
        var reloaded = await harness.Runtime.SessionManager.LoadAsync(sessionId, CancellationToken.None);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.NotNull(reloaded);
        Assert.Equal("persisted-meta-state", reloaded.ModelOverride);
        Assert.Equal("pre-existing-user", reloaded.AuthenticatedUserId);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task MetaInvocationEndpoint_WhenRuntimeFailsOrCancels_ShouldRestoreAuthenticatedUserId(bool cancelExecution)
    {
        await using var harness = await CreateHarnessAsync(nonLoopbackBind: true);
        var (token, accountId) = CreateAccountTokenWithId(harness, "meta-invoke-restore", OperatorRoleNames.Operator);
        const string sessionId = "meta-invoke-restore-session";
        var session = await harness.Runtime.SessionManager.GetOrCreateByIdAsync(
            sessionId, "integration-api", "meta-invoke-restore", CancellationToken.None, ownerAccountId: accountId);
        session.AuthenticatedUserId = "pre-existing-user";
        var invocation = harness.Runtime.AgentRuntime.InvokeMetaSkillAsync(
            Arg.Any<Session>(), Arg.Any<string>(), Arg.Any<string?>(), Arg.Any<CancellationToken>());
        if (cancelExecution)
            invocation.Returns(Task.FromCanceled<string>(new CancellationToken(canceled: true)));
        else
            invocation.Returns<Task<string>>(_ => throw new InvalidOperationException("runtime failed"));

        using var response = await PostMetaInvocationAsync(
            harness, token, "restore-key", "named-skill", "input", sessionId);

        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        Assert.Equal("pre-existing-user", session.AuthenticatedUserId);
    }

    [Fact]
    public async Task MetaInvocationEndpoint_WhenTerminalStateCannotBePersisted_ShouldReturnConflict()
    {
        var logs = new CapturingLoggerProvider();
        await using var harness = await CreateHarnessAsync(
            nonLoopbackBind: true,
            configureServices: (services, _) => services.AddSingleton<ILoggerProvider>(logs));
        var (token, accountId) = CreateAccountTokenWithId(harness, "meta-invoke-persistence", OperatorRoleNames.Operator);
        const string sessionId = "meta-invoke-persistence-session";
        await harness.Runtime.SessionManager.GetOrCreateByIdAsync(
            sessionId, "integration-api", "meta-invoke-persistence", CancellationToken.None, ownerAccountId: accountId);
        harness.Runtime.AgentRuntime.InvokeMetaSkillAsync(
                Arg.Any<Session>(), Arg.Any<string>(), Arg.Any<string?>(), Arg.Any<CancellationToken>())
            .Returns(async _ =>
            {
                await File.WriteAllTextAsync(Path.Combine(harness.StoragePath, "meta-invocations.json"), "invalid ledger");
                return "runtime result";
            });

        using var response = await PostMetaInvocationAsync(
            harness, token, "persistence-key", "named-skill", "input", sessionId);
        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());

        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        Assert.Contains("persist", document.RootElement.GetProperty("error").GetString(), StringComparison.OrdinalIgnoreCase);
        Assert.Contains(logs.Errors, message => message.Contains("completed result", StringComparison.Ordinal));
        Assert.Contains(logs.Errors, message => message.Contains("uncertain state", StringComparison.Ordinal));
    }

    [Fact]
    public async Task MetaInvocationEndpoint_WhenSameKeyAndBodyAreReplayed_ShouldReturnOriginalResult()
    {
        await using var harness = await CreateHarnessAsync(nonLoopbackBind: true);
        var (token, accountId) = CreateAccountTokenWithId(harness, "meta-invoke-replay", OperatorRoleNames.Operator);
        const string sessionId = "meta-invoke-replay-session";
        await harness.Runtime.SessionManager.GetOrCreateByIdAsync(
            sessionId, "integration-api", "meta-invoke-replay", CancellationToken.None, ownerAccountId: accountId);
        harness.Runtime.AgentRuntime.InvokeMetaSkillAsync(
                Arg.Any<Session>(), Arg.Any<string>(), Arg.Any<string?>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult("persisted DAG result"));

        using var firstResponse = await PostMetaInvocationAsync(
            harness, token, "replay-key", "named-skill", "same input", sessionId);
        using var firstDocument = JsonDocument.Parse(await firstResponse.Content.ReadAsStringAsync());
        using var replayResponse = await PostMetaInvocationAsync(
            harness, token, "replay-key", "named-skill", "same input", sessionId);
        using var replayDocument = JsonDocument.Parse(await replayResponse.Content.ReadAsStringAsync());

        Assert.Equal(HttpStatusCode.OK, firstResponse.StatusCode);
        Assert.Equal(HttpStatusCode.OK, replayResponse.StatusCode);
        Assert.Equal(firstDocument.RootElement.GetProperty("invocationId").GetString(), replayDocument.RootElement.GetProperty("invocationId").GetString());
        Assert.Equal("persisted DAG result", replayDocument.RootElement.GetProperty("result").GetString());
        await harness.Runtime.AgentRuntime.Received(1).InvokeMetaSkillAsync(
            Arg.Any<Session>(), "named-skill", "same input", Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task MetaInvocationEndpoint_WhenSameKeyHasDifferentBody_ShouldReturnConflict()
    {
        await using var harness = await CreateHarnessAsync(nonLoopbackBind: true);
        var (token, accountId) = CreateAccountTokenWithId(harness, "meta-invoke-conflict", OperatorRoleNames.Operator);
        const string sessionId = "meta-invoke-conflict-session";
        await harness.Runtime.SessionManager.GetOrCreateByIdAsync(
            sessionId, "integration-api", "meta-invoke-conflict", CancellationToken.None, ownerAccountId: accountId);
        harness.Runtime.AgentRuntime.InvokeMetaSkillAsync(
                Arg.Any<Session>(), Arg.Any<string>(), Arg.Any<string?>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult("first result"));

        using var firstResponse = await PostMetaInvocationAsync(
            harness, token, "conflict-key", "named-skill", "first input", sessionId);
        using var conflictResponse = await PostMetaInvocationAsync(
            harness, token, "conflict-key", "named-skill", "different input", sessionId);
        using var conflictDocument = JsonDocument.Parse(await conflictResponse.Content.ReadAsStringAsync());

        Assert.Equal(HttpStatusCode.OK, firstResponse.StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, conflictResponse.StatusCode);
        Assert.Contains("different request", conflictDocument.RootElement.GetProperty("error").GetString(), StringComparison.Ordinal);
        Assert.False(conflictDocument.RootElement.TryGetProperty("result", out _));
        await harness.Runtime.AgentRuntime.Received(1).InvokeMetaSkillAsync(
            Arg.Any<Session>(), "named-skill", "first input", Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task MetaInvocationEndpoint_WhenDuplicateArrivesDuringExecution_ShouldNotInvokeRuntimeTwice()
    {
        await using var harness = await CreateHarnessAsync(nonLoopbackBind: true);
        var (token, accountId) = CreateAccountTokenWithId(harness, "meta-invoke-concurrent", OperatorRoleNames.Operator);
        const string sessionId = "meta-invoke-concurrent-session";
        await harness.Runtime.SessionManager.GetOrCreateByIdAsync(
            sessionId, "integration-api", "meta-invoke-concurrent", CancellationToken.None, ownerAccountId: accountId);
        var executionStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var completeExecution = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        harness.Runtime.AgentRuntime.InvokeMetaSkillAsync(
                Arg.Any<Session>(), Arg.Any<string>(), Arg.Any<string?>(), Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                executionStarted.TrySetResult();
                return completeExecution.Task;
            });

        var firstResponseTask = PostMetaInvocationAsync(
            harness, token, "concurrent-key", "named-skill", "same input", sessionId);
        await executionStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var duplicateResponseTask = PostMetaInvocationAsync(
            harness, token, "concurrent-key", "named-skill", "same input", sessionId);
        var duplicateFinishedBeforeExecution = await Task.WhenAny(
            duplicateResponseTask,
            Task.Delay(TimeSpan.FromSeconds(2))) == duplicateResponseTask;
        completeExecution.TrySetResult("completed DAG result");

        using var firstResponse = await firstResponseTask;
        using var duplicateResponse = await duplicateResponseTask;
        using var firstDocument = JsonDocument.Parse(await firstResponse.Content.ReadAsStringAsync());
        using var duplicateDocument = JsonDocument.Parse(await duplicateResponse.Content.ReadAsStringAsync());

        Assert.True(duplicateFinishedBeforeExecution, "Duplicate invocation should return while the first DAG is still running.");
        Assert.Equal(HttpStatusCode.OK, firstResponse.StatusCode);
        Assert.Equal(HttpStatusCode.Accepted, duplicateResponse.StatusCode);
        Assert.Equal("Running", duplicateDocument.RootElement.GetProperty("status").GetString());
        Assert.Equal(firstDocument.RootElement.GetProperty("invocationId").GetString(), duplicateDocument.RootElement.GetProperty("invocationId").GetString());
        await harness.Runtime.AgentRuntime.Received(1).InvokeMetaSkillAsync(
            Arg.Any<Session>(), "named-skill", "same input", Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task MetaInvocationEndpoint_WhenCallerDoesNotOwnSession_ShouldRejectBeforeClaimingKey()
    {
        await using var harness = await CreateHarnessAsync(nonLoopbackBind: true);
        var (_, ownerId) = CreateAccountTokenWithId(harness, "meta-invoke-owner", OperatorRoleNames.Operator);
        var (callerToken, callerId) = CreateAccountTokenWithId(harness, "meta-invoke-non-owner", OperatorRoleNames.Operator);
        const string sessionId = "meta-invoke-not-owned-session";
        var session = await harness.Runtime.SessionManager.GetOrCreateByIdAsync(
            sessionId, "integration-api", "meta-invoke-owner", CancellationToken.None, ownerAccountId: ownerId);
        harness.Runtime.AgentRuntime.InvokeMetaSkillAsync(
                Arg.Any<Session>(), Arg.Any<string>(), Arg.Any<string?>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult("owned result"));

        using var deniedResponse = await PostMetaInvocationAsync(
            harness, callerToken, "unclaimed-key", "named-skill", "same input", sessionId);
        session.OwnerAccountId = callerId;
        using var admittedResponse = await PostMetaInvocationAsync(
            harness, callerToken, "unclaimed-key", "named-skill", "same input", sessionId);

        Assert.Equal(HttpStatusCode.Forbidden, deniedResponse.StatusCode);
        Assert.Equal(HttpStatusCode.OK, admittedResponse.StatusCode);
        await harness.Runtime.AgentRuntime.Received(1).InvokeMetaSkillAsync(
            Arg.Any<Session>(), "named-skill", "same input", Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task McpSendMessage_WhenSessionOwnedByAnotherAccount_ShouldReturnToolError()
    {
        await using var harness = await CreateHarnessAsync(nonLoopbackBind: true);
        var (_, ownerId) = CreateAccountTokenWithId(harness, "mcp-owner", OperatorRoleNames.Operator);
        var (otherToken, _) = CreateAccountTokenWithId(harness, "mcp-other", OperatorRoleNames.Operator);
        await harness.Runtime.SessionManager.GetOrCreateByIdAsync("owned-mcp", "agentqi-mobile", "owner", CancellationToken.None, ownerAccountId: ownerId);

        using var result = await CallMcpToolAsync(harness, otherToken, "openclaw.send_message", """{"text":"hello","sessionId":"owned-mcp"}""");

        Assert.True(result.RootElement.GetProperty("isError").GetBoolean());
        Assert.Contains("another account", result.RootElement.GetProperty("content")[0].GetProperty("text").GetString(), StringComparison.Ordinal);
        Assert.False(harness.Runtime.Pipeline.InboundReader.TryRead(out _));
    }

    [Fact]
    public async Task AppsChat_WhenSessionOwnedByAnotherAccount_ShouldReturnForbidden()
    {
        await using var harness = await CreateHarnessAsync(nonLoopbackBind: true);
        var (_, ownerId) = CreateAccountTokenWithId(harness, "apps-owner", OperatorRoleNames.Operator);
        var (otherToken, _) = CreateAccountTokenWithId(harness, "apps-other", OperatorRoleNames.Operator);
        await harness.Runtime.SessionManager.GetOrCreateByIdAsync("owned-apps", "apps", "owned-apps", CancellationToken.None, ownerAccountId: ownerId);

        using var request = new HttpRequestMessage(HttpMethod.Post, "/apps/chat") { Content = JsonContent("""{"message":"hello","sessionId":"owned-apps"}""") };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", otherToken);
        var response = await harness.Client.SendAsync(request);

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        harness.Runtime.AgentRuntime.DidNotReceiveWithAnyArgs().RunStreamingAsync(default!, default!, default);
    }

    [Fact]
    public async Task A2ABridge_WhenSessionOwnedByAnotherAccount_ShouldNotRunAgent()
    {
        await using var harness = await CreateHarnessAsync(nonLoopbackBind: true);
        await harness.Runtime.SessionManager.GetOrCreateByIdAsync("owned-a2a", "a2a", "ctx", CancellationToken.None, ownerAccountId: "acct-owner");
        var bridge = new OpenClawA2AExecutionBridge(new GatewayRuntimeHolder { Runtime = harness.Runtime }, NullLogger<OpenClawA2AExecutionBridge>.Instance);
        var events = new List<AgentStreamEvent>();

        A2ACallerContext.AccountId = "acct-other";
        try
        {
            await bridge.ExecuteStreamingAsync(
                new OpenClaw.MicrosoftAgentFrameworkAdapter.A2A.OpenClawA2AExecutionRequest
                {
                    SessionId = "owned-a2a",
                    ChannelId = "a2a",
                    SenderId = "ctx",
                    UserText = "hello"
                },
                (evt, _) =>
                {
                    events.Add(evt);
                    return ValueTask.CompletedTask;
                },
                CancellationToken.None);
        }
        finally
        {
            A2ACallerContext.AccountId = null;
        }

        harness.Runtime.AgentRuntime.DidNotReceiveWithAnyArgs().RunStreamingAsync(default!, default!, default);
        Assert.Contains(events, evt => evt.Type == AgentStreamEventType.Error && evt.Content == SessionAccess.DeniedMessage);
    }

    [Theory]
    [InlineData("/v1/chat/completions", """{"messages":[{"role":"user","content":"hello"}]}""")]
    [InlineData("/v1/responses", """{"input":"hello"}""")]
    public async Task OpenAiStableSession_WhenOwnedByAnotherBrowserAccount_ShouldReturnForbidden(string path, string body)
    {
        await using var harness = await CreateHarnessAsync(nonLoopbackBind: true);
        var (ownerToken, _) = CreateAccountTokenWithId(harness, "cookie-owner", OperatorRoleNames.Operator);
        var (otherToken, _) = CreateAccountTokenWithId(harness, "cookie-other", OperatorRoleNames.Operator);
        var (ownerCookie, _) = await LoginAsync(harness.Client, ownerToken);
        var (otherCookie, _) = await LoginAsync(harness.Client, otherToken);
        harness.Runtime.AgentRuntime.RunAsync(
                Arg.Any<Session>(),
                Arg.Any<string>(),
                Arg.Any<CancellationToken>(),
                Arg.Any<ToolApprovalCallback?>(),
                Arg.Any<JsonElement?>())
            .Returns("ok");

        // Browser sessions have no bearer token, so both accounts derive the stable session from the same client address.
        async Task<HttpResponseMessage> SendAsync(string cookie)
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, path) { Content = JsonContent(body) };
            request.Headers.Add("Cookie", cookie);
            request.Headers.Add("X-OpenClaw-Session-Id", "shared-stable");
            return await harness.Client.SendAsync(request);
        }

        Assert.Equal(HttpStatusCode.OK, (await SendAsync(ownerCookie)).StatusCode);
        var denied = await SendAsync(otherCookie);

        Assert.Equal(HttpStatusCode.Forbidden, denied.StatusCode);
        using var payload = await ReadJsonAsync(denied);
        Assert.Equal("session_forbidden", payload.RootElement.GetProperty("error").GetProperty("code").GetString());
    }

    [Theory]
    [InlineData("DELETE", "/admin/sessions/owned-admin")]
    [InlineData("POST", "/admin/sessions/owned-admin/metadata")]
    [InlineData("POST", "/admin/sessions/owned-admin/abort")]
    [InlineData("POST", "/admin/branches/owned-admin:branch:b1/restore")]
    [InlineData("POST", "/admin/sessions/owned-admin/recovery")]
    public async Task SessionManagement_WhenSessionOwnedByAnotherAccount_ShouldReturnForbidden(string method, string path)
    {
        await using var harness = await CreateHarnessAsync(nonLoopbackBind: true);
        var (_, ownerId) = CreateAccountTokenWithId(harness, "manage-owner", OperatorRoleNames.Operator);
        var (otherToken, _) = CreateAccountTokenWithId(harness, "manage-other", OperatorRoleNames.Operator);
        await harness.MemoryStore.SaveSessionAsync(
            new Session { Id = "owned-admin", ChannelId = "agentqi-mobile", SenderId = "owner", OwnerAccountId = ownerId },
            CancellationToken.None);

        using var request = new HttpRequestMessage(new HttpMethod(method), path) { Content = JsonContent("{}") };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", otherToken);
        var response = await harness.Client.SendAsync(request);

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        Assert.NotNull(await harness.MemoryStore.GetSessionAsync("owned-admin", CancellationToken.None));
    }

    [Fact]
    public async Task SessionManagement_WhenOwnerOrAdmin_ShouldAllowWrites()
    {
        await using var harness = await CreateHarnessAsync(nonLoopbackBind: true);
        var (ownerToken, ownerId) = CreateAccountTokenWithId(harness, "manage-self", OperatorRoleNames.Operator);
        var (adminToken, _) = CreateAccountTokenWithId(harness, "manage-admin", OperatorRoleNames.Admin);
        await harness.MemoryStore.SaveSessionAsync(
            new Session { Id = "owned-admin", ChannelId = "agentqi-mobile", SenderId = "owner", OwnerAccountId = ownerId },
            CancellationToken.None);

        using var metadata = new HttpRequestMessage(HttpMethod.Post, "/admin/sessions/owned-admin/metadata") { Content = JsonContent("""{"starred":true}""") };
        metadata.Headers.Authorization = new AuthenticationHeaderValue("Bearer", ownerToken);
        Assert.Equal(HttpStatusCode.OK, (await harness.Client.SendAsync(metadata)).StatusCode);

        using var delete = new HttpRequestMessage(HttpMethod.Delete, "/admin/sessions/owned-admin");
        delete.Headers.Authorization = new AuthenticationHeaderValue("Bearer", adminToken);
        Assert.Equal(HttpStatusCode.OK, (await harness.Client.SendAsync(delete)).StatusCode);
        Assert.Null(await harness.MemoryStore.GetSessionAsync("owned-admin", CancellationToken.None));
    }

    [Fact]
    public async Task ChatCompletions_WhenAccountToken_ShouldRecordSessionOwner()
    {
        await using var harness = await CreateHarnessAsync(nonLoopbackBind: true);
        var (token, accountId) = CreateAccountTokenWithId(harness, "openai-owner", OperatorRoleNames.Operator);
        Session? ran = null;
        harness.Runtime.AgentRuntime.RunAsync(
                Arg.Any<Session>(),
                Arg.Any<string>(),
                Arg.Any<CancellationToken>(),
                Arg.Any<ToolApprovalCallback?>(),
                Arg.Any<JsonElement?>())
            .Returns(callInfo =>
            {
                ran = callInfo.Arg<Session>();
                return Task.FromResult("ok");
            });

        await SendChatCompletionAsync(harness, token);

        Assert.Equal(accountId, ran?.OwnerAccountId);
    }

    [Fact]
    public async Task IntegrationSessions_WhenOwnerIsMe_ShouldListOnlyCallerOwnedSessions()
    {
        await using var harness = await CreateHarnessAsync(nonLoopbackBind: true);
        var (token, accountId) = CreateAccountTokenWithId(harness, "list-owner", OperatorRoleNames.Viewer);
        await harness.Runtime.SessionManager.GetOrCreateByIdAsync("mine-active", "agentqi-mobile", "me", CancellationToken.None, ownerAccountId: accountId);
        await harness.Runtime.SessionManager.GetOrCreateByIdAsync("theirs-active", "agentqi-mobile", "them", CancellationToken.None, ownerAccountId: "acct-someone-else");
        await harness.MemoryStore.SaveSessionAsync(new Session { Id = "mine-stored", ChannelId = "agentqi-mobile", SenderId = "me", OwnerAccountId = accountId }, CancellationToken.None);
        await harness.MemoryStore.SaveSessionAsync(new Session { Id = "unowned-stored", ChannelId = "telegram", SenderId = "t" }, CancellationToken.None);

        using var request = new HttpRequestMessage(HttpMethod.Get, "/api/integration/sessions?owner=me");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        var response = await harness.Client.SendAsync(request);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var payload = await ReadJsonAsync(response);
        var active = payload.RootElement.GetProperty("active").EnumerateArray().Select(static item => item.GetProperty("id").GetString()!).ToArray();
        var persisted = payload.RootElement.GetProperty("persisted").GetProperty("items").EnumerateArray().Select(static item => item.GetProperty("id").GetString()!).ToArray();
        Assert.Equal(["mine-active"], active);
        Assert.Equal(["mine-stored"], persisted);
        Assert.Equal(accountId, payload.RootElement.GetProperty("active")[0].GetProperty("ownerAccountId").GetString());
    }

    private static async IAsyncEnumerable<AgentStreamEvent> NoAgentEvents()
    {
        await Task.CompletedTask;
        yield break;
    }

    private static (string Token, string AccountId) CreateAccountTokenWithId(GatewayTestHarness harness, string username, string role)
    {
        var operatorAccounts = harness.App.Services.GetRequiredService<OperatorAccountService>();
        var account = operatorAccounts.Create(new OperatorAccountCreateRequest
        {
            Username = username,
            Password = "P@ssw0rd123!",
            Role = role
        });
        return (operatorAccounts.CreateToken(account.Id, new OperatorAccountTokenCreateRequest { Label = username })!.Token, account.Id);
    }

    private static async Task<JsonDocument> CallMcpToolAsync(GatewayTestHarness harness, string bearerToken, string toolName, string argumentsJson)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "/mcp")
        {
            Content = JsonContent($$$"""{"jsonrpc":"2.0","id":1,"method":"tools/call","params":{"name":"{{{toolName}}}","arguments":{{{argumentsJson}}}}}""")
        };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearerToken);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("text/event-stream"));
        var response = await harness.Client.SendAsync(request);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var payload = await ReadMcpJsonAsync(response);
        return JsonDocument.Parse(payload.RootElement.GetProperty("result").GetRawText());
    }

    private static string CreateAccountToken(GatewayTestHarness harness, string username, string role)
    {
        var operatorAccounts = harness.App.Services.GetRequiredService<OperatorAccountService>();
        var account = operatorAccounts.Create(new OperatorAccountCreateRequest
        {
            Username = username,
            Password = "P@ssw0rd123!",
            Role = role
        });
        var token = operatorAccounts.CreateToken(account.Id, new OperatorAccountTokenCreateRequest { Label = username });
        Assert.NotNull(token);
        return token!.Token;
    }

    private static async Task<WebSocket> ConnectWebSocketAsync(GatewayTestHarness harness, string? bearerToken, string path = "/ws")
    {
        var client = harness.App.GetTestServer().CreateWebSocketClient();
        if (bearerToken is not null)
            client.ConfigureRequest = request => request.Headers.Authorization = $"Bearer {bearerToken}";
        return await client.ConnectAsync(new Uri("ws://localhost" + path), CancellationToken.None);
    }

    // Returns null when nothing arrives in time, which for these tests means the server kept the connection open.
    private static async Task<WebSocketReceiveResult?> ReceiveWithinAsync(WebSocket ws, TimeSpan timeout)
    {
        using var cts = new CancellationTokenSource(timeout);
        try
        {
            return await ws.ReceiveAsync(new byte[1024], cts.Token);
        }
        catch (OperationCanceledException)
        {
            return null;
        }
    }

    [Fact]
    public async Task HarnessContracts_AdminApi_RequiresAuthAndSupportsCreateListDetailAndStatus()
    {
        await using var harness = await CreateHarnessAsync(nonLoopbackBind: true);

        var anonymousResponse = await harness.Client.GetAsync("/admin/harness/contracts");
        Assert.Equal(HttpStatusCode.Unauthorized, anonymousResponse.StatusCode);

        var operatorAccounts = harness.App.Services.GetRequiredService<OperatorAccountService>();
        var viewer = operatorAccounts.Create(new OperatorAccountCreateRequest
        {
            Username = "harness-viewer",
            Password = "viewer-pass",
            Role = OperatorRoleNames.Viewer
        });
        var viewerToken = operatorAccounts.CreateToken(viewer.Id, new OperatorAccountTokenCreateRequest { Label = "viewer" });
        Assert.NotNull(viewerToken);

        using var viewerListRequest = new HttpRequestMessage(HttpMethod.Get, "/admin/harness/contracts");
        viewerListRequest.Headers.Authorization = new AuthenticationHeaderValue("Bearer", viewerToken!.Token);
        var viewerListResponse = await harness.Client.SendAsync(viewerListRequest);
        Assert.Equal(HttpStatusCode.OK, viewerListResponse.StatusCode);

        using var viewerCreateRequest = new HttpRequestMessage(HttpMethod.Post, "/admin/harness/contracts")
        {
            Content = JsonContent("""{"goal":"viewer cannot create"}""")
        };
        viewerCreateRequest.Headers.Authorization = new AuthenticationHeaderValue("Bearer", viewerToken.Token);
        var viewerCreateResponse = await harness.Client.SendAsync(viewerCreateRequest);
        Assert.Equal(HttpStatusCode.Forbidden, viewerCreateResponse.StatusCode);

        var (cookie, csrfToken) = await LoginAsync(harness.Client, harness.AuthToken);
        var contractJson = JsonSerializer.Serialize(new HarnessContract
        {
            Id = "hctr_admin",
            Goal = "Create a passive harness contract",
            UserRequestSummary = "Admin test contract",
            SourceSessionId = "session-harness",
            ChannelId = "web",
            SenderId = "operator",
            PlannedActions =
            [
                new HarnessContractAction
                {
                    Id = "write",
                    Title = "Write docs",
                    ToolName = "file_write",
                    ActionType = "write",
                    WriteSet = [new HarnessContractResourceRef { Kind = HarnessContractResourceKinds.File, Path = "docs/HARNESS_CONTRACTS.md" }]
                }
            ],
            VerificationPlan =
            [
                new HarnessContractVerificationStep
                {
                    Id = "test",
                    Title = "Run tests",
                    Kind = "command",
                    Command = "dotnet test"
                }
            ]
        }, CoreJsonContext.Default.HarnessContract);

        using var missingCsrfRequest = new HttpRequestMessage(HttpMethod.Post, "/admin/harness/contracts")
        {
            Content = JsonContent(contractJson)
        };
        missingCsrfRequest.Headers.Add("Cookie", cookie);
        var missingCsrfResponse = await harness.Client.SendAsync(missingCsrfRequest);
        Assert.Equal(HttpStatusCode.Unauthorized, missingCsrfResponse.StatusCode);

        using var createRequest = new HttpRequestMessage(HttpMethod.Post, "/admin/harness/contracts")
        {
            Content = JsonContent(contractJson)
        };
        createRequest.Headers.Add("Cookie", cookie);
        createRequest.Headers.Add(BrowserSessionAuthService.CsrfHeaderName, csrfToken);
        var createResponse = await harness.Client.SendAsync(createRequest);
        Assert.Equal(HttpStatusCode.Created, createResponse.StatusCode);
        using var createPayload = await ReadJsonAsync(createResponse);
        Assert.True(createPayload.RootElement.GetProperty("success").GetBoolean());
        Assert.Equal(HarnessContractRiskLevels.Medium, createPayload.RootElement.GetProperty("contract").GetProperty("riskLevel").GetString());

        using var detailRequest = new HttpRequestMessage(HttpMethod.Get, "/admin/harness/contracts/hctr_admin");
        detailRequest.Headers.Authorization = new AuthenticationHeaderValue("Bearer", harness.AuthToken);
        var detailResponse = await harness.Client.SendAsync(detailRequest);
        Assert.Equal(HttpStatusCode.OK, detailResponse.StatusCode);
        using var detailPayload = await ReadJsonAsync(detailResponse);
        Assert.Equal("hctr_admin", detailPayload.RootElement.GetProperty("contract").GetProperty("id").GetString());

        using var listRequest = new HttpRequestMessage(HttpMethod.Get, "/admin/harness/contracts?status=draft&riskLevel=medium");
        listRequest.Headers.Authorization = new AuthenticationHeaderValue("Bearer", harness.AuthToken);
        var listResponse = await harness.Client.SendAsync(listRequest);
        Assert.Equal(HttpStatusCode.OK, listResponse.StatusCode);
        using var listPayload = await ReadJsonAsync(listResponse);
        Assert.Single(listPayload.RootElement.GetProperty("items").EnumerateArray());

        using var statusRequest = new HttpRequestMessage(HttpMethod.Post, "/admin/harness/contracts/hctr_admin/status")
        {
            Content = JsonContent("""{"status":"verified"}""")
        };
        statusRequest.Headers.Add("Cookie", cookie);
        statusRequest.Headers.Add(BrowserSessionAuthService.CsrfHeaderName, csrfToken);
        var statusResponse = await harness.Client.SendAsync(statusRequest);
        Assert.Equal(HttpStatusCode.OK, statusResponse.StatusCode);
        using var statusPayload = await ReadJsonAsync(statusResponse);
        Assert.Equal(HarnessContractStatus.Verified, statusPayload.RootElement.GetProperty("contract").GetProperty("status").GetString());

        var events = harness.Runtime.Operations.RuntimeEvents.Query(new RuntimeEventQuery { Component = "harness", Limit = 10 });
        Assert.Contains(events, item => item.Action == "contract_created" && item.CorrelationId == "hctr_admin");
        Assert.Contains(events, item => item.Action == "contract_status_changed" && item.CorrelationId == "hctr_admin");
    }

    [Fact]
    public async Task SharedHarnessState_AdminApi_RequiresAuthAndSupportsCreateListDetailAndConflicts()
    {
        await using var harness = await CreateHarnessAsync(nonLoopbackBind: true);

        var anonymousResponse = await harness.Client.GetAsync("/admin/harness/shared-state");
        Assert.Equal(HttpStatusCode.Unauthorized, anonymousResponse.StatusCode);

        var viewerToken = CreateOperatorToken(harness, OperatorRoleNames.Viewer, "shared-state-viewer");
        using var viewerListRequest = new HttpRequestMessage(HttpMethod.Get, "/admin/harness/shared-state");
        viewerListRequest.Headers.Authorization = new AuthenticationHeaderValue("Bearer", viewerToken);
        var viewerListResponse = await harness.Client.SendAsync(viewerListRequest);
        Assert.Equal(HttpStatusCode.OK, viewerListResponse.StatusCode);

        using var viewerCreateRequest = new HttpRequestMessage(HttpMethod.Post, "/admin/harness/shared-state")
        {
            Content = JsonContent("""{"goal":"viewer cannot create"}""")
        };
        viewerCreateRequest.Headers.Authorization = new AuthenticationHeaderValue("Bearer", viewerToken);
        var viewerCreateResponse = await harness.Client.SendAsync(viewerCreateRequest);
        Assert.Equal(HttpStatusCode.Forbidden, viewerCreateResponse.StatusCode);

        var (cookie, csrfToken) = await LoginAsync(harness.Client, harness.AuthToken);
        var stateJson = JsonSerializer.Serialize(new SharedHarnessState
        {
            Id = "shs_admin",
            SessionId = "session-shared",
            ParentSessionId = "session-parent",
            HarnessContractId = "hctr_shared",
            Goal = "Coordinate delegated test work",
            Tags = ["shared"]
        }, CoreJsonContext.Default.SharedHarnessState);

        using var missingCsrfRequest = new HttpRequestMessage(HttpMethod.Post, "/admin/harness/shared-state")
        {
            Content = JsonContent(stateJson)
        };
        missingCsrfRequest.Headers.Add("Cookie", cookie);
        var missingCsrfResponse = await harness.Client.SendAsync(missingCsrfRequest);
        Assert.Equal(HttpStatusCode.Unauthorized, missingCsrfResponse.StatusCode);

        using var createRequest = new HttpRequestMessage(HttpMethod.Post, "/admin/harness/shared-state")
        {
            Content = JsonContent(stateJson)
        };
        createRequest.Headers.Add("Cookie", cookie);
        createRequest.Headers.Add(BrowserSessionAuthService.CsrfHeaderName, csrfToken);
        var createResponse = await harness.Client.SendAsync(createRequest);
        Assert.Equal(HttpStatusCode.Created, createResponse.StatusCode);
        using var createPayload = await ReadJsonAsync(createResponse);
        Assert.True(createPayload.RootElement.GetProperty("success").GetBoolean());
        Assert.Equal("shs_admin", createPayload.RootElement.GetProperty("state").GetProperty("id").GetString());

        using var detailRequest = new HttpRequestMessage(HttpMethod.Get, "/admin/harness/shared-state/shs_admin");
        detailRequest.Headers.Authorization = new AuthenticationHeaderValue("Bearer", harness.AuthToken);
        var detailResponse = await harness.Client.SendAsync(detailRequest);
        Assert.Equal(HttpStatusCode.OK, detailResponse.StatusCode);
        using var detailPayload = await ReadJsonAsync(detailResponse);
        Assert.Equal("session-shared", detailPayload.RootElement.GetProperty("state").GetProperty("sessionId").GetString());

        using var bySessionRequest = new HttpRequestMessage(HttpMethod.Get, "/admin/sessions/session-shared/harness-state");
        bySessionRequest.Headers.Authorization = new AuthenticationHeaderValue("Bearer", harness.AuthToken);
        var bySessionResponse = await harness.Client.SendAsync(bySessionRequest);
        Assert.Equal(HttpStatusCode.OK, bySessionResponse.StatusCode);

        using var listRequest = new HttpRequestMessage(HttpMethod.Get, "/admin/harness/shared-state?sessionId=session-shared&tag=shared");
        listRequest.Headers.Authorization = new AuthenticationHeaderValue("Bearer", harness.AuthToken);
        var listResponse = await harness.Client.SendAsync(listRequest);
        Assert.Equal(HttpStatusCode.OK, listResponse.StatusCode);
        using var listPayload = await ReadJsonAsync(listResponse);
        Assert.Single(listPayload.RootElement.GetProperty("items").EnumerateArray());

        using var participantRequest = new HttpRequestMessage(HttpMethod.Post, "/admin/harness/shared-state/shs_admin/participants")
        {
            Content = JsonContent("""{"id":"coder","role":"coder","sessionId":"session-coder"}""")
        };
        participantRequest.Headers.Add("Cookie", cookie);
        participantRequest.Headers.Add(BrowserSessionAuthService.CsrfHeaderName, csrfToken);
        var participantResponse = await harness.Client.SendAsync(participantRequest);
        Assert.Equal(HttpStatusCode.OK, participantResponse.StatusCode);

        using var firstActionRequest = new HttpRequestMessage(HttpMethod.Post, "/admin/harness/shared-state/shs_admin/actions")
        {
            Content = JsonContent("""{"id":"write-a","participantId":"coder","title":"Write A","writeSet":[{"kind":"file","path":"README.md"}]}""")
        };
        firstActionRequest.Headers.Add("Cookie", cookie);
        firstActionRequest.Headers.Add(BrowserSessionAuthService.CsrfHeaderName, csrfToken);
        var firstActionResponse = await harness.Client.SendAsync(firstActionRequest);
        Assert.Equal(HttpStatusCode.OK, firstActionResponse.StatusCode);

        using var secondActionRequest = new HttpRequestMessage(HttpMethod.Post, "/admin/harness/shared-state/shs_admin/actions")
        {
            Content = JsonContent("""{"id":"write-b","participantId":"coder","title":"Write B","writeSet":[{"kind":"file","path":"README.md"}]}""")
        };
        secondActionRequest.Headers.Add("Cookie", cookie);
        secondActionRequest.Headers.Add(BrowserSessionAuthService.CsrfHeaderName, csrfToken);
        var secondActionResponse = await harness.Client.SendAsync(secondActionRequest);
        Assert.Equal(HttpStatusCode.OK, secondActionResponse.StatusCode);

        using var detectRequest = new HttpRequestMessage(HttpMethod.Post, "/admin/harness/shared-state/shs_admin/detect-conflicts");
        detectRequest.Headers.Add("Cookie", cookie);
        detectRequest.Headers.Add(BrowserSessionAuthService.CsrfHeaderName, csrfToken);
        var detectResponse = await harness.Client.SendAsync(detectRequest);
        Assert.Equal(HttpStatusCode.OK, detectResponse.StatusCode);
        using var detectPayload = await ReadJsonAsync(detectResponse);
        Assert.Single(detectPayload.RootElement.GetProperty("state").GetProperty("conflicts").EnumerateArray());

        var events = harness.Runtime.Operations.RuntimeEvents.Query(new RuntimeEventQuery { Component = "harness", Limit = 20 });
        Assert.Contains(events, item => item.Action == "shared_state_created" && item.CorrelationId == "shs_admin");
        Assert.Contains(events, item => item.Action == "shared_state_conflicts_detected" && item.CorrelationId == "shs_admin");
    }

    [Fact]
    public async Task CodebaseHarnessMap_AdminApi_RequiresAuthAndRejectsUnsafeRoot()
    {
        var workspace = CreateSafeTempDirectory("openclaw-codebase-map-workspace");
        var outside = CreateSafeTempDirectory("openclaw-codebase-map-outside");
        try
        {
            Directory.CreateDirectory(Path.Join(workspace, "src", "OpenClaw.Gateway"));
            await File.WriteAllTextAsync(Path.Join(workspace, "OpenClaw.Net.slnx"), "<Solution></Solution>");
            await File.WriteAllTextAsync(
                Path.Join(workspace, "src", "OpenClaw.Gateway", "OpenClaw.Gateway.csproj"),
                """
                <Project Sdk="Microsoft.NET.Sdk.Web">
                  <PropertyGroup>
                    <TargetFramework>net10.0</TargetFramework>
                  </PropertyGroup>
                </Project>
                """);
            await File.WriteAllTextAsync(
                Path.Join(workspace, "src", "OpenClaw.Gateway", "Program.cs"),
                """var app = WebApplication.Create(); app.MapGet("/health", () => "ok");""");

            await using var harness = await CreateHarnessAsync(nonLoopbackBind: true, config =>
            {
                config.Tooling.WorkspaceRoot = workspace;
            });

            var anonymousResponse = await harness.Client.GetAsync("/admin/harness/codebase-map");
            Assert.Equal(HttpStatusCode.Unauthorized, anonymousResponse.StatusCode);

            using var unsafeRequest = new HttpRequestMessage(HttpMethod.Get, $"/admin/harness/codebase-map?root={Uri.EscapeDataString(outside)}");
            unsafeRequest.Headers.Authorization = new AuthenticationHeaderValue("Bearer", harness.AuthToken);
            var unsafeResponse = await harness.Client.SendAsync(unsafeRequest);
            Assert.Equal(HttpStatusCode.BadRequest, unsafeResponse.StatusCode);

            var symlinkPath = Path.Join(workspace, "linked-outside");
            var symlinkCreated = true;
            try
            {
                Directory.CreateSymbolicLink(symlinkPath, outside);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or PlatformNotSupportedException)
            {
                symlinkCreated = false;
            }

            if (symlinkCreated)
            {
                using var symlinkRequest = new HttpRequestMessage(HttpMethod.Get, $"/admin/harness/codebase-map?root={Uri.EscapeDataString(symlinkPath)}");
                symlinkRequest.Headers.Authorization = new AuthenticationHeaderValue("Bearer", harness.AuthToken);
                var symlinkResponse = await harness.Client.SendAsync(symlinkRequest);
                Assert.Equal(HttpStatusCode.BadRequest, symlinkResponse.StatusCode);
            }

            using var safeRequest = new HttpRequestMessage(HttpMethod.Get, $"/admin/harness/codebase-map?root={Uri.EscapeDataString(workspace)}");
            safeRequest.Headers.Authorization = new AuthenticationHeaderValue("Bearer", harness.AuthToken);
            var safeResponse = await harness.Client.SendAsync(safeRequest);
            Assert.Equal(HttpStatusCode.OK, safeResponse.StatusCode);
            using var payload = await ReadJsonAsync(safeResponse);
            Assert.Equal(workspace, payload.RootElement.GetProperty("repositoryRoot").GetString());
            Assert.Equal(1, payload.RootElement.GetProperty("summary").GetProperty("projectFilesCount").GetInt32());
        }
        finally
        {
            Directory.Delete(workspace, recursive: true);
            Directory.Delete(outside, recursive: true);
        }
    }

    [Fact]
    public async Task EvidenceBundles_AdminApi_RequiresAuthAndSupportsCreateListDetailAndAppend()
    {
        await using var harness = await CreateHarnessAsync(nonLoopbackBind: true);

        var anonymousResponse = await harness.Client.GetAsync("/admin/harness/evidence");
        Assert.Equal(HttpStatusCode.Unauthorized, anonymousResponse.StatusCode);

        var operatorAccounts = harness.App.Services.GetRequiredService<OperatorAccountService>();
        var viewer = operatorAccounts.Create(new OperatorAccountCreateRequest
        {
            Username = "evidence-viewer",
            Password = "viewer-pass",
            Role = OperatorRoleNames.Viewer
        });
        var viewerToken = operatorAccounts.CreateToken(viewer.Id, new OperatorAccountTokenCreateRequest { Label = "viewer" });
        Assert.NotNull(viewerToken);

        using var viewerListRequest = new HttpRequestMessage(HttpMethod.Get, "/admin/harness/evidence");
        viewerListRequest.Headers.Authorization = new AuthenticationHeaderValue("Bearer", viewerToken!.Token);
        var viewerListResponse = await harness.Client.SendAsync(viewerListRequest);
        Assert.Equal(HttpStatusCode.OK, viewerListResponse.StatusCode);

        using var viewerCreateRequest = new HttpRequestMessage(HttpMethod.Post, "/admin/harness/evidence")
        {
            Content = JsonContent("""{"title":"viewer cannot create"}""")
        };
        viewerCreateRequest.Headers.Authorization = new AuthenticationHeaderValue("Bearer", viewerToken.Token);
        var viewerCreateResponse = await harness.Client.SendAsync(viewerCreateRequest);
        Assert.Equal(HttpStatusCode.Forbidden, viewerCreateResponse.StatusCode);

        var (cookie, csrfToken) = await LoginAsync(harness.Client, harness.AuthToken);
        var bundleJson = JsonSerializer.Serialize(new EvidenceBundle
        {
            Id = "evb_admin",
            Title = "Admin evidence",
            Summary = "Manual evidence created through the admin API.",
            SourceSessionId = "session-evidence",
            HarnessContractId = "hctr_admin",
            ChannelId = "web",
            SenderId = "operator",
            Confidence = EvidenceConfidenceLevels.Medium,
            Tags = ["evidence"]
        }, CoreJsonContext.Default.EvidenceBundle);

        using var missingCsrfRequest = new HttpRequestMessage(HttpMethod.Post, "/admin/harness/evidence")
        {
            Content = JsonContent(bundleJson)
        };
        missingCsrfRequest.Headers.Add("Cookie", cookie);
        var missingCsrfResponse = await harness.Client.SendAsync(missingCsrfRequest);
        Assert.Equal(HttpStatusCode.Unauthorized, missingCsrfResponse.StatusCode);

        using var createRequest = new HttpRequestMessage(HttpMethod.Post, "/admin/harness/evidence")
        {
            Content = JsonContent(bundleJson)
        };
        createRequest.Headers.Add("Cookie", cookie);
        createRequest.Headers.Add(BrowserSessionAuthService.CsrfHeaderName, csrfToken);
        var createResponse = await harness.Client.SendAsync(createRequest);
        Assert.Equal(HttpStatusCode.Created, createResponse.StatusCode);
        using var createPayload = await ReadJsonAsync(createResponse);
        Assert.True(createPayload.RootElement.GetProperty("success").GetBoolean());
        Assert.Equal(EvidenceConfidenceLevels.Medium, createPayload.RootElement.GetProperty("bundle").GetProperty("confidence").GetString());

        using var detailRequest = new HttpRequestMessage(HttpMethod.Get, "/admin/harness/evidence/evb_admin");
        detailRequest.Headers.Authorization = new AuthenticationHeaderValue("Bearer", harness.AuthToken);
        var detailResponse = await harness.Client.SendAsync(detailRequest);
        Assert.Equal(HttpStatusCode.OK, detailResponse.StatusCode);
        using var detailPayload = await ReadJsonAsync(detailResponse);
        Assert.Equal("evb_admin", detailPayload.RootElement.GetProperty("bundle").GetProperty("id").GetString());

        using var listRequest = new HttpRequestMessage(HttpMethod.Get, "/admin/harness/evidence?sourceSessionId=session-evidence&harnessContractId=hctr_admin");
        listRequest.Headers.Authorization = new AuthenticationHeaderValue("Bearer", harness.AuthToken);
        var listResponse = await harness.Client.SendAsync(listRequest);
        Assert.Equal(HttpStatusCode.OK, listResponse.StatusCode);
        using var listPayload = await ReadJsonAsync(listResponse);
        Assert.Single(listPayload.RootElement.GetProperty("items").EnumerateArray());

        using var itemRequest = new HttpRequestMessage(HttpMethod.Post, "/admin/harness/evidence/evb_admin/items")
        {
            Content = JsonContent("""{"kind":"note","title":"Operator note","summary":"Reviewed output."}""")
        };
        itemRequest.Headers.Add("Cookie", cookie);
        itemRequest.Headers.Add(BrowserSessionAuthService.CsrfHeaderName, csrfToken);
        var itemResponse = await harness.Client.SendAsync(itemRequest);
        Assert.Equal(HttpStatusCode.OK, itemResponse.StatusCode);
        using var itemPayload = await ReadJsonAsync(itemResponse);
        Assert.Single(itemPayload.RootElement.GetProperty("bundle").GetProperty("items").EnumerateArray());

        using var checkRequest = new HttpRequestMessage(HttpMethod.Post, "/admin/harness/evidence/evb_admin/checks")
        {
            Content = JsonContent("""{"name":"Focused tests","status":"passed","summary":"Tests passed."}""")
        };
        checkRequest.Headers.Add("Cookie", cookie);
        checkRequest.Headers.Add(BrowserSessionAuthService.CsrfHeaderName, csrfToken);
        var checkResponse = await harness.Client.SendAsync(checkRequest);
        Assert.Equal(HttpStatusCode.OK, checkResponse.StatusCode);
        using var checkPayload = await ReadJsonAsync(checkResponse);
        Assert.Single(checkPayload.RootElement.GetProperty("bundle").GetProperty("checks").EnumerateArray());

        using var reviewRequest = new HttpRequestMessage(HttpMethod.Post, "/admin/harness/evidence/evb_admin/reviews")
        {
            Content = JsonContent("""{"reviewer":"operator","decision":"accepted","notes":"Looks good."}""")
        };
        reviewRequest.Headers.Add("Cookie", cookie);
        reviewRequest.Headers.Add(BrowserSessionAuthService.CsrfHeaderName, csrfToken);
        var reviewResponse = await harness.Client.SendAsync(reviewRequest);
        Assert.Equal(HttpStatusCode.OK, reviewResponse.StatusCode);
        using var reviewPayload = await ReadJsonAsync(reviewResponse);
        Assert.Single(reviewPayload.RootElement.GetProperty("bundle").GetProperty("humanReviews").EnumerateArray());

        var events = harness.Runtime.Operations.RuntimeEvents.Query(new RuntimeEventQuery { Component = "harness", Limit = 10 });
        Assert.Contains(events, item => item.Action == "evidence_bundle_created" && item.CorrelationId == "evb_admin");
        Assert.Contains(events, item => item.Action == "evidence_bundle_updated" && item.CorrelationId == "evb_admin");
    }

    [Fact]
    public async Task GovernanceLedger_AdminApi_RequiresAuthAndSupportsCreateListDetailAndRevoke()
    {
        await using var harness = await CreateHarnessAsync(nonLoopbackBind: true);

        var anonymousResponse = await harness.Client.GetAsync("/admin/governance/ledger");
        Assert.Equal(HttpStatusCode.Unauthorized, anonymousResponse.StatusCode);

        var viewerToken = CreateOperatorToken(harness, OperatorRoleNames.Viewer, "governance-viewer");
        using var viewerListRequest = new HttpRequestMessage(HttpMethod.Get, "/admin/governance/ledger");
        viewerListRequest.Headers.Authorization = new AuthenticationHeaderValue("Bearer", viewerToken);
        var viewerListResponse = await harness.Client.SendAsync(viewerListRequest);
        Assert.Equal(HttpStatusCode.OK, viewerListResponse.StatusCode);

        using var viewerCreateRequest = new HttpRequestMessage(HttpMethod.Post, "/admin/governance/ledger")
        {
            Content = JsonContent("""{"actionSummary":"viewer cannot create"}""")
        };
        viewerCreateRequest.Headers.Authorization = new AuthenticationHeaderValue("Bearer", viewerToken);
        var viewerCreateResponse = await harness.Client.SendAsync(viewerCreateRequest);
        Assert.Equal(HttpStatusCode.Forbidden, viewerCreateResponse.StatusCode);

        var (cookie, csrfToken) = await LoginAsync(harness.Client, harness.AuthToken);
        var entryJson = JsonSerializer.Serialize(new GovernanceLedgerEntry
        {
            Id = "gov_admin",
            Decision = GovernanceDecisions.Approved,
            Status = GovernanceDecisionStatuses.Active,
            Source = GovernanceLedgerSources.Manual,
            ToolName = "shell",
            ActionType = "write",
            ActionSummary = "Operator approved a governed shell action.",
            ArgumentSummary = """{"cmd":"echo sk-testsecret123"}""",
            RedactedArguments = """{"cmd":"echo sk-testsecret123"}""",
            RiskLevel = GovernanceRiskLevels.High,
            Scope = GovernanceScopes.Session,
            ScopeKey = "session-governance",
            SessionId = "session-governance",
            ApprovalId = "apr_admin",
            DecidedBy = "operator",
            DecisionReason = "manual review passed",
            Tags = ["approval"]
        }, CoreJsonContext.Default.GovernanceLedgerEntry);

        using var missingCsrfRequest = new HttpRequestMessage(HttpMethod.Post, "/admin/governance/ledger")
        {
            Content = JsonContent(entryJson)
        };
        missingCsrfRequest.Headers.Add("Cookie", cookie);
        var missingCsrfResponse = await harness.Client.SendAsync(missingCsrfRequest);
        Assert.Equal(HttpStatusCode.Unauthorized, missingCsrfResponse.StatusCode);

        using var malformedCreateRequest = new HttpRequestMessage(HttpMethod.Post, "/admin/governance/ledger")
        {
            Content = new StringContent("{", Encoding.UTF8, "application/json")
        };
        malformedCreateRequest.Headers.Add("Cookie", cookie);
        malformedCreateRequest.Headers.Add(BrowserSessionAuthService.CsrfHeaderName, csrfToken);
        var malformedCreateResponse = await harness.Client.SendAsync(malformedCreateRequest);
        Assert.Equal(HttpStatusCode.BadRequest, malformedCreateResponse.StatusCode);

        using var createRequest = new HttpRequestMessage(HttpMethod.Post, "/admin/governance/ledger")
        {
            Content = JsonContent(entryJson)
        };
        createRequest.Headers.Add("Cookie", cookie);
        createRequest.Headers.Add(BrowserSessionAuthService.CsrfHeaderName, csrfToken);
        var createResponse = await harness.Client.SendAsync(createRequest);
        Assert.Equal(HttpStatusCode.Created, createResponse.StatusCode);
        using var createPayload = await ReadJsonAsync(createResponse);
        Assert.True(createPayload.RootElement.GetProperty("success").GetBoolean());
        Assert.Equal(GovernanceDecisions.Approved, createPayload.RootElement.GetProperty("entry").GetProperty("decision").GetString());
        Assert.DoesNotContain("sk-testsecret123", createPayload.RootElement.GetProperty("entry").GetProperty("redactedArguments").GetString());

        using var detailRequest = new HttpRequestMessage(HttpMethod.Get, "/admin/governance/ledger/gov_admin");
        detailRequest.Headers.Authorization = new AuthenticationHeaderValue("Bearer", harness.AuthToken);
        var detailResponse = await harness.Client.SendAsync(detailRequest);
        Assert.Equal(HttpStatusCode.OK, detailResponse.StatusCode);
        using var detailPayload = await ReadJsonAsync(detailResponse);
        Assert.Equal("gov_admin", detailPayload.RootElement.GetProperty("entry").GetProperty("id").GetString());

        using var listRequest = new HttpRequestMessage(HttpMethod.Get, "/admin/governance/ledger?decision=approved&toolName=shell&sessionId=session-governance");
        listRequest.Headers.Authorization = new AuthenticationHeaderValue("Bearer", harness.AuthToken);
        var listResponse = await harness.Client.SendAsync(listRequest);
        Assert.Equal(HttpStatusCode.OK, listResponse.StatusCode);
        using var listPayload = await ReadJsonAsync(listResponse);
        Assert.Single(listPayload.RootElement.GetProperty("items").EnumerateArray());

        using var revokeRequest = new HttpRequestMessage(HttpMethod.Post, "/admin/governance/ledger/gov_admin/revoke")
        {
            Content = JsonContent("""{"reason":"scope changed"}""")
        };
        revokeRequest.Headers.Add("Cookie", cookie);
        revokeRequest.Headers.Add(BrowserSessionAuthService.CsrfHeaderName, csrfToken);
        var revokeResponse = await harness.Client.SendAsync(revokeRequest);
        Assert.Equal(HttpStatusCode.OK, revokeResponse.StatusCode);
        using var revokePayload = await ReadJsonAsync(revokeResponse);
        Assert.Equal(GovernanceDecisionStatuses.Revoked, revokePayload.RootElement.GetProperty("entry").GetProperty("status").GetString());
        Assert.Equal("scope changed", revokePayload.RootElement.GetProperty("entry").GetProperty("revocationReason").GetString());

        using var malformedRevokeRequest = new HttpRequestMessage(HttpMethod.Post, "/admin/governance/ledger/gov_admin/revoke")
        {
            Content = new StringContent("{", Encoding.UTF8, "application/json")
        };
        malformedRevokeRequest.Headers.Add("Cookie", cookie);
        malformedRevokeRequest.Headers.Add(BrowserSessionAuthService.CsrfHeaderName, csrfToken);
        var malformedRevokeResponse = await harness.Client.SendAsync(malformedRevokeRequest);
        Assert.Equal(HttpStatusCode.BadRequest, malformedRevokeResponse.StatusCode);

        var events = harness.Runtime.Operations.RuntimeEvents.Query(new RuntimeEventQuery { Component = "harness", Limit = 10 });
        Assert.Contains(events, item => item.Action == "governance_ledger_entry_recorded" && item.CorrelationId == "gov_admin");
        Assert.Contains(events, item => item.Action == "governance_ledger_entry_revoked" && item.CorrelationId == "gov_admin");
    }

    [Fact]
    public async Task AuthOperatorToken_ExchangeAndRevocation_Work()
    {
        await using var harness = await CreateHarnessAsync(nonLoopbackBind: true);
        var operatorAccounts = harness.App.Services.GetRequiredService<OperatorAccountService>();
        var created = operatorAccounts.Create(new OperatorAccountCreateRequest
        {
            Username = "operator-one",
            Password = "operator-pass",
            Role = OperatorRoleNames.Operator,
            DisplayName = "Operator One"
        });

        using var exchangeRequest = new HttpRequestMessage(HttpMethod.Post, "/auth/operator-token")
        {
            Content = JsonContent("""{"username":"operator-one","password":"operator-pass","label":"desktop"}""")
        };
        var exchangeResponse = await harness.Client.SendAsync(exchangeRequest);
        exchangeResponse.EnsureSuccessStatusCode();
        using var exchangePayload = await ReadJsonAsync(exchangeResponse);
        var issuedToken = exchangePayload.RootElement.GetProperty("token").GetString();
        var tokenId = exchangePayload.RootElement.GetProperty("tokenInfo").GetProperty("id").GetString();
        Assert.Equal("account_token", exchangePayload.RootElement.GetProperty("authMode").GetString());
        Assert.Equal(created.Id, exchangePayload.RootElement.GetProperty("account").GetProperty("id").GetString());
        Assert.False(string.IsNullOrWhiteSpace(issuedToken));
        Assert.False(string.IsNullOrWhiteSpace(tokenId));

        using var sessionRequest = new HttpRequestMessage(HttpMethod.Get, "/auth/session");
        sessionRequest.Headers.Authorization = new AuthenticationHeaderValue("Bearer", issuedToken);
        var sessionResponse = await harness.Client.SendAsync(sessionRequest);
        sessionResponse.EnsureSuccessStatusCode();
        using var sessionPayload = await ReadJsonAsync(sessionResponse);
        Assert.Equal("account_token", sessionPayload.RootElement.GetProperty("authMode").GetString());
        Assert.Equal("operator", sessionPayload.RootElement.GetProperty("role").GetString());
        Assert.Equal("operator-one", sessionPayload.RootElement.GetProperty("username").GetString());

        Assert.True(operatorAccounts.RevokeToken(created.Id, tokenId!));

        using var revokedRequest = new HttpRequestMessage(HttpMethod.Get, "/auth/session");
        revokedRequest.Headers.Authorization = new AuthenticationHeaderValue("Bearer", issuedToken);
        var revokedResponse = await harness.Client.SendAsync(revokedRequest);
        Assert.Equal(HttpStatusCode.Unauthorized, revokedResponse.StatusCode);
    }

    [Fact]
    public async Task ViewerRole_CannotManageOperatorAccounts()
    {
        await using var harness = await CreateHarnessAsync(nonLoopbackBind: true);
        var operatorAccounts = harness.App.Services.GetRequiredService<OperatorAccountService>();
        var created = operatorAccounts.Create(new OperatorAccountCreateRequest
        {
            Username = "viewer-only",
            Password = "viewer-pass",
            Role = OperatorRoleNames.Viewer
        });
        var token = operatorAccounts.CreateToken(created.Id, new OperatorAccountTokenCreateRequest { Label = "viewer" });
        Assert.NotNull(token);

        using var request = new HttpRequestMessage(HttpMethod.Get, "/admin/operator-accounts");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token!.Token);
        var response = await harness.Client.SendAsync(request);

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
    }

    [Fact]
    public async Task ViewerRole_CannotReadSkillsAdminEndpoints()
    {
        await using var harness = await CreateHarnessAsync(nonLoopbackBind: true);
        var viewerToken = CreateOperatorToken(harness, OperatorRoleNames.Viewer, "viewer-skills");

        using var listRequest = new HttpRequestMessage(HttpMethod.Get, "/admin/skills");
        listRequest.Headers.Authorization = new AuthenticationHeaderValue("Bearer", viewerToken);
        using var listResponse = await harness.Client.SendAsync(listRequest);
        Assert.Equal(HttpStatusCode.Forbidden, listResponse.StatusCode);

        using var estimateRequest = new HttpRequestMessage(HttpMethod.Get, "/admin/skills/cost-estimate");
        estimateRequest.Headers.Authorization = new AuthenticationHeaderValue("Bearer", viewerToken);
        using var estimateResponse = await harness.Client.SendAsync(estimateRequest);
        Assert.Equal(HttpStatusCode.Forbidden, estimateResponse.StatusCode);
    }

    [Fact]
    public async Task SkillsCostEstimate_DoesNotRefreshRuntimeLoadedSkills()
    {
        await using var harness = await CreateHarnessAsync(nonLoopbackBind: true);
        SkillDefinition[] loadedSkills =
        [
            new()
            {
                Name = "existing",
                Description = "Existing runtime skill.",
                Instructions = "Body.",
                Location = "/virtual/existing",
                Source = SkillSource.Managed
            }
        ];
        harness.Runtime.LoadedSkills = loadedSkills;

        using var request = new HttpRequestMessage(HttpMethod.Get, "/admin/skills/cost-estimate");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", harness.AuthToken);
        using var response = await harness.Client.SendAsync(request);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Same(loadedSkills, harness.Runtime.LoadedSkills);
    }

    [Fact]
    public async Task MissingBootstrapToken_FailsClosed_WithoutThrowing()
    {
        await using var harness = await CreateHarnessAsync(nonLoopbackBind: true, config =>
        {
            config.AuthToken = "";
        });
        var policyService = harness.App.Services.GetRequiredService<OrganizationPolicyService>();
        policyService.Update(new OrganizationPolicySnapshot
        {
            BootstrapTokenEnabled = true,
            AllowedAuthModes = [OrganizationAuthModeNames.BootstrapToken]
        });

        using var adminRequest = new HttpRequestMessage(HttpMethod.Get, "/admin/settings");
        adminRequest.Headers.Authorization = new AuthenticationHeaderValue("Bearer", "not-a-real-token");
        var adminResponse = await harness.Client.SendAsync(adminRequest);
        Assert.Equal(HttpStatusCode.Unauthorized, adminResponse.StatusCode);

        using var openAiRequest = new HttpRequestMessage(HttpMethod.Post, "/v1/chat/completions")
        {
            Content = JsonContent("""{"messages":[{"role":"user","content":"hello"}]}""")
        };
        openAiRequest.Headers.Authorization = new AuthenticationHeaderValue("Bearer", "not-a-real-token");
        var openAiResponse = await harness.Client.SendAsync(openAiRequest);
        Assert.Equal(HttpStatusCode.Unauthorized, openAiResponse.StatusCode);
    }

    [Fact]
    public async Task AdminSetupStatus_ReportsArtifactsAndPolicy()
    {
        await using var harness = await CreateHarnessAsync(nonLoopbackBind: true);
        var operatorAccounts = harness.App.Services.GetRequiredService<OperatorAccountService>();
        var policyService = harness.App.Services.GetRequiredService<OrganizationPolicyService>();
        var admin = operatorAccounts.Create(new OperatorAccountCreateRequest
        {
            Username = "admin-user",
            Password = "admin-pass",
            Role = OperatorRoleNames.Admin
        });
        var token = operatorAccounts.CreateToken(admin.Id, new OperatorAccountTokenCreateRequest { Label = "admin" });
        Assert.NotNull(token);

        var deployDir = Path.Combine(Path.GetDirectoryName(harness.StoragePath)!, "deploy");
        Directory.CreateDirectory(deployDir);
        await File.WriteAllTextAsync(Path.Combine(deployDir, "Caddyfile"), "example");
        policyService.Update(new OrganizationPolicySnapshot
        {
            BootstrapTokenEnabled = false,
            AllowedAuthModes = [OrganizationAuthModeNames.BrowserSession, OrganizationAuthModeNames.AccountToken],
            MinimumPluginTrustLevel = "reviewed",
            ExportRetentionDays = 45
        });

        using var request = new HttpRequestMessage(HttpMethod.Get, "/admin/setup/status");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token!.Token);
        var response = await harness.Client.SendAsync(request);

        response.EnsureSuccessStatusCode();
        using var payload = await ReadJsonAsync(response);
        Assert.False(payload.RootElement.GetProperty("bootstrapTokenEnabled").GetBoolean());
        Assert.Equal("reviewed", payload.RootElement.GetProperty("minimumPluginTrustLevel").GetString());
        Assert.True(payload.RootElement.GetProperty("hasOperatorAccounts").GetBoolean());
        Assert.True(payload.RootElement.GetProperty("operatorAccountCount").GetInt32() >= 1);
        Assert.Equal("complete", payload.RootElement.GetProperty("bootstrapGuidanceState").GetString());
        Assert.True(payload.RootElement.GetProperty("recommendedNextActions").GetArrayLength() >= 1);
        Assert.Contains(
            payload.RootElement.GetProperty("artifacts").EnumerateArray().Select(static item => item.GetProperty("id").GetString()).OfType<string>(),
            id => id == "caddy");
        var caddy = payload.RootElement.GetProperty("artifacts").EnumerateArray().First(item => item.GetProperty("id").GetString() == "caddy");
        Assert.True(caddy.GetProperty("exists").GetBoolean());
        Assert.True(payload.RootElement.GetProperty("reliability").GetProperty("score").GetInt32() >= 0);
    }

    [Fact]
    public async Task AdminSetupStatus_IncludesTailscaleServeStatusWhenConfiguredAndHeadersPresent()
    {
        await using var harness = await CreateHarnessAsync(nonLoopbackBind: false, config =>
        {
            config.Deployment = new DeploymentConfig
            {
                Mode = "tailscale-serve",
                PublicExposure = false,
                ReverseProxy = "tailscale-serve",
                ExpectedLocalUrl = "http://127.0.0.1:18789"
            };
        });
        var operatorAccounts = harness.App.Services.GetRequiredService<OperatorAccountService>();
        var admin = operatorAccounts.Create(new OperatorAccountCreateRequest
        {
            Username = "admin-user",
            Password = "admin-pass",
            Role = OperatorRoleNames.Admin
        });
        var token = operatorAccounts.CreateToken(admin.Id, new OperatorAccountTokenCreateRequest { Label = "admin" });
        Assert.NotNull(token);

        using var request = new HttpRequestMessage(HttpMethod.Get, "/admin/setup/status");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token!.Token);
        request.Headers.Add("Tailscale-User-Login", "operator@example.test");
        var response = await harness.Client.SendAsync(request);

        response.EnsureSuccessStatusCode();
        using var payload = await ReadJsonAsync(response);
        Assert.Equal("tailscale-serve", payload.RootElement.GetProperty("profile").GetString());
        var tailscale = payload.RootElement.GetProperty("tailscaleServe");
        Assert.Equal("tailscale-serve", tailscale.GetProperty("mode").GetString());
        Assert.Equal("http://127.0.0.1:18789", tailscale.GetProperty("localGatewayUrl").GetString());
        Assert.True(tailscale.GetProperty("identityHeadersPresent").GetBoolean());
        Assert.False(tailscale.GetProperty("publicBind").GetBoolean());
        Assert.Equal("tailscale serve --bg http://127.0.0.1:18789", tailscale.GetProperty("suggestedServeCommand").GetString());
    }

    [Fact]
    public async Task AdminMaintenance_ReportsFindings_AndFixesManagedArtifacts()
    {
        await using var harness = await CreateHarnessAsync(nonLoopbackBind: false);
        var adminRoot = Path.Combine(harness.StoragePath, "admin");
        var evaluationRoot = Path.Combine(adminRoot, "model-evaluations");
        Directory.CreateDirectory(evaluationRoot);
        Directory.CreateDirectory(Path.Combine(harness.StoragePath, "logs"));

        await File.WriteAllTextAsync(Path.Combine(harness.StoragePath, "logs", "cache-trace.jsonl"), "trace");
        await File.WriteAllTextAsync(Path.Combine(evaluationRoot, "eval-old-01.json"), "{}");
        await File.WriteAllTextAsync(
            Path.Combine(adminRoot, "session-metadata.json"),
            JsonSerializer.Serialize(
                new List<SessionMetadataSnapshot> { new() { SessionId = "missing-session" } },
                CoreJsonContext.Default.ListSessionMetadataSnapshot));

        using var reportRequest = new HttpRequestMessage(HttpMethod.Get, "/admin/maintenance");
        reportRequest.Headers.Authorization = new AuthenticationHeaderValue("Bearer", harness.AuthToken);
        var reportResponse = await harness.Client.SendAsync(reportRequest);
        reportResponse.EnsureSuccessStatusCode();

        using var reportPayload = await ReadJsonAsync(reportResponse);
        Assert.True(reportPayload.RootElement.GetProperty("reliability").GetProperty("score").GetInt32() >= 0);
        Assert.Contains(
            reportPayload.RootElement.GetProperty("findings").EnumerateArray().Select(static item => item.GetProperty("id").GetString()).OfType<string>(),
            id => id == "orphaned-session-metadata");

        using var fixRequest = new HttpRequestMessage(HttpMethod.Post, "/admin/maintenance/fix");
        fixRequest.Headers.Authorization = new AuthenticationHeaderValue("Bearer", harness.AuthToken);
        fixRequest.Content = new StringContent(
            JsonSerializer.Serialize(
                new MaintenanceFixRequest
                {
                    DryRun = false,
                    Apply = "all"
                },
                CoreJsonContext.Default.MaintenanceFixRequest),
            Encoding.UTF8,
            "application/json");
        var fixResponse = await harness.Client.SendAsync(fixRequest);
        fixResponse.EnsureSuccessStatusCode();

        Assert.False(File.Exists(Path.Combine(harness.StoragePath, "logs", "cache-trace.jsonl")));
        var metadata = JsonSerializer.Deserialize(
            await File.ReadAllTextAsync(Path.Combine(adminRoot, "session-metadata.json")),
            CoreJsonContext.Default.ListSessionMetadataSnapshot);
        Assert.Empty(metadata ?? []);
    }

    [Fact]
    public async Task AdminSummary_WritesSingleMaintenanceSnapshotPerRequest()
    {
        await using var harness = await CreateHarnessAsync(nonLoopbackBind: false);

        using var request = new HttpRequestMessage(HttpMethod.Get, "/admin/summary");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", harness.AuthToken);
        var response = await harness.Client.SendAsync(request);
        response.EnsureSuccessStatusCode();

        var history = JsonSerializer.Deserialize(
            await File.ReadAllTextAsync(Path.Combine(harness.StoragePath, "admin", "maintenance-history.json")),
            CoreJsonContext.Default.ListMaintenanceHistorySnapshot);
        Assert.Single(history ?? []);
    }

    [Fact]
    public async Task AdminMaintenance_WritesSingleMaintenanceSnapshotPerRequest()
    {
        await using var harness = await CreateHarnessAsync(nonLoopbackBind: false);

        using var request = new HttpRequestMessage(HttpMethod.Get, "/admin/maintenance");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", harness.AuthToken);
        var response = await harness.Client.SendAsync(request);
        response.EnsureSuccessStatusCode();

        var history = JsonSerializer.Deserialize(
            await File.ReadAllTextAsync(Path.Combine(harness.StoragePath, "admin", "maintenance-history.json")),
            CoreJsonContext.Default.ListMaintenanceHistorySnapshot);
        Assert.Single(history ?? []);
    }

    [Fact]
    public async Task AdminSetupVerify_ReturnsStructuredChecks()
    {
        await using var harness = await CreateHarnessAsync(nonLoopbackBind: false);

        using var request = new HttpRequestMessage(HttpMethod.Get, "/admin/setup/verify");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", harness.AuthToken);
        var response = await harness.Client.SendAsync(request);

        response.EnsureSuccessStatusCode();
        using var payload = await ReadJsonAsync(response);
        Assert.True(payload.RootElement.TryGetProperty("overallStatus", out _));
        Assert.True(payload.RootElement.GetProperty("checks").GetArrayLength() >= 5);
        Assert.Contains(
            payload.RootElement.GetProperty("checks").EnumerateArray().Select(static item => item.GetProperty("id").GetString()).OfType<string>(),
            id => id == "provider_smoke");
    }

    [Fact]
    public async Task ViewerRole_CanReadObservabilityAndAuditExport_ButCannotMutateWhatsAppSetup()
    {
        await using var harness = await CreateHarnessAsync(nonLoopbackBind: true, config =>
        {
            config.Channels.WhatsApp.Enabled = true;
        });
        var operatorAccounts = harness.App.Services.GetRequiredService<OperatorAccountService>();
        var created = operatorAccounts.Create(new OperatorAccountCreateRequest
        {
            Username = "viewer-audit",
            Password = "viewer-pass",
            Role = OperatorRoleNames.Viewer
        });
        var token = operatorAccounts.CreateToken(created.Id, new OperatorAccountTokenCreateRequest { Label = "viewer" });
        Assert.NotNull(token);

        using var observabilityRequest = new HttpRequestMessage(HttpMethod.Get, "/admin/observability/summary");
        observabilityRequest.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token!.Token);
        var observabilityResponse = await harness.Client.SendAsync(observabilityRequest);
        observabilityResponse.EnsureSuccessStatusCode();

        using var exportRequest = new HttpRequestMessage(HttpMethod.Get, "/admin/audit/export");
        exportRequest.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token.Token);
        var exportResponse = await harness.Client.SendAsync(exportRequest);
        exportResponse.EnsureSuccessStatusCode();

        using var mutateRequest = new HttpRequestMessage(HttpMethod.Put, "/admin/channels/whatsapp/setup")
        {
            Content = JsonContent("""{"enabled":true,"type":"official"}""")
        };
        mutateRequest.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token.Token);
        var mutateResponse = await harness.Client.SendAsync(mutateRequest);
        Assert.Equal(HttpStatusCode.Forbidden, mutateResponse.StatusCode);
    }

    [Fact]
    public async Task AdminAudit_AssignsSequenceHashAndHonorsTimeFilters()
    {
        await using var harness = await CreateHarnessAsync(nonLoopbackBind: true);
        var firstTimestamp = DateTimeOffset.UtcNow.AddMinutes(-10);
        var secondTimestamp = DateTimeOffset.UtcNow.AddMinutes(-1);
        harness.Runtime.Operations.OperatorAudit.Append(new OperatorAuditEntry
        {
            Id = "audit_first",
            TimestampUtc = firstTimestamp,
            ActorId = "operator:first",
            AuthMode = "bearer",
            ActionType = "first",
            TargetId = "target:first",
            Summary = "first entry",
            Success = true
        });
        harness.Runtime.Operations.OperatorAudit.Append(new OperatorAuditEntry
        {
            Id = "audit_second",
            TimestampUtc = secondTimestamp,
            ActorId = "operator:second",
            AuthMode = "bearer",
            ActionType = "second",
            TargetId = "target:second",
            Summary = "second entry",
            Success = true
        });

        using var request = new HttpRequestMessage(HttpMethod.Get, $"/admin/audit?fromUtc={Uri.EscapeDataString(DateTimeOffset.UtcNow.AddMinutes(-5).ToString("O"))}");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", harness.AuthToken);
        var response = await harness.Client.SendAsync(request);

        response.EnsureSuccessStatusCode();
        using var payload = await ReadJsonAsync(response);
        var items = payload.RootElement.GetProperty("items").EnumerateArray().ToArray();
        Assert.Single(items);
        Assert.Equal("audit_second", items[0].GetProperty("id").GetString());
        Assert.True(items[0].GetProperty("sequence").GetInt64() >= 2);
        Assert.False(string.IsNullOrWhiteSpace(items[0].GetProperty("entryHash").GetString()));
    }

    [Fact]
    public async Task AdminObservability_SummaryAndSeries_AggregateExistingStores()
    {
        await using var harness = await CreateHarnessAsync(nonLoopbackBind: true);
        var operatorAccounts = harness.App.Services.GetRequiredService<OperatorAccountService>();
        var heartbeatService = harness.App.Services.GetRequiredService<HeartbeatService>();
        var store = new FileFeatureStore(harness.StoragePath);
        var created = operatorAccounts.Create(new OperatorAccountCreateRequest
        {
            Username = "viewer-observe",
            Password = "viewer-pass",
            Role = OperatorRoleNames.Viewer,
            DisplayName = "Viewer Observe"
        });
        var token = operatorAccounts.CreateToken(created.Id, new OperatorAccountTokenCreateRequest { Label = "viewer" });
        Assert.NotNull(token);

        var now = DateTimeOffset.UtcNow;
        var request = new ToolApprovalRequest
        {
            ApprovalId = "approval-1",
            SessionId = "sess-1",
            ChannelId = "telegram",
            SenderId = "user-1",
            ToolName = "shell",
            Arguments = "{\"cmd\":\"pwd\"}",
            Action = "execute",
            IsMutation = true,
            Summary = "Run shell",
            CreatedAt = now.AddMinutes(-20)
        };
        Assert.True(harness.Runtime.ApprovalAuditStore.RecordCreated(request));
        Assert.True(harness.Runtime.ApprovalAuditStore.RecordDecision(request, approved: true, decisionSource: "admin_ui", actorChannelId: "web", actorSenderId: "viewer-observe"));

        harness.Runtime.Operations.RuntimeEvents.Append(new RuntimeEventEntry
        {
            Id = "evt-1",
            TimestampUtc = now.AddMinutes(-15),
            SessionId = "sess-1",
            ChannelId = "telegram",
            SenderId = "user-1",
            Component = "gateway",
            Action = "provider_error",
            Severity = "error",
            Summary = "provider failed"
        });
        harness.Runtime.Operations.OperatorAudit.Append(new OperatorAuditEntry
        {
            Id = "audit-observe",
            TimestampUtc = now.AddMinutes(-10),
            ActorId = $"account:{created.Id}",
            ActorRole = created.Role,
            ActorDisplayName = created.DisplayName,
            AuthMode = OrganizationAuthModeNames.AccountToken,
            ActionType = "approval_review",
            TargetId = "approval-1",
            Summary = "Reviewed approval",
            Success = true
        });
        harness.Runtime.Operations.WebhookDeliveries.RecordDeadLetter(new WebhookDeadLetterRecord
        {
            Entry = new WebhookDeadLetterEntry
            {
                Id = "dead-1",
                Source = "slack",
                DeliveryKey = "dead-key",
                EndpointName = "slack",
                ChannelId = "slack",
                SenderId = "sender-1",
                SessionId = "sess-1",
                CreatedAtUtc = now.AddMinutes(-5),
                Error = "signature invalid",
                PayloadPreview = "{}"
            }
        });
        harness.Runtime.ProviderUsage.RecordError("openai", "gpt-4o");
        harness.Runtime.ProviderUsage.RecordRetry("openai", "gpt-4o");

        await store.SaveAutomationAsync(new AutomationDefinition
        {
            Id = "auto-observability-fail",
            Name = "Observability Failure",
            Enabled = true,
            Schedule = "@daily",
            Prompt = "Report failures.",
            DeliveryChannelId = "cron",
            RetryPolicy = new AutomationRetryPolicy()
        }, TestContext.Current.CancellationToken);
        await store.SaveRunStateAsync(new AutomationRunState
        {
            AutomationId = "auto-observability-fail",
            Outcome = AutomationVerificationStatuses.Failed,
            LastRunAtUtc = now.AddMinutes(-8),
            LastCompletedAtUtc = now.AddMinutes(-8),
            LastRunId = "run-observe-1",
            FailureStreak = 1,
            VerificationSummary = "Expected report file was missing."
        }, TestContext.Current.CancellationToken);

        var heartbeatSession = await harness.Runtime.SessionManager.GetOrCreateByIdAsync("heartbeat-observe", "web", "viewer-observe", TestContext.Current.CancellationToken);
        heartbeatService.RecordResult(heartbeatSession, "Urgent competitor alert", suppressed: false, inputTokenDelta: 12, outputTokenDelta: 34);

        var range = $"fromUtc={Uri.EscapeDataString(now.AddHours(-1).ToString("O"))}&toUtc={Uri.EscapeDataString(now.AddMinutes(1).ToString("O"))}";
        using var summaryRequest = new HttpRequestMessage(HttpMethod.Get, $"/admin/observability/summary?{range}");
        summaryRequest.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token!.Token);
        var summaryResponse = await harness.Client.SendAsync(summaryRequest);
        summaryResponse.EnsureSuccessStatusCode();
        using var summaryPayload = await ReadJsonAsync(summaryResponse);
        var cards = summaryPayload.RootElement.GetProperty("cards").EnumerateArray().ToArray();
        Assert.Contains(cards, item => item.GetProperty("id").GetString() == "operator-actions" && item.GetProperty("value").GetInt32() >= 1);
        Assert.Contains(cards, item => item.GetProperty("id").GetString() == "dead-letters" && item.GetProperty("value").GetInt32() >= 1);
        Assert.Contains(cards, item => item.GetProperty("id").GetString() == "automation-failures" && item.GetProperty("value").GetInt32() == 1);
        Assert.Contains(
            summaryPayload.RootElement.GetProperty("operatorActions").EnumerateArray().Select(static item => item.GetProperty("label").GetString()).OfType<string>(),
            value => value == "approval_review");

        using var seriesRequest = new HttpRequestMessage(HttpMethod.Get, $"/admin/observability/series?{range}&bucketMinutes=30");
        seriesRequest.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token.Token);
        var seriesResponse = await harness.Client.SendAsync(seriesRequest);
        seriesResponse.EnsureSuccessStatusCode();
        using var seriesPayload = await ReadJsonAsync(seriesResponse);
        var points = seriesPayload.RootElement.GetProperty("points").EnumerateArray().ToArray();
        Assert.NotEmpty(points);
        Assert.Contains(points, item => item.GetProperty("operatorActions").GetInt32() >= 1);
        Assert.All(points, item => Assert.Equal(1, item.GetProperty("automationFailures").GetInt32()));
        var expectedProviderErrors = points[0].GetProperty("providerErrors").GetInt32();
        var expectedProviderRetries = points[0].GetProperty("providerRetries").GetInt32();
        Assert.All(points, item => Assert.Equal(expectedProviderErrors, item.GetProperty("providerErrors").GetInt32()));
        Assert.All(points, item => Assert.Equal(expectedProviderRetries, item.GetProperty("providerRetries").GetInt32()));
    }

    [Fact]
    public async Task AdminAuditExport_WritesExpectedBundleAndClampsToRetentionWindow()
    {
        await using var harness = await CreateHarnessAsync(nonLoopbackBind: true);
        var operatorAccounts = harness.App.Services.GetRequiredService<OperatorAccountService>();
        var policyService = harness.App.Services.GetRequiredService<OrganizationPolicyService>();
        var created = operatorAccounts.Create(new OperatorAccountCreateRequest
        {
            Username = "viewer-export",
            Password = "viewer-pass",
            Role = OperatorRoleNames.Viewer
        });
        var token = operatorAccounts.CreateToken(created.Id, new OperatorAccountTokenCreateRequest { Label = "viewer" });
        Assert.NotNull(token);
        policyService.Update(new OrganizationPolicySnapshot
        {
            BootstrapTokenEnabled = true,
            AllowedAuthModes = [OrganizationAuthModeNames.BootstrapToken, OrganizationAuthModeNames.BrowserSession, OrganizationAuthModeNames.AccountToken],
            MinimumPluginTrustLevel = "reviewed",
            ExportRetentionDays = 1,
            PublicDeploymentGuardrails = true
        });

        harness.Runtime.Operations.OperatorAudit.Append(new OperatorAuditEntry
        {
            Id = "audit-old",
            TimestampUtc = DateTimeOffset.UtcNow.AddDays(-5),
            ActorId = "operator:old",
            AuthMode = "bearer",
            ActionType = "old",
            TargetId = "old",
            Summary = "old",
            Success = true
        });
        harness.Runtime.Operations.OperatorAudit.Append(new OperatorAuditEntry
        {
            Id = "audit-new",
            TimestampUtc = DateTimeOffset.UtcNow.AddHours(-1),
            ActorId = "operator:new",
            AuthMode = "bearer",
            ActionType = "new",
            TargetId = "new",
            Summary = "new",
            Success = true
        });
        await CreateGovernanceLedgerService(harness).CreateAsync(new GovernanceLedgerEntry
        {
            Id = "gov_audit_export",
            Decision = GovernanceDecisions.Approved,
            Status = GovernanceDecisionStatuses.Active,
            Source = GovernanceLedgerSources.Manual,
            ActionSummary = "Audit export governance record.",
            ToolName = "shell",
            SessionId = "sess-audit-export"
        }, TestContext.Current.CancellationToken);

        using var exportRequest = new HttpRequestMessage(HttpMethod.Get, $"/admin/audit/export?fromUtc={Uri.EscapeDataString(DateTimeOffset.UtcNow.AddDays(-30).ToString("O"))}");
        exportRequest.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token!.Token);
        var exportResponse = await harness.Client.SendAsync(exportRequest);
        exportResponse.EnsureSuccessStatusCode();
        var bytes = await exportResponse.Content.ReadAsByteArrayAsync();

        using var archive = new ZipArchive(new MemoryStream(bytes), ZipArchiveMode.Read);
        var names = archive.Entries.Select(static entry => entry.FullName).OrderBy(static item => item, StringComparer.Ordinal).ToArray();
        Assert.Contains("manifest.json", names);
        Assert.Contains("operator-audit.jsonl", names);
        Assert.Contains("runtime-events.jsonl", names);
        Assert.Contains("approval-history.jsonl", names);
        Assert.Contains("provider-usage.json", names);
        Assert.Contains("provider-routes.json", names);
        Assert.Contains("dead-letter.jsonl", names);
        Assert.Contains("session-metadata.json", names);
        Assert.DoesNotContain("governance-ledger.jsonl", names);

        using var manifestStream = archive.GetEntry("manifest.json")!.Open();
        using var manifestDoc = await JsonDocument.ParseAsync(manifestStream);
        Assert.Equal(1, manifestDoc.RootElement.GetProperty("retentionDays").GetInt32());
        Assert.Contains(
            manifestDoc.RootElement.GetProperty("warnings").EnumerateArray().Select(static item => item.GetString()).OfType<string>(),
            value => value.Contains("retention window", StringComparison.OrdinalIgnoreCase));
        Assert.True(manifestDoc.RootElement.GetProperty("fileEntryCounts").GetProperty("operator-audit.jsonl").GetInt32() >= 1);

        using var governanceExportRequest = new HttpRequestMessage(HttpMethod.Get, $"/admin/audit/export?includeGovernance=true&fromUtc={Uri.EscapeDataString(DateTimeOffset.UtcNow.AddDays(-1).ToString("O"))}");
        governanceExportRequest.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token.Token);
        var governanceExportResponse = await harness.Client.SendAsync(governanceExportRequest);
        governanceExportResponse.EnsureSuccessStatusCode();
        var governanceBytes = await governanceExportResponse.Content.ReadAsByteArrayAsync();
        using var governanceArchive = new ZipArchive(new MemoryStream(governanceBytes), ZipArchiveMode.Read);
        Assert.Contains(governanceArchive.Entries, entry => entry.FullName == "governance-ledger.jsonl");
    }

    [Fact]
    public async Task AdminInsights_SummarizesRuntimeTelemetryAndSessions()
    {
        await using var harness = await CreateHarnessAsync(nonLoopbackBind: true);
        harness.Runtime.ProviderUsage.RecordRequest("openai", "gpt-4o");
        harness.Runtime.ProviderUsage.AddTokens("openai", "gpt-4o", inputTokens: 1000, outputTokens: 500);
        harness.App.Services.GetRequiredService<ToolUsageTracker>()
            .RecordToolCall("web_fetch", TimeSpan.FromMilliseconds(125), failed: false, timedOut: false);

        var session = await harness.Runtime.SessionManager.GetOrCreateByIdAsync("sess-insights", "web", "operator", TestContext.Current.CancellationToken);
        session.History.Add(new ChatTurn { Role = "user", Content = "hello" });
        await harness.Runtime.SessionManager.PersistAsync(session, TestContext.Current.CancellationToken);

        using var request = new HttpRequestMessage(HttpMethod.Get, "/admin/insights");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", harness.AuthToken);
        var response = await harness.Client.SendAsync(request);

        response.EnsureSuccessStatusCode();
        using var payload = await ReadJsonAsync(response);
        Assert.Equal(1, payload.RootElement.GetProperty("totals").GetProperty("providerRequests").GetInt64());
        Assert.Equal(1500, payload.RootElement.GetProperty("totals").GetProperty("totalTokens").GetInt64());
        Assert.True(payload.RootElement.GetProperty("sessions").GetProperty("uniqueTotal").GetInt32() >= 1);
        Assert.Contains(
            payload.RootElement.GetProperty("providers").EnumerateArray(),
            item => item.GetProperty("providerId").GetString() == "openai" &&
                    item.GetProperty("modelId").GetString() == "gpt-4o");
        Assert.Contains(
            payload.RootElement.GetProperty("tools").EnumerateArray(),
            item => item.GetProperty("toolName").GetString() == "web_fetch" &&
                    item.GetProperty("calls").GetInt64() == 1);
    }

    [Theory]
    [InlineData("/admin/providers")]
    [InlineData("/api/integration/providers")]
    public async Task ProviderUsage_WhenHarnessExposureIsRecorded_ShouldOmitPrivateEvidence(string route)
    {
        await using var harness = await CreateHarnessAsync(nonLoopbackBind: true);
        var usage = harness.Runtime.ProviderUsage;
        var digest = HarnessCallExposure.Digest("private-skill");
        usage.RecordTurn(new TurnTokenUsageRecord
        {
            SessionId = "private-evidence", ChannelId = "api", ProviderId = "offline",
            ModelId = "fixture", InputTokens = 42, EstimatedInputTokensByComponent = new(),
            HarnessExposure = new(HarnessCallExposure.ToolsetDigest([]), [], [digest], null)
        });

        using var request = new HttpRequestMessage(HttpMethod.Get, route);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", harness.AuthToken);
        using var response = await harness.Client.SendAsync(request);
        response.EnsureSuccessStatusCode();
        using var payload = await ReadJsonAsync(response);
        var record = Assert.Single(payload.RootElement.GetProperty("recentTurns").EnumerateArray());
        Assert.Equal(42, record.GetProperty("inputTokens").GetInt64());
        Assert.False(record.TryGetProperty("harnessExposure", out _));
        Assert.Contains(digest, Assert.Single(usage.RecentHarnessTurns("private-evidence")).HarnessExposure!.VisibleSkillIds!);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ToolAudit_WhenHarnessResultIsRecorded_ShouldOmitPrivateEvidence(bool completed)
    {
        await using var harness = await CreateHarnessAsync(nonLoopbackBind: true,
            configureServices: static (services, _) => services.AddSingleton(static provider => new ToolAuditLog(null)));
        var audit = harness.App.Services.GetRequiredService<ToolAuditLog>();
        audit.Record(new ToolAuditEntry
        {
            TimestampUtc = DateTimeOffset.UtcNow, ToolName = "read_file", SessionId = "private-evidence",
            ChannelId = "api", SenderId = "operator", CorrelationId = "test", DurationMs = 1,
            Failed = !completed, TimedOut = false, HarnessResult = completed ? new("complete") : null,
            ReadOperation = new(new string('f', 32), 1)
        });

        using var request = new HttpRequestMessage(HttpMethod.Get, "/admin/audit/tools");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", harness.AuthToken);
        using var response = await harness.Client.SendAsync(request);
        response.EnsureSuccessStatusCode();
        using var payload = await ReadJsonAsync(response);
        var record = Assert.Single(payload.RootElement.EnumerateArray());
        Assert.Equal("read_file", record.GetProperty("toolName").GetString());
        Assert.False(record.TryGetProperty("harnessResult", out _));
        Assert.False(record.TryGetProperty("readOperation", out _));
        var retained = Assert.Single(audit.SnapshotRecent());
        Assert.Equal(completed, retained.HarnessResult is not null);
        Assert.NotNull(retained.ReadOperation);
    }

    [Fact]
    public async Task AdminTrajectoryExport_CanReplayACompleteNativeExchange()
    {
        await using var harness = await CreateHarnessAsync(nonLoopbackBind: true);
        var session = await harness.Runtime.SessionManager.GetOrCreateByIdAsync("replay-export", "api", "operator", TestContext.Current.CancellationToken);
        session.History.Add(new ChatTurn { Role = "user", Content = "Look up the answer" });
        session.History.Add(new ChatTurn { Role = "assistant", Content = "[tool_use]", ToolCalls =
            [new() { CallId = "original-call", ToolName = "lookup", Arguments = "{}", Result = "42", ResultStatus = ToolResultStatuses.Completed }] });
        session.History.Add(new ChatTurn { Role = "assistant", Content = "The answer is 42" });
        await harness.Runtime.SessionManager.PersistAsync(session, TestContext.Current.CancellationToken);
        using var request = new HttpRequestMessage(HttpMethod.Get, "/admin/trajectory/export?sessionId=replay-export&anonymize=true");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", harness.AuthToken);
        using var response = await harness.Client.SendAsync(request);
        response.EnsureSuccessStatusCode();
        var jsonl = await response.Content.ReadAsStringAsync();
        using var first = JsonDocument.Parse(jsonl.Split('\n', StringSplitOptions.RemoveEmptyEntries)[0]);
        var exportedId = first.RootElement.GetProperty("sessionId").GetString()!;
        using var trajectoryReader = new StringReader(jsonl);
        var fixture = await OpenClaw.Testing.TrajectoryReplayImporter.ImportAsync(trajectoryReader, exportedId, 0,
            new RedactionPipeline([new BaselineSecretRedactor()]), TestContext.Current.CancellationToken);
        Assert.Empty(fixture.Responses[0].Text);
        var result = await OpenClaw.Testing.RuntimeScenarioRunner.RunReplayAsync(fixture,
            [new() { Type = OpenClaw.Testing.ScenarioOracleTypes.FinalAnswerContains, Value = JsonSerializer.SerializeToElement("42") }],
            (provider, tools) => new AgentRuntime(provider, tools, Substitute.For<IMemoryStore>(), new LlmProviderConfig { Model = "offline" }, maxHistoryTurns: 20),
            cancellationToken: TestContext.Current.CancellationToken);
        Assert.True(result.Passed, result.FailureSummary);
        Assert.Equal("The answer is 42", result.Trace.FinalAnswer);
    }

    [Theory]
    [InlineData("", false)]
    [InlineData("&includeHarnessIdentity=true", true)]
    [InlineData("&includeHarnessIdentity=true&anonymize=true", false)]
    public async Task AdminTrajectoryExport_WhenIdentityIsRequested_ShouldIncludeOnlyAllowedPersistedIds(string query, bool expected)
    {
        await using var harness = await CreateHarnessAsync(nonLoopbackBind: true);
        var ct = TestContext.Current.CancellationToken;
        var session = await harness.Runtime.SessionManager.GetOrCreateByIdAsync("harness-export", "web", "operator", ct);
        var messageId = "hs_" + new string('a', 32);
        var toolId = "hs_" + new string('b', 32);
        session.History.Add(new ChatTurn { Role = "user", Content = "Recorded prompt", HarnessSnapshotId = messageId, HarnessTurnId = "private-turn" });
        session.History.Add(new ChatTurn
        {
            Role = "assistant",
            Content = "[tool_use]",
            HarnessSnapshotId = messageId,
            ToolCalls =
            [
                new ToolInvocation { ToolName = "lookup", Arguments = "{}", Result = "found", Duration = TimeSpan.Zero,
                    HarnessSnapshotId = toolId, HarnessTurnId = "other-turn", HarnessInvocationId = "private-invocation" }
            ]
        });
        session.History.Add(new ChatTurn { Role = "assistant", Content = "Legacy answer" });
        await harness.Runtime.SessionManager.PersistAsync(session, ct);

        using var request = new HttpRequestMessage(HttpMethod.Get, "/admin/trajectory/export?sessionId=harness-export" + query);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", harness.AuthToken);
        using var response = await harness.Client.SendAsync(request, ct);
        response.EnsureSuccessStatusCode();
        var jsonl = await response.Content.ReadAsStringAsync(ct);
        Assert.DoesNotContain("harnessTurnId", jsonl);
        Assert.DoesNotContain("harnessInvocationId", jsonl);
        var records = jsonl.Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Select(line => JsonSerializer.Deserialize(line, CoreJsonContext.Default.TrajectoryExportRecord)!).ToArray();
        Assert.Equal(5, records.Length);
        Assert.All(records, record => Assert.Equal(1, record.SchemaVersion));
        Assert.Equal(expected ? messageId : null, records[0].HarnessSnapshotId);
        Assert.Equal(expected ? messageId : null, records[1].HarnessSnapshotId);
        Assert.Equal(expected ? toolId : null, records[2].HarnessSnapshotId);
        Assert.Equal(expected ? toolId : null, records[3].HarnessSnapshotId);
        Assert.Null(records[4].HarnessSnapshotId);
        if (!expected)
            Assert.DoesNotContain("harnessSnapshotId", jsonl);
    }

    [Fact]
    public async Task HarnessArchive_WhenOperatorCapturesAndAddsFeedback_ShouldExposeASeparatedPrivateRun()
    {
        await using var harness = await CreateArchiveHarnessAsync(analyzer: false);
        var ct = TestContext.Current.CancellationToken;
        var session = await harness.Runtime.SessionManager.GetOrCreateByIdAsync("archive-session", "web", "operator", ct);
        var turnId = new string('a', 32);
        session.History.Add(new ChatTurn { Role = "user", Content = "Archived prompt", HarnessTurnId = turnId });
        await harness.Runtime.SessionManager.PersistAsync(session, ct);
        const string route = "/admin/harness/archive";

        using var denied = await harness.Client.GetAsync(route, ct);
        Assert.Equal(HttpStatusCode.Unauthorized, denied.StatusCode);

        using var unknown = ArchiveRequest(HttpMethod.Post, route, harness.AuthToken,
            JsonSerializer.Serialize(new CaptureHarnessEvidenceRequest(session.Id, new string('b', 32)),
                CoreJsonContext.Default.CaptureHarnessEvidenceRequest));
        using var unknownResponse = await harness.Client.SendAsync(unknown, ct);
        Assert.Equal(HttpStatusCode.NotFound, unknownResponse.StatusCode);
        Assert.False(Directory.Exists(Path.Join(harness.StoragePath, "harness-archive")));

        using var create = ArchiveRequest(HttpMethod.Post, route, harness.AuthToken,
            JsonSerializer.Serialize(new CaptureHarnessEvidenceRequest(session.Id, turnId), CoreJsonContext.Default.CaptureHarnessEvidenceRequest));
        using var created = await harness.Client.SendAsync(create, ct);
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        var manifest = JsonSerializer.Deserialize(await created.Content.ReadAsStringAsync(ct), CoreJsonContext.Default.HarnessEvidenceManifest)!;
        Assert.False(manifest.EvidenceComplete);
        Assert.Contains("terminal_record_missing:" + turnId, manifest.Gaps);

        using var feedback = ArchiveRequest(HttpMethod.Post, route + "/" + manifest.Id + "/feedback", harness.AuthToken,
            JsonSerializer.Serialize(new AppendHarnessFeedbackRequest("Operator observed the missing response."),
                CoreJsonContext.Default.AppendHarnessFeedbackRequest));
        using var feedbackResponse = await harness.Client.SendAsync(feedback, ct);
        Assert.Equal(HttpStatusCode.Created, feedbackResponse.StatusCode);

        // Valid JSON can escape every character of the longest accepted note.
        foreach (var (length, status) in new[] { (2000, HttpStatusCode.Created), (2001, HttpStatusCode.BadRequest) })
        {
            using var escaped = ArchiveRequest(HttpMethod.Post, route + "/" + manifest.Id + "/feedback", harness.AuthToken,
                "{\"note\":\"" + string.Concat(Enumerable.Repeat("\\u4e2d", length)) + "\"}");
            using var escapedResponse = await harness.Client.SendAsync(escaped, ct);
            Assert.Equal(status, escapedResponse.StatusCode);
        }

        using var read = ArchiveRequest(HttpMethod.Get, route + "/" + manifest.Id, harness.AuthToken);
        using var readResponse = await harness.Client.SendAsync(read, ct);
        readResponse.EnsureSuccessStatusCode();
        Assert.True(readResponse.Headers.CacheControl?.NoStore);
        var run = JsonSerializer.Deserialize(await readResponse.Content.ReadAsStringAsync(ct), CoreJsonContext.Default.HarnessEvidenceRun)!;
        Assert.Equal(manifest.TraceSha256, run.Manifest.TraceSha256);
        Assert.Equal("Archived prompt", Assert.Single(run.Trace.History).Turn.Content);
        Assert.Equal([HarnessEvidenceOutcomeKinds.Unknown, HarnessEvidenceOutcomeKinds.OperatorFeedback, HarnessEvidenceOutcomeKinds.OperatorFeedback],
            run.Outcomes.Select(outcome => outcome.Kind));

        using var index = ArchiveRequest(HttpMethod.Get, route, harness.AuthToken);
        using var indexResponse = await harness.Client.SendAsync(index, ct);
        indexResponse.EnsureSuccessStatusCode();
        var indexJson = await indexResponse.Content.ReadAsStringAsync(ct);
        Assert.Contains(manifest.Id, indexJson);
        Assert.DoesNotContain("Archived prompt", indexJson);
    }

    [Fact]
    public async Task HarnessArchive_WhenComparingReadRetries_ShouldAuthorizeAndShowFirstObservedDivergence()
    {
        await using var harness = await CreateArchiveHarnessAsync(analyzer: false);
        var ct = TestContext.Current.CancellationToken;
        var store = harness.App.Services.GetRequiredService<HarnessEvidenceArchiveStore>();
        var left = await HarnessReadTimelineTests.SaveAsync(store, recovered: false);
        var right = await HarnessReadTimelineTests.SaveAsync(store);
        var route = $"/admin/harness/archive/{left}/compare/";
        using var denied = await harness.Client.GetAsync(route + right, ct);
        Assert.Equal(HttpStatusCode.Unauthorized, denied.StatusCode);

        async Task<HttpResponseMessage> Compare(string id)
        {
            using var request = ArchiveRequest(HttpMethod.Get, route + id, harness.AuthToken);
            return await harness.Client.SendAsync(request, ct);
        }

        using var response = await Compare(right);
        response.EnsureSuccessStatusCode();
        Assert.True(response.Headers.CacheControl?.NoStore);
        var json = await response.Content.ReadAsStringAsync(ct);
        Assert.DoesNotContain("private-", json);
        var original = (await store.ReadAsync(right, ct))!;
        Assert.DoesNotContain(original.Trace.ToolAudits[0].ReadOperation!.Id, json);
        var comparison = JsonSerializer.Deserialize(json, CoreJsonContext.Default.HarnessReadComparison)!;
        Assert.Equal(2, comparison.FirstDifference);
        Assert.Null(comparison.Left[0].RecoveredBy);
        Assert.Equal(2, comparison.Right[0].RecoveredBy);
        Assert.Equal(1, comparison.Right[1].Operation);
        Assert.Equal(2, comparison.Left[1].Operation);
        Assert.Equal("timeout", comparison.Right[0].Outcome);

        using var equivalent = await Compare(await HarnessReadTimelineTests.SaveAsync(store, recovered: false));
        equivalent.EnsureSuccessStatusCode();
        Assert.Null(JsonSerializer.Deserialize(await equivalent.Content.ReadAsStringAsync(ct),
            CoreJsonContext.Default.HarnessReadComparison)!.FirstDifference);
        using var same = await Compare(left);
        Assert.Equal(HttpStatusCode.BadRequest, same.StatusCode);
        using var crossSession = await Compare(await HarnessReadTimelineTests.SaveAsync(store, session: "other"));
        Assert.Equal(HttpStatusCode.Conflict, crossSession.StatusCode);
        using var crossSnapshot = await Compare(await HarnessReadTimelineTests.SaveAsync(store, "hs_" + new string('c', 32)));
        Assert.Equal(HttpStatusCode.Conflict, crossSnapshot.StatusCode);
        using var missing = await Compare(new string('f', 32));
        Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);
    }

    private static Task<GatewayTestHarness> CreateArchiveHarnessAsync(bool analyzer)
    {
        return CreateHarnessAsync(nonLoopbackBind: true, configureServices: (services, config) =>
        {
            config.Learning.HarnessAnalyzerEnabled = analyzer;
            services.AddSingleton(_ => new HarnessEvidenceArchiveStore(Path.Join(config.Memory.StoragePath, "harness-archive")));
            services.AddSingleton<IHarnessSnapshotStore>(_ => new FileHarnessSnapshotStore(Path.Join(config.Memory.StoragePath, "harness-snapshots")));
            services.AddSingleton(_ => new ToolAuditLog(null));
            services.AddSingleton<IRedactionPipeline>(_ => new RedactionPipeline([new BaselineSecretRedactor()]));
            services.AddSingleton<HarnessEvidenceArchiveService>();
        });
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task HarnessArchive_WhenAnalyzing_ShouldRequireOptInCsrfAndStrictScope(bool enabled)
    {
        await using var harness = await CreateArchiveHarnessAsync(enabled);
        const string route = "/admin/harness/archive/analyze";
        const string json = """{"sessionId":"scope","scenarioId":"fix","runIds":[],"path":"oracle"}""";
        var ct = TestContext.Current.CancellationToken;
        var (cookie, csrf) = await LoginAsync(harness.Client, harness.AuthToken);
        using var noCsrf = new HttpRequestMessage(HttpMethod.Post, route) { Content = JsonContent(json) };
        noCsrf.Headers.Add("Cookie", cookie);
        using var denied = await harness.Client.SendAsync(noCsrf, ct);
        Assert.Equal(enabled ? HttpStatusCode.Unauthorized : HttpStatusCode.MethodNotAllowed, denied.StatusCode);
        using var request = new HttpRequestMessage(HttpMethod.Post, route) { Content = JsonContent(json) };
        request.Headers.Add("Cookie", cookie);
        request.Headers.Add(BrowserSessionAuthService.CsrfHeaderName, csrf);
        using var response = await harness.Client.SendAsync(request, ct);
        Assert.Equal(enabled ? HttpStatusCode.BadRequest : HttpStatusCode.MethodNotAllowed, response.StatusCode);
    }

    [Fact]
    public async Task HarnessArchive_WhenDisabled_ShouldLeaveRouteUnavailable()
    {
        await using var harness = await CreateHarnessAsync(nonLoopbackBind: true);
        using var request = ArchiveRequest(HttpMethod.Get, "/admin/harness/archive", harness.AuthToken);
        using var response = await harness.Client.SendAsync(request, TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    private static HttpRequestMessage ArchiveRequest(HttpMethod method, string path, string token, string? json = null)
    {
        var request = new HttpRequestMessage(method, path);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        if (json is not null)
            request.Content = new StringContent(json, Encoding.UTF8, "application/json");
        return request;
    }

    [Fact]
    public async Task AdminTrajectoryExport_ExportsJsonlAndAnonymizes()
    {
        await using var harness = await CreateHarnessAsync(nonLoopbackBind: true);
        var session = await harness.Runtime.SessionManager.GetOrCreateByIdAsync("sess-trajectory", "web", "alice@example.com", TestContext.Current.CancellationToken);
        session.History.Add(new ChatTurn
        {
            Role = "user",
            Content = "Email alice@example.com using sk-testsecret123",
            ToolCalls =
            [
                new ToolInvocation
                {
                    CallId = "call-1",
                    ToolName = "web_fetch",
                    Arguments = """{"url":"https://example.com","token":"secret-value"}""",
                    Result = "Contact alice@example.com",
                    Duration = TimeSpan.FromMilliseconds(42),
                    ResultStatus = ToolResultStatuses.Completed
                }
            ]
        });
        session.History.Add(new ChatTurn { Role = "assistant", Content = "Done for alice@example.com" });
        await harness.Runtime.SessionManager.PersistAsync(session, TestContext.Current.CancellationToken);
        var evidenceService = new EvidenceBundleService(
            new FileEvidenceBundleStore(harness.StoragePath),
            harness.Runtime.Operations.RuntimeEvents,
            NullLogger<EvidenceBundleService>.Instance);
        await evidenceService.CreateAsync(new EvidenceBundle
        {
            Id = "evb-trajectory",
            Title = "Evidence for alice@example.com",
            Summary = "Verified result with sk-testsecret123.",
            SourceSessionId = "sess-trajectory",
            Confidence = EvidenceConfidenceLevels.High,
            Items =
            [
                new EvidenceItem
                {
                    Kind = EvidenceItemKinds.Note,
                    Title = "Review",
                    Summary = "Contains alice@example.com and sk-testsecret123."
                }
            ],
            HumanReviews =
            [
                new EvidenceHumanReview
                {
                    Reviewer = "alice@example.com",
                    Decision = "accepted for alice@example.com with sk-testsecret123",
                    Notes = "Reviewed with sk-testsecret123."
                }
            ],
            Tags = ["alice@example.com", "sk-testsecret123"],
            Metadata = new EvidenceBundleMetadata
            {
                Source = "ticket for alice@example.com using sk-testsecret123",
                Properties = new Dictionary<string, string>
                {
                    ["ticket"] = "alice@example.com sk-testsecret123"
                }
            }
        }, TestContext.Current.CancellationToken);
        await CreateGovernanceLedgerService(harness).CreateAsync(new GovernanceLedgerEntry
        {
            Id = "gov-trajectory",
            Decision = GovernanceDecisions.Approved,
            Status = GovernanceDecisionStatuses.Active,
            Source = GovernanceLedgerSources.Manual,
            ActionSummary = "Approved action for alice@example.com with sk-testsecret123.",
            ArgumentSummary = """{"email":"alice@example.com","token":"sk-testsecret123"}""",
            RedactedArguments = """{"email":"alice@example.com","token":"sk-testsecret123"}""",
            ToolName = "web_fetch",
            RiskLevel = GovernanceRiskLevels.Medium,
            Scope = GovernanceScopes.Session,
            SessionId = "sess-trajectory",
            ChannelId = "web",
            SenderId = "alice@example.com",
            DecidedBy = "alice@example.com",
            DecisionReason = "reviewed with sk-testsecret123",
            Tags = ["alice@example.com", "sk-testsecret123"]
        }, TestContext.Current.CancellationToken);

        using var request = new HttpRequestMessage(HttpMethod.Get, "/admin/trajectory/export?sessionId=sess-trajectory&anonymize=true");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", harness.AuthToken);
        var response = await harness.Client.SendAsync(request);

        response.EnsureSuccessStatusCode();
        var jsonl = await response.Content.ReadAsStringAsync();
        Assert.Contains("\"type\":\"prompt\"", jsonl);
        Assert.Contains("\"type\":\"response\"", jsonl);
        Assert.Contains("\"type\":\"tool_call\"", jsonl);
        Assert.Contains("\"type\":\"tool_result\"", jsonl);
        Assert.Contains("anon_", jsonl);
        Assert.DoesNotContain("\"type\":\"evidence_bundle\"", jsonl);
        Assert.DoesNotContain("\"type\":\"governance_ledger_entry\"", jsonl);
        Assert.DoesNotContain("alice@example.com", jsonl);
        Assert.DoesNotContain("sk-testsecret123", jsonl);
        Assert.DoesNotContain("secret-value", jsonl);

        using var evidenceRequest = new HttpRequestMessage(HttpMethod.Get, "/admin/trajectory/export?sessionId=sess-trajectory&anonymize=true&includeEvidence=true");
        evidenceRequest.Headers.Authorization = new AuthenticationHeaderValue("Bearer", harness.AuthToken);
        var evidenceResponse = await harness.Client.SendAsync(evidenceRequest);

        evidenceResponse.EnsureSuccessStatusCode();
        var evidenceJsonl = await evidenceResponse.Content.ReadAsStringAsync();
        Assert.Contains("\"type\":\"evidence_bundle\"", evidenceJsonl);
        Assert.Contains("\"evidenceBundle\"", evidenceJsonl);
        Assert.DoesNotContain("\"type\":\"governance_ledger_entry\"", evidenceJsonl);
        Assert.DoesNotContain("alice@example.com", evidenceJsonl);
        Assert.DoesNotContain("sk-testsecret123", evidenceJsonl);
        Assert.DoesNotContain("secret-value", evidenceJsonl);

        using var governanceRequest = new HttpRequestMessage(HttpMethod.Get, "/admin/trajectory/export?sessionId=sess-trajectory&anonymize=true&includeGovernance=true");
        governanceRequest.Headers.Authorization = new AuthenticationHeaderValue("Bearer", harness.AuthToken);
        var governanceResponse = await harness.Client.SendAsync(governanceRequest);

        governanceResponse.EnsureSuccessStatusCode();
        var governanceJsonl = await governanceResponse.Content.ReadAsStringAsync();
        Assert.Contains("\"type\":\"governance_ledger_entry\"", governanceJsonl);
        Assert.Contains("\"governanceLedgerEntry\"", governanceJsonl);
        Assert.DoesNotContain("alice@example.com", governanceJsonl);
        Assert.DoesNotContain("sk-testsecret123", governanceJsonl);
        Assert.DoesNotContain("secret-value", governanceJsonl);
    }

    [Fact]
    public void OperatorAuditStore_AppendUsesHashForHighestExistingSequence()
    {
        var storagePath = Path.Combine(Path.GetTempPath(), "openclaw-audit-store-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(storagePath);
        try
        {
            var store = new OperatorAuditStore(storagePath, NullLogger<OperatorAuditStore>.Instance);
            Directory.CreateDirectory(Path.GetDirectoryName(store.Path)!);

            var highest = new OperatorAuditEntry
            {
                Id = "existing-high",
                Sequence = 5,
                TimestampUtc = DateTimeOffset.UtcNow.AddMinutes(-5),
                ActorId = "operator:high",
                ActorRole = OperatorRoleNames.Admin,
                AuthMode = "bearer",
                ActionType = "high",
                TargetId = "target-high",
                Summary = "highest sequence",
                PreviousEntryHash = "hash-four",
                EntryHash = "hash-five",
                Success = true
            };
            var older = new OperatorAuditEntry
            {
                Id = "existing-old",
                Sequence = 3,
                TimestampUtc = DateTimeOffset.UtcNow.AddMinutes(-4),
                ActorId = "operator:old",
                ActorRole = OperatorRoleNames.Admin,
                AuthMode = "bearer",
                ActionType = "old",
                TargetId = "target-old",
                Summary = "older sequence",
                PreviousEntryHash = "hash-two",
                EntryHash = "hash-three",
                Success = true
            };

            File.WriteAllText(
                store.Path,
                JsonSerializer.Serialize(highest, CoreJsonContext.Default.OperatorAuditEntry) + Environment.NewLine +
                JsonSerializer.Serialize(older, CoreJsonContext.Default.OperatorAuditEntry) + Environment.NewLine);

            store.Append(new OperatorAuditEntry
            {
                Id = "new-entry",
                TimestampUtc = DateTimeOffset.UtcNow,
                ActorId = "operator:new",
                AuthMode = "bearer",
                ActionType = "new",
                TargetId = "target-new",
                Summary = "new sequence",
                Success = true
            });

            var latest = Assert.Single(store.Query(new OperatorAuditQuery { Limit = 1 }));
            Assert.Equal(6, latest.Sequence);
            Assert.Equal("hash-five", latest.PreviousEntryHash);
        }
        finally
        {
            Directory.Delete(storagePath, recursive: true);
        }
    }

    [Fact]
    public async Task AdminPosture_ReportsPublicBindRisks()
    {
        await using var harness = await CreateHarnessAsync(nonLoopbackBind: true);

        using var request = new HttpRequestMessage(HttpMethod.Get, "/admin/posture");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", harness.AuthToken);
        var response = await harness.Client.SendAsync(request);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var payload = await ReadJsonAsync(response);
        Assert.True(payload.RootElement.GetProperty("publicBind").GetBoolean());
        Assert.False(payload.RootElement.GetProperty("requireRequesterMatchForHttpToolApproval").GetBoolean());
        Assert.Contains(
            payload.RootElement.GetProperty("riskFlags").EnumerateArray().Select(static item => item.GetString()).OfType<string>(),
            flag => flag == "public_bind_admin_override_tool_approval");
    }

    [Fact]
    public async Task ApprovalSimulation_ReturnsRequiresApprovalForEffectiveToolPolicy()
    {
        await using var harness = await CreateHarnessAsync(nonLoopbackBind: true);

        using var request = new HttpRequestMessage(HttpMethod.Post, "/admin/approvals/simulate")
        {
            Content = JsonContent("""{"toolName":"shell","autonomyMode":"full","requireToolApproval":true,"approvalRequiredTools":["shell"]}""")
        };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", harness.AuthToken);
        var response = await harness.Client.SendAsync(request);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var payload = await ReadJsonAsync(response);
        Assert.Equal("requires_approval", payload.RootElement.GetProperty("decision").GetString());
    }

    [Fact]
    public async Task ApprovalSimulation_NormalizesToolAliasForAutonomyChecks()
    {
        await using var harness = await CreateHarnessAsync(nonLoopbackBind: true, config =>
        {
            config.Tooling.ReadOnlyMode = true;
        });

        using var request = new HttpRequestMessage(HttpMethod.Post, "/admin/approvals/simulate")
        {
            Content = JsonContent("""{"toolName":"file_write","autonomyMode":"readonly","requireToolApproval":false}""")
        };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", harness.AuthToken);
        var response = await harness.Client.SendAsync(request);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var payload = await ReadJsonAsync(response);
        Assert.Equal("deny", payload.RootElement.GetProperty("decision").GetString());
    }

    [Fact]
    public async Task ApprovalSimulation_DeniesProcessWorkingDirectoryOutsideWorkspace()
    {
        var workspaceRoot = Path.Combine(Path.GetTempPath(), "openclaw-process-workspace", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(workspaceRoot);

        await using var harness = await CreateHarnessAsync(nonLoopbackBind: true, config =>
        {
            config.Tooling.WorkspaceOnly = true;
            config.Tooling.WorkspaceRoot = workspaceRoot;
        });

        using var request = new HttpRequestMessage(HttpMethod.Post, "/admin/approvals/simulate")
        {
            Content = JsonContent("""{"toolName":"process","argumentsJson":"{\"working_directory\":\"/tmp\"}","autonomyMode":"full","requireToolApproval":false}""")
        };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", harness.AuthToken);
        var response = await harness.Client.SendAsync(request);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var payload = await ReadJsonAsync(response);
        Assert.Equal("deny", payload.RootElement.GetProperty("decision").GetString());
    }

    [Fact]
    public async Task ApprovalSimulation_DeniesProcessForbiddenWorkingDirectory()
    {
        await using var harness = await CreateHarnessAsync(nonLoopbackBind: true, config =>
        {
            config.Tooling.ForbiddenPathGlobs = ["/workspace/secret*"];
        });

        using var request = new HttpRequestMessage(HttpMethod.Post, "/admin/approvals/simulate")
        {
            Content = JsonContent("""{"toolName":"process","argumentsJson":"{\"working_directory\":\"/workspace/secret-data\"}","autonomyMode":"full","requireToolApproval":false}""")
        };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", harness.AuthToken);
        var response = await harness.Client.SendAsync(request);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var payload = await ReadJsonAsync(response);
        Assert.Equal("deny", payload.RootElement.GetProperty("decision").GetString());
    }

    [Fact]
    public async Task ApprovalSimulation_ReportsExecutionRouteMetadata()
    {
        await using var harness = await CreateHarnessAsync(nonLoopbackBind: true, config =>
        {
            config.Tooling.AllowShell = true;
            config.Sandbox = new SandboxConfig
            {
                Provider = SandboxProviderNames.OpenSandbox,
                Endpoint = "http://sandbox.example",
                Tools = new Dictionary<string, SandboxToolConfig>(StringComparer.Ordinal)
                {
                    ["process"] = new()
                    {
                        Mode = nameof(ToolSandboxMode.Require),
                        Template = "ghcr.io/example/process:latest"
                    }
                }
            };
        });

        using var request = new HttpRequestMessage(HttpMethod.Post, "/admin/approvals/simulate")
        {
            Content = JsonContent("""{"toolName":"process","argumentsJson":"{\"working_directory\":\"/workspace\"}","autonomyMode":"full","requireToolApproval":false}""")
        };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", harness.AuthToken);
        var response = await harness.Client.SendAsync(request);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var payload = await ReadJsonAsync(response);
        Assert.Equal("opensandbox", payload.RootElement.GetProperty("executionBackend").GetString());
        Assert.Equal("require", payload.RootElement.GetProperty("executionSandboxMode").GetString());
    }

    [Fact]
    public async Task IncidentExport_RedactsSensitiveRuntimeEventContent()
    {
        await using var harness = await CreateHarnessAsync(nonLoopbackBind: true);
        harness.Runtime.Operations.RuntimeEvents.Append(new RuntimeEventEntry
        {
            Id = "evt_sensitive",
            Component = "test",
            Action = "sensitive",
            Severity = "warning",
            Summary = "raw:super-secret-token",
            Metadata = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["authorization"] = "Bearer abc123"
            }
        });

        using var request = new HttpRequestMessage(HttpMethod.Get, "/admin/incident/export");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", harness.AuthToken);
        var response = await harness.Client.SendAsync(request);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var payload = await ReadJsonAsync(response);
        var runtimeEvent = payload.RootElement.GetProperty("runtimeEvents").EnumerateArray()
            .First(item => item.GetProperty("id").GetString() == "evt_sensitive");
        Assert.DoesNotContain("super-secret-token", runtimeEvent.GetProperty("summary").GetString(), StringComparison.Ordinal);
        Assert.Equal("[redacted]", runtimeEvent.GetProperty("metadata").GetProperty("authorization").GetString());
    }

    [Fact]
    public async Task Allowlists_DiscordChannel_UsesConfiguredAllowlist()
    {
        await using var harness = await CreateHarnessAsync(nonLoopbackBind: true, config =>
        {
            config.Channels.Discord.AllowedFromUserIds = ["discord-user"];
        });

        using var request = new HttpRequestMessage(HttpMethod.Get, "/allowlists/discord");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", harness.AuthToken);
        var response = await harness.Client.SendAsync(request);

        response.EnsureSuccessStatusCode();
        using var payload = await ReadJsonAsync(response);
        var allowed = payload.RootElement.GetProperty("effective").GetProperty("allowedFrom").EnumerateArray().Select(static item => item.GetString()).OfType<string>().ToArray();
        Assert.Single(allowed);
        Assert.Equal("discord-user", allowed[0]);
    }

    [Fact]
    public async Task DoctorText_ListsAllChannelAllowlists()
    {
        await using var harness = await CreateHarnessAsync(nonLoopbackBind: true, config =>
        {
            config.Channels.Teams.AllowedFromIds = ["teams-user"];
            config.Channels.Slack.AllowedFromUserIds = ["slack-user"];
            config.Channels.Discord.AllowedFromUserIds = ["discord-user"];
            config.Channels.Signal.AllowedFromNumbers = ["+15551230000"];
        });

        using var request = new HttpRequestMessage(HttpMethod.Get, "/doctor/text");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", harness.AuthToken);
        var response = await harness.Client.SendAsync(request);

        response.EnsureSuccessStatusCode();
        var text = await response.Content.ReadAsStringAsync();
        Assert.Contains("- teams:", text, StringComparison.Ordinal);
        Assert.Contains("- slack:", text, StringComparison.Ordinal);
        Assert.Contains("- discord:", text, StringComparison.Ordinal);
        Assert.Contains("- signal:", text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task DoctorText_ReportsBrowserToolAvailability_WhenLocalExecutionIsUnavailable()
    {
        await using var harness = await CreateHarnessAsync(
            nonLoopbackBind: true,
            configure: config => config.Tooling.EnableBrowserTool = true,
            runtimeStateOverride: new GatewayRuntimeState
            {
                RequestedMode = "aot",
                EffectiveMode = GatewayRuntimeMode.Aot,
                DynamicCodeSupported = false
            });

        using var request = new HttpRequestMessage(HttpMethod.Get, "/doctor/text");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", harness.AuthToken);
        var response = await harness.Client.SendAsync(request);

        response.EnsureSuccessStatusCode();
        var text = await response.Content.ReadAsStringAsync();
        Assert.Contains(
            "- browser_tool: configured=yes registered=no local_supported=no backend_configured=no",
            text,
            StringComparison.Ordinal);
        Assert.Contains(
            "Configure a non-local execution backend or sandbox for the browser tool, or disable Tooling.EnableBrowserTool.",
            text,
            StringComparison.Ordinal);
    }

    [Fact]
    public async Task LearningProposalDetail_ProfileUpdate_IncludesDiffAndProvenance()
    {
        await using var harness = await CreateHarnessAsync(nonLoopbackBind: true);
        var store = new FileFeatureStore(harness.StoragePath);
        var actorId = "telegram:detail-user";

        await store.SaveProfileAsync(new UserProfile
        {
            ActorId = actorId,
            ChannelId = "telegram",
            SenderId = "detail-user",
            Summary = "Prefers terse updates.",
            Tone = "concise",
            Preferences = ["terse"],
            RecentIntents = ["status"],
            Facts =
            [
                new UserProfileFact
                {
                    Key = "style",
                    Value = "terse",
                    Confidence = 0.6f,
                    SourceSessionIds = ["sess-prev"]
                }
            ]
        }, TestContext.Current.CancellationToken);

        await store.SaveProposalAsync(new LearningProposal
        {
            Id = "lp_detail_profile",
            Kind = LearningProposalKind.ProfileUpdate,
            Status = LearningProposalStatus.Pending,
            ActorId = actorId,
            Title = "Profile update suggestion",
            Summary = "Detected a style preference change.",
            ProfileUpdate = new UserProfile
            {
                ActorId = actorId,
                ChannelId = "telegram",
                SenderId = "detail-user",
                Summary = "Prefers terse updates and weekly summaries.",
                Tone = "concise",
                Preferences = ["terse", "weekly-digest"],
                RecentIntents = ["status", "digest"],
                Facts =
                [
                    new UserProfileFact
                    {
                        Key = "style",
                        Value = "terse",
                        Confidence = 0.7f,
                        SourceSessionIds = ["sess-new"]
                    }
                ]
            },
            SourceSessionIds = ["sess-1", "sess-2"],
            Confidence = 0.72f
        }, TestContext.Current.CancellationToken);

        using var request = new HttpRequestMessage(HttpMethod.Get, "/admin/learning/proposals/lp_detail_profile");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", harness.AuthToken);
        var response = await harness.Client.SendAsync(request);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var payload = await ReadJsonAsync(response);
        Assert.Equal("lp_detail_profile", payload.RootElement.GetProperty("proposal").GetProperty("id").GetString());
        Assert.Equal("Prefers terse updates.", payload.RootElement.GetProperty("baselineProfile").GetProperty("summary").GetString());
        Assert.Equal("Prefers terse updates.", payload.RootElement.GetProperty("currentProfile").GetProperty("summary").GetString());
        Assert.False(payload.RootElement.GetProperty("canRollback").GetBoolean());
        Assert.Equal(0.72f, payload.RootElement.GetProperty("provenance").GetProperty("confidence").GetSingle());

        var diff = payload.RootElement.GetProperty("profileDiff").EnumerateArray().ToArray();
        Assert.Contains(diff, entry => entry.GetProperty("path").GetString() == "summary" &&
                                       entry.GetProperty("before").GetString() == "Prefers terse updates." &&
                                       entry.GetProperty("after").GetString() == "Prefers terse updates and weekly summaries.");
        Assert.Contains(diff, entry => entry.GetProperty("path").GetString() == "preferences" &&
                                       entry.GetProperty("before").GetString()!.Contains("terse", StringComparison.Ordinal) &&
                                       entry.GetProperty("after").GetString()!.Contains("weekly-digest", StringComparison.Ordinal));
        Assert.Contains(diff, entry => entry.GetProperty("path").GetString() == "facts" &&
                                       entry.GetProperty("before").GetString()!.Contains("confidence:0.6", StringComparison.Ordinal) &&
                                       entry.GetProperty("after").GetString()!.Contains("confidence:0.7", StringComparison.Ordinal));
        var sourceSessions = payload.RootElement.GetProperty("provenance").GetProperty("sourceSessionIds").EnumerateArray().Select(static item => item.GetString()).OfType<string>().ToArray();
        Assert.Equal(["sess-1", "sess-2"], sourceSessions);
    }

    [Fact]
    public async Task FractalMemory_AdminEndpoints_RequireAuthAndUseStructuredProvider()
    {
        var structuredProvider = new AdminFakeStructuredMemoryProvider();
        await using var harness = await CreateHarnessAsync(
            nonLoopbackBind: true,
            configure: config =>
            {
                config.Memory.Fractal.Enabled = true;
                config.Memory.Fractal.AutoContextMode = "manual";
                config.Memory.Fractal.AllowWrites = false;
            },
            configureServices: (services, _) =>
                services.AddSingleton<IStructuredMemoryProvider>(structuredProvider));

        var anonymous = await harness.Client.GetAsync("/admin/memory/fractal/status");
        Assert.Equal(HttpStatusCode.Unauthorized, anonymous.StatusCode);

        using var statusRequest = new HttpRequestMessage(HttpMethod.Get, "/admin/memory/fractal/status");
        statusRequest.Headers.Authorization = new AuthenticationHeaderValue("Bearer", harness.AuthToken);
        var statusResponse = await harness.Client.SendAsync(statusRequest);
        Assert.Equal(HttpStatusCode.OK, statusResponse.StatusCode);
        using var statusPayload = await ReadJsonAsync(statusResponse);
        Assert.True(statusPayload.RootElement.GetProperty("enabled").GetBoolean());
        Assert.True(statusPayload.RootElement.GetProperty("available").GetBoolean());
        Assert.Equal("available_with_warnings", statusPayload.RootElement.GetProperty("status").GetString());
        Assert.Contains(statusPayload.RootElement.GetProperty("warnings").EnumerateArray(), warning =>
            warning.GetString()!.Contains("does not support Fractal Memory workflows", StringComparison.Ordinal));

        using var emptySearchRequest = new HttpRequestMessage(HttpMethod.Get, "/admin/memory/fractal/search?query=%20%20");
        emptySearchRequest.Headers.Authorization = new AuthenticationHeaderValue("Bearer", harness.AuthToken);
        var emptySearchResponse = await harness.Client.SendAsync(emptySearchRequest);
        Assert.Equal(HttpStatusCode.BadRequest, emptySearchResponse.StatusCode);

        using var searchRequest = new HttpRequestMessage(HttpMethod.Get, "/admin/memory/fractal/search?query=%20context%20&limit=999&scope=%20project%20");
        searchRequest.Headers.Authorization = new AuthenticationHeaderValue("Bearer", harness.AuthToken);
        var searchResponse = await harness.Client.SendAsync(searchRequest);
        Assert.Equal(HttpStatusCode.OK, searchResponse.StatusCode);
        using var searchPayload = await ReadJsonAsync(searchResponse);
        Assert.True(searchPayload.RootElement.GetProperty("success").GetBoolean());
        Assert.Equal("context", searchPayload.RootElement.GetProperty("query").GetString());
        Assert.Equal("project", searchPayload.RootElement.GetProperty("scope").GetString());
        Assert.Equal(50, structuredProvider.LastSearchLimit);
        Assert.Equal("projects/admin", Assert.Single(searchPayload.RootElement.GetProperty("items").EnumerateArray()).GetProperty("path").GetString());

        using var openRequest = new HttpRequestMessage(HttpMethod.Get, "/admin/memory/fractal/open?path=%20projects/admin%20&depth=99&view=bad-view");
        openRequest.Headers.Authorization = new AuthenticationHeaderValue("Bearer", harness.AuthToken);
        var openResponse = await harness.Client.SendAsync(openRequest);
        Assert.Equal(HttpStatusCode.OK, openResponse.StatusCode);
        using var openPayload = await ReadJsonAsync(openResponse);
        Assert.Equal("projects/admin", openPayload.RootElement.GetProperty("path").GetString());
        Assert.Equal(3, openPayload.RootElement.GetProperty("depth").GetInt32());
        Assert.Equal("index", openPayload.RootElement.GetProperty("view").GetString());

        using var recentRequest = new HttpRequestMessage(HttpMethod.Get, "/admin/memory/fractal/recent?days=0&limit=999&scope=%20workspace%20");
        recentRequest.Headers.Authorization = new AuthenticationHeaderValue("Bearer", harness.AuthToken);
        var recentResponse = await harness.Client.SendAsync(recentRequest);
        Assert.Equal(HttpStatusCode.OK, recentResponse.StatusCode);
        using var recentPayload = await ReadJsonAsync(recentResponse);
        Assert.Equal(1, recentPayload.RootElement.GetProperty("days").GetInt32());
        Assert.Equal("workspace", recentPayload.RootElement.GetProperty("scope").GetString());
        Assert.Equal(100, structuredProvider.LastRecentLimit);

        var (cookie, csrfToken) = await LoginAsync(harness.Client, harness.AuthToken);
        using var handoffRequest = new HttpRequestMessage(HttpMethod.Post, "/admin/memory/fractal/handoff")
        {
            Content = JsonContent("""{"path":"projects/admin"}""")
        };
        handoffRequest.Headers.Add("Cookie", cookie);
        handoffRequest.Headers.Add(BrowserSessionAuthService.CsrfHeaderName, csrfToken);
        var handoffResponse = await harness.Client.SendAsync(handoffRequest);
        Assert.Equal(HttpStatusCode.Forbidden, handoffResponse.StatusCode);
    }

    [Fact]
    public async Task LearningProposalRollback_ProfileUpdate_RestoresPreviousProfile()
    {
        await using var harness = await CreateHarnessAsync(nonLoopbackBind: true);
        var store = new FileFeatureStore(harness.StoragePath);
        var actorId = "slack:rollback-user";
        var beforeProfile = new UserProfile
        {
            ActorId = actorId,
            ChannelId = "slack",
            SenderId = "rollback-user",
            Summary = "Original profile",
            Tone = "friendly",
            Preferences = ["plain-text"]
        };
        var updatedProfile = new UserProfile
        {
            ActorId = actorId,
            ChannelId = "slack",
            SenderId = "rollback-user",
            Summary = "Updated profile",
            Tone = "friendly",
            Preferences = ["plain-text", "charts"]
        };

        await store.SaveProfileAsync(updatedProfile, TestContext.Current.CancellationToken);
        await store.SaveProposalAsync(new LearningProposal
        {
            Id = "lp_rollback_profile",
            Kind = LearningProposalKind.ProfileUpdate,
            Status = LearningProposalStatus.Approved,
            ActorId = actorId,
            Title = "Profile update suggestion",
            Summary = "Approved change.",
            ProfileUpdate = updatedProfile,
            AppliedProfileBefore = beforeProfile,
            SourceSessionIds = ["sess-rollback"],
            Confidence = 0.8f,
            ReviewedAtUtc = DateTimeOffset.UtcNow,
            ReviewNotes = "approved"
        }, TestContext.Current.CancellationToken);

        using var rollbackRequest = new HttpRequestMessage(HttpMethod.Post, "/admin/learning/proposals/lp_rollback_profile/rollback")
        {
            Content = JsonContent("""{"reason":"revert noisy preference"}""")
        };
        rollbackRequest.Headers.Authorization = new AuthenticationHeaderValue("Bearer", harness.AuthToken);
        var rollbackResponse = await harness.Client.SendAsync(rollbackRequest);

        Assert.Equal(HttpStatusCode.OK, rollbackResponse.StatusCode);
        using var rollbackPayload = await ReadJsonAsync(rollbackResponse);
        Assert.Equal("rolled_back", rollbackPayload.RootElement.GetProperty("status").GetString());
        Assert.True(rollbackPayload.RootElement.GetProperty("rolledBack").GetBoolean());
        Assert.Equal("revert noisy preference", rollbackPayload.RootElement.GetProperty("rollbackReason").GetString());

        using var profileRequest = new HttpRequestMessage(HttpMethod.Get, $"/admin/profiles/{Uri.EscapeDataString(actorId)}");
        profileRequest.Headers.Authorization = new AuthenticationHeaderValue("Bearer", harness.AuthToken);
        var profileResponse = await harness.Client.SendAsync(profileRequest);
        Assert.Equal(HttpStatusCode.OK, profileResponse.StatusCode);
        using var profilePayload = await ReadJsonAsync(profileResponse);
        Assert.Equal("Original profile", profilePayload.RootElement.GetProperty("profile").GetProperty("summary").GetString());
    }

    [Fact]
    public async Task LearningService_SkillDraftProposal_IncludesRiskWarningsAndSuppressesDuplicates()
    {
        var storagePath = Path.Join(Path.GetTempPath(), "openclaw-learning-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(storagePath);
        try
        {
            var store = new FileFeatureStore(storagePath);
            var service = new LearningService(
                new LearningConfig { SkillProposalThreshold = 2, AutomationProposalThreshold = 99 },
                store,
                store,
                store,
                new StaticSessionSearchStore([]),
                NullLogger<LearningService>.Instance);
            var session = new Session
            {
                Id = "sess-skill-risk",
                ChannelId = "web",
                SenderId = "operator",
                History =
                [
                    new ChatTurn { Role = "user", Content = "Patch the file and run the check." },
                    BuildAssistantToolTurn("shell", "apply_patch"),
                    BuildAssistantToolTurn("shell", "apply_patch")
                ]
            };

            await service.ObserveSessionAsync(session, TestContext.Current.CancellationToken);
            await service.ObserveSessionAsync(session, TestContext.Current.CancellationToken);

            var proposals = await store.ListProposalsAsync(LearningProposalStatus.Pending, LearningProposalKind.SkillDraft, TestContext.Current.CancellationToken);
            var proposal = Assert.Single(proposals);
            Assert.Equal("high", proposal.RiskLevel);
            Assert.Equal("warning", proposal.ValidationStatus);
            Assert.Equal(2, proposal.RepeatedCount);
            Assert.Equal(["shell", "apply_patch"], proposal.ToolSequence);
            Assert.Contains("shell", proposal.ToolNames, StringComparer.OrdinalIgnoreCase);
            Assert.Contains("apply_patch", proposal.ToolNames, StringComparer.OrdinalIgnoreCase);
            Assert.Equal(["sess-skill-risk"], proposal.SourceSessionIds);
            Assert.True(proposal.SourceTurnIds.Count >= 1);
            Assert.False(string.IsNullOrWhiteSpace(proposal.ProposalFingerprint));
            Assert.False(string.IsNullOrWhiteSpace(proposal.DraftPreview));
            Assert.Contains(proposal.ToolObservations, static item => item.IsMutating == true);
            Assert.Contains(proposal.ValidationWarnings, static warning => warning.Contains("mutating tools", StringComparison.OrdinalIgnoreCase));
            Assert.Contains(proposal.ValidationWarnings, static warning => warning.Contains("fallback template", StringComparison.OrdinalIgnoreCase));
        }
        finally
        {
            if (Directory.Exists(storagePath))
                Directory.Delete(storagePath, recursive: true);
        }
    }

    [Fact]
    public async Task LearningService_SkillDraftProposal_IgnoresRepeatedSingleToolWorkflow()
    {
        var storagePath = Path.Join(Path.GetTempPath(), "openclaw-learning-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(storagePath);
        try
        {
            var store = new FileFeatureStore(storagePath);
            var service = new LearningService(
                new LearningConfig { SkillProposalThreshold = 2, AutomationProposalThreshold = 99 },
                store,
                store,
                store,
                new StaticSessionSearchStore([]),
                NullLogger<LearningService>.Instance);
            var session = new Session
            {
                Id = "sess-single-tool-repeat",
                ChannelId = "web",
                SenderId = "operator",
                History =
                [
                    new ChatTurn { Role = "user", Content = "Check session history." },
                    BuildAssistantToolTurn("sessions_history", "sessions_history", "sessions_history"),
                    BuildAssistantToolTurn("sessions_history", "sessions_history", "sessions_history")
                ]
            };

            await service.ObserveSessionAsync(session, TestContext.Current.CancellationToken);

            var proposals = await store.ListProposalsAsync(LearningProposalStatus.Pending, LearningProposalKind.SkillDraft, TestContext.Current.CancellationToken);
            Assert.Empty(proposals);
        }
        finally
        {
            if (Directory.Exists(storagePath))
                Directory.Delete(storagePath, recursive: true);
        }
    }

    [Fact]
    public async Task LearningService_AutomationSuggestion_DuplicateUpdatesPendingProposal()
    {
        var storagePath = Path.Join(Path.GetTempPath(), "openclaw-learning-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(storagePath);
        try
        {
            var store = new FileFeatureStore(storagePath);
            var searchStore = new StaticSessionSearchStore(
            [
                new SessionSearchHit { SessionId = "sess-search-1", ChannelId = "web", SenderId = "operator", Role = "user", Snippet = "Send the daily review", Score = 0.9f },
                new SessionSearchHit { SessionId = "sess-search-2", ChannelId = "web", SenderId = "operator", Role = "user", Snippet = "Send the daily review", Score = 0.8f }
            ]);
            var service = new LearningService(
                new LearningConfig { SkillProposalThreshold = 99, AutomationProposalThreshold = 2 },
                store,
                store,
                store,
                searchStore,
                NullLogger<LearningService>.Instance);

            await service.ObserveSessionAsync(BuildUserSession("sess-auto-1", "Send the daily review"), TestContext.Current.CancellationToken);
            await service.ObserveSessionAsync(BuildUserSession("sess-auto-2", "Send the daily review"), TestContext.Current.CancellationToken);

            var proposals = await store.ListProposalsAsync(LearningProposalStatus.Pending, LearningProposalKind.AutomationSuggestion, TestContext.Current.CancellationToken);
            var proposal = Assert.Single(proposals);
            Assert.Equal("medium", proposal.RiskLevel);
            Assert.Equal("warning", proposal.ValidationStatus);
            Assert.True(proposal.Confidence >= 0.5f);
            Assert.Equal(3, proposal.RepeatedCount);
            Assert.Null(proposal.AutomationDraft);
            Assert.Equal(AutomationSuggestionQualityDecisions.LearningOnly, proposal.AutomationQuality!.Decision);
            Assert.NotNull(proposal.AutomationSuggestionPreview);
            Assert.Contains("sess-search-1", proposal.SourceSessionIds);
            Assert.Contains("sess-search-2", proposal.SourceSessionIds);
            Assert.Contains("sess-auto-1", proposal.SourceSessionIds);
            Assert.Contains("sess-auto-2", proposal.SourceSessionIds);
        }
        finally
        {
            if (Directory.Exists(storagePath))
                Directory.Delete(storagePath, recursive: true);
        }
    }

    [Fact]
    public void HarnessEvolutionProposal_RoundTrips_WithSourceGeneratedJson()
    {
        var proposal = new LearningProposal
        {
            Id = "lp_harness_roundtrip",
            Kind = LearningProposalKind.HarnessChange,
            Status = LearningProposalStatus.Pending,
            ActorId = "operator:harness",
            Title = "Harness change proposal",
            Summary = "Memory retrieval could be improved.",
            HarnessEvolution = new HarnessEvolutionProposal
            {
                Component = HarnessEvolutionComponents.Memory,
                FailureMode = "Memory retrieval missed repeated project notes.",
                ProposedChange = "Review memory retrieval ranking for project-scoped notes.",
                PredictedImprovement = "Improve retrieval precision for governed harness context.",
                InvariantsToPreserve = ["Do not include secrets", "Keep durable changes review-first"],
                FalsificationTests = ["harness regression: memory"],
                RollbackPlan = "Keep the existing retrieval policy.",
                SourceRuntimeEventIds = ["evt_1"],
                RelatedEvidenceBundleIds = ["ev_1"],
                RiskLevel = LearningProposalRiskLevels.Medium,
                Confidence = 0.7f,
                ProposalFingerprint = "fp_1",
                RegressionCategories = ["memory"]
            },
            RiskLevel = LearningProposalRiskLevels.Medium,
            Confidence = 0.7f
        };

        var json = JsonSerializer.Serialize(proposal, CoreJsonContext.Default.LearningProposal);
        var restored = JsonSerializer.Deserialize(json, CoreJsonContext.Default.LearningProposal);

        Assert.NotNull(restored);
        Assert.Equal(LearningProposalKind.HarnessChange, restored.Kind);
        Assert.Equal(HarnessEvolutionComponents.Memory, restored.HarnessEvolution?.Component);
        Assert.Equal("Review memory retrieval ranking for project-scoped notes.", restored.HarnessEvolution?.ProposedChange);
        Assert.Equal(["memory"], restored.HarnessEvolution?.RegressionCategories);
    }

    [Fact]
    public async Task LearningService_HarnessChangeProposal_AssignsRiskValidatesAndSuppressesDuplicates()
    {
        var storagePath = Path.Join(Path.GetTempPath(), "openclaw-learning-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(storagePath);
        try
        {
            var store = new FileFeatureStore(storagePath);
            var service = new LearningService(
                new LearningConfig { HarnessEvolutionEnabled = true },
                store,
                store,
                store,
                new StaticSessionSearchStore([]),
                NullLogger<LearningService>.Instance);

            var first = await service.CreateHarnessChangeProposalAsync(new HarnessEvolutionProposalCreateRequest
            {
                ActorId = "operator:harness",
                Component = HarnessEvolutionComponents.Memory,
                FailureMode = "Memory misses repeated project notes.",
                ProposedChange = "Tune project-scoped memory retrieval ranking.",
                PredictedImprovement = "Improve retrieval precision for governed context.",
                FalsificationTests = ["harness regression: memory"],
                SourceRuntimeEventIds = ["evt_1"]
            }, TestContext.Current.CancellationToken);
            var second = await service.CreateHarnessChangeProposalAsync(new HarnessEvolutionProposalCreateRequest
            {
                ActorId = "operator:harness",
                Component = HarnessEvolutionComponents.Memory,
                FailureMode = "Memory misses repeated project notes.",
                ProposedChange = "Tune project-scoped memory retrieval ranking.",
                PredictedImprovement = "Improve retrieval precision for governed context.",
                FalsificationTests = ["harness regression: memory"],
                SourceRuntimeEventIds = ["evt_2"],
                SourceSessionIds = ["sess_1", "sess_2"],
                RiskLevel = LearningProposalRiskLevels.High,
                RequiresRegression = false,
                RegressionCategories = ["harness"]
            }, TestContext.Current.CancellationToken);
            var third = await service.CreateHarnessChangeProposalAsync(new HarnessEvolutionProposalCreateRequest
            {
                ActorId = "operator:harness",
                Component = HarnessEvolutionComponents.Memory,
                FailureMode = "Memory misses repeated project notes.",
                ProposedChange = "Tune project-scoped memory retrieval ranking.",
                PredictedImprovement = "Improve retrieval precision for governed context.",
                FalsificationTests = ["harness regression: memory"],
                SourceRuntimeEventIds = ["evt_2"],
                SourceSessionIds = ["sess_1", "sess_2"],
                RiskLevel = LearningProposalRiskLevels.High,
                RequiresRegression = false,
                RegressionCategories = ["harness"]
            }, TestContext.Current.CancellationToken);
            var toolPolicy = await service.CreateHarnessChangeProposalAsync(new HarnessEvolutionProposalCreateRequest
            {
                Component = HarnessEvolutionComponents.Tools,
                FailureMode = "Tool failures recur for write actions.",
                ProposedChange = "Review write-tool governance policy.",
                PredictedImprovement = "Reduce repeated failed governed tool attempts.",
                FalsificationTests = ["harness regression: tools"],
                RollbackPlan = "Keep existing tool policy.",
                RegressionCategories = ["tools"]
            }, TestContext.Current.CancellationToken);
            var pulse = await service.CreateHarnessChangeProposalAsync(new HarnessEvolutionProposalCreateRequest
            {
                Component = HarnessEvolutionComponents.Pulse,
                FailureMode = "Pulse skips recur.",
                ProposedChange = "Review pulse scheduling thresholds.",
                PredictedImprovement = "Reduce repeated pulse skip warnings.",
                FalsificationTests = ["pulse schedule check"],
                RollbackPlan = "Keep existing pulse thresholds."
            }, TestContext.Current.CancellationToken);
            var unknown = await service.CreateHarnessChangeProposalAsync(new HarnessEvolutionProposalCreateRequest
            {
                Component = HarnessEvolutionComponents.Unknown,
                FailureMode = "Unknown harness signal recurs.",
                ProposedChange = "Review unknown harness signal classification.",
                PredictedImprovement = "Improve operator triage of unknown harness signals.",
                FalsificationTests = ["harness regression: harness"],
                RollbackPlan = "Keep existing classification.",
                RegressionCategories = ["harness"]
            }, TestContext.Current.CancellationToken);

            Assert.Equal(first.Id, second.Id);
            Assert.Equal(second.Id, third.Id);
            Assert.Equal(LearningProposalRiskLevels.High, second.RiskLevel);
            Assert.Equal(3, second.RepeatedCount);
            Assert.Equal(3, third.RepeatedCount);
            Assert.Contains("evt_1", second.HarnessEvolution!.SourceRuntimeEventIds);
            Assert.Contains("evt_2", second.HarnessEvolution.SourceRuntimeEventIds);
            Assert.Contains("sess_1", second.HarnessEvolution.SourceSessionIds);
            Assert.True(second.HarnessEvolution.RequiresRegression);
            Assert.Contains("harness", second.HarnessEvolution.RegressionCategories);
            Assert.Contains(second.ValidationWarnings, static warning => warning.Contains("rollback plan", StringComparison.OrdinalIgnoreCase));
            Assert.Equal(LearningProposalRiskLevels.High, toolPolicy.RiskLevel);
            Assert.Equal(LearningProposalRiskLevels.Low, pulse.RiskLevel);
            Assert.Equal(LearningProposalRiskLevels.High, unknown.RiskLevel);

            await Assert.ThrowsAsync<ArgumentException>(async () =>
                await service.CreateHarnessChangeProposalAsync(new HarnessEvolutionProposalCreateRequest
                {
                    Component = HarnessEvolutionComponents.Security,
                    FailureMode = "Security policy needs review.",
                    ProposedChange = "Allow public bind without hardening.",
                    PredictedImprovement = "Make access easier.",
                    FalsificationTests = ["harness regression: security"],
                    RollbackPlan = "Restore current security policy.",
                    IsAutoApplicable = true,
                    RegressionCategories = ["security"]
                }, TestContext.Current.CancellationToken).AsTask());

            var proposals = await store.ListProposalsAsync(null, LearningProposalKind.HarnessChange, TestContext.Current.CancellationToken);
            Assert.Equal(4, proposals.Count);
        }
        finally
        {
            if (Directory.Exists(storagePath))
                Directory.Delete(storagePath, recursive: true);
        }
    }

    [Fact]
    public async Task LearningService_HarnessChangeDetection_IsExplicitAndThresholded()
    {
        var storagePath = Path.Join(Path.GetTempPath(), "openclaw-learning-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(storagePath);
        try
        {
            var store = new FileFeatureStore(storagePath);
            var service = new LearningService(
                new LearningConfig { HarnessEvolutionEnabled = true, HarnessEvolutionProposalThreshold = 3 },
                store,
                store,
                store,
                new StaticSessionSearchStore([]),
                NullLogger<LearningService>.Instance);
            var runtimeEvents = new RuntimeEventStore(storagePath, NullLogger<RuntimeEventStore>.Instance);
            for (var i = 0; i < 3; i++)
            {
                runtimeEvents.Append(new RuntimeEventEntry
                {
                    Id = $"evt_tool_{i}",
                    TimestampUtc = DateTimeOffset.UtcNow.AddMinutes(-i),
                    SessionId = $"sess_{i}",
                    Component = "tools",
                    Action = "failed",
                    Severity = "warning",
                    Summary = "Tool write failed under supervised policy."
                });
            }
            runtimeEvents.Append(new RuntimeEventEntry
            {
                Id = "evt_single",
                TimestampUtc = DateTimeOffset.UtcNow,
                Component = "memory",
                Action = "miss",
                Severity = "warning",
                Summary = "Single memory miss."
            });

            var response = await service.DetectHarnessChangeProposalsAsync(
                runtimeEvents,
                new HarnessEvolutionDetectionRequest { Threshold = 3 },
                TestContext.Current.CancellationToken);

            var proposal = Assert.Single(response.Proposals);
            Assert.Equal(2, response.GroupsEvaluated);
            Assert.Equal(1, response.GroupsMeetingThreshold);
            Assert.Equal(HarnessEvolutionComponents.Tools, proposal.HarnessEvolution?.Component);
            Assert.Equal(3, proposal.HarnessEvolution?.SourceRuntimeEventIds.Count);
        }
        finally
        {
            if (Directory.Exists(storagePath))
                Directory.Delete(storagePath, recursive: true);
        }
    }

    [Fact]
    public async Task LearningService_HarnessEvolutionDisabled_RejectsCreationAndDetection()
    {
        var storagePath = Path.Join(Path.GetTempPath(), "openclaw-learning-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(storagePath);
        try
        {
            var store = new FileFeatureStore(storagePath);
            var service = new LearningService(
                new LearningConfig { HarnessEvolutionEnabled = false },
                store,
                store,
                store,
                new StaticSessionSearchStore([]),
                NullLogger<LearningService>.Instance);
            var runtimeEvents = new RuntimeEventStore(storagePath, NullLogger<RuntimeEventStore>.Instance);

            await Assert.ThrowsAsync<InvalidOperationException>(async () =>
                await service.CreateHarnessChangeProposalAsync(new HarnessEvolutionProposalCreateRequest
                {
                    Component = HarnessEvolutionComponents.Memory,
                    FailureMode = "Memory misses repeated project notes.",
                    ProposedChange = "Tune project-scoped memory retrieval ranking."
                }, TestContext.Current.CancellationToken).AsTask());
            await Assert.ThrowsAsync<InvalidOperationException>(async () =>
                await service.DetectHarnessChangeProposalsAsync(runtimeEvents, null, TestContext.Current.CancellationToken).AsTask());
        }
        finally
        {
            if (Directory.Exists(storagePath))
                Directory.Delete(storagePath, recursive: true);
        }
    }

    [Theory]
    [InlineData("{\"candidate\":{\"edits\":[{\"recall\":{\"maxNotes\":3,\"maxNotes\":4}}]}}")]
    [InlineData("{\"candidate\":{\"edits\":[{\"recall\":{\"maxNotes\":3,\"enabled\":true}}]}}")]
    public async Task CreateHarnessChange_WhenCandidateJsonIsAmbiguousOrUnsupported_ShouldRejectWithoutSaving(string json)
    {
        await using var harness = await CreateHarnessAsync(nonLoopbackBind: true, config => config.Learning.HarnessEvolutionEnabled = true);
        using var request = new HttpRequestMessage(HttpMethod.Post, "/admin/learning/proposals/harness-change") { Content = JsonContent(json) };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", harness.AuthToken);
        using var response = await harness.Client.SendAsync(request, TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        using var payload = await ReadJsonAsync(response);
        Assert.Contains("malformed or contains unsupported candidate fields", payload.RootElement.GetProperty("error").GetString());
        var store = new FileFeatureStore(harness.StoragePath);
        Assert.Empty(await store.ListProposalsAsync(null, LearningProposalKind.HarnessChange, TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task CreateHarnessChange_WhenOptionalListsAreOmitted_ShouldValidateCandidate()
    {
        await using var harness = await CreateHarnessAsync(nonLoopbackBind: true, config => config.Learning.HarnessEvolutionEnabled = true);
        using var request = new HttpRequestMessage(HttpMethod.Post, "/admin/learning/proposals/harness-change")
        {
            Content = JsonContent("""{"component":"memory","proposedChange":"Reduce recall limits.","candidate":{}}""")
        };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", harness.AuthToken);
        using var response = await harness.Client.SendAsync(request, TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        using var payload = await ReadJsonAsync(response);
        Assert.Contains("A valid harness snapshot ID is required", payload.RootElement.GetProperty("error").GetString());
    }

    [Fact]
    public async Task HarnessComparison_WhenOperatorPostsSignedReport_ShouldReturnLinkedEvidence()
    {
        var ct = TestContext.Current.CancellationToken;
        var experiment = HarnessComparisonTests.CreateRecallExperiment();
        var snapshot = experiment.Baseline.Snapshot;
        var snapshots = Substitute.For<IHarnessSnapshotStore>();
        snapshots.GetAsync(snapshot.Id, Arg.Any<CancellationToken>()).Returns(new ValueTask<HarnessSnapshot?>(snapshot));
        using var key = System.Security.Cryptography.ECDsa.Create(System.Security.Cryptography.ECCurve.NamedCurves.nistP256);
        await using var harness = await CreateHarnessAsync(true, config =>
        {
            config.Learning.HarnessEvolutionEnabled = true;
            config.Learning.HarnessCandidateEvaluation = HarnessExperiment.Manifest(experiment.Spec);
            config.Learning.HarnessEvaluatorPublicKey = Convert.ToBase64String(key.ExportSubjectPublicKeyInfo());
            config.Memory.Recall = experiment.Baseline.Recall;
        }, configureServices: (services, _) => services.AddSingleton(snapshots));
        harness.Runtime.AgentRuntime.CurrentHarnessSnapshotId.Returns(snapshot.Id);
        await new FileFeatureStore(harness.StoragePath).SaveProposalAsync(experiment.Proposal, ct);
        var report = await HarnessComparisonRunner.RunAsync(experiment, ct: ct);
        var signed = HarnessComparison.Seal(report, key);
        var payload = JsonSerializer.Serialize(signed, CoreJsonContext.Default.HarnessComparisonEnvelope);
        using var request = new HttpRequestMessage(HttpMethod.Post, $"/admin/learning/proposals/{experiment.Proposal.Id}/comparisons")
        {
            Content = JsonContent(payload)
        };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", harness.AuthToken);
        using var response = await harness.Client.SendAsync(request, ct);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var evidence = await ReadJsonAsync(response);
        Assert.Equal(experiment.Proposal.Id, evidence.RootElement.GetProperty("learningProposalId").GetString());
        Assert.Equal("evb_" + signed.Digest, evidence.RootElement.GetProperty("id").GetString());
    }

    [Fact]
    public async Task HarnessComparison_WhenUnauthenticatedOrUntrusted_ShouldRejectImport()
    {
        await using var harness = await CreateHarnessAsync(nonLoopbackBind: true, config => config.Learning.HarnessEvolutionEnabled = true);
        const string path = "/admin/learning/proposals/lp_test/comparisons";
        var ct = TestContext.Current.CancellationToken;
        using var unauthenticated = await harness.Client.PostAsync(path, JsonContent("{}"), ct);
        Assert.Equal(HttpStatusCode.Unauthorized, unauthenticated.StatusCode);
        using var request = new HttpRequestMessage(HttpMethod.Post, path) { Content = JsonContent("""{"digest":"x","digest":"y"}""") };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", harness.AuthToken);
        using var response = await harness.Client.SendAsync(request, ct);
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        var audit = Assert.Single(harness.Runtime.Operations.OperatorAudit.Query(new OperatorAuditQuery
        {
            ActionType = "harness_comparison_import"
        }));
        Assert.False(audit.Success);
        Assert.Equal("lp_test", audit.TargetId);
    }

    [Theory]
    [InlineData("apply")]
    [InlineData("rollback")]
    public async Task HarnessDeployment_WhenUsingBrowserSession_ShouldRequireAuthCsrfAndOptIn(string operation)
    {
        await using var harness = await CreateHarnessAsync(nonLoopbackBind: true);
        var (cookie, csrfToken) = await LoginAsync(harness.Client, harness.AuthToken);
        var store = new FileFeatureStore(harness.StoragePath);
        await store.SaveProposalAsync(new LearningProposal
        {
            Id = "lp_deploy", Kind = LearningProposalKind.HarnessChange, Status = LearningProposalStatus.Approved
        }, TestContext.Current.CancellationToken);
        var path = $"/admin/learning/proposals/lp_deploy/{operation}";
        using var anonymous = await harness.Client.PostAsync(path, JsonContent("{}"), TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.Unauthorized, anonymous.StatusCode);
        using var missing = new HttpRequestMessage(HttpMethod.Post, path) { Content = JsonContent("{}") };
        missing.Headers.Add("Cookie", cookie);
        using var forbidden = await harness.Client.SendAsync(missing, TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.Unauthorized, forbidden.StatusCode);
        using var request = new HttpRequestMessage(HttpMethod.Post, path) { Content = JsonContent("{}") };
        request.Headers.Add("Cookie", cookie);
        request.Headers.Add(BrowserSessionAuthService.CsrfHeaderName, csrfToken);
        using var disabled = await harness.Client.SendAsync(request, TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.BadRequest, disabled.StatusCode);
        Assert.Contains("disabled", await disabled.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
    }

    [Theory]
    [InlineData("lp_lost", HttpStatusCode.OK)]
    [InlineData("lp_unknown", HttpStatusCode.NotFound)]
    public async Task HarnessDeployment_WhenProposalFileIsLost_ShouldCancelOnlyJournaledVersion(string id, HttpStatusCode expected)
    {
        await using var harness = await CreateHarnessAsync(nonLoopbackBind: true, config =>
        {
            config.Learning.HarnessEvolutionEnabled = true;
            config.Learning.HarnessIdentityEnabled = true;
            config.Learning.HarnessApplyEnabled = true;
        }, configureServices: (services, config) => services.AddSingleton(sp =>
        {
            var root = config.Memory.StoragePath;
            var store = new FileFeatureStore(root);
            var events = sp.GetRequiredService<RuntimeEventStore>();
            return new HarnessDeploymentService(config,
                new LearningService(config.Learning, store, store, store, new StaticSessionSearchStore([]),
                    NullLogger<LearningService>.Instance),
                new HarnessCandidateValidationService(config, sp.GetRequiredService<IMemoryStore>()),
                new EvidenceBundleService(new FileEvidenceBundleStore(root), events, NullLogger<EvidenceBundleService>.Instance),
                new GovernanceLedgerService(new FileGovernanceLedgerStore(root), events, null,
                    NullLogger<GovernanceLedgerService>.Instance));
        }));
        const string after = "---\nname: concise\ndescription: Brief answers\n---\nRespond in one sentence.";
        var journal = new HarnessDeploymentJournal(harness.StoragePath);
        using (journal.Lock())
        {
            journal.Commit(new HarnessVersion("lp_lost", new HarnessApplication(HarnessApplicationStates.Staged,
                new HarnessApplyRequest("base", "candidate", "evaluation"), DateTimeOffset.UtcNow, "gov_apply",
                HarnessDeploymentJournal.Digest(null), HarnessDeploymentJournal.Digest(after)), null, after));
        }

        using var request = new HttpRequestMessage(HttpMethod.Post, $"/admin/learning/proposals/{id}/rollback")
        {
            Content = JsonContent("{}")
        };
        var (cookie, csrfToken) = await LoginAsync(harness.Client, harness.AuthToken);
        request.Headers.Add("Cookie", cookie);
        request.Headers.Add(BrowserSessionAuthService.CsrfHeaderName, csrfToken);
        using var response = await harness.Client.SendAsync(request, TestContext.Current.CancellationToken);

        Assert.Equal(expected, response.StatusCode);
        using (journal.Lock())
            Assert.Equal(id == "lp_lost" ? HarnessApplicationStates.RolledBack : HarnessApplicationStates.Staged,
                Assert.Single(journal.Read()).Application.State);
    }

    [Fact]
    public async Task LearningProposalHarnessChange_AdminCreateFilterApproveRejectAndGovernanceLink()
    {
        await using var harness = await CreateHarnessAsync(nonLoopbackBind: true, config => config.Learning.HarnessEvolutionEnabled = true);
        var (cookie, csrfToken) = await LoginAsync(harness.Client, harness.AuthToken);
        var createJson = JsonSerializer.Serialize(new HarnessEvolutionProposalCreateRequest
        {
            Component = HarnessEvolutionComponents.Approvals,
            FailureMode = "Operators repeatedly deny the same low-value tool action.",
            ProposedChange = "Review approval policy guidance for repeated denied tool actions.",
            PredictedImprovement = "Improve governance triage while keeping approval decisions review-first.",
            InvariantsToPreserve = ["Do not bypass approval"],
            FalsificationTests = ["harness regression: approvals"],
            RollbackPlan = "Keep the existing approval policy.",
            RelatedEvidenceBundleIds = ["ev_admin"],
            RegressionCategories = ["approvals"]
        }, CoreJsonContext.Default.HarnessEvolutionProposalCreateRequest);

        using var createRequest = new HttpRequestMessage(HttpMethod.Post, "/admin/learning/proposals/harness-change")
        {
            Content = JsonContent(createJson)
        };
        createRequest.Headers.Add("Cookie", cookie);
        createRequest.Headers.Add(BrowserSessionAuthService.CsrfHeaderName, csrfToken);
        var createResponse = await harness.Client.SendAsync(createRequest);
        Assert.Equal(HttpStatusCode.OK, createResponse.StatusCode);
        using var createPayload = await ReadJsonAsync(createResponse);
        var proposalId = createPayload.RootElement.GetProperty("id").GetString();
        Assert.False(string.IsNullOrWhiteSpace(proposalId));
        Assert.Equal(LearningProposalKind.HarnessChange, createPayload.RootElement.GetProperty("kind").GetString());
        Assert.Equal(LearningProposalRiskLevels.High, createPayload.RootElement.GetProperty("riskLevel").GetString());
        Assert.False(createPayload.RootElement.GetProperty("harnessEvolution").TryGetProperty("candidate", out _));

        using var candidateRequest = new HttpRequestMessage(HttpMethod.Get, $"/admin/learning/proposals/{proposalId}/candidate-validation");
        candidateRequest.Headers.Authorization = new AuthenticationHeaderValue("Bearer", harness.AuthToken);
        using var candidateResponse = await harness.Client.SendAsync(candidateRequest, TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.NotFound, candidateResponse.StatusCode);

        using var listRequest = new HttpRequestMessage(HttpMethod.Get, "/admin/learning/proposals?kind=harness_change&component=approvals&risk=high");
        listRequest.Headers.Authorization = new AuthenticationHeaderValue("Bearer", harness.AuthToken);
        var listResponse = await harness.Client.SendAsync(listRequest);
        Assert.Equal(HttpStatusCode.OK, listResponse.StatusCode);
        using var listPayload = await ReadJsonAsync(listResponse);
        var item = Assert.Single(listPayload.RootElement.GetProperty("items").EnumerateArray());
        Assert.Equal(proposalId, item.GetProperty("id").GetString());

        using var approveRequest = new HttpRequestMessage(HttpMethod.Post, $"/admin/learning/proposals/{proposalId}/approve")
        {
            Content = JsonContent("{}")
        };
        approveRequest.Headers.Add("Cookie", cookie);
        approveRequest.Headers.Add(BrowserSessionAuthService.CsrfHeaderName, csrfToken);
        var approveResponse = await harness.Client.SendAsync(approveRequest);
        Assert.Equal(HttpStatusCode.OK, approveResponse.StatusCode);
        using var approvePayload = await ReadJsonAsync(approveResponse);
        Assert.Equal(LearningProposalStatus.Approved, approvePayload.RootElement.GetProperty("status").GetString());
        Assert.Equal("approved; manual application required", approvePayload.RootElement.GetProperty("reviewNotes").GetString());
        Assert.NotEmpty(approvePayload.RootElement.GetProperty("harnessEvolution").GetProperty("relatedGovernanceLedgerIds").EnumerateArray());

        var automations = await new FileFeatureStore(harness.StoragePath).ListAutomationsAsync(TestContext.Current.CancellationToken);
        Assert.Empty(automations);

        var ledger = await CreateGovernanceLedgerService(harness).ListAsync(new GovernanceLedgerListQuery
        {
            Decision = GovernanceDecisions.Approved,
            Limit = 10
        }, TestContext.Current.CancellationToken);
        Assert.Contains(ledger, entry => entry.LearningProposalId == proposalId && entry.Source == GovernanceLedgerSources.LearningProposal);

        var rejectJson = JsonSerializer.Serialize(new HarnessEvolutionProposalCreateRequest
        {
            Component = HarnessEvolutionComponents.Pulse,
            FailureMode = "Pulse skip warnings repeat.",
            ProposedChange = "Review pulse skip threshold.",
            PredictedImprovement = "Reduce repeated skip warnings.",
            FalsificationTests = ["pulse threshold check"],
            RollbackPlan = "Keep current pulse threshold."
        }, CoreJsonContext.Default.HarnessEvolutionProposalCreateRequest);
        using var rejectCreateRequest = new HttpRequestMessage(HttpMethod.Post, "/admin/learning/proposals/harness-change")
        {
            Content = JsonContent(rejectJson)
        };
        rejectCreateRequest.Headers.Add("Cookie", cookie);
        rejectCreateRequest.Headers.Add(BrowserSessionAuthService.CsrfHeaderName, csrfToken);
        var rejectCreateResponse = await harness.Client.SendAsync(rejectCreateRequest);
        Assert.Equal(HttpStatusCode.OK, rejectCreateResponse.StatusCode);
        using var rejectCreatePayload = await ReadJsonAsync(rejectCreateResponse);
        var rejectProposalId = rejectCreatePayload.RootElement.GetProperty("id").GetString();

        using var rejectRequest = new HttpRequestMessage(HttpMethod.Post, $"/admin/learning/proposals/{rejectProposalId}/reject")
        {
            Content = JsonContent("""{"reason":"not useful"}""")
        };
        rejectRequest.Headers.Add("Cookie", cookie);
        rejectRequest.Headers.Add(BrowserSessionAuthService.CsrfHeaderName, csrfToken);
        var rejectResponse = await harness.Client.SendAsync(rejectRequest);
        Assert.Equal(HttpStatusCode.OK, rejectResponse.StatusCode);
        using var rejectPayload = await ReadJsonAsync(rejectResponse);
        Assert.Equal(LearningProposalStatus.Rejected, rejectPayload.RootElement.GetProperty("status").GetString());
        Assert.NotEmpty(rejectPayload.RootElement.GetProperty("harnessEvolution").GetProperty("relatedGovernanceLedgerIds").EnumerateArray());
    }

    [Fact]
    public async Task LearningService_AutomationSuggestion_ConversationReviewCreatesRefinedDisabledDraft()
    {
        var storagePath = Path.Join(Path.GetTempPath(), "openclaw-learning-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(storagePath);
        try
        {
            var store = new FileFeatureStore(storagePath);
            var searchStore = new StaticSessionSearchStore(
            [
                new SessionSearchHit { SessionId = "sess-search-review-1", ChannelId = "web", SenderId = "operator", Role = "user", Snippet = "比较当前的会话内容，做一个整体的评估", Score = 0.9f },
                new SessionSearchHit { SessionId = "sess-search-review-2", ChannelId = "web", SenderId = "operator", Role = "user", Snippet = "比较当前的会话内容，做一个整体的评估", Score = 0.8f }
            ]);
            var service = new LearningService(
                new LearningConfig { SkillProposalThreshold = 99, AutomationProposalThreshold = 2 },
                store,
                store,
                store,
                searchStore,
                NullLogger<LearningService>.Instance);

            await service.ObserveSessionAsync(BuildUserSession("sess-auto-review", "比较当前的会话内容，做一个整体的评估"), TestContext.Current.CancellationToken);

            var proposals = await store.ListProposalsAsync(LearningProposalStatus.Pending, LearningProposalKind.AutomationSuggestion, TestContext.Current.CancellationToken);
            var proposal = Assert.Single(proposals);
            Assert.NotNull(proposal.AutomationDraft);
            Assert.False(proposal.AutomationDraft.Enabled);
            Assert.True(proposal.AutomationDraft.IsDraft);
            Assert.Equal("learning", proposal.AutomationDraft.Source);
            Assert.Equal(proposal.Id, proposal.AutomationDraft.CreatedByLearningProposalId);
            Assert.Contains("past 24 hours", proposal.AutomationDraft.Prompt, StringComparison.Ordinal);
            Assert.Equal(AutomationSuggestionQualityDecisions.ReadyDraft, proposal.AutomationQuality!.Decision);
            Assert.Contains("past 24 hours", proposal.AutomationSuggestionPreview!.RefinedPrompt, StringComparison.Ordinal);
        }
        finally
        {
            if (Directory.Exists(storagePath))
                Directory.Delete(storagePath, recursive: true);
        }
    }

    [Fact]
    public async Task LearningService_AutomationSuggestion_WhenCronUnavailable_StaysLearningOnly()
    {
        var storagePath = Path.Join(Path.GetTempPath(), "openclaw-learning-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(storagePath);
        try
        {
            var store = new FileFeatureStore(storagePath);
            var searchStore = new StaticSessionSearchStore(
            [
                new SessionSearchHit { SessionId = "sess-search-no-cron-1", ChannelId = "web", SenderId = "operator", Role = "user", Snippet = "比较当前的会话内容，做一个整体的评估", Score = 0.9f },
                new SessionSearchHit { SessionId = "sess-search-no-cron-2", ChannelId = "web", SenderId = "operator", Role = "user", Snippet = "比较当前的会话内容，做一个整体的评估", Score = 0.8f }
            ]);
            var service = new LearningService(
                new LearningConfig { SkillProposalThreshold = 99, AutomationProposalThreshold = 2 },
                store,
                store,
                store,
                searchStore,
                NullLogger<LearningService>.Instance,
                providerRegistry: null,
                runtimeHolder: null,
                deliveryChannelIds: ["websocket", "email"]);

            await service.ObserveSessionAsync(BuildUserSession("sess-auto-no-cron", "比较当前的会话内容，做一个整体的评估"), TestContext.Current.CancellationToken);

            var proposals = await store.ListProposalsAsync(LearningProposalStatus.Pending, LearningProposalKind.AutomationSuggestion, TestContext.Current.CancellationToken);
            var proposal = Assert.Single(proposals);
            Assert.Null(proposal.AutomationDraft);
            Assert.Equal(AutomationSuggestionQualityDecisions.LearningOnly, proposal.AutomationQuality!.Decision);
            Assert.Contains(proposal.AutomationQuality.BlockingIssues, static issue => issue.Contains("Delivery channel does not exist", StringComparison.Ordinal));
        }
        finally
        {
            if (Directory.Exists(storagePath))
                Directory.Delete(storagePath, recursive: true);
        }
    }

    [Fact]
    public void AutomationSuggestionRefinerAndPreviewBuilder_ConversationReview_AddStableDraftAndExplanation()
    {
        var originalPrompt = "比较当前的会话内容，做一个整体的评估";
        var intent = new AutomationSuggestionIntent
        {
            Intent = "daily_conversation_review",
            TargetObject = "recent_conversations",
            ExpectedOutcome = "actionable_followup_list",
            CadenceHint = "daily",
            TriggerEvidence = [originalPrompt],
            Ambiguities = ["Current conversation has no stable meaning in a scheduled task."]
        };
        var refiner = new AutomationSuggestionRefiner();
        var candidate = refiner.Refine(originalPrompt, intent);
        var quality = new AutomationSuggestionQualityGate().Evaluate(
            candidate,
            intent,
            [],
            new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "cron" });
        var preview = new AutomationSuggestionPreviewBuilder().Build(originalPrompt, candidate, intent, quality);

        Assert.Equal("Daily conversation follow-up review", candidate.Name);
        Assert.False(candidate.Enabled);
        Assert.True(candidate.IsDraft);
        Assert.Contains("past 24 hours", candidate.Prompt, StringComparison.Ordinal);
        Assert.Contains("Output only", candidate.Prompt, StringComparison.Ordinal);
        Assert.Equal(AutomationSuggestionQualityDecisions.ReadyDraft, quality.Decision);
        Assert.Equal(originalPrompt, preview.OriginalPrompt);
        Assert.Equal(candidate.Prompt, preview.RefinedPrompt);
        Assert.Contains("unfinishedItems", preview.ExpectedOutputSections);
        Assert.Contains(preview.Warnings, static warning => warning.Contains("past 24 hours", StringComparison.Ordinal));
    }

    [Fact]
    public void AutomationSuggestionQualityGate_VaguePrompt_StaysLearningOnlyWithBlockingIssues()
    {
        var gate = new AutomationSuggestionQualityGate();
        var result = gate.Evaluate(
            new AutomationDefinition
            {
                Id = "suggested:vague",
                Name = "比较当前的会话内容，做一个整体的评估",
                Enabled = false,
                Schedule = "@daily",
                Prompt = "比较当前的会话内容，做一个整体的评估",
                DeliveryChannelId = "cron",
                IsDraft = true,
                Source = "learning"
            },
            new AutomationSuggestionIntent
            {
                Intent = "daily_conversation_review",
                TargetObject = "recent_conversations",
                ExpectedOutcome = "actionable_followup_list",
                CadenceHint = "daily"
            },
            [],
            new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "cron" });

        Assert.Equal(AutomationSuggestionQualityDecisions.LearningOnly, result.Decision);
        Assert.Contains(result.BlockingIssues, static issue => issue.Contains("Name and prompt", StringComparison.Ordinal));
        Assert.Contains(result.BlockingIssues, static issue => issue.Contains("stable input range", StringComparison.Ordinal));
        Assert.Contains(result.BlockingIssues, static issue => issue.Contains("expected output", StringComparison.Ordinal));
    }

    [Fact]
    public void AutomationSuggestionQualityGate_RefinedConversationReview_IsReadyDraft()
    {
        var gate = new AutomationSuggestionQualityGate();
        var result = gate.Evaluate(
            new AutomationDefinition
            {
                Id = "suggested:refined",
                Name = "Daily conversation follow-up review",
                Enabled = false,
                Schedule = "@daily",
                Prompt = "Every day, review conversations from the past 24 hours. Output only: 1) unfinished items; 2) preferences the user explicitly asked to remember; 3) risks that need follow-up; 4) recommended next actions. If there is nothing worth following up on, output that there are no follow-up items today.",
                DeliveryChannelId = "cron",
                IsDraft = true,
                Source = "learning"
            },
            new AutomationSuggestionIntent
            {
                Intent = "daily_conversation_review",
                TargetObject = "recent_conversations",
                ExpectedOutcome = "actionable_followup_list",
                CadenceHint = "daily"
            },
            [],
            new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "cron" });

        Assert.Equal(AutomationSuggestionQualityDecisions.ReadyDraft, result.Decision);
        Assert.True(result.Score >= 85);
        Assert.Empty(result.BlockingIssues);
    }

    [Fact]
    public void AutomationSuggestionIntentExtractor_ConversationReviewPrompt_KeepsAmbiguitiesAndEvidence()
    {
        var extractor = new AutomationSuggestionIntentExtractor();
        var intent = extractor.Extract(
            "比较当前的会话内容，做一个整体的评估",
            [
                new SessionSearchHit
                {
                    SessionId = "sess-search-1",
                    ChannelId = "web",
                    SenderId = "operator",
                    Role = "user",
                    Snippet = "比较当前的会话内容，做一个整体的评估",
                    Score = 0.9f
                }
            ]);

        Assert.Equal("daily_conversation_review", intent.Intent);
        Assert.Equal("recent_conversations", intent.TargetObject);
        Assert.Equal("actionable_followup_list", intent.ExpectedOutcome);
        Assert.Equal("daily", intent.CadenceHint);
        Assert.Contains("比较当前的会话内容，做一个整体的评估", intent.TriggerEvidence);
        Assert.Contains(intent.Ambiguities, static ambiguity => ambiguity.Contains("input range", StringComparison.Ordinal));
        Assert.Contains(intent.Ambiguities, static ambiguity => ambiguity.Contains("comparison baseline", StringComparison.Ordinal));
        Assert.Contains(intent.Ambiguities, static ambiguity => ambiguity.Contains("output format", StringComparison.Ordinal));
    }

    [Fact]
    public async Task LearningProposal_AutomationQualityMetadata_RoundTripsThroughFileStore()
    {
        var storagePath = Path.Join(Path.GetTempPath(), "openclaw-learning-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(storagePath);
        try
        {
            var store = new FileFeatureStore(storagePath);
            var proposal = new LearningProposal
            {
                Id = "lp_quality_roundtrip",
                Kind = LearningProposalKind.AutomationSuggestion,
                Status = LearningProposalStatus.Pending,
                Title = "Daily conversation follow-up review",
                Summary = "Automation suggestion passed the quality gate.",
                AutomationIntent = new AutomationSuggestionIntent
                {
                    Intent = "daily_conversation_review",
                    TargetObject = "recent_conversations",
                    ExpectedOutcome = "actionable_followup_list",
                    CadenceHint = "daily",
                    TriggerEvidence = ["User repeatedly requested a conversation review."],
                    Ambiguities = ["The original prompt's current conversation scope is unstable."]
                },
                AutomationQuality = new AutomationSuggestionQualityResult
                {
                    Score = 88,
                    Decision = AutomationSuggestionQualityDecisions.ReadyDraft,
                    Dimensions =
                    [
                        new AutomationSuggestionQualityDimension
                        {
                            Name = "input_scope",
                            Score = 90,
                            Reason = "The prompt is scoped to the past 24 hours."
                        }
                    ],
                    Warnings = ["原始提示已被精炼。"]
                },
                AutomationSuggestionPreview = new LearningAutomationSuggestionPreview
                {
                    WhySuggested = "User repeatedly requested a conversation review.",
                    OriginalPrompt = "比较当前的会话内容，做一个整体的评估",
                    RefinedPrompt = "Every day, review conversations from the past 24 hours.",
                    QualityScore = 88,
                    QualityDecision = AutomationSuggestionQualityDecisions.ReadyDraft,
                    Warnings = ["The current conversation scope was replaced with the past 24 hours."],
                    ExpectedOutputSections = ["unfinishedItems", "risks", "nextActions"]
                },
                FeedbackEvents =
                [
                    new LearningProposalFeedbackEvent
                    {
                        Action = LearningProposalFeedbackActions.AcceptedWithoutEdits,
                        ChangedFields = [],
                        BeforeQualityScore = 88,
                        AfterQualityScore = 88,
                        Summary = "User accepted the proposal without edits.",
                        CreatedAtUtc = DateTimeOffset.Parse("2026-05-23T00:00:00Z")
                    }
                ]
            };

            await store.SaveProposalAsync(proposal, TestContext.Current.CancellationToken);

            var loaded = await store.GetProposalAsync("lp_quality_roundtrip", TestContext.Current.CancellationToken);
            Assert.NotNull(loaded);
            Assert.Equal("daily_conversation_review", loaded.AutomationIntent!.Intent);
            Assert.Equal(88, loaded.AutomationQuality!.Score);
            Assert.Equal(AutomationSuggestionQualityDecisions.ReadyDraft, loaded.AutomationQuality.Decision);
            Assert.Equal("Every day, review conversations from the past 24 hours.", loaded.AutomationSuggestionPreview!.RefinedPrompt);
            Assert.Single(loaded.FeedbackEvents);
            Assert.Equal(LearningProposalFeedbackActions.AcceptedWithoutEdits, loaded.FeedbackEvents[0].Action);
        }
        finally
        {
            if (Directory.Exists(storagePath))
                Directory.Delete(storagePath, recursive: true);
        }
    }

    [Fact]
    public void LearningFeedbackRecorder_CopyWithFeedback_PreservesMetadataAndHarnessEvolution()
    {
        var createdAt = DateTimeOffset.UtcNow.AddDays(-2);
        var proposal = new LearningProposal
        {
            Id = "lp_feedback_copy",
            Kind = LearningProposalKind.HarnessChange,
            Status = LearningProposalStatus.Pending,
            Title = "Harness proposal",
            Summary = "Preserve fields during feedback copy.",
            Metadata = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["source"] = "unit-test"
            },
            HarnessEvolution = new HarnessEvolutionProposal
            {
                Component = HarnessEvolutionComponents.Tools,
                FailureMode = "Tool output was noisy.",
                ProposedChange = "Tighten tool result schema.",
                RiskLevel = LearningProposalRiskLevels.Low,
                Confidence = 0.6f,
                ProposalFingerprint = "fp-feedback-copy",
                ApplyMode = HarnessEvolutionApplyModes.ManualOnly,
                IsAutoApplicable = false,
                RequiresRegression = false
            },
            CreatedAtUtc = createdAt,
            UpdatedAtUtc = createdAt
        };
        var feedbackEvents =
            new LearningProposalFeedbackEvent
            {
                Action = LearningProposalFeedbackActions.AcceptedWithoutEdits,
                ChangedFields = [],
                BeforeQualityScore = null,
                AfterQualityScore = null,
                Summary = "Accepted.",
                CreatedAtUtc = DateTimeOffset.UtcNow
            };

        var copied = LearningFeedbackRecorder.CopyWithFeedback(proposal, [feedbackEvents]);

        Assert.Same(proposal.Metadata, copied.Metadata);
        Assert.Same(proposal.HarnessEvolution, copied.HarnessEvolution);
        Assert.Single(copied.FeedbackEvents);
        Assert.Equal(feedbackEvents.Action, copied.FeedbackEvents[0].Action);
        Assert.Equal(proposal.CreatedAtUtc, copied.CreatedAtUtc);
        Assert.True(copied.UpdatedAtUtc >= proposal.UpdatedAtUtc);
    }

    [Fact]
    public async Task GatewayAutomationService_SaveLearnedAutomationEdit_RecordsFeedbackEvent()
    {
        var storagePath = Path.Join(Path.GetTempPath(), "openclaw-learning-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(storagePath);
        try
        {
            var store = new FileFeatureStore(storagePath);
            await store.SaveProposalAsync(new LearningProposal
            {
                Id = "lp_edit_feedback",
                Kind = LearningProposalKind.AutomationSuggestion,
                Status = LearningProposalStatus.Approved,
                Title = "Daily conversation follow-up review",
                Summary = "Feedback test.",
                AutomationQuality = new AutomationSuggestionQualityResult
                {
                    Score = 88,
                    Decision = AutomationSuggestionQualityDecisions.ReadyDraft
                },
                AppliedAutomationId = "suggested:editfeed"
            }, TestContext.Current.CancellationToken);
            await store.SaveAutomationAsync(new AutomationDefinition
            {
                Id = "suggested:editfeed",
                Name = "Daily conversation follow-up review",
                Enabled = false,
                Schedule = "@daily",
                Prompt = "Every day, review conversations from the past 24 hours. Output only: 1) unfinished items.",
                DeliveryChannelId = "cron",
                IsDraft = true,
                Source = "learning",
                CreatedByLearningProposalId = "lp_edit_feedback"
            }, TestContext.Current.CancellationToken);
            var service = new GatewayAutomationService(
                new GatewayConfig(),
                store,
                null!,
                null!,
                proposalStore: store);

            await service.SaveAsync(new AutomationDefinition
            {
                Id = "suggested:editfeed",
                Name = "Daily conversation follow-up review",
                Enabled = false,
                Schedule = "@daily",
                Prompt = "Every day, review conversations from the past 24 hours. Output only: 1) unfinished items; 2) risks.",
                DeliveryChannelId = "cron",
                IsDraft = true,
                Source = "learning",
                CreatedByLearningProposalId = "lp_edit_feedback"
            }, TestContext.Current.CancellationToken);

            var proposal = await store.GetProposalAsync("lp_edit_feedback", TestContext.Current.CancellationToken);
            Assert.NotNull(proposal);
            var feedbackEvent = Assert.Single(proposal.FeedbackEvents);
            Assert.Equal(LearningProposalFeedbackActions.EditedAfterApproval, feedbackEvent.Action);
            Assert.Equal(["prompt"], feedbackEvent.ChangedFields);
            Assert.Equal(88, feedbackEvent.BeforeQualityScore);
        }
        finally
        {
            if (Directory.Exists(storagePath))
                Directory.Delete(storagePath, recursive: true);
        }
    }

    [Fact]
    public async Task LearningService_AutomationSuggestionReview_RecordsFeedbackEvents()
    {
        var storagePath = Path.Join(Path.GetTempPath(), "openclaw-learning-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(storagePath);
        try
        {
            var store = new FileFeatureStore(storagePath);
            var approveService = new LearningService(
                new LearningConfig(),
                store,
                store,
                store,
                new StaticSessionSearchStore([]),
                NullLogger<LearningService>.Instance);
            await store.SaveProposalAsync(new LearningProposal
            {
                Id = "lp_feedback_accept",
                Kind = LearningProposalKind.AutomationSuggestion,
                Status = LearningProposalStatus.Pending,
                Title = "Daily conversation follow-up review",
                Summary = "Feedback test.",
                AutomationDraft = new AutomationDefinition
                {
                    Id = "suggested:feedback",
                    Name = "Daily conversation follow-up review",
                    Enabled = false,
                    Schedule = "@daily",
                    Prompt = "Every day, review conversations from the past 24 hours. Output only: 1) unfinished items.",
                    DeliveryChannelId = "cron",
                    IsDraft = true,
                    Source = "learning"
                },
                AutomationQuality = new AutomationSuggestionQualityResult
                {
                    Score = 88,
                    Decision = AutomationSuggestionQualityDecisions.ReadyDraft
                }
            }, TestContext.Current.CancellationToken);
            await store.SaveProposalAsync(new LearningProposal
            {
                Id = "lp_feedback_reject",
                Kind = LearningProposalKind.AutomationSuggestion,
                Status = LearningProposalStatus.Pending,
                Title = "Low-quality automation suggestion",
                Summary = "Feedback test.",
                AutomationQuality = new AutomationSuggestionQualityResult
                {
                    Score = 48,
                    Decision = AutomationSuggestionQualityDecisions.LearningOnly
                }
            }, TestContext.Current.CancellationToken);

            var approved = await approveService.ApproveAsync("lp_feedback_accept", Substitute.For<IAgentRuntime>(), TestContext.Current.CancellationToken);
            var rejected = await approveService.RejectAsync("lp_feedback_reject", "not useful", TestContext.Current.CancellationToken);

            Assert.NotNull(approved);
            var acceptedEvent = Assert.Single(approved.FeedbackEvents);
            Assert.Equal(LearningProposalFeedbackActions.AcceptedWithoutEdits, acceptedEvent.Action);
            Assert.Equal(88, acceptedEvent.BeforeQualityScore);
            Assert.Equal(88, acceptedEvent.AfterQualityScore);
            Assert.NotNull(rejected);
            var rejectedEvent = Assert.Single(rejected.FeedbackEvents);
            Assert.Equal(LearningProposalFeedbackActions.Rejected, rejectedEvent.Action);
            Assert.Equal(48, rejectedEvent.BeforeQualityScore);
            Assert.Null(rejectedEvent.AfterQualityScore);
            Assert.Equal("not useful", rejectedEvent.Summary);
        }
        finally
        {
            if (Directory.Exists(storagePath))
                Directory.Delete(storagePath, recursive: true);
        }
    }

    [Fact]
    public async Task LearningProposalApproveRollback_SkillDraft_ManagesOnlyLearningSkill()
    {
        await using var harness = await CreateHarnessAsync(nonLoopbackBind: true);
        var store = new FileFeatureStore(harness.StoragePath);
        var skillName = $"rollback-skill-{Guid.NewGuid():N}";
        var skillsRoot = Path.Join(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".openclaw", "skills");
        var skillPath = Path.Join(skillsRoot, Path.GetFileName(skillName));
        if (Directory.Exists(skillPath))
            Directory.Delete(skillPath, recursive: true);

        var draft = $"""
            ---
            name: {skillName}
            description: Validate managed learning skill rollback
            ---

            Use when testing approved learning skill rollback.
            """;

        try
        {
            await store.SaveProposalAsync(new LearningProposal
            {
                Id = "lp_rollback_skill",
                Kind = LearningProposalKind.SkillDraft,
                Status = LearningProposalStatus.Pending,
                ActorId = "web:operator",
                Title = "Managed skill draft",
                Summary = "Skill rollback test.",
                SkillName = skillName,
                DraftContent = draft,
                DraftContentHash = ComputeTestHash(draft),
                RiskLevel = LearningProposalRiskLevels.High,
                ValidationStatus = LearningProposalValidationStatuses.Warning,
                ValidationWarnings = ["Observed tool sequence includes mutating tools."]
            }, TestContext.Current.CancellationToken);

            using var approveRequest = new HttpRequestMessage(HttpMethod.Post, "/admin/learning/proposals/lp_rollback_skill/approve");
            approveRequest.Headers.Authorization = new AuthenticationHeaderValue("Bearer", harness.AuthToken);
            using var approveResponse = await harness.Client.SendAsync(approveRequest);
            Assert.Equal(HttpStatusCode.OK, approveResponse.StatusCode);
            using var approvePayload = await ReadJsonAsync(approveResponse);
            Assert.Equal("approved", approvePayload.RootElement.GetProperty("status").GetString());
            Assert.Equal(skillPath, approvePayload.RootElement.GetProperty("managedSkillPath").GetString());
            Assert.True(File.Exists(Path.Join(skillPath, "SKILL.md")));
            Assert.True(File.Exists(Path.Join(skillPath, ".openclaw-learning.json")));

            using var rollbackRequest = new HttpRequestMessage(HttpMethod.Post, "/admin/learning/proposals/lp_rollback_skill/rollback")
            {
                Content = JsonContent("""{"reason":"remove test skill"}""")
            };
            rollbackRequest.Headers.Authorization = new AuthenticationHeaderValue("Bearer", harness.AuthToken);
            using var rollbackResponse = await harness.Client.SendAsync(rollbackRequest);
            Assert.Equal(HttpStatusCode.OK, rollbackResponse.StatusCode);
            using var rollbackPayload = await ReadJsonAsync(rollbackResponse);
            Assert.Equal("rolled_back", rollbackPayload.RootElement.GetProperty("status").GetString());
            Assert.False(Directory.Exists(skillPath));
            await harness.Runtime.AgentRuntime.Received(2).ReloadSkillsAsync(Arg.Any<CancellationToken>());

            var events = harness.Runtime.Operations.RuntimeEvents.Query(new RuntimeEventQuery { Component = "learning", Limit = 10 });
            Assert.Contains(events, static item => item.Action == "approved" && item.Summary.Contains("lp_rollback_skill", StringComparison.Ordinal));
            Assert.Contains(events, static item => item.Action == "rolled_back" && item.Summary.Contains("lp_rollback_skill", StringComparison.Ordinal));
        }
        finally
        {
            if (Directory.Exists(skillPath))
                Directory.Delete(skillPath, recursive: true);
        }
    }

    [Fact]
    public async Task LearningProposalApproveRollback_AutomationSuggestion_DisablesManagedDraft()
    {
        await using var harness = await CreateHarnessAsync(nonLoopbackBind: true);
        var store = new FileFeatureStore(harness.StoragePath);
        await store.SaveProposalAsync(new LearningProposal
        {
            Id = "lp_rollback_automation",
            Kind = LearningProposalKind.AutomationSuggestion,
            Status = LearningProposalStatus.Pending,
            ActorId = "web:operator",
            Title = "Daily review automation",
            Summary = "Automation rollback test.",
            AutomationDraft = new AutomationDefinition
            {
                Id = "auto_learning_rollback",
                Name = "Daily review automation",
                Enabled = true,
                Schedule = "@daily",
                Prompt = "Send the daily review.",
                DeliveryChannelId = "cron",
                IsDraft = false,
                Source = "learning",
                TemplateKey = "custom"
            },
            RiskLevel = LearningProposalRiskLevels.Medium,
            ValidationStatus = LearningProposalValidationStatuses.Warning
        }, TestContext.Current.CancellationToken);

        using var approveRequest = new HttpRequestMessage(HttpMethod.Post, "/admin/learning/proposals/lp_rollback_automation/approve");
        approveRequest.Headers.Authorization = new AuthenticationHeaderValue("Bearer", harness.AuthToken);
        using var approveResponse = await harness.Client.SendAsync(approveRequest);
        Assert.Equal(HttpStatusCode.OK, approveResponse.StatusCode);

        var approvedAutomation = await store.GetAutomationAsync("auto_learning_rollback", TestContext.Current.CancellationToken);
        Assert.NotNull(approvedAutomation);
        Assert.False(approvedAutomation.Enabled);
        Assert.True(approvedAutomation.IsDraft);
        Assert.Equal("lp_rollback_automation", approvedAutomation.CreatedByLearningProposalId);

        await store.SaveAutomationAsync(new AutomationDefinition
        {
            Id = "auto_learning_rollback",
            Name = "Daily review automation",
            Enabled = true,
            Schedule = "@daily",
            Prompt = "Send the daily review.",
            DeliveryChannelId = "cron",
            IsDraft = false,
            Source = "learning",
            CreatedByLearningProposalId = "lp_rollback_automation",
            TemplateKey = "custom"
        }, TestContext.Current.CancellationToken);

        using var rollbackRequest = new HttpRequestMessage(HttpMethod.Post, "/admin/learning/proposals/lp_rollback_automation/rollback")
        {
            Content = JsonContent("""{"reason":"operator cancelled automation"}""")
        };
        rollbackRequest.Headers.Authorization = new AuthenticationHeaderValue("Bearer", harness.AuthToken);
        using var rollbackResponse = await harness.Client.SendAsync(rollbackRequest);
        Assert.Equal(HttpStatusCode.OK, rollbackResponse.StatusCode);
        using var rollbackPayload = await ReadJsonAsync(rollbackResponse);
        Assert.Equal("rolled_back", rollbackPayload.RootElement.GetProperty("status").GetString());

        var rolledBackAutomation = await store.GetAutomationAsync("auto_learning_rollback", TestContext.Current.CancellationToken);
        Assert.NotNull(rolledBackAutomation);
        Assert.False(rolledBackAutomation.Enabled);
        Assert.True(rolledBackAutomation.IsDraft);
        Assert.Equal("lp_rollback_automation", rolledBackAutomation.CreatedByLearningProposalId);
    }

    [Fact]
    public async Task LearningProposalApprove_SkillDraft_WithReasoningMarkupRejectsWithValidationError()
    {
        await using var harness = await CreateHarnessAsync(nonLoopbackBind: true);
        var store = new FileFeatureStore(harness.StoragePath);
        var draft = """
            </think>

            ---
            name: reasoning-leak-skill
            description: Validate reasoning markup rejection
            ---

            Use when testing leaked reasoning markup rejection.
            """;
        await store.SaveProposalAsync(new LearningProposal
        {
            Id = "lp_reasoning_markup_skill",
            Kind = LearningProposalKind.SkillDraft,
            Status = LearningProposalStatus.Pending,
            ActorId = "web:operator",
            Title = "Reasoning markup skill draft",
            Summary = "Leaked reasoning markup test.",
            SkillName = "reasoning-leak-skill",
            DraftContent = draft,
            DraftContentHash = ComputeTestHash(draft)
        }, TestContext.Current.CancellationToken);

        using var approveRequest = new HttpRequestMessage(HttpMethod.Post, "/admin/learning/proposals/lp_reasoning_markup_skill/approve");
        approveRequest.Headers.Authorization = new AuthenticationHeaderValue("Bearer", harness.AuthToken);
        using var approveResponse = await harness.Client.SendAsync(approveRequest);
        Assert.Equal(HttpStatusCode.OK, approveResponse.StatusCode);
        using var approvePayload = await ReadJsonAsync(approveResponse);
        Assert.Equal("rejected", approvePayload.RootElement.GetProperty("status").GetString());
        Assert.Equal("error", approvePayload.RootElement.GetProperty("validationStatus").GetString());
        Assert.Contains(
            approvePayload.RootElement.GetProperty("validationErrors").EnumerateArray().Select(static item => item.GetString()),
            static error => error is not null && error.Contains("reasoning markup", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task LearningProposalApprove_SkillDraft_ReloadFailureApprovesAndReportsFailure()
    {
        await using var harness = await CreateHarnessAsync(nonLoopbackBind: true);
        harness.Runtime.AgentRuntime.ReloadSkillsAsync(Arg.Any<CancellationToken>())
            .Returns<Task<IReadOnlyList<string>>>(_ => throw new InvalidOperationException("Skill reload failed."));

        var store = new FileFeatureStore(harness.StoragePath);
        var skillName = $"reload-failure-skill-{Guid.NewGuid():N}";
        var skillsRoot = Path.Join(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".openclaw", "skills");
        var skillPath = Path.Join(skillsRoot, Path.GetFileName(skillName));
        if (Directory.Exists(skillPath))
            Directory.Delete(skillPath, recursive: true);

        var draft = $"""
            ---
            name: {skillName}
            description: Validate reload failure does not fail approval
            ---

            Use when testing approved learning skill reload failure handling.
            """;

        try
        {
            await store.SaveProposalAsync(new LearningProposal
            {
                Id = "lp_reload_failure_skill",
                Kind = LearningProposalKind.SkillDraft,
                Status = LearningProposalStatus.Pending,
                ActorId = "web:operator",
                Title = "Reload failure skill draft",
                Summary = "Skill reload failure approval test.",
                SkillName = skillName,
                DraftContent = draft,
                DraftContentHash = ComputeTestHash(draft),
                RiskLevel = LearningProposalRiskLevels.High,
                ValidationStatus = LearningProposalValidationStatuses.Warning,
                ValidationWarnings = ["Observed tool sequence includes mutating tools."]
            }, TestContext.Current.CancellationToken);

            using var approveRequest = new HttpRequestMessage(HttpMethod.Post, "/admin/learning/proposals/lp_reload_failure_skill/approve");
            approveRequest.Headers.Authorization = new AuthenticationHeaderValue("Bearer", harness.AuthToken);
            using var approveResponse = await harness.Client.SendAsync(approveRequest);
            Assert.Equal(HttpStatusCode.OK, approveResponse.StatusCode);
            using var approvePayload = await ReadJsonAsync(approveResponse);
            Assert.Equal("approved", approvePayload.RootElement.GetProperty("status").GetString());
            Assert.Equal(skillPath, approvePayload.RootElement.GetProperty("managedSkillPath").GetString());
            var metadata = approvePayload.RootElement.GetProperty("metadata");
            Assert.Equal("true", metadata.GetProperty("reloadFailed").GetString());
            Assert.Equal("Skill reload failed.", metadata.GetProperty("reloadError").GetString());
            Assert.Equal("InvalidOperationException", metadata.GetProperty("reloadException").GetString());
            Assert.True(File.Exists(Path.Join(skillPath, "SKILL.md")));

            using var detailRequest = new HttpRequestMessage(HttpMethod.Get, "/admin/learning/proposals/lp_reload_failure_skill");
            detailRequest.Headers.Authorization = new AuthenticationHeaderValue("Bearer", harness.AuthToken);
            using var detailResponse = await harness.Client.SendAsync(detailRequest);
            Assert.Equal(HttpStatusCode.OK, detailResponse.StatusCode);
            using var detailPayload = await ReadJsonAsync(detailResponse);
            var persistedMetadata = detailPayload.RootElement.GetProperty("proposal").GetProperty("metadata");
            Assert.Equal("true", persistedMetadata.GetProperty("reloadFailed").GetString());
            Assert.Equal("Skill reload failed.", persistedMetadata.GetProperty("reloadError").GetString());
            Assert.Equal("InvalidOperationException", persistedMetadata.GetProperty("reloadException").GetString());
        }
        finally
        {
            if (Directory.Exists(skillPath))
                Directory.Delete(skillPath, recursive: true);
        }
    }

    [Fact]
    public async Task LearningProposalApprove_SkillDraft_NullValidationCollectionsStillApprovesProposal()
    {
        await using var harness = await CreateHarnessAsync(nonLoopbackBind: true);
        var store = new FileFeatureStore(harness.StoragePath);
        var skillName = $"legacy-null-collections-skill-{Guid.NewGuid():N}";
        var skillsRoot = Path.Join(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".openclaw", "skills");
        var skillPath = Path.Join(skillsRoot, Path.GetFileName(skillName));
        if (Directory.Exists(skillPath))
            Directory.Delete(skillPath, recursive: true);

        var draft = $"""
            ---
            name: {skillName}
            description: Validate legacy null collection approval
            ---

            Use when testing legacy learning proposal approval.
            """;

        try
        {
            await store.SaveProposalAsync(new LearningProposal
            {
                Id = "lp_legacy_null_collections_skill",
                Kind = LearningProposalKind.SkillDraft,
                Status = LearningProposalStatus.Pending,
                ActorId = "web:operator",
                Title = "Legacy null collections skill draft",
                Summary = "Legacy proposal approval test.",
                SkillName = skillName,
                DraftContent = draft,
                DraftContentHash = ComputeTestHash(draft),
                ValidationWarnings = null!,
                ValidationErrors = null!,
                ToolObservations = null!
            }, TestContext.Current.CancellationToken);

            using var approveRequest = new HttpRequestMessage(HttpMethod.Post, "/admin/learning/proposals/lp_legacy_null_collections_skill/approve");
            approveRequest.Headers.Authorization = new AuthenticationHeaderValue("Bearer", harness.AuthToken);
            using var approveResponse = await harness.Client.SendAsync(approveRequest);
            Assert.Equal(HttpStatusCode.OK, approveResponse.StatusCode);
            using var approvePayload = await ReadJsonAsync(approveResponse);
            Assert.Equal("approved", approvePayload.RootElement.GetProperty("status").GetString());
            Assert.Equal(skillPath, approvePayload.RootElement.GetProperty("managedSkillPath").GetString());
            Assert.True(File.Exists(Path.Join(skillPath, "SKILL.md")));
        }
        finally
        {
            if (Directory.Exists(skillPath))
                Directory.Delete(skillPath, recursive: true);
        }
    }

    [Fact]
    public async Task LearningProposalApprove_InvalidSkillDraft_RejectsWithValidationError()
    {
        await using var harness = await CreateHarnessAsync(nonLoopbackBind: true);
        var store = new FileFeatureStore(harness.StoragePath);
        await store.SaveProposalAsync(new LearningProposal
        {
            Id = "lp_invalid_skill",
            Kind = LearningProposalKind.SkillDraft,
            Status = LearningProposalStatus.Pending,
            ActorId = "web:operator",
            Title = "Invalid skill draft",
            Summary = "Invalid draft test.",
            SkillName = "invalid-skill",
            DraftContent = "---\nname: invalid-skill\ndescription: Invalid hash test skill\n---\nUse for validation tests.",
            DraftContentHash = "not-the-reviewed-hash"
        }, TestContext.Current.CancellationToken);

        using var approveRequest = new HttpRequestMessage(HttpMethod.Post, "/admin/learning/proposals/lp_invalid_skill/approve");
        approveRequest.Headers.Authorization = new AuthenticationHeaderValue("Bearer", harness.AuthToken);
        using var approveResponse = await harness.Client.SendAsync(approveRequest);
        Assert.Equal(HttpStatusCode.OK, approveResponse.StatusCode);
        using var approvePayload = await ReadJsonAsync(approveResponse);
        Assert.Equal("rejected", approvePayload.RootElement.GetProperty("status").GetString());
        Assert.Equal("error", approvePayload.RootElement.GetProperty("validationStatus").GetString());
        Assert.Contains("no longer matches", approvePayload.RootElement.GetProperty("reviewNotes").GetString(), StringComparison.OrdinalIgnoreCase);
        Assert.Contains(
            approvePayload.RootElement.GetProperty("validationErrors").EnumerateArray().Select(static item => item.GetString()),
            static error => error is not null && error.Contains("no longer matches", StringComparison.OrdinalIgnoreCase));

        var events = harness.Runtime.Operations.RuntimeEvents.Query(new RuntimeEventQuery { Component = "learning", Limit = 10 });
        Assert.Contains(events, static item => item.Action == "rejected" && item.Summary.Contains("validation", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task AdminProfiles_ExportAndImport_RoundTripsProfilesAndProposals()
    {
        const string actorId = "discord:portable-user";

        await using var sourceHarness = await CreateHarnessAsync(nonLoopbackBind: true);
        var sourceStore = new FileFeatureStore(sourceHarness.StoragePath);
        await sourceStore.SaveProfileAsync(new UserProfile
        {
            ActorId = actorId,
            ChannelId = "discord",
            SenderId = "portable-user",
            Summary = "Portable memory",
            Tone = "direct",
            Preferences = ["summaries"],
            ActiveProjects = ["roadmap"]
        }, TestContext.Current.CancellationToken);
        await sourceStore.SaveProposalAsync(new LearningProposal
        {
            Id = "lp_portable_profile",
            Kind = LearningProposalKind.ProfileUpdate,
            Status = LearningProposalStatus.Pending,
            ActorId = actorId,
            Title = "Portable proposal",
            Summary = "Pending proposal in export bundle.",
            ProfileUpdate = new UserProfile
            {
                ActorId = actorId,
                ChannelId = "discord",
                SenderId = "portable-user",
                Summary = "Portable memory with follow-up cadence",
                Tone = "direct",
                Preferences = ["summaries", "cadence"]
            },
            SourceSessionIds = ["sess-portable"],
            Confidence = 0.66f
        }, TestContext.Current.CancellationToken);

        using var exportRequest = new HttpRequestMessage(HttpMethod.Get, $"/admin/profiles/export?actorId={Uri.EscapeDataString(actorId)}");
        exportRequest.Headers.Authorization = new AuthenticationHeaderValue("Bearer", sourceHarness.AuthToken);
        var exportResponse = await sourceHarness.Client.SendAsync(exportRequest);
        Assert.Equal(HttpStatusCode.OK, exportResponse.StatusCode);
        var exportJson = await exportResponse.Content.ReadAsStringAsync();

        await using var targetHarness = await CreateHarnessAsync(nonLoopbackBind: true);
        using var importRequest = new HttpRequestMessage(HttpMethod.Post, "/admin/profiles/import")
        {
            Content = new StringContent(exportJson, Encoding.UTF8, "application/json")
        };
        importRequest.Headers.Authorization = new AuthenticationHeaderValue("Bearer", targetHarness.AuthToken);
        var importResponse = await targetHarness.Client.SendAsync(importRequest);
        Assert.Equal(HttpStatusCode.OK, importResponse.StatusCode);
        using var importPayload = await ReadJsonAsync(importResponse);
        Assert.True(importPayload.RootElement.GetProperty("success").GetBoolean());
        Assert.Equal(1, importPayload.RootElement.GetProperty("profilesImported").GetInt32());
        Assert.Equal(1, importPayload.RootElement.GetProperty("proposalsImported").GetInt32());

        using var detailRequest = new HttpRequestMessage(HttpMethod.Get, $"/admin/profiles/{Uri.EscapeDataString(actorId)}");
        detailRequest.Headers.Authorization = new AuthenticationHeaderValue("Bearer", targetHarness.AuthToken);
        var detailResponse = await targetHarness.Client.SendAsync(detailRequest);
        Assert.Equal(HttpStatusCode.OK, detailResponse.StatusCode);
        using var detailPayload = await ReadJsonAsync(detailResponse);
        Assert.Equal("Portable memory", detailPayload.RootElement.GetProperty("profile").GetProperty("summary").GetString());

        using var proposalRequest = new HttpRequestMessage(HttpMethod.Get, "/admin/learning/proposals/lp_portable_profile");
        proposalRequest.Headers.Authorization = new AuthenticationHeaderValue("Bearer", targetHarness.AuthToken);
        var proposalResponse = await targetHarness.Client.SendAsync(proposalRequest);
        Assert.Equal(HttpStatusCode.OK, proposalResponse.StatusCode);
        using var proposalPayload = await ReadJsonAsync(proposalResponse);
        Assert.Equal("lp_portable_profile", proposalPayload.RootElement.GetProperty("proposal").GetProperty("id").GetString());
    }

    [Fact]
    public async Task AdminMemoryNotes_ListSearchSaveAndDelete_Work()
    {
        await using var harness = await CreateHarnessAsync(nonLoopbackBind: true);
        await harness.MemoryStore.SaveNoteAsync("project:alpha:architecture", "Use NativeAOT for the shipping target.", TestContext.Current.CancellationToken);
        await harness.MemoryStore.SaveNoteAsync("runbook:deploy-checklist", "Confirm doctor and posture before deploy.", TestContext.Current.CancellationToken);

        using var listRequest = new HttpRequestMessage(HttpMethod.Get, "/admin/memory/notes?memoryClass=project_fact&projectId=alpha");
        listRequest.Headers.Authorization = new AuthenticationHeaderValue("Bearer", harness.AuthToken);
        var listResponse = await harness.Client.SendAsync(listRequest);
        Assert.Equal(HttpStatusCode.OK, listResponse.StatusCode);
        using var listPayload = await ReadJsonAsync(listResponse);
        var listedItems = listPayload.RootElement.GetProperty("items").EnumerateArray().ToArray();
        Assert.Single(listedItems);
        Assert.Equal("project:alpha:architecture", listedItems[0].GetProperty("key").GetString());
        Assert.Equal("architecture", listedItems[0].GetProperty("displayKey").GetString());
        Assert.Equal("project_fact", listedItems[0].GetProperty("memoryClass").GetString());

        using var searchRequest = new HttpRequestMessage(HttpMethod.Get, "/admin/memory/search?query=NativeAOT&memoryClass=project_fact&projectId=alpha");
        searchRequest.Headers.Authorization = new AuthenticationHeaderValue("Bearer", harness.AuthToken);
        var searchResponse = await harness.Client.SendAsync(searchRequest);
        Assert.Equal(HttpStatusCode.OK, searchResponse.StatusCode);
        using var searchPayload = await ReadJsonAsync(searchResponse);
        Assert.Single(searchPayload.RootElement.GetProperty("items").EnumerateArray());

        using var saveRequest = new HttpRequestMessage(HttpMethod.Post, "/admin/memory/notes")
        {
            Content = JsonContent("""{"key":"daily-triage","memoryClass":"approved_automation","content":"Run inbox triage every morning."}""")
        };
        saveRequest.Headers.Authorization = new AuthenticationHeaderValue("Bearer", harness.AuthToken);
        var saveResponse = await harness.Client.SendAsync(saveRequest);
        Assert.Equal(HttpStatusCode.OK, saveResponse.StatusCode);
        using var savePayload = await ReadJsonAsync(saveResponse);
        var savedNote = savePayload.RootElement.GetProperty("note");
        Assert.Equal("automation:daily-triage", savedNote.GetProperty("key").GetString());
        Assert.Equal("approved_automation", savedNote.GetProperty("memoryClass").GetString());
        Assert.Equal("Run inbox triage every morning.", savedNote.GetProperty("content").GetString());

        using var detailRequest = new HttpRequestMessage(HttpMethod.Get, "/admin/memory/notes/automation%3Adaily-triage");
        detailRequest.Headers.Authorization = new AuthenticationHeaderValue("Bearer", harness.AuthToken);
        var detailResponse = await harness.Client.SendAsync(detailRequest);
        Assert.Equal(HttpStatusCode.OK, detailResponse.StatusCode);
        using var detailPayload = await ReadJsonAsync(detailResponse);
        Assert.Equal("daily-triage", detailPayload.RootElement.GetProperty("note").GetProperty("displayKey").GetString());

        using var deleteRequest = new HttpRequestMessage(HttpMethod.Delete, "/admin/memory/notes/automation%3Adaily-triage");
        deleteRequest.Headers.Authorization = new AuthenticationHeaderValue("Bearer", harness.AuthToken);
        var deleteResponse = await harness.Client.SendAsync(deleteRequest);
        Assert.Equal(HttpStatusCode.OK, deleteResponse.StatusCode);

        Assert.Null(await harness.MemoryStore.LoadNoteAsync("automation:daily-triage", TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task AdminMemoryExportImport_RoundTripsNotesProfilesProposalsAndAutomations()
    {
        const string actorId = "telegram:memory-portable";

        await using var sourceHarness = await CreateHarnessAsync(nonLoopbackBind: true);
        var sourceFeatureStore = new FileFeatureStore(sourceHarness.StoragePath);

        await sourceHarness.MemoryStore.SaveNoteAsync("project:apollo:runbook", "Escalate incidents through the launch room.", TestContext.Current.CancellationToken);
        await sourceFeatureStore.SaveProfileAsync(new UserProfile
        {
            ActorId = actorId,
            ChannelId = "telegram",
            SenderId = "memory-portable",
            Summary = "Portable operator profile",
            Tone = "direct",
            Preferences = ["daily-summary"]
        }, TestContext.Current.CancellationToken);
        await sourceFeatureStore.SaveProposalAsync(new LearningProposal
        {
            Id = "lp_memory_bundle",
            Kind = LearningProposalKind.SkillDraft,
            Status = LearningProposalStatus.Pending,
            ActorId = actorId,
            Title = "Skill draft bundle item",
            Summary = "Draft captured in memory export.",
            SkillName = "incident-followup",
            DraftContent = "---\nname: incident-followup\ndescription: Follow up incidents\n---\nUse after incidents.",
            DraftContentHash = "hash",
            SourceSessionIds = ["sess-memory"],
            Confidence = 0.7f
        }, TestContext.Current.CancellationToken);
        await sourceFeatureStore.SaveAutomationAsync(new AutomationDefinition
        {
            Id = "auto_memory_bundle",
            Name = "Daily memory digest",
            Enabled = false,
            Schedule = "@daily",
            Prompt = "Summarize memory changes.",
            DeliveryChannelId = "cron",
            IsDraft = true,
            Source = "learning",
            TemplateKey = "custom"
        }, TestContext.Current.CancellationToken);

        using var exportRequest = new HttpRequestMessage(HttpMethod.Get, "/admin/memory/export?projectId=apollo");
        exportRequest.Headers.Authorization = new AuthenticationHeaderValue("Bearer", sourceHarness.AuthToken);
        var exportResponse = await sourceHarness.Client.SendAsync(exportRequest);
        Assert.Equal(HttpStatusCode.OK, exportResponse.StatusCode);
        var exportJson = await exportResponse.Content.ReadAsStringAsync();

        await using var targetHarness = await CreateHarnessAsync(nonLoopbackBind: true);
        using var importRequest = new HttpRequestMessage(HttpMethod.Post, "/admin/memory/import")
        {
            Content = new StringContent(exportJson, Encoding.UTF8, "application/json")
        };
        importRequest.Headers.Authorization = new AuthenticationHeaderValue("Bearer", targetHarness.AuthToken);
        var importResponse = await targetHarness.Client.SendAsync(importRequest);
        Assert.Equal(HttpStatusCode.OK, importResponse.StatusCode);
        using var importPayload = await ReadJsonAsync(importResponse);
        Assert.True(importPayload.RootElement.GetProperty("success").GetBoolean());
        Assert.Equal(1, importPayload.RootElement.GetProperty("notesImported").GetInt32());
        Assert.Equal(1, importPayload.RootElement.GetProperty("profilesImported").GetInt32());
        Assert.Equal(1, importPayload.RootElement.GetProperty("proposalsImported").GetInt32());
        Assert.True(importPayload.RootElement.GetProperty("automationsImported").GetInt32() >= 1);

        using var noteRequest = new HttpRequestMessage(HttpMethod.Get, "/admin/memory/notes?memoryClass=project_fact&projectId=apollo");
        noteRequest.Headers.Authorization = new AuthenticationHeaderValue("Bearer", targetHarness.AuthToken);
        var noteResponse = await targetHarness.Client.SendAsync(noteRequest);
        Assert.Equal(HttpStatusCode.OK, noteResponse.StatusCode);
        using var notePayload = await ReadJsonAsync(noteResponse);
        Assert.Single(notePayload.RootElement.GetProperty("items").EnumerateArray());

        using var profileRequest = new HttpRequestMessage(HttpMethod.Get, $"/admin/profiles/{Uri.EscapeDataString(actorId)}");
        profileRequest.Headers.Authorization = new AuthenticationHeaderValue("Bearer", targetHarness.AuthToken);
        var profileResponse = await targetHarness.Client.SendAsync(profileRequest);
        Assert.Equal(HttpStatusCode.OK, profileResponse.StatusCode);

        using var proposalRequest = new HttpRequestMessage(HttpMethod.Get, "/admin/learning/proposals/lp_memory_bundle");
        proposalRequest.Headers.Authorization = new AuthenticationHeaderValue("Bearer", targetHarness.AuthToken);
        var proposalResponse = await targetHarness.Client.SendAsync(proposalRequest);
        Assert.Equal(HttpStatusCode.OK, proposalResponse.StatusCode);

        using var automationRequest = new HttpRequestMessage(HttpMethod.Get, "/admin/automations/auto_memory_bundle");
        automationRequest.Headers.Authorization = new AuthenticationHeaderValue("Bearer", targetHarness.AuthToken);
        var automationResponse = await targetHarness.Client.SendAsync(automationRequest);
        Assert.Equal(HttpStatusCode.OK, automationResponse.StatusCode);
        using var automationPayload = await ReadJsonAsync(automationResponse);
        Assert.Equal("Daily memory digest", automationPayload.RootElement.GetProperty("automation").GetProperty("name").GetString());
    }

    [Fact]
    public async Task AdminMemoryEndpoints_RejectInvalidKeys()
    {
        await using var harness = await CreateHarnessAsync(nonLoopbackBind: true);

        using var detailRequest = new HttpRequestMessage(HttpMethod.Get, "/admin/memory/notes/bad..key");
        detailRequest.Headers.Authorization = new AuthenticationHeaderValue("Bearer", harness.AuthToken);
        var detailResponse = await harness.Client.SendAsync(detailRequest);
        Assert.Equal(HttpStatusCode.BadRequest, detailResponse.StatusCode);

        using var deleteRequest = new HttpRequestMessage(HttpMethod.Delete, "/admin/memory/notes/bad..key");
        deleteRequest.Headers.Authorization = new AuthenticationHeaderValue("Bearer", harness.AuthToken);
        var deleteResponse = await harness.Client.SendAsync(deleteRequest);
        Assert.Equal(HttpStatusCode.BadRequest, deleteResponse.StatusCode);

        using var importRequest = new HttpRequestMessage(HttpMethod.Post, "/admin/memory/import")
        {
            Content = JsonContent("""{"notes":[{"key":"bad..key","displayKey":"bad..key","memoryClass":"general","preview":"bad","content":"bad"}],"profiles":[],"proposals":[],"automations":[]}""")
        };
        importRequest.Headers.Authorization = new AuthenticationHeaderValue("Bearer", harness.AuthToken);
        var importResponse = await harness.Client.SendAsync(importRequest);
        Assert.Equal(HttpStatusCode.BadRequest, importResponse.StatusCode);
    }

    [Fact]
    public async Task AgentBundleExportImport_RoundTripsSettingsPoliciesSkillsAndMemoryState()
    {
        const string actorId = "telegram:agent-bundle-user";
        var skillSlug = $"bundle-skill-{Guid.NewGuid():N}";
        var managedSkillRoot = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".openclaw", "skills", skillSlug);

        if (Directory.Exists(managedSkillRoot))
            Directory.Delete(managedSkillRoot, recursive: true);

        try
        {
            await using var targetHarness = await CreateHarnessAsync(nonLoopbackBind: true);
            await using var sourceHarness = await CreateHarnessAsync(nonLoopbackBind: true);
            var sourceFeatureStore = new FileFeatureStore(sourceHarness.StoragePath);

            using (var currentSettingsRequest = new HttpRequestMessage(HttpMethod.Get, "/admin/settings"))
            {
                currentSettingsRequest.Headers.Authorization = new AuthenticationHeaderValue("Bearer", sourceHarness.AuthToken);
                using var currentSettingsResponse = await sourceHarness.Client.SendAsync(currentSettingsRequest);
                currentSettingsResponse.EnsureSuccessStatusCode();
                using var currentSettings = await ReadJsonAsync(currentSettingsResponse);
                var settingsPayload = currentSettings.RootElement.GetProperty("settings").Clone();
                var settingsDict = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(settingsPayload.GetRawText(), CoreJsonContext.Default.BridgeDictionaryStringJsonElement)!;
                settingsDict["usageFooter"] = JsonSerializer.SerializeToElement("tokens");
                settingsDict["allowlistSemantics"] = JsonSerializer.SerializeToElement("strict");

                using var updateSettingsRequest = new HttpRequestMessage(HttpMethod.Post, "/admin/settings")
                {
                    Content = JsonContent(JsonSerializer.Serialize(settingsDict, CoreJsonContext.Default.BridgeDictionaryStringJsonElement))
                };
                updateSettingsRequest.Headers.Authorization = new AuthenticationHeaderValue("Bearer", sourceHarness.AuthToken);
                using var updateSettingsResponse = await sourceHarness.Client.SendAsync(updateSettingsRequest);
                Assert.Equal(HttpStatusCode.OK, updateSettingsResponse.StatusCode);
            }

            await sourceHarness.MemoryStore.SaveNoteAsync("project:apollo:runbook", "Escalate incidents through the launch room.", TestContext.Current.CancellationToken);
            await sourceFeatureStore.SaveProfileAsync(new UserProfile
            {
                ActorId = actorId,
                ChannelId = "telegram",
                SenderId = "agent-bundle-user",
                Summary = "Portable operator profile",
                Tone = "direct",
                Preferences = ["daily-summary"]
            }, TestContext.Current.CancellationToken);
            await sourceFeatureStore.SaveProposalAsync(new LearningProposal
            {
                Id = "lp_agent_bundle",
                Kind = LearningProposalKind.SkillDraft,
                Status = LearningProposalStatus.Pending,
                ActorId = actorId,
                Title = "Skill draft bundle item",
                Summary = "Draft captured in agent bundle export.",
                SkillName = "incident-followup",
                DraftContent = "---\nname: incident-followup\ndescription: Follow up incidents\n---\nUse after incidents.",
                DraftContentHash = "hash",
                SourceSessionIds = ["sess-agent-bundle"],
                Confidence = 0.7f
            }, TestContext.Current.CancellationToken);
            await sourceFeatureStore.SaveAutomationAsync(new AutomationDefinition
            {
                Id = "auto_agent_bundle",
                Name = "Daily bundle digest",
                Enabled = false,
                Schedule = "@daily",
                Prompt = "Summarize bundle changes.",
                DeliveryChannelId = "cron",
                IsDraft = true,
                Source = "learning",
                TemplateKey = "custom"
            }, TestContext.Current.CancellationToken);

            using (var providerPolicyRequest = new HttpRequestMessage(HttpMethod.Post, "/admin/providers/policies")
            {
                Content = JsonContent("""{"id":"pp_bundle","priority":250,"enabled":true,"providerId":"openai","modelId":"gpt-4.1-mini","fallbackModels":["gpt-4o-mini"]}""")
            })
            {
                providerPolicyRequest.Headers.Authorization = new AuthenticationHeaderValue("Bearer", sourceHarness.AuthToken);
                using var providerPolicyResponse = await sourceHarness.Client.SendAsync(providerPolicyRequest);
                Assert.Equal(HttpStatusCode.OK, providerPolicyResponse.StatusCode);
            }

            Directory.CreateDirectory(managedSkillRoot);
            await File.WriteAllTextAsync(
                Path.Combine(managedSkillRoot, "SKILL.md"),
                """
                ---
                name: portable-bundle-skill
                description: Validate portable bundle skills
                ---

                Use when validating imported agent bundle skills.
                """);

            using var exportRequest = new HttpRequestMessage(HttpMethod.Get, "/admin/agent-bundle/export?projectId=apollo");
            exportRequest.Headers.Authorization = new AuthenticationHeaderValue("Bearer", sourceHarness.AuthToken);
            using var exportResponse = await sourceHarness.Client.SendAsync(exportRequest);
            Assert.Equal(HttpStatusCode.OK, exportResponse.StatusCode);
            var exportJson = await exportResponse.Content.ReadAsStringAsync();

            using var importRequest = new HttpRequestMessage(HttpMethod.Post, "/admin/agent-bundle/import")
            {
                Content = new StringContent(exportJson, Encoding.UTF8, "application/json")
            };
            importRequest.Headers.Authorization = new AuthenticationHeaderValue("Bearer", targetHarness.AuthToken);
            using var importResponse = await targetHarness.Client.SendAsync(importRequest);
            Assert.Equal(HttpStatusCode.OK, importResponse.StatusCode);
            using var importPayload = await ReadJsonAsync(importResponse);
            Assert.True(importPayload.RootElement.GetProperty("success").GetBoolean());
            Assert.True(importPayload.RootElement.GetProperty("settingsImported").GetBoolean());
            Assert.Equal(1, importPayload.RootElement.GetProperty("notesImported").GetInt32());
            Assert.Equal(1, importPayload.RootElement.GetProperty("profilesImported").GetInt32());
            Assert.Equal(1, importPayload.RootElement.GetProperty("proposalsImported").GetInt32());
            Assert.True(importPayload.RootElement.GetProperty("automationsImported").GetInt32() >= 1);
            Assert.True(importPayload.RootElement.GetProperty("providerPoliciesImported").GetInt32() >= 1);
            Assert.True(importPayload.RootElement.GetProperty("managedSkillsImported").GetInt32() >= 1);
            Assert.True(importPayload.RootElement.GetProperty("skillsReloaded").GetBoolean());

            using var targetSettingsRequest = new HttpRequestMessage(HttpMethod.Get, "/admin/settings");
            targetSettingsRequest.Headers.Authorization = new AuthenticationHeaderValue("Bearer", targetHarness.AuthToken);
            using var targetSettingsResponse = await targetHarness.Client.SendAsync(targetSettingsRequest);
            Assert.Equal(HttpStatusCode.OK, targetSettingsResponse.StatusCode);
            using var targetSettingsPayload = await ReadJsonAsync(targetSettingsResponse);
            Assert.Equal("tokens", targetSettingsPayload.RootElement.GetProperty("settings").GetProperty("usageFooter").GetString());
            Assert.Equal("strict", targetSettingsPayload.RootElement.GetProperty("settings").GetProperty("allowlistSemantics").GetString());

            using var policyListRequest = new HttpRequestMessage(HttpMethod.Get, "/admin/providers/policies");
            policyListRequest.Headers.Authorization = new AuthenticationHeaderValue("Bearer", targetHarness.AuthToken);
            using var policyListResponse = await targetHarness.Client.SendAsync(policyListRequest);
            Assert.Equal(HttpStatusCode.OK, policyListResponse.StatusCode);
            using var policyPayload = await ReadJsonAsync(policyListResponse);
            Assert.Contains(
                policyPayload.RootElement.GetProperty("items").EnumerateArray().Select(static item => item.GetProperty("id").GetString()),
                static id => string.Equals(id, "pp_bundle", StringComparison.Ordinal));

            using var skillsRequest = new HttpRequestMessage(HttpMethod.Get, "/admin/skills");
            skillsRequest.Headers.Authorization = new AuthenticationHeaderValue("Bearer", targetHarness.AuthToken);
            using var skillsResponse = await targetHarness.Client.SendAsync(skillsRequest);
            Assert.Equal(HttpStatusCode.OK, skillsResponse.StatusCode);
            using var skillsPayload = await ReadJsonAsync(skillsResponse);
            Assert.Contains(
                skillsPayload.RootElement.GetProperty("skills").EnumerateArray().Select(static item => item.GetProperty("name").GetString()),
                static name => string.Equals(name, "portable-bundle-skill", StringComparison.Ordinal));

            using var noteRequest = new HttpRequestMessage(HttpMethod.Get, "/admin/memory/notes?memoryClass=project_fact&projectId=apollo");
            noteRequest.Headers.Authorization = new AuthenticationHeaderValue("Bearer", targetHarness.AuthToken);
            using var noteResponse = await targetHarness.Client.SendAsync(noteRequest);
            Assert.Equal(HttpStatusCode.OK, noteResponse.StatusCode);
            using var notePayload = await ReadJsonAsync(noteResponse);
            Assert.Single(notePayload.RootElement.GetProperty("items").EnumerateArray());

            using var profileRequest = new HttpRequestMessage(HttpMethod.Get, $"/admin/profiles/{Uri.EscapeDataString(actorId)}");
            profileRequest.Headers.Authorization = new AuthenticationHeaderValue("Bearer", targetHarness.AuthToken);
            using var profileResponse = await targetHarness.Client.SendAsync(profileRequest);
            Assert.Equal(HttpStatusCode.OK, profileResponse.StatusCode);

            using var proposalRequest = new HttpRequestMessage(HttpMethod.Get, "/admin/learning/proposals/lp_agent_bundle");
            proposalRequest.Headers.Authorization = new AuthenticationHeaderValue("Bearer", targetHarness.AuthToken);
            using var proposalResponse = await targetHarness.Client.SendAsync(proposalRequest);
            Assert.Equal(HttpStatusCode.OK, proposalResponse.StatusCode);

            using var automationRequest = new HttpRequestMessage(HttpMethod.Get, "/admin/automations/auto_agent_bundle");
            automationRequest.Headers.Authorization = new AuthenticationHeaderValue("Bearer", targetHarness.AuthToken);
            using var automationResponse = await targetHarness.Client.SendAsync(automationRequest);
            Assert.Equal(HttpStatusCode.OK, automationResponse.StatusCode);
        }
        finally
        {
            if (Directory.Exists(managedSkillRoot))
                Directory.Delete(managedSkillRoot, recursive: true);
        }
    }

    [Fact]
    public async Task HeartbeatEndpoints_PreviewSaveAndStatus_Work()
    {
        await using var harness = await CreateHarnessAsync(nonLoopbackBind: true);
        await File.WriteAllTextAsync(Path.Combine(harness.StoragePath, "memory.md"), "Prefer concise summaries.");

        var config = new HeartbeatConfigDto
        {
            Enabled = true,
            CronExpression = "@hourly",
            Timezone = "UTC",
            DeliveryChannelId = "cron",
            DeliverySubject = "Ops heartbeat",
            ModelId = "gpt-4o-mini",
            Tasks =
            [
                new HeartbeatTaskDto
                {
                    Id = "watch-critical-alerts",
                    TemplateKey = "custom",
                    Title = "Watch critical alerts",
                    Instruction = "Only report urgent findings."
                }
            ]
        };

        using var previewRequest = new HttpRequestMessage(HttpMethod.Post, "/admin/heartbeat/preview")
        {
            Content = JsonContent(JsonSerializer.Serialize(config, CoreJsonContext.Default.HeartbeatConfigDto))
        };
        previewRequest.Headers.Authorization = new AuthenticationHeaderValue("Bearer", harness.AuthToken);
        var previewResponse = await harness.Client.SendAsync(previewRequest);
        Assert.Equal(HttpStatusCode.OK, previewResponse.StatusCode);

        using var previewPayload = await ReadJsonAsync(previewResponse);
        Assert.True(Path.IsPathRooted(previewPayload.RootElement.GetProperty("configPath").GetString()!));
        Assert.True(Path.IsPathRooted(previewPayload.RootElement.GetProperty("heartbeatPath").GetString()!));
        Assert.True(Path.IsPathRooted(previewPayload.RootElement.GetProperty("memoryMarkdownPath").GetString()!));
        Assert.Equal("gpt-4o-mini", previewPayload.RootElement.GetProperty("costEstimate").GetProperty("modelId").GetString());
        Assert.Equal(0, previewPayload.RootElement.GetProperty("issues").GetArrayLength());

        using var saveRequest = new HttpRequestMessage(HttpMethod.Put, "/admin/heartbeat")
        {
            Content = JsonContent(JsonSerializer.Serialize(config, CoreJsonContext.Default.HeartbeatConfigDto))
        };
        saveRequest.Headers.Authorization = new AuthenticationHeaderValue("Bearer", harness.AuthToken);
        var saveResponse = await harness.Client.SendAsync(saveRequest);
        Assert.Equal(HttpStatusCode.OK, saveResponse.StatusCode);

        using var savePayload = await ReadJsonAsync(saveResponse);
        var configPath = savePayload.RootElement.GetProperty("configPath").GetString()!;
        var heartbeatPath = savePayload.RootElement.GetProperty("heartbeatPath").GetString()!;
        Assert.True(File.Exists(configPath));
        Assert.True(File.Exists(heartbeatPath));

        var heartbeatMarkdown = await File.ReadAllTextAsync(heartbeatPath);
        Assert.Contains("managed_by: openclaw_heartbeat_wizard", heartbeatMarkdown, StringComparison.Ordinal);
        Assert.Contains("source_hash:", heartbeatMarkdown, StringComparison.Ordinal);

        using var statusRequest = new HttpRequestMessage(HttpMethod.Get, "/admin/heartbeat/status");
        statusRequest.Headers.Authorization = new AuthenticationHeaderValue("Bearer", harness.AuthToken);
        var statusResponse = await harness.Client.SendAsync(statusRequest);
        Assert.Equal(HttpStatusCode.OK, statusResponse.StatusCode);

        using var statusPayload = await ReadJsonAsync(statusResponse);
        Assert.True(statusPayload.RootElement.GetProperty("configExists").GetBoolean());
        Assert.True(statusPayload.RootElement.GetProperty("heartbeatExists").GetBoolean());
        Assert.Equal(Path.Combine(harness.StoragePath, "memory.md"), statusPayload.RootElement.GetProperty("memoryMarkdownPath").GetString());
        Assert.Equal("cron", statusPayload.RootElement.GetProperty("config").GetProperty("deliveryChannelId").GetString());
    }

    [Fact]
    public async Task PulseEndpoints_StatusEnableDisable_Work()
    {
        await using var harness = await CreateHarnessAsync(nonLoopbackBind: true, config =>
        {
            config.Pulse.Enabled = false;
        });

        using var statusRequest = new HttpRequestMessage(HttpMethod.Get, "/admin/pulse/status");
        statusRequest.Headers.Authorization = new AuthenticationHeaderValue("Bearer", harness.AuthToken);
        var statusResponse = await harness.Client.SendAsync(statusRequest);
        statusResponse.EnsureSuccessStatusCode();
        using var statusPayload = await ReadJsonAsync(statusResponse);
        Assert.False(statusPayload.RootElement.GetProperty("enabled").GetBoolean());
        Assert.Equal("30m", statusPayload.RootElement.GetProperty("interval").GetString());

        using var enableRequest = new HttpRequestMessage(HttpMethod.Post, "/admin/pulse/enable");
        enableRequest.Headers.Authorization = new AuthenticationHeaderValue("Bearer", harness.AuthToken);
        var enableResponse = await harness.Client.SendAsync(enableRequest);
        enableResponse.EnsureSuccessStatusCode();
        using var enablePayload = await ReadJsonAsync(enableResponse);
        Assert.True(enablePayload.RootElement.GetProperty("enabled").GetBoolean());

        using var disableRequest = new HttpRequestMessage(HttpMethod.Post, "/admin/pulse/disable");
        disableRequest.Headers.Authorization = new AuthenticationHeaderValue("Bearer", harness.AuthToken);
        var disableResponse = await harness.Client.SendAsync(disableRequest);
        disableResponse.EnsureSuccessStatusCode();
        using var disablePayload = await ReadJsonAsync(disableResponse);
        Assert.False(disablePayload.RootElement.GetProperty("enabled").GetBoolean());
    }

    [Fact]
    public async Task ViewerRole_CannotReadPulseStatusOrEvents()
    {
        await using var harness = await CreateHarnessAsync(nonLoopbackBind: true);
        var viewerToken = CreateOperatorToken(harness, OperatorRoleNames.Viewer, "viewer-pulse");

        using var statusRequest = new HttpRequestMessage(HttpMethod.Get, "/admin/pulse/status");
        statusRequest.Headers.Authorization = new AuthenticationHeaderValue("Bearer", viewerToken);
        var statusResponse = await harness.Client.SendAsync(statusRequest);
        Assert.Equal(HttpStatusCode.Forbidden, statusResponse.StatusCode);

        using var eventsRequest = new HttpRequestMessage(HttpMethod.Get, "/admin/pulse/events");
        eventsRequest.Headers.Authorization = new AuthenticationHeaderValue("Bearer", viewerToken);
        var eventsResponse = await harness.Client.SendAsync(eventsRequest);
        Assert.Equal(HttpStatusCode.Forbidden, eventsResponse.StatusCode);
    }

    [Fact]
    public async Task RunNowAsync_WhenPulseUsesResidentSession_ShouldRunWithoutPreviousCallerIdentity()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var harness = await CreateHarnessAsync(nonLoopbackBind: true);
        var session = await harness.Runtime.SessionManager.GetOrCreateByIdAsync("main", "test", "user", ct);
        session.AuthenticatedUserId = "interactive-user";
        var config = new GatewayConfig { Memory = new() { StoragePath = harness.StoragePath } };
        var startup = new GatewayStartupContext
        {
            Config = config, WorkspacePath = harness.StoragePath, IsNonLoopbackBind = true,
            RuntimeState = new() { RequestedMode = "jit", EffectiveMode = GatewayRuntimeMode.Jit, DynamicCodeSupported = true }
        };
        using var service = new RuntimePulseService(config, startup, new GatewayRuntimeHolder { Runtime = harness.Runtime },
            harness.Runtime.Operations.RuntimeEvents, harness.Runtime.RuntimeMetrics, NullLogger<RuntimePulseService>.Instance);
        using var outerScope = new SessionWriteCaller("interactive-user", true).Enter();
        string? observedIdentity = "not-called";
        SessionWriteCaller? observedCaller = null;
        harness.Runtime.AgentRuntime.RunAsync(session, Arg.Any<string>(), Arg.Any<CancellationToken>()).Returns(_ =>
        {
            observedIdentity = session.AuthenticatedUserId;
            observedCaller = SessionWriteCaller.ForTool(session);
            return Task.FromResult("HEARTBEAT_OK");
        });

        var response = await service.RunNowAsync("check", ct);
        Assert.True(response.Success);
        Assert.Null(observedIdentity);
        Assert.Equal(new SessionWriteCaller(null, false), observedCaller);
        Assert.Equal("interactive-user", session.AuthenticatedUserId);
        Assert.True(SessionWriteCaller.ForTool(session).IsAdmin);
    }

    [Fact]
    public async Task PulseRunNextHeartbeat_RejectsEmptyText()
    {
        await using var harness = await CreateHarnessAsync(nonLoopbackBind: true);

        using var request = new HttpRequestMessage(HttpMethod.Post, "/admin/pulse/run")
        {
            Content = JsonContent("""{"mode":"next-heartbeat"}""")
        };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", harness.AuthToken);

        var response = await harness.Client.SendAsync(request);
        response.EnsureSuccessStatusCode();
        using var payload = await ReadJsonAsync(response);
        Assert.False(payload.RootElement.GetProperty("success").GetBoolean());
        Assert.Equal("not-queued", payload.RootElement.GetProperty("outcome").GetString());
        Assert.Equal(PulseSkipReasons.EmptyManualWake, payload.RootElement.GetProperty("skipReason").GetString());
    }

    [Fact]
    public async Task HeartbeatPreview_UsesSuggestionsAndCostEstimateVariesBySchedule()
    {
        await using var harness = await CreateHarnessAsync(nonLoopbackBind: true);

        await harness.MemoryStore.SaveNoteAsync("competitor-watch", "Check https://example.com/status for outages.", TestContext.Current.CancellationToken);
        await File.WriteAllTextAsync(Path.Combine(harness.StoragePath, "memory.md"), "Please keep checking https://example.com/status for major changes.");
        var session = await harness.Runtime.SessionManager.GetOrCreateAsync("websocket", "tester", TestContext.Current.CancellationToken);
        session.History.Add(new ChatTurn
        {
            Role = "user",
            Content = "Please monitor https://example.com/status and /tmp/competitor-alerts for changes."
        });
        await harness.Runtime.SessionManager.PersistAsync(session, TestContext.Current.CancellationToken);

        var dailyConfig = new HeartbeatConfigDto
        {
            Enabled = true,
            CronExpression = "0 9 * * *",
            Timezone = "UTC",
            DeliveryChannelId = "cron",
            ModelId = "gpt-4o-mini",
            Tasks =
            [
                new HeartbeatTaskDto
                {
                    Id = "watch-site",
                    TemplateKey = "website_monitoring",
                    Title = "Watch competitor status page",
                    Target = "https://example.com/status"
                }
            ]
        };

        using var dailyPreviewRequest = new HttpRequestMessage(HttpMethod.Post, "/admin/heartbeat/preview")
        {
            Content = JsonContent(JsonSerializer.Serialize(dailyConfig, CoreJsonContext.Default.HeartbeatConfigDto))
        };
        dailyPreviewRequest.Headers.Authorization = new AuthenticationHeaderValue("Bearer", harness.AuthToken);
        var dailyPreviewResponse = await harness.Client.SendAsync(dailyPreviewRequest);
        Assert.Equal(HttpStatusCode.OK, dailyPreviewResponse.StatusCode);

        using var dailyPayload = await ReadJsonAsync(dailyPreviewResponse);
        Assert.Contains(
            dailyPayload.RootElement.GetProperty("suggestions").EnumerateArray(),
            item => string.Equals(item.GetProperty("target").GetString(), "https://example.com/status", StringComparison.Ordinal));
        Assert.Contains(
            dailyPayload.RootElement.GetProperty("suggestions").EnumerateArray(),
            item => item.GetProperty("reason").GetString()!.Contains("memory.md", StringComparison.Ordinal));

        var dailyRuns = dailyPayload.RootElement.GetProperty("costEstimate").GetProperty("estimatedRunsPerMonth").GetInt32();

        var hourlyConfig = new HeartbeatConfigDto
        {
            Enabled = true,
            CronExpression = "@hourly",
            Timezone = "UTC",
            DeliveryChannelId = "cron",
            ModelId = "gpt-4o-mini",
            Tasks = dailyConfig.Tasks
        };

        using var hourlyPreviewRequest = new HttpRequestMessage(HttpMethod.Post, "/admin/heartbeat/preview")
        {
            Content = JsonContent(JsonSerializer.Serialize(hourlyConfig, CoreJsonContext.Default.HeartbeatConfigDto))
        };
        hourlyPreviewRequest.Headers.Authorization = new AuthenticationHeaderValue("Bearer", harness.AuthToken);
        var hourlyPreviewResponse = await harness.Client.SendAsync(hourlyPreviewRequest);
        Assert.Equal(HttpStatusCode.OK, hourlyPreviewResponse.StatusCode);

        using var hourlyPayload = await ReadJsonAsync(hourlyPreviewResponse);
        var hourlyRuns = hourlyPayload.RootElement.GetProperty("costEstimate").GetProperty("estimatedRunsPerMonth").GetInt32();

        Assert.True(hourlyRuns > dailyRuns);
    }

    [Fact]
    public async Task HeartbeatSave_InvalidConfig_ReturnsBadRequest()
    {
        await using var harness = await CreateHarnessAsync(nonLoopbackBind: true);

        var invalidConfig = new HeartbeatConfigDto
        {
            Enabled = true,
            CronExpression = "not-a-cron",
            Timezone = "Mars/Phobos",
            DeliveryChannelId = "telegram",
            Tasks = []
        };

        using var saveRequest = new HttpRequestMessage(HttpMethod.Put, "/admin/heartbeat")
        {
            Content = JsonContent(JsonSerializer.Serialize(invalidConfig, CoreJsonContext.Default.HeartbeatConfigDto))
        };
        saveRequest.Headers.Authorization = new AuthenticationHeaderValue("Bearer", harness.AuthToken);
        var saveResponse = await harness.Client.SendAsync(saveRequest);

        Assert.Equal(HttpStatusCode.BadRequest, saveResponse.StatusCode);
        using var payload = await ReadJsonAsync(saveResponse);
        Assert.NotEqual(0, payload.RootElement.GetProperty("issues").GetArrayLength());
    }

    [Fact]
    public async Task AdminSettings_Mutation_RejectsOversizedPayload()
    {
        await using var harness = await CreateHarnessAsync(nonLoopbackBind: true);

        var oversizedFooter = new string('x', 300_000);
        using var request = new HttpRequestMessage(HttpMethod.Post, "/admin/settings")
        {
            Content = JsonContent($$"""{"usageFooter":"{{oversizedFooter}}"}""")
        };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", harness.AuthToken);

        var response = await harness.Client.SendAsync(request);

        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, response.StatusCode);
    }

    [Fact]
    public async Task ChatCompletions_RequestTooLarge_Returns413()
    {
        await using var harness = await CreateHarnessAsync(nonLoopbackBind: true);

        var oversizedPrompt = new string('x', 1024 * 1024);
        using var request = new HttpRequestMessage(HttpMethod.Post, "/v1/chat/completions")
        {
            Content = JsonContent($$"""{"messages":[{"role":"user","content":"{{oversizedPrompt}}"}]}""")
        };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", harness.AuthToken);

        var response = await harness.Client.SendAsync(request);

        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, response.StatusCode);
        Assert.Equal("Request too large.", await response.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task ChatCompletions_DefaultProfileWithoutTools_RunsPromptOnlyWhenNoPresetRequested()
    {
        await using var harness = await CreateHarnessAsync(nonLoopbackBind: true, ConfigureNoToolDefaultProfile);
        Session? capturedSession = null;
        harness.Runtime.AgentRuntime.RunAsync(
                Arg.Any<Session>(),
                Arg.Any<string>(),
                Arg.Any<CancellationToken>(),
                Arg.Any<ToolApprovalCallback?>(),
                Arg.Any<JsonElement?>())
            .Returns(callInfo =>
            {
                capturedSession = callInfo.Arg<Session>();
                return Task.FromResult("plain chat ok");
            });

        using var request = new HttpRequestMessage(HttpMethod.Post, "/v1/chat/completions")
        {
            Content = JsonContent("""{"messages":[{"role":"user","content":"hello"}]}""")
        };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", harness.AuthToken);

        var response = await harness.Client.SendAsync(request);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.NotNull(capturedSession);
        Assert.Single(capturedSession!.RouteAllowedTools);
        Assert.Contains("no_implicit_tools", capturedSession.RouteAllowedTools[0], StringComparison.Ordinal);
    }

    [Fact]
    public async Task ChatCompletions_DefaultProfileWithoutTools_KeepsPresetRequestsExplicit()
    {
        await using var harness = await CreateHarnessAsync(nonLoopbackBind: true, ConfigureNoToolDefaultProfile);
        Session? capturedSession = null;
        harness.Runtime.AgentRuntime.RunAsync(
                Arg.Any<Session>(),
                Arg.Any<string>(),
                Arg.Any<CancellationToken>(),
                Arg.Any<ToolApprovalCallback?>(),
                Arg.Any<JsonElement?>())
            .Returns(callInfo =>
            {
                capturedSession = callInfo.Arg<Session>();
                return Task.FromResult("preset chat ok");
            });

        using var request = new HttpRequestMessage(HttpMethod.Post, "/v1/chat/completions")
        {
            Content = JsonContent("""{"messages":[{"role":"user","content":"use the configured preset"}]}""")
        };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", harness.AuthToken);
        request.Headers.Add("X-OpenClaw-Preset", "web");

        var response = await harness.Client.SendAsync(request);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.NotNull(capturedSession);
        Assert.Empty(capturedSession!.RouteAllowedTools);
    }

    [Fact]
    public async Task ChatCompletions_DefaultProfileWithoutTools_DoesNotSuppressToolsForLiteralModelOverride()
    {
        await using var harness = await CreateHarnessAsync(nonLoopbackBind: true, ConfigureNoToolDefaultProfile);
        Session? capturedSession = null;
        harness.Runtime.AgentRuntime.RunAsync(
                Arg.Any<Session>(),
                Arg.Any<string>(),
                Arg.Any<CancellationToken>(),
                Arg.Any<ToolApprovalCallback?>(),
                Arg.Any<JsonElement?>())
            .Returns(callInfo =>
            {
                capturedSession = callInfo.Arg<Session>();
                return Task.FromResult("override chat ok");
            });

        using var request = new HttpRequestMessage(HttpMethod.Post, "/v1/chat/completions")
        {
            Content = JsonContent("""{"model":"llama3.2:latest","messages":[{"role":"user","content":"hello"}]}""")
        };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", harness.AuthToken);

        var response = await harness.Client.SendAsync(request);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.NotNull(capturedSession);
        Assert.Equal("llama3.2:latest", capturedSession!.ModelOverride);
        Assert.Empty(capturedSession.RouteAllowedTools);
    }

    [Fact]
    public async Task ChatCompletions_DefaultProfileWithoutTools_KeepsPersistedPresetRequestsExplicit()
    {
        await using var harness = await CreateHarnessAsync(nonLoopbackBind: true, ConfigureNoToolDefaultProfile);
        var capturedSessions = new List<Session>();
        harness.Runtime.AgentRuntime.RunAsync(
                Arg.Any<Session>(),
                Arg.Any<string>(),
                Arg.Any<CancellationToken>(),
                Arg.Any<ToolApprovalCallback?>(),
                Arg.Any<JsonElement?>())
            .Returns(callInfo =>
            {
                capturedSessions.Add(callInfo.Arg<Session>());
                return Task.FromResult("stable preset chat ok");
            });

        const string stableSessionId = "stable-preset-session";
        using var firstRequest = new HttpRequestMessage(HttpMethod.Post, "/v1/chat/completions")
        {
            Content = JsonContent("""{"messages":[{"role":"user","content":"set preset"}]}""")
        };
        firstRequest.Headers.Authorization = new AuthenticationHeaderValue("Bearer", harness.AuthToken);
        firstRequest.Headers.Add("X-OpenClaw-Session-Id", stableSessionId);
        firstRequest.Headers.Add("X-OpenClaw-Preset", "web");

        using var firstResponse = await harness.Client.SendAsync(firstRequest);
        Assert.Equal(HttpStatusCode.OK, firstResponse.StatusCode);

        using var secondRequest = new HttpRequestMessage(HttpMethod.Post, "/v1/chat/completions")
        {
            Content = JsonContent("""{"messages":[{"role":"user","content":"follow up"}]}""")
        };
        secondRequest.Headers.Authorization = new AuthenticationHeaderValue("Bearer", harness.AuthToken);
        secondRequest.Headers.Add("X-OpenClaw-Session-Id", stableSessionId);

        using var secondResponse = await harness.Client.SendAsync(secondRequest);

        Assert.Equal(HttpStatusCode.OK, secondResponse.StatusCode);
        Assert.Equal(2, capturedSessions.Count);
        Assert.Empty(capturedSessions[1].RouteAllowedTools);

        var activeSession = await FindStableSessionAsync(harness, stableSessionId);
        Assert.NotNull(activeSession);
        Assert.True(harness.Runtime.SessionManager.RemoveActive(activeSession!.Id));
    }

    [Fact]
    public async Task ChatCompletions_StableSession_DoesNotDuplicatePersistedHistory()
    {
        await using var harness = await CreateHarnessAsync(nonLoopbackBind: true);
        harness.Runtime.AgentRuntime.RunAsync(
                Arg.Any<Session>(),
                Arg.Any<string>(),
                Arg.Any<CancellationToken>(),
                Arg.Any<ToolApprovalCallback?>(),
                Arg.Any<JsonElement?>())
            .Returns(callInfo =>
            {
                var session = callInfo.Arg<Session>();
                var userMessage = callInfo.ArgAt<string>(1);
                session.History.Add(new ChatTurn { Role = "user", Content = userMessage });
                var response = $"history:{session.History.Count}";
                session.History.Add(new ChatTurn { Role = "assistant", Content = response });
                return Task.FromResult(response);
            });

        const string stableSessionId = "stable-chat-session";

        using var firstRequest = new HttpRequestMessage(HttpMethod.Post, "/v1/chat/completions")
        {
            Content = JsonContent("""
                {
                  "messages": [
                    { "role": "system", "content": "You are helpful." },
                    { "role": "user", "content": "hello" }
                  ]
                }
                """)
        };
        firstRequest.Headers.Authorization = new AuthenticationHeaderValue("Bearer", harness.AuthToken);
        firstRequest.Headers.Add("X-OpenClaw-Session-Id", stableSessionId);

        var firstResponse = await harness.Client.SendAsync(firstRequest);
        Assert.Equal(HttpStatusCode.OK, firstResponse.StatusCode);
        using var firstPayload = await ReadJsonAsync(firstResponse);
        Assert.Equal(
            "history:2",
            firstPayload.RootElement.GetProperty("choices")[0].GetProperty("message").GetProperty("content").GetString());

        using var secondRequest = new HttpRequestMessage(HttpMethod.Post, "/v1/chat/completions")
        {
            Content = JsonContent("""
                {
                  "messages": [
                    { "role": "system", "content": "You are helpful." },
                    { "role": "user", "content": "hello" },
                    { "role": "assistant", "content": "history:2" },
                    { "role": "user", "content": "follow up" }
                  ]
                }
                """)
        };
        secondRequest.Headers.Authorization = new AuthenticationHeaderValue("Bearer", harness.AuthToken);
        secondRequest.Headers.Add("X-OpenClaw-Session-Id", stableSessionId);

        var secondResponse = await harness.Client.SendAsync(secondRequest);
        Assert.Equal(HttpStatusCode.OK, secondResponse.StatusCode);
        using var secondPayload = await ReadJsonAsync(secondResponse);
        Assert.Equal(
            "history:4",
            secondPayload.RootElement.GetProperty("choices")[0].GetProperty("message").GetProperty("content").GetString());

        var activeSession = await FindStableSessionAsync(harness, stableSessionId);
        Assert.NotNull(activeSession);

        var persisted = await harness.MemoryStore.GetSessionAsync(activeSession!.Id, TestContext.Current.CancellationToken);
        Assert.NotNull(persisted);
        Assert.Collection(
            persisted!.History,
            turn =>
            {
                Assert.Equal("system", turn.Role);
                Assert.Equal("You are helpful.", turn.Content);
            },
            turn =>
            {
                Assert.Equal("user", turn.Role);
                Assert.Equal("hello", turn.Content);
            },
            turn =>
            {
                Assert.Equal("assistant", turn.Role);
                Assert.Equal("history:2", turn.Content);
            },
            turn =>
            {
                Assert.Equal("user", turn.Role);
                Assert.Equal("follow up", turn.Content);
            },
            turn =>
            {
                Assert.Equal("assistant", turn.Role);
                Assert.Equal("history:4", turn.Content);
            });

        Assert.True(harness.Runtime.SessionManager.RemoveActive(activeSession.Id));
    }

    [Fact]
    public async Task ChatCompletions_StableSession_ReturnsResponseWhenPersistenceFails()
    {
        await using var harness = await CreateHarnessAsync(
            nonLoopbackBind: true,
            memoryStoreFactory: storagePath => new FailingSaveMemoryStore(new FileMemoryStore(storagePath, maxCachedSessions: 8)));
        harness.Runtime.AgentRuntime.RunAsync(
                Arg.Any<Session>(),
                Arg.Any<string>(),
                Arg.Any<CancellationToken>(),
                Arg.Any<ToolApprovalCallback?>(),
                Arg.Any<JsonElement?>())
            .Returns(callInfo =>
            {
                var session = callInfo.Arg<Session>();
                var userMessage = callInfo.ArgAt<string>(1);
                session.History.Add(new ChatTurn { Role = "user", Content = userMessage });
                session.History.Add(new ChatTurn { Role = "assistant", Content = "ok" });
                return Task.FromResult("ok");
            });

        using var request = new HttpRequestMessage(HttpMethod.Post, "/v1/chat/completions")
        {
            Content = JsonContent("""
                {
                  "messages": [
                    { "role": "user", "content": "hello" }
                  ]
                }
                """)
        };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", harness.AuthToken);
        request.Headers.Add("X-OpenClaw-Session-Id", "stable-save-failure");

        var response = await harness.Client.SendAsync(request);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var payload = await ReadJsonAsync(response);
        Assert.Equal(
            "ok",
            payload.RootElement.GetProperty("choices")[0].GetProperty("message").GetProperty("content").GetString());

        var activeSession = await FindStableSessionAsync(harness, "stable-save-failure");
        Assert.NotNull(activeSession);
        Assert.True(harness.Runtime.SessionManager.RemoveActive(activeSession!.Id));
    }

    [Fact]
    public async Task ChatCompletions_StableSession_PersistsHistoryWhenRequestAborts()
    {
        await using var harness = await CreateHarnessAsync(nonLoopbackBind: true);
        var agentEntered = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);

        harness.Runtime.AgentRuntime.RunAsync(
                Arg.Any<Session>(),
                Arg.Any<string>(),
                Arg.Any<CancellationToken>(),
                Arg.Any<ToolApprovalCallback?>(),
                Arg.Any<JsonElement?>())
            .Returns(async callInfo =>
            {
                var session = callInfo.Arg<Session>();
                var userMessage = callInfo.ArgAt<string>(1);
                var ct = callInfo.ArgAt<CancellationToken>(2);
                session.History.Add(new ChatTurn { Role = "user", Content = userMessage });
                session.History.Add(new ChatTurn { Role = "assistant", Content = "partial before abort" });
                agentEntered.TrySetResult(session.Id);
                await Task.Delay(Timeout.InfiniteTimeSpan, ct);
                return "unreachable";
            });

        using var request = CreateStableChatCompletionRequest("stable-chat-abort", "hello", harness.AuthToken);
        using var abortCts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var responseTask = harness.Client.SendAsync(request, abortCts.Token);

        var sessionId = await agentEntered.Task.WaitAsync(TimeSpan.FromSeconds(2));
        abortCts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => responseTask.WaitAsync(TimeSpan.FromSeconds(2)));

        var persisted = await WaitForPersistedSessionAsync(harness.MemoryStore, sessionId, TimeSpan.FromSeconds(2));
        Assert.Equal("stable-chat-abort", persisted.StableSessionBinding?.ExternalSessionId);
        Assert.Collection(
            persisted.History,
            turn =>
            {
                Assert.Equal("user", turn.Role);
                Assert.Equal("hello", turn.Content);
            },
            turn =>
            {
                Assert.Equal("assistant", turn.Role);
                Assert.Equal("partial before abort", turn.Content);
            });

        Assert.True(harness.Runtime.SessionManager.RemoveActive(sessionId));
    }

    [Fact]
    public async Task ChatCompletions_StableSession_RejectsUnsafeStableSessionId()
    {
        await using var harness = await CreateHarnessAsync(nonLoopbackBind: false);

        using var request = new HttpRequestMessage(HttpMethod.Post, "/v1/chat/completions")
        {
            Content = JsonContent("""{"messages":[{"role":"user","content":"hello"}]}""")
        };
        request.Headers.Add("X-OpenClaw-Session-Id", "../escape-target");

        var response = await harness.Client.SendAsync(request);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Contains("unsafe stable session id", await response.Content.ReadAsStringAsync(), StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task ChatCompletions_StableSession_NamespacesByRequester()
    {
        await using var harness = await CreateHarnessAsync(nonLoopbackBind: false);
        harness.Runtime.AgentRuntime.RunAsync(
                Arg.Any<Session>(),
                Arg.Any<string>(),
                Arg.Any<CancellationToken>(),
                Arg.Any<ToolApprovalCallback?>(),
                Arg.Any<JsonElement?>())
            .Returns(callInfo =>
            {
                var session = callInfo.Arg<Session>();
                var userMessage = callInfo.ArgAt<string>(1);
                session.History.Add(new ChatTurn { Role = "user", Content = userMessage });
                var response = $"ok:{session.Id}";
                session.History.Add(new ChatTurn { Role = "assistant", Content = response });
                return Task.FromResult(response);
            });

        const string stableSessionId = "shared-stable-session";

        using var firstRequest = new HttpRequestMessage(HttpMethod.Post, "/v1/chat/completions")
        {
            Content = JsonContent("""{"messages":[{"role":"user","content":"hello"}]}""")
        };
        firstRequest.Headers.Authorization = new AuthenticationHeaderValue("Bearer", "owner-token");
        firstRequest.Headers.Add("X-OpenClaw-Session-Id", stableSessionId);

        using var firstResponse = await harness.Client.SendAsync(firstRequest);
        Assert.Equal(HttpStatusCode.OK, firstResponse.StatusCode);

        using var secondRequest = new HttpRequestMessage(HttpMethod.Post, "/v1/chat/completions")
        {
            Content = JsonContent("""{"messages":[{"role":"user","content":"hello again"}]}""")
        };
        secondRequest.Headers.Authorization = new AuthenticationHeaderValue("Bearer", "different-owner-token");
        secondRequest.Headers.Add("X-OpenClaw-Session-Id", stableSessionId);

        using var secondResponse = await harness.Client.SendAsync(secondRequest);
        Assert.Equal(HttpStatusCode.OK, secondResponse.StatusCode);

        var stableSessions = (await harness.Runtime.SessionManager.ListActiveAsync(TestContext.Current.CancellationToken))
            .Where(session => string.Equals(session.StableSessionBinding?.ExternalSessionId, stableSessionId, StringComparison.Ordinal))
            .OrderBy(session => session.SenderId, StringComparer.Ordinal)
            .ToArray();

        Assert.Equal(2, stableSessions.Length);
        Assert.All(stableSessions, session =>
        {
            Assert.Equal(stableSessionId, session.StableSessionBinding?.ExternalSessionId);
            Assert.Equal(session.SenderId, session.StableSessionBinding?.OwnerKey);
        });
        Assert.NotEqual(stableSessions[0].Id, stableSessions[1].Id);
        Assert.NotEqual(
            stableSessions[0].StableSessionBinding?.Namespace,
            stableSessions[1].StableSessionBinding?.Namespace);

        using var adminRequest = new HttpRequestMessage(HttpMethod.Get, $"/admin/sessions?search={Uri.EscapeDataString(stableSessionId)}");
        adminRequest.Headers.Authorization = new AuthenticationHeaderValue("Bearer", harness.AuthToken);
        using var adminResponse = await harness.Client.SendAsync(adminRequest);
        Assert.Equal(HttpStatusCode.OK, adminResponse.StatusCode);

        using var adminPayload = await ReadJsonAsync(adminResponse);
        var activeSessions = adminPayload.RootElement.GetProperty("active").EnumerateArray().ToArray();
        Assert.Equal(2, activeSessions.Length);
        Assert.All(activeSessions, item =>
        {
            Assert.Equal(stableSessionId, item.GetProperty("stableSessionId").GetString());
            Assert.False(string.IsNullOrWhiteSpace(item.GetProperty("stableSessionNamespace").GetString()));
            Assert.False(string.IsNullOrWhiteSpace(item.GetProperty("stableSessionOwnerKey").GetString()));
        });
    }

    [Fact]
    public async Task ChatCompletions_StableSession_BindingConflict_ReleasesSessionLock()
    {
        await using var harness = await CreateHarnessAsync(nonLoopbackBind: false);
        const string stableSessionId = "binding-conflict-chat";
        const string bearerToken = "owner-token";
        var requesterKey = CreateHttpRequesterKey(bearerToken);
        var binding = CreateStableSessionBinding(stableSessionId, requesterKey);
        var scopedSessionId = BuildScopedStableSessionId(binding);
        var conflictingSession = await harness.Runtime.SessionManager.GetOrCreateByIdAsync(
            scopedSessionId,
            "openai-http",
            "another-requester",
            TestContext.Current.CancellationToken);
        conflictingSession.StableSessionBinding = new StableSessionBindingInfo
        {
            ExternalSessionId = stableSessionId,
            Namespace = binding.Namespace,
            OwnerKey = "another-requester",
            BoundAtUtc = DateTimeOffset.UtcNow
        };

        using var request = CreateStableChatCompletionRequest(stableSessionId, "hello", bearerToken);
        using var response = await harness.Client.SendAsync(request);

        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        Assert.Contains("belongs to another requester scope", await response.Content.ReadAsStringAsync(), StringComparison.OrdinalIgnoreCase);

        await AssertSessionLockReleasedAsync(harness, scopedSessionId);
    }

    [Fact]
    public async Task ChatCompletions_StableSession_SerializesConcurrentRequests()
    {
        await using var harness = await CreateHarnessAsync(nonLoopbackBind: false);
        var firstInvocationStarted = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseFirstInvocation = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var callCount = 0;
        var inFlight = 0;
        var maxInFlight = 0;

        harness.Runtime.AgentRuntime.RunAsync(
                Arg.Any<Session>(),
                Arg.Any<string>(),
                Arg.Any<CancellationToken>(),
                Arg.Any<ToolApprovalCallback?>(),
                Arg.Any<JsonElement?>())
            .Returns(async callInfo =>
            {
                var currentInFlight = Interlocked.Increment(ref inFlight);
                UpdateMax(ref maxInFlight, currentInFlight);
                var invocation = Interlocked.Increment(ref callCount);
                try
                {
                    if (invocation == 1)
                    {
                        firstInvocationStarted.TrySetResult(true);
                        await releaseFirstInvocation.Task;
                    }

                    var session = callInfo.Arg<Session>();
                    var userMessage = callInfo.ArgAt<string>(1);
                    session.History.Add(new ChatTurn { Role = "user", Content = userMessage });
                    var response = $"history:{session.History.Count}";
                    session.History.Add(new ChatTurn { Role = "assistant", Content = response });
                    return response;
                }
                finally
                {
                    Interlocked.Decrement(ref inFlight);
                }
            });

        const string stableSessionId = "serialized-stable-session";
        var firstRequest = CreateStableChatCompletionRequest(stableSessionId, "first", bearerToken: "shared-owner");
        var secondRequest = CreateStableChatCompletionRequest(stableSessionId, "second", bearerToken: "shared-owner");

        var firstResponseTask = harness.Client.SendAsync(firstRequest);
        await firstInvocationStarted.Task;

        var secondResponseTask = harness.Client.SendAsync(secondRequest);
        await Task.Delay(100);
        Assert.Equal(1, Volatile.Read(ref maxInFlight));

        releaseFirstInvocation.SetResult(true);

        using var firstResponse = await firstResponseTask;
        using var secondResponse = await secondResponseTask;
        Assert.Equal(HttpStatusCode.OK, firstResponse.StatusCode);
        Assert.Equal(HttpStatusCode.OK, secondResponse.StatusCode);
        Assert.Equal(2, Volatile.Read(ref callCount));
        Assert.Equal(1, Volatile.Read(ref maxInFlight));

        var activeSession = await FindStableSessionAsync(harness, stableSessionId);
        Assert.NotNull(activeSession);

        var persisted = await harness.MemoryStore.GetSessionAsync(activeSession!.Id, TestContext.Current.CancellationToken);
        Assert.NotNull(persisted);
        Assert.Collection(
            persisted!.History,
            turn => Assert.Equal("first", turn.Content),
            turn => Assert.Equal("history:1", turn.Content),
            turn => Assert.Equal("second", turn.Content),
            turn => Assert.Equal("history:3", turn.Content));
    }

    [Fact]
    public async Task Responses_StableSession_AccumulatesPersistedHistory()
    {
        await using var harness = await CreateHarnessAsync(nonLoopbackBind: true);
        harness.Runtime.AgentRuntime.RunAsync(
                Arg.Any<Session>(),
                Arg.Any<string>(),
                Arg.Any<CancellationToken>(),
                Arg.Any<ToolApprovalCallback?>(),
                Arg.Any<JsonElement?>())
            .Returns(callInfo =>
            {
                var session = callInfo.Arg<Session>();
                var userMessage = callInfo.ArgAt<string>(1);
                session.History.Add(new ChatTurn { Role = "user", Content = userMessage });
                var response = $"history:{session.History.Count}";
                session.History.Add(new ChatTurn { Role = "assistant", Content = response });
                return Task.FromResult(response);
            });

        const string stableSessionId = "stable-responses-session";

        using var firstRequest = new HttpRequestMessage(HttpMethod.Post, "/v1/responses")
        {
            Content = JsonContent("""{"input":"hello"}""")
        };
        firstRequest.Headers.Authorization = new AuthenticationHeaderValue("Bearer", harness.AuthToken);
        firstRequest.Headers.Add("X-OpenClaw-Session-Id", stableSessionId);

        var firstResponse = await harness.Client.SendAsync(firstRequest);
        Assert.Equal(HttpStatusCode.OK, firstResponse.StatusCode);
        using var firstPayload = await ReadJsonAsync(firstResponse);
        // Unlike chat completions, /v1/responses does not hydrate request history into the session,
        // so the stub sees an empty session on the first turn (count is 1 after appending the user).
        Assert.Equal(
            "history:1",
            GetResponsesAssistantText(firstPayload.RootElement));

        using var secondRequest = new HttpRequestMessage(HttpMethod.Post, "/v1/responses")
        {
            Content = JsonContent("""{"input":"follow up"}""")
        };
        secondRequest.Headers.Authorization = new AuthenticationHeaderValue("Bearer", harness.AuthToken);
        secondRequest.Headers.Add("X-OpenClaw-Session-Id", stableSessionId);

        var secondResponse = await harness.Client.SendAsync(secondRequest);
        Assert.Equal(HttpStatusCode.OK, secondResponse.StatusCode);
        using var secondPayload = await ReadJsonAsync(secondResponse);
        Assert.Equal(
            "history:3",
            GetResponsesAssistantText(secondPayload.RootElement));

        var activeSession = await FindStableSessionAsync(harness, stableSessionId);
        Assert.NotNull(activeSession);

        var persisted = await harness.MemoryStore.GetSessionAsync(activeSession!.Id, TestContext.Current.CancellationToken);
        Assert.NotNull(persisted);
        Assert.Collection(
            persisted!.History,
            turn =>
            {
                Assert.Equal("user", turn.Role);
                Assert.Equal("hello", turn.Content);
            },
            turn =>
            {
                Assert.Equal("assistant", turn.Role);
                Assert.Equal("history:1", turn.Content);
            },
            turn =>
            {
                Assert.Equal("user", turn.Role);
                Assert.Equal("follow up", turn.Content);
            },
            turn =>
            {
                Assert.Equal("assistant", turn.Role);
                Assert.Equal("history:3", turn.Content);
            });

        Assert.True(harness.Runtime.SessionManager.RemoveActive(activeSession.Id));
    }

    [Fact]
    public async Task Responses_StableSession_BindingConflict_ReleasesSessionLock()
    {
        await using var harness = await CreateHarnessAsync(nonLoopbackBind: true);
        const string stableSessionId = "binding-conflict-responses";
        var bearerToken = harness.AuthToken;
        var requesterKey = CreateHttpRequesterKey(bearerToken);
        var binding = CreateStableSessionBinding(stableSessionId, requesterKey);
        var scopedSessionId = BuildScopedStableSessionId(binding);
        var conflictingSession = await harness.Runtime.SessionManager.GetOrCreateByIdAsync(
            scopedSessionId,
            "openai-responses",
            "another-requester",
            TestContext.Current.CancellationToken);
        conflictingSession.StableSessionBinding = new StableSessionBindingInfo
        {
            ExternalSessionId = stableSessionId,
            Namespace = binding.Namespace,
            OwnerKey = "another-requester",
            BoundAtUtc = DateTimeOffset.UtcNow
        };

        using var request = new HttpRequestMessage(HttpMethod.Post, "/v1/responses")
        {
            Content = JsonContent("""{"input":"hello"}""")
        };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearerToken);
        request.Headers.Add("X-OpenClaw-Session-Id", stableSessionId);

        using var response = await harness.Client.SendAsync(request);

        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        Assert.Contains("belongs to another requester scope", await response.Content.ReadAsStringAsync(), StringComparison.OrdinalIgnoreCase);

        await AssertSessionLockReleasedAsync(harness, scopedSessionId);
    }

    [Fact]
    public async Task Responses_StableSession_ReturnsResponseWhenPersistenceFails()
    {
        await using var harness = await CreateHarnessAsync(
            nonLoopbackBind: true,
            memoryStoreFactory: storagePath => new FailingSaveMemoryStore(new FileMemoryStore(storagePath, maxCachedSessions: 8)));
        harness.Runtime.AgentRuntime.RunAsync(
                Arg.Any<Session>(),
                Arg.Any<string>(),
                Arg.Any<CancellationToken>(),
                Arg.Any<ToolApprovalCallback?>(),
                Arg.Any<JsonElement?>())
            .Returns(callInfo =>
            {
                var session = callInfo.Arg<Session>();
                var userMessage = callInfo.ArgAt<string>(1);
                session.History.Add(new ChatTurn { Role = "user", Content = userMessage });
                session.History.Add(new ChatTurn { Role = "assistant", Content = "ok" });
                return Task.FromResult("ok");
            });

        using var request = new HttpRequestMessage(HttpMethod.Post, "/v1/responses")
        {
            Content = JsonContent("""{"input":"hello"}""")
        };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", harness.AuthToken);
        request.Headers.Add("X-OpenClaw-Session-Id", "stable-responses-save-failure");

        var response = await harness.Client.SendAsync(request);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var payload = await ReadJsonAsync(response);
        Assert.Equal("ok", GetResponsesAssistantText(payload.RootElement));

        var activeSession = await FindStableSessionAsync(harness, "stable-responses-save-failure");
        Assert.NotNull(activeSession);
        Assert.True(harness.Runtime.SessionManager.RemoveActive(activeSession!.Id));
    }

    [Fact]
    public async Task Responses_StableSession_PersistsHistoryWhenRequestAborts()
    {
        await using var harness = await CreateHarnessAsync(nonLoopbackBind: true);
        var agentEntered = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);

        harness.Runtime.AgentRuntime.RunAsync(
                Arg.Any<Session>(),
                Arg.Any<string>(),
                Arg.Any<CancellationToken>(),
                Arg.Any<ToolApprovalCallback?>(),
                Arg.Any<JsonElement?>())
            .Returns(async callInfo =>
            {
                var session = callInfo.Arg<Session>();
                var userMessage = callInfo.ArgAt<string>(1);
                var ct = callInfo.ArgAt<CancellationToken>(2);
                session.History.Add(new ChatTurn { Role = "user", Content = userMessage });
                session.History.Add(new ChatTurn { Role = "assistant", Content = "partial response before abort" });
                agentEntered.TrySetResult(session.Id);
                await Task.Delay(Timeout.InfiniteTimeSpan, ct);
                return "unreachable";
            });

        using var request = new HttpRequestMessage(HttpMethod.Post, "/v1/responses")
        {
            Content = JsonContent("""{"input":"hello"}""")
        };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", harness.AuthToken);
        request.Headers.Add("X-OpenClaw-Session-Id", "stable-responses-abort");
        using var abortCts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var responseTask = harness.Client.SendAsync(request, abortCts.Token);

        var sessionId = await agentEntered.Task.WaitAsync(TimeSpan.FromSeconds(2));
        abortCts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => responseTask.WaitAsync(TimeSpan.FromSeconds(2)));

        var persisted = await WaitForPersistedSessionAsync(harness.MemoryStore, sessionId, TimeSpan.FromSeconds(2));
        Assert.Equal("stable-responses-abort", persisted.StableSessionBinding?.ExternalSessionId);
        Assert.Collection(
            persisted.History,
            turn =>
            {
                Assert.Equal("user", turn.Role);
                Assert.Equal("hello", turn.Content);
            },
            turn =>
            {
                Assert.Equal("assistant", turn.Role);
                Assert.Equal("partial response before abort", turn.Content);
            });

        Assert.True(harness.Runtime.SessionManager.RemoveActive(sessionId));
    }

    [Fact]
    public async Task ChatCompletions_NonStreaming_OpenAiHttpApprovalWaitsForApprovalAndResumes()
    {
        await using var harness = await CreateHarnessAsync(nonLoopbackBind: true, config =>
        {
            config.Security.RequireRequesterMatchForHttpToolApproval = true;
        });
        harness.Runtime.AgentRuntime.RunAsync(
                Arg.Any<Session>(),
                Arg.Any<string>(),
                Arg.Any<CancellationToken>(),
                Arg.Any<ToolApprovalCallback?>(),
                Arg.Any<JsonElement?>())
            .Returns(callInfo => WaitForToolApprovalAsync(
                callInfo.ArgAt<ToolApprovalCallback?>(3),
                callInfo.ArgAt<CancellationToken>(2),
                approvedText: "approved via openai-http",
                deniedText: "denied via openai-http"));

        using var request = new HttpRequestMessage(HttpMethod.Post, "/v1/chat/completions")
        {
            Content = JsonContent("""{"messages":[{"role":"user","content":"hello"}]}""")
        };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", harness.AuthToken);

        var responseTask = harness.Client.SendAsync(request);
        var approval = await WaitForPendingApprovalAsync(harness.Runtime.ToolApprovalService, "openai-http");

        Assert.Equal("openai-http", approval.ChannelId);
        Assert.Equal("shell", approval.ToolName);

        using var approvalResponse = await SubmitApprovalDecisionAsync(harness.Client, harness.AuthToken, approval, approved: true);
        Assert.Equal(HttpStatusCode.OK, approvalResponse.StatusCode);

        using var response = await responseTask;
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var payload = await ReadJsonAsync(response);
        Assert.Equal(
            "approved via openai-http",
            payload.RootElement.GetProperty("choices")[0].GetProperty("message").GetProperty("content").GetString());

        var decision = harness.Runtime.ApprovalAuditStore.Query(new ApprovalHistoryQuery { Limit = 10, ChannelId = "openai-http" })
            .Single(item => item.EventType == "decision");
        Assert.Equal("http_requester", decision.DecisionSource);
        Assert.True(decision.Approved);
    }

    [Fact]
    public async Task ChatCompletions_Streaming_OpenAiHttpApprovalDenialReturnsToolFailureContent()
    {
        await using var harness = await CreateHarnessAsync(nonLoopbackBind: true, config =>
        {
            config.Security.RequireRequesterMatchForHttpToolApproval = true;
        });
        harness.Runtime.AgentRuntime.RunStreamingAsync(
                Arg.Any<Session>(),
                Arg.Any<string>(),
                Arg.Any<CancellationToken>(),
                Arg.Any<ToolApprovalCallback?>())
            .Returns(callInfo => StreamToolApprovalAsync(
                callInfo.ArgAt<ToolApprovalCallback?>(3),
                callInfo.ArgAt<CancellationToken>(2),
                approvedText: "tool approved by reviewer",
                deniedText: "tool denied by reviewer"));

        using var request = new HttpRequestMessage(HttpMethod.Post, "/v1/chat/completions")
        {
            Content = JsonContent("""{"messages":[{"role":"user","content":"hello"}],"stream":true}""")
        };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", harness.AuthToken);

        var responseTask = harness.Client.SendAsync(request);
        var approval = await WaitForPendingApprovalAsync(harness.Runtime.ToolApprovalService, "openai-http");

        using var denialResponse = await SubmitApprovalDecisionAsync(harness.Client, harness.AuthToken, approval, approved: false);
        Assert.Equal(HttpStatusCode.OK, denialResponse.StatusCode);

        using var response = await responseTask;
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("text/event-stream", response.Content.Headers.ContentType?.MediaType);
        var payload = await response.Content.ReadAsStringAsync();
        Assert.Contains("tool denied by reviewer", payload, StringComparison.Ordinal);
        Assert.Contains("openclaw_tool_result", payload, StringComparison.Ordinal);
        Assert.Contains("data: [DONE]", payload, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Responses_NonStreaming_OpenAiHttpApprovalTimeoutReturnsDeniedResultAndRecordsTimeout()
    {
        await using var harness = await CreateHarnessAsync(nonLoopbackBind: true, config =>
        {
            config.Security.RequireRequesterMatchForHttpToolApproval = true;
            config.Tooling.ToolApprovalTimeoutSeconds = 5;
        });
        harness.Runtime.AgentRuntime.RunAsync(
                Arg.Any<Session>(),
                Arg.Any<string>(),
                Arg.Any<CancellationToken>(),
                Arg.Any<ToolApprovalCallback?>(),
                Arg.Any<JsonElement?>())
            .Returns(callInfo => WaitForToolApprovalAsync(
                callInfo.ArgAt<ToolApprovalCallback?>(3),
                callInfo.ArgAt<CancellationToken>(2),
                approvedText: "approved via responses",
                deniedText: "approval timed out"));

        using var request = new HttpRequestMessage(HttpMethod.Post, "/v1/responses")
        {
            Content = JsonContent("""{"input":"hello"}""")
        };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", harness.AuthToken);

        var responseTask = harness.Client.SendAsync(request);
        var approval = await WaitForPendingApprovalAsync(harness.Runtime.ToolApprovalService, "openai-http");

        Assert.Equal("openai-http", approval.ChannelId);

        using var response = await responseTask;
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var payload = await ReadJsonAsync(response);
        Assert.Equal("approval timed out", GetResponsesAssistantText(payload.RootElement));

        var decision = harness.Runtime.ApprovalAuditStore.Query(new ApprovalHistoryQuery { Limit = 10, ChannelId = "openai-http" })
            .Single(item => item.EventType == "decision");
        Assert.Equal("timeout", decision.DecisionSource);
        Assert.False(decision.Approved);

        var governance = await CreateGovernanceLedgerService(harness)
            .ListAsync(new GovernanceLedgerListQuery { SessionId = approval.SessionId, Decision = GovernanceDecisions.Expired }, TestContext.Current.CancellationToken);
        var expired = Assert.Single(governance);
        Assert.Equal(GovernanceDecisionStatuses.Expired, expired.Status);
        Assert.Equal(approval.ApprovalId, expired.ApprovalId);
    }

    [Fact]
    public async Task Responses_Streaming_OpenAiHttpApprovalWaitsForApprovalAndResumes()
    {
        await using var harness = await CreateHarnessAsync(nonLoopbackBind: true, config =>
        {
            config.Security.RequireRequesterMatchForHttpToolApproval = true;
        });
        harness.Runtime.AgentRuntime.RunStreamingAsync(
                Arg.Any<Session>(),
                Arg.Any<string>(),
                Arg.Any<CancellationToken>(),
                Arg.Any<ToolApprovalCallback?>())
            .Returns(callInfo => StreamToolApprovalAsync(
                callInfo.ArgAt<ToolApprovalCallback?>(3),
                callInfo.ArgAt<CancellationToken>(2),
                approvedText: "tool approved by reviewer",
                deniedText: "tool denied by reviewer"));

        using var request = new HttpRequestMessage(HttpMethod.Post, "/v1/responses")
        {
            Content = JsonContent("""{"input":"hello","stream":true}""")
        };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", harness.AuthToken);

        var responseTask = harness.Client.SendAsync(request);
        var approval = await WaitForPendingApprovalAsync(harness.Runtime.ToolApprovalService, "openai-http");

        using var approvalResponse = await SubmitApprovalDecisionAsync(harness.Client, harness.AuthToken, approval, approved: true);
        Assert.Equal(HttpStatusCode.OK, approvalResponse.StatusCode);

        using var response = await responseTask;
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("text/event-stream", response.Content.Headers.ContentType?.MediaType);
        var payload = await response.Content.ReadAsStringAsync();
        Assert.Contains("response.openclaw_tool_result", payload, StringComparison.Ordinal);
        Assert.Contains("tool approved by reviewer", payload, StringComparison.Ordinal);
        Assert.Contains("response.completed", payload, StringComparison.Ordinal);
    }

    private static string GetResponsesAssistantText(JsonElement root)
    {
        foreach (var item in root.GetProperty("output").EnumerateArray())
        {
            if (item.GetProperty("type").GetString() != "message")
                continue;
            return item.GetProperty("content")[0].GetProperty("text").GetString()!;
        }

        throw new InvalidOperationException("No assistant message in responses output.");
    }

    [Fact]
    public async Task GenericWebhook_HmacAndIdempotencyUseFullBody_WhenPromptBodyIsTruncated()
    {
        await using var harness = await CreateHarnessAsync(
            nonLoopbackBind: true,
            configure: config =>
            {
                config.Webhooks.Enabled = true;
                config.Webhooks.Endpoints["alerts"] = new WebhookEndpointConfig
                {
                    Secret = "raw:test-secret",
                    ValidateHmac = true,
                    MaxRequestBytes = 4096,
                    MaxBodyLength = 20,
                    PromptTemplate = "Webhook received:\n{body}"
                };
            });

        const string body1 = """{"payload":"12345678901234567890AAAA"}""";
        const string body2 = """{"payload":"12345678901234567890BBBB"}""";

        var first = await PostWebhookAsync(harness.Client, "alerts", body1, "test-secret");
        var second = await PostWebhookAsync(harness.Client, "alerts", body2, "test-secret");
        var duplicate = await PostWebhookAsync(harness.Client, "alerts", body1, "test-secret");

        Assert.Equal(HttpStatusCode.Accepted, first.StatusCode);
        Assert.Equal("Webhook queued.", await first.Content.ReadAsStringAsync());

        Assert.Equal(HttpStatusCode.Accepted, second.StatusCode);
        Assert.Equal("Webhook queued.", await second.Content.ReadAsStringAsync());

        Assert.Equal(HttpStatusCode.Accepted, duplicate.StatusCode);
        Assert.Equal("Webhook already processed.", await duplicate.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task ToolsApprovals_AndHistory_AreServed()
    {
        await using var harness = await CreateHarnessAsync(nonLoopbackBind: true);
        var approval = harness.Runtime.ToolApprovalService.Create("sess1", "telegram", "sender1", "shell", """{"cmd":"ls"}""", TimeSpan.FromMinutes(5));
        harness.Runtime.ApprovalAuditStore.RecordCreated(approval);

        using var approvalsRequest = new HttpRequestMessage(HttpMethod.Get, "/tools/approvals");
        approvalsRequest.Headers.Authorization = new AuthenticationHeaderValue("Bearer", harness.AuthToken);
        var approvalsResponse = await harness.Client.SendAsync(approvalsRequest);
        Assert.Equal(HttpStatusCode.OK, approvalsResponse.StatusCode);
        var approvalsPayload = await ReadJsonAsync(approvalsResponse);
        Assert.Equal(1, approvalsPayload.RootElement.GetProperty("items").GetArrayLength());

        using var historyRequest = new HttpRequestMessage(HttpMethod.Get, "/tools/approvals/history?limit=10");
        historyRequest.Headers.Authorization = new AuthenticationHeaderValue("Bearer", harness.AuthToken);
        var historyResponse = await harness.Client.SendAsync(historyRequest);
        Assert.Equal(HttpStatusCode.OK, historyResponse.StatusCode);
        var historyPayload = await ReadJsonAsync(historyResponse);
        Assert.Equal(1, historyPayload.RootElement.GetProperty("items").GetArrayLength());
        Assert.Equal("created", historyPayload.RootElement.GetProperty("items")[0].GetProperty("eventType").GetString());
    }

    [Fact]
    public async Task ToolsApprove_RecordsGovernanceLedgerEntry()
    {
        await using var harness = await CreateHarnessAsync(nonLoopbackBind: true);
        var approval = harness.Runtime.ToolApprovalService.Create(
            "sess-governance-approve",
            "telegram",
            "sender1",
            "shell",
            """{"cmd":"echo sk-testsecret123"}""",
            TimeSpan.FromMinutes(5),
            action: "execute",
            isMutation: true,
            summary: "Run a shell command.");
        harness.Runtime.ApprovalAuditStore.RecordCreated(approval);

        using var approvalResponse = await SubmitApprovalDecisionAsync(harness.Client, harness.AuthToken, approval, approved: true);
        Assert.Equal(HttpStatusCode.OK, approvalResponse.StatusCode);

        using var ledgerRequest = new HttpRequestMessage(HttpMethod.Get, "/admin/governance/ledger?sessionId=sess-governance-approve&decision=approved");
        ledgerRequest.Headers.Authorization = new AuthenticationHeaderValue("Bearer", harness.AuthToken);
        var ledgerResponse = await harness.Client.SendAsync(ledgerRequest);
        Assert.Equal(HttpStatusCode.OK, ledgerResponse.StatusCode);
        using var ledgerPayload = await ReadJsonAsync(ledgerResponse);
        var items = ledgerPayload.RootElement.GetProperty("items").EnumerateArray().ToArray();
        Assert.Single(items);
        Assert.Equal(approval.ApprovalId, items[0].GetProperty("approvalId").GetString());
        Assert.Equal(GovernanceRiskLevels.High, items[0].GetProperty("riskLevel").GetString());
        Assert.DoesNotContain("sk-testsecret123", items[0].GetProperty("redactedArguments").GetString());
    }

    [Fact]
    public async Task CompatibilityExport_ReturnsPostureChannelsAndCatalog()
    {
        await using var harness = await CreateHarnessAsync(nonLoopbackBind: true, config =>
        {
            config.Sandbox = new SandboxConfig
            {
                Provider = SandboxProviderNames.OpenSandbox,
                Endpoint = "http://sandbox.example",
                Tools = new Dictionary<string, SandboxToolConfig>(StringComparer.Ordinal)
                {
                    ["process"] = new()
                    {
                        Mode = nameof(ToolSandboxMode.Require),
                        Template = "ghcr.io/example/process:latest"
                    }
                }
            };
        });

        using var request = new HttpRequestMessage(HttpMethod.Get, "/api/integration/compatibility/export");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", harness.AuthToken);
        var response = await harness.Client.SendAsync(request);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var payload = await ReadJsonAsync(response);
        Assert.True(payload.RootElement.GetProperty("posture").GetProperty("publicBind").GetBoolean());
        Assert.True(payload.RootElement.GetProperty("posture").GetProperty("stableSessionsScopedByRequester").GetBoolean());
        Assert.True(payload.RootElement.GetProperty("posture").GetProperty("processToolSafeForPublicBind").GetBoolean());
        Assert.True(payload.RootElement.GetProperty("channels").GetArrayLength() >= 1);
        Assert.True(payload.RootElement.GetProperty("catalog").GetProperty("items").GetArrayLength() >= 1);
    }

    [Fact]
    public async Task ViewerRole_CannotMutateControlOrDiagnosticsEndpoints()
    {
        await using var harness = await CreateHarnessAsync(nonLoopbackBind: true);
        var viewerToken = CreateOperatorToken(harness, OperatorRoleNames.Viewer, "viewer-control");

        using var pairingRequest = new HttpRequestMessage(HttpMethod.Post, "/pairing/revoke?channelId=telegram&senderId=user1");
        pairingRequest.Headers.Authorization = new AuthenticationHeaderValue("Bearer", viewerToken);
        var pairingResponse = await harness.Client.SendAsync(pairingRequest);
        Assert.Equal(HttpStatusCode.Forbidden, pairingResponse.StatusCode);

        using var sweepRequest = new HttpRequestMessage(HttpMethod.Post, "/memory/retention/sweep?dryRun=true");
        sweepRequest.Headers.Authorization = new AuthenticationHeaderValue("Bearer", viewerToken);
        var sweepResponse = await harness.Client.SendAsync(sweepRequest);
        Assert.Equal(HttpStatusCode.Forbidden, sweepResponse.StatusCode);
    }

    [Fact]
    public async Task ViewerRole_CannotListOrMutatePendingApprovals()
    {
        await using var harness = await CreateHarnessAsync(nonLoopbackBind: true);
        var viewerToken = CreateOperatorToken(harness, OperatorRoleNames.Viewer, "viewer-approvals");
        var approval = harness.Runtime.ToolApprovalService.Create("sess1", "telegram", "sender1", "shell", """{"cmd":"ls"}""", TimeSpan.FromMinutes(5));

        using var listRequest = new HttpRequestMessage(HttpMethod.Get, "/tools/approvals");
        listRequest.Headers.Authorization = new AuthenticationHeaderValue("Bearer", viewerToken);
        var listResponse = await harness.Client.SendAsync(listRequest);
        Assert.Equal(HttpStatusCode.Forbidden, listResponse.StatusCode);

        using var approveRequest = new HttpRequestMessage(
            HttpMethod.Post,
            $"/tools/approve?approvalId={Uri.EscapeDataString(approval.ApprovalId)}&approved=true&requesterChannelId=telegram&requesterSenderId=sender1");
        approveRequest.Headers.Authorization = new AuthenticationHeaderValue("Bearer", viewerToken);
        var approveResponse = await harness.Client.SendAsync(approveRequest);
        Assert.Equal(HttpStatusCode.Forbidden, approveResponse.StatusCode);
    }

    [Fact]
    public async Task ProviderPolicies_Audit_AndRateLimits_AreServed()
    {
        await using var harness = await CreateHarnessAsync(nonLoopbackBind: true);

        using var createPolicy = new HttpRequestMessage(HttpMethod.Post, "/admin/providers/policies")
        {
            Content = JsonContent("""
                {
                  "id": "pp_test",
                  "priority": 10,
                  "providerId": "openai",
                  "modelId": "gpt-4o-mini",
                  "enabled": true,
                  "fallbackModels": ["gpt-4o"]
                }
                """)
        };
        createPolicy.Headers.Authorization = new AuthenticationHeaderValue("Bearer", harness.AuthToken);
        var createPolicyResponse = await harness.Client.SendAsync(createPolicy);
        Assert.Equal(HttpStatusCode.OK, createPolicyResponse.StatusCode);

        using var listPolicies = new HttpRequestMessage(HttpMethod.Get, "/admin/providers/policies");
        listPolicies.Headers.Authorization = new AuthenticationHeaderValue("Bearer", harness.AuthToken);
        var listPoliciesResponse = await harness.Client.SendAsync(listPolicies);
        Assert.Equal(HttpStatusCode.OK, listPoliciesResponse.StatusCode);
        using var policiesPayload = await ReadJsonAsync(listPoliciesResponse);
        Assert.Equal(1, policiesPayload.RootElement.GetProperty("items").GetArrayLength());

        using var resetCircuit = new HttpRequestMessage(HttpMethod.Post, "/admin/providers/openai/circuit/reset");
        resetCircuit.Headers.Authorization = new AuthenticationHeaderValue("Bearer", harness.AuthToken);
        var resetCircuitResponse = await harness.Client.SendAsync(resetCircuit);
        Assert.Equal(HttpStatusCode.OK, resetCircuitResponse.StatusCode);

        using var createRateLimit = new HttpRequestMessage(HttpMethod.Post, "/admin/rate-limits")
        {
            Content = JsonContent("""
                {
                  "id": "rl_test",
                  "actorType": "ip",
                  "endpointScope": "openai_http",
                  "burstLimit": 5,
                  "burstWindowSeconds": 60,
                  "sustainedLimit": 10,
                  "sustainedWindowSeconds": 300,
                  "enabled": true
                }
                """)
        };
        createRateLimit.Headers.Authorization = new AuthenticationHeaderValue("Bearer", harness.AuthToken);
        var createRateLimitResponse = await harness.Client.SendAsync(createRateLimit);
        Assert.Equal(HttpStatusCode.OK, createRateLimitResponse.StatusCode);

        using var auditRequest = new HttpRequestMessage(HttpMethod.Get, "/admin/audit?limit=10");
        auditRequest.Headers.Authorization = new AuthenticationHeaderValue("Bearer", harness.AuthToken);
        var auditResponse = await harness.Client.SendAsync(auditRequest);
        Assert.Equal(HttpStatusCode.OK, auditResponse.StatusCode);
        using var auditPayload = await ReadJsonAsync(auditResponse);
        var actions = auditPayload.RootElement.GetProperty("items").EnumerateArray()
            .Select(item => item.GetProperty("actionType").GetString())
            .ToArray();
        Assert.Contains("provider_policy_upsert", actions);
        Assert.Contains("provider_circuit_reset", actions);
        Assert.Contains("rate_limit_policy_upsert", actions);
    }

    [Fact]
    public async Task PluginState_ApprovalPolicies_AndTimeline_AreServed()
    {
        await using var harness = await CreateHarnessAsync(nonLoopbackBind: true);

        using var disablePlugin = new HttpRequestMessage(HttpMethod.Post, "/admin/plugins/test-plugin/disable")
        {
            Content = JsonContent("""{"reason":"maintenance"}""")
        };
        disablePlugin.Headers.Authorization = new AuthenticationHeaderValue("Bearer", harness.AuthToken);
        var disableResponse = await harness.Client.SendAsync(disablePlugin);
        Assert.Equal(HttpStatusCode.OK, disableResponse.StatusCode);

        using var pluginRequest = new HttpRequestMessage(HttpMethod.Get, "/admin/plugins/test-plugin");
        pluginRequest.Headers.Authorization = new AuthenticationHeaderValue("Bearer", harness.AuthToken);
        var pluginResponse = await harness.Client.SendAsync(pluginRequest);
        Assert.Equal(HttpStatusCode.OK, pluginResponse.StatusCode);
        using var pluginPayload = await ReadJsonAsync(pluginResponse);
        Assert.True(pluginPayload.RootElement.GetProperty("disabled").GetBoolean());

        using var createGrant = new HttpRequestMessage(HttpMethod.Post, "/tools/approval-policies")
        {
            Content = JsonContent("""
                {
                  "id": "grant_test",
                  "scope": "sender_tool_window",
                  "channelId": "telegram",
                  "senderId": "user1",
                  "toolName": "shell",
                  "grantedBy": "tester",
                  "grantSource": "test",
                  "remainingUses": 1
                }
                """)
        };
        createGrant.Headers.Authorization = new AuthenticationHeaderValue("Bearer", harness.AuthToken);
        var createGrantResponse = await harness.Client.SendAsync(createGrant);
        Assert.Equal(HttpStatusCode.OK, createGrantResponse.StatusCode);

        using var listGrantRequest = new HttpRequestMessage(HttpMethod.Get, "/tools/approval-policies");
        listGrantRequest.Headers.Authorization = new AuthenticationHeaderValue("Bearer", harness.AuthToken);
        var listGrantResponse = await harness.Client.SendAsync(listGrantRequest);
        Assert.Equal(HttpStatusCode.OK, listGrantResponse.StatusCode);
        using var grantPayload = await ReadJsonAsync(listGrantResponse);
        Assert.Equal(1, grantPayload.RootElement.GetProperty("items").GetArrayLength());

        var session = await harness.Runtime.SessionManager.GetOrCreateByIdAsync("sess-timeline", "telegram", "user1", TestContext.Current.CancellationToken);
        session.History.Add(new ChatTurn { Role = "user", Content = "hello" });
        await harness.Runtime.SessionManager.PersistAsync(session, TestContext.Current.CancellationToken);
        harness.Runtime.Operations.RuntimeEvents.Append(new RuntimeEventEntry
        {
            Id = "evt_timeline",
            SessionId = session.Id,
            ChannelId = session.ChannelId,
            SenderId = session.SenderId,
            Component = "test",
            Action = "seeded",
            Severity = "info",
            Summary = "seeded"
        });

        using var timelineRequest = new HttpRequestMessage(HttpMethod.Get, $"/admin/sessions/{Uri.EscapeDataString(session.Id)}/timeline");
        timelineRequest.Headers.Authorization = new AuthenticationHeaderValue("Bearer", harness.AuthToken);
        var timelineResponse = await harness.Client.SendAsync(timelineRequest);
        Assert.Equal(HttpStatusCode.OK, timelineResponse.StatusCode);
        using var timelinePayload = await ReadJsonAsync(timelineResponse);
        Assert.Equal(session.Id, timelinePayload.RootElement.GetProperty("sessionId").GetString());
        Assert.Equal(1, timelinePayload.RootElement.GetProperty("events").GetArrayLength());
    }

    [Fact]
    public async Task PluginTrustReview_AndSkillListing_AreServed()
    {
        await using var harness = await CreateHarnessAsync(nonLoopbackBind: true);
        harness.Runtime.Operations.PluginHealth.SetRuntimeReports(
            [
                new PluginLoadReport
                {
                    PluginId = "qqbot",
                    SourcePath = "/tmp/plugins/qqbot",
                    EntryPath = "/tmp/plugins/qqbot/index.js",
                    Origin = "bridge",
                    Loaded = true,
                    EffectiveRuntimeMode = "jit",
                    RequestedCapabilities = ["tools", "channels"],
                    ToolCount = 2,
                    ChannelCount = 1,
                    CommandCount = 0,
                    ProviderCount = 0,
                    SkillDirectories = ["skills"],
                    Diagnostics = []
                }
            ],
            pluginRuntimeTelemetry: null,
            nativeDynamicPluginRuntimeTelemetry: null);
        using var pluginRequest = new HttpRequestMessage(HttpMethod.Get, "/admin/plugins/qqbot");
        pluginRequest.Headers.Authorization = new AuthenticationHeaderValue("Bearer", harness.AuthToken);
        var pluginResponse = await harness.Client.SendAsync(pluginRequest);
        Assert.Equal(HttpStatusCode.OK, pluginResponse.StatusCode);
        using var pluginPayload = await ReadJsonAsync(pluginResponse);
        Assert.Equal("upstream-compatible", pluginPayload.RootElement.GetProperty("trustLevel").GetString());
        Assert.False(pluginPayload.RootElement.GetProperty("reviewed").GetBoolean());

        using var reviewRequest = new HttpRequestMessage(HttpMethod.Post, "/admin/plugins/qqbot/review")
        {
            Content = JsonContent("""{"reason":"validated in staging"}""")
        };
        reviewRequest.Headers.Authorization = new AuthenticationHeaderValue("Bearer", harness.AuthToken);
        var reviewResponse = await harness.Client.SendAsync(reviewRequest);
        Assert.Equal(HttpStatusCode.OK, reviewResponse.StatusCode);

        using var reviewedPluginRequest = new HttpRequestMessage(HttpMethod.Get, "/admin/plugins/qqbot");
        reviewedPluginRequest.Headers.Authorization = new AuthenticationHeaderValue("Bearer", harness.AuthToken);
        var reviewedPluginResponse = await harness.Client.SendAsync(reviewedPluginRequest);
        Assert.Equal(HttpStatusCode.OK, reviewedPluginResponse.StatusCode);
        using var reviewedPluginPayload = await ReadJsonAsync(reviewedPluginResponse);
        Assert.Equal("third-party-reviewed", reviewedPluginPayload.RootElement.GetProperty("trustLevel").GetString());
        Assert.True(reviewedPluginPayload.RootElement.GetProperty("reviewed").GetBoolean());
        Assert.Equal("validated in staging", reviewedPluginPayload.RootElement.GetProperty("reviewNotes").GetString());

        using var skillsRequest = new HttpRequestMessage(HttpMethod.Get, "/admin/skills");
        skillsRequest.Headers.Authorization = new AuthenticationHeaderValue("Bearer", harness.AuthToken);
        var skillsResponse = await harness.Client.SendAsync(skillsRequest);
        Assert.Equal(HttpStatusCode.OK, skillsResponse.StatusCode);
        using var skillsPayload = await ReadJsonAsync(skillsResponse);
        var skills = skillsPayload.RootElement.GetProperty("skills").EnumerateArray().ToArray();
        Assert.NotEmpty(skills);
        Assert.Contains(skills, static item => string.Equals(item.GetProperty("source").GetString(), "bundled", StringComparison.Ordinal));
        Assert.All(skills, static item =>
        {
            Assert.True(item.TryGetProperty("trustLevel", out _));
            Assert.True(item.TryGetProperty("requiredEnv", out var requiredEnv));
            Assert.Equal(JsonValueKind.Array, requiredEnv.ValueKind);
        });

        using var compatibilityRequest = new HttpRequestMessage(HttpMethod.Get, "/admin/compatibility/catalog?compatibilityStatus=compatible&kind=npm-plugin");
        compatibilityRequest.Headers.Authorization = new AuthenticationHeaderValue("Bearer", harness.AuthToken);
        var compatibilityResponse = await harness.Client.SendAsync(compatibilityRequest);
        Assert.Equal(HttpStatusCode.OK, compatibilityResponse.StatusCode);
        using var compatibilityPayload = await ReadJsonAsync(compatibilityResponse);
        var catalogItems = compatibilityPayload.RootElement.GetProperty("catalog").GetProperty("items").EnumerateArray().ToArray();
        Assert.NotEmpty(catalogItems);
        Assert.All(catalogItems, static item =>
        {
            Assert.Equal("compatible", item.GetProperty("compatibilityStatus").GetString());
            Assert.Equal("npm-plugin", item.GetProperty("kind").GetString());
        });
    }

    [Fact]
    public async Task AdminSummary_IncludesRuntimeOrchestrator()
    {
        await using var harness = await CreateHarnessAsync(nonLoopbackBind: false);

        using var request = new HttpRequestMessage(HttpMethod.Get, "/admin/summary");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", harness.AuthToken);
        var response = await harness.Client.SendAsync(request);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var payload = await ReadJsonAsync(response);
        Assert.Equal(
            OpenClaw.Core.Models.RuntimeOrchestrator.Native,
            payload.RootElement.GetProperty("runtime").GetProperty("orchestrator").GetString());
    }

    [Fact]
    public async Task AdminSessions_StarredFilter_PaginatesAfterMetadataMatch()
    {
        await using var harness = await CreateHarnessAsync(nonLoopbackBind: false);
        var t = DateTimeOffset.Parse("2025-06-01T12:00:00Z", System.Globalization.CultureInfo.InvariantCulture);
        await harness.MemoryStore.SaveSessionAsync(new Session
        {
            Id = "sess-old",
            ChannelId = "ch",
            SenderId = "u",
            CreatedAt = t,
            LastActiveAt = t,
            State = SessionState.Active,
            History = []
        }, TestContext.Current.CancellationToken);
        await harness.MemoryStore.SaveSessionAsync(new Session
        {
            Id = "sess-mid",
            ChannelId = "ch",
            SenderId = "u",
            CreatedAt = t.AddHours(1),
            LastActiveAt = t.AddHours(1),
            State = SessionState.Active,
            History = []
        }, TestContext.Current.CancellationToken);
        await harness.MemoryStore.SaveSessionAsync(new Session
        {
            Id = "sess-new",
            ChannelId = "ch",
            SenderId = "u",
            CreatedAt = t.AddHours(2),
            LastActiveAt = t.AddHours(2),
            State = SessionState.Active,
            History = []
        }, TestContext.Current.CancellationToken);

        harness.Runtime.Operations.SessionMetadata.Set("sess-old", new SessionMetadataUpdateRequest { Starred = true });

        using var request = new HttpRequestMessage(HttpMethod.Get, "/admin/sessions?page=1&pageSize=2&starred=true");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", harness.AuthToken);
        var response = await harness.Client.SendAsync(request);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var payload = await ReadJsonAsync(response);
        var items = payload.RootElement.GetProperty("persisted").GetProperty("items");
        Assert.Equal(1, items.GetArrayLength());
        Assert.Equal("sess-old", items[0].GetProperty("id").GetString());
    }

    [Fact]
    public async Task AdminSessions_TagFilter_PaginatesAfterMetadataMatch()
    {
        await using var harness = await CreateHarnessAsync(nonLoopbackBind: false);
        var t = DateTimeOffset.Parse("2025-06-01T12:00:00Z", System.Globalization.CultureInfo.InvariantCulture);
        for (var i = 0; i < 3; i++)
        {
            await harness.MemoryStore.SaveSessionAsync(new Session
            {
                Id = $"sess-tag-{i}",
                ChannelId = "ch",
                SenderId = "u",
                CreatedAt = t.AddHours(i),
                LastActiveAt = t.AddHours(i),
                State = SessionState.Active,
                History = []
            }, TestContext.Current.CancellationToken);
        }

        harness.Runtime.Operations.SessionMetadata.Set("sess-tag-0", new SessionMetadataUpdateRequest { Tags = ["vip"] });

        using var request = new HttpRequestMessage(HttpMethod.Get, "/admin/sessions?page=1&pageSize=2&tag=vip");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", harness.AuthToken);
        var response = await harness.Client.SendAsync(request);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var payload = await ReadJsonAsync(response);
        var items = payload.RootElement.GetProperty("persisted").GetProperty("items");
        Assert.Equal(1, items.GetArrayLength());
        Assert.Equal("sess-tag-0", items[0].GetProperty("id").GetString());
    }

    [Fact]
    public async Task IntegrationApi_Status_Sessions_Events_AndMessageQueue_AreServed()
    {
        await using var harness = await CreateHarnessAsync(nonLoopbackBind: true);

        var session = await harness.Runtime.SessionManager.GetOrCreateByIdAsync("sess-integration", "api", "user1", TestContext.Current.CancellationToken);
        session.History.Add(new ChatTurn { Role = "user", Content = "hello" });
        await harness.Runtime.SessionManager.PersistAsync(session, TestContext.Current.CancellationToken);
        harness.Runtime.Operations.RuntimeEvents.Append(new RuntimeEventEntry
        {
            Id = "evt_integration",
            SessionId = session.Id,
            ChannelId = session.ChannelId,
            SenderId = session.SenderId,
            Component = "integration-test",
            Action = "seeded",
            Severity = "info",
            Summary = "seeded"
        });

        using var statusRequest = new HttpRequestMessage(HttpMethod.Get, "/api/integration/status");
        statusRequest.Headers.Authorization = new AuthenticationHeaderValue("Bearer", harness.AuthToken);
        var statusResponse = await harness.Client.SendAsync(statusRequest);
        Assert.Equal(HttpStatusCode.OK, statusResponse.StatusCode);
        using var statusPayload = await ReadJsonAsync(statusResponse);
        Assert.Equal("ok", statusPayload.RootElement.GetProperty("health").GetProperty("status").GetString());
        Assert.True(statusPayload.RootElement.GetProperty("activeSessions").GetInt32() >= 1);

        using var sessionsRequest = new HttpRequestMessage(HttpMethod.Get, "/api/integration/sessions?page=1&pageSize=10&channelId=api");
        sessionsRequest.Headers.Authorization = new AuthenticationHeaderValue("Bearer", harness.AuthToken);
        var sessionsResponse = await harness.Client.SendAsync(sessionsRequest);
        Assert.Equal(HttpStatusCode.OK, sessionsResponse.StatusCode);
        using var sessionsPayload = await ReadJsonAsync(sessionsResponse);
        Assert.Equal(1, sessionsPayload.RootElement.GetProperty("active").GetArrayLength());

        using var detailRequest = new HttpRequestMessage(HttpMethod.Get, $"/api/integration/sessions/{Uri.EscapeDataString(session.Id)}");
        detailRequest.Headers.Authorization = new AuthenticationHeaderValue("Bearer", harness.AuthToken);
        var detailResponse = await harness.Client.SendAsync(detailRequest);
        Assert.Equal(HttpStatusCode.OK, detailResponse.StatusCode);
        using var detailPayload = await ReadJsonAsync(detailResponse);
        Assert.Equal(session.Id, detailPayload.RootElement.GetProperty("session").GetProperty("id").GetString());
        Assert.True(detailPayload.RootElement.GetProperty("isActive").GetBoolean());

        using var eventsRequest = new HttpRequestMessage(HttpMethod.Get, "/api/integration/runtime-events?limit=10&component=integration-test");
        eventsRequest.Headers.Authorization = new AuthenticationHeaderValue("Bearer", harness.AuthToken);
        var eventsResponse = await harness.Client.SendAsync(eventsRequest);
        Assert.Equal(HttpStatusCode.OK, eventsResponse.StatusCode);
        using var eventsPayload = await ReadJsonAsync(eventsResponse);
        Assert.Equal(1, eventsPayload.RootElement.GetProperty("items").GetArrayLength());

        using var enqueueRequest = new HttpRequestMessage(HttpMethod.Post, "/api/integration/messages")
        {
            Content = JsonContent("""
                {
                  "channelId": "api",
                  "senderId": "client-1",
                  "text": "queued message"
                }
                """)
        };
        enqueueRequest.Headers.Authorization = new AuthenticationHeaderValue("Bearer", harness.AuthToken);
        var enqueueResponse = await harness.Client.SendAsync(enqueueRequest);
        Assert.Equal(HttpStatusCode.Accepted, enqueueResponse.StatusCode);
        using var enqueuePayload = await ReadJsonAsync(enqueueResponse);
        Assert.True(enqueuePayload.RootElement.GetProperty("accepted").GetBoolean());

        var queued = await harness.Runtime.Pipeline.InboundReader.ReadAsync(TestContext.Current.CancellationToken);
        Assert.Equal("api", queued.ChannelId);
        Assert.Equal("client-1", queued.SenderId);
        Assert.Equal("queued message", queued.Text);
    }

    [Theory]
    [InlineData("/admin/sessions/")]
    [InlineData("/api/integration/sessions/")]
    public async Task SessionDetail_ExplainsRecordedFailure(string route)
    {
        await using var harness = await CreateHarnessAsync(nonLoopbackBind: true);
        var session = await harness.Runtime.SessionManager.GetOrCreateByIdAsync("recovery-test", "api", "operator", TestContext.Current.CancellationToken);
        session.RunState = SessionRunState.Failed;
        session.BackgroundRun = new() { LastStopReason = "Failed" };
        await harness.Runtime.SessionManager.PersistAsync(session, TestContext.Current.CancellationToken);
        using var request = new HttpRequestMessage(HttpMethod.Get, route + session.Id);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", harness.AuthToken);
        using var response = await harness.Client.SendAsync(request);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var payload = await ReadJsonAsync(response);
        var recovery = payload.RootElement.GetProperty("recovery");
        Assert.Equal("failed", recovery.GetProperty("status").GetString());
        Assert.Contains("Do not blindly repeat", recovery.GetProperty("nextSteps").ToString());
    }

    [Fact]
    public async Task SessionDetail_And_Promotion_Surface_Work()
    {
        await using var harness = await CreateHarnessAsync(nonLoopbackBind: true);

        var session = await harness.Runtime.SessionManager.GetOrCreateByIdAsync("sess-promote", "api", "user-promote", TestContext.Current.CancellationToken);
        session.History.Add(new ChatTurn
        {
            Role = "user",
            Content = "Generate the daily operations recap"
        });
        session.History.Add(new ChatTurn
        {
            Role = "assistant",
            Content = "Prepared a recap.",
            ToolCalls =
            [
                new ToolInvocation
                {
                    ToolName = "shell",
                    Arguments = """{"command":"git status --short"}""",
                    Result = "ok",
                    Duration = TimeSpan.FromMilliseconds(10)
                }
            ]
        });
        session.DelegatedSessions.Add(new SessionDelegationChildSummary
        {
            SessionId = "delegate:reviewer:test",
            Profile = "reviewer",
            TaskPreview = "Inspect the latest changes",
            Status = "completed",
            ToolUsage =
            [
                new SessionDelegationToolUsage
                {
                    ToolName = "shell",
                    Summary = "Execute tool 'shell'.",
                    IsMutation = true,
                    Count = 1
                }
            ],
            ProposedChanges =
            [
                new SessionDelegationChangeSummary
                {
                    ToolName = "shell",
                    Summary = "Execute tool 'shell'."
                }
            ],
            FinalResponsePreview = "Reviewed and summarized."
        });
        await harness.Runtime.SessionManager.PersistAsync(session, TestContext.Current.CancellationToken);
        harness.Runtime.ProviderUsage.RecordTurn(
            session.Id,
            session.ChannelId,
            providerId: "openai",
            modelId: "gpt-5.4",
            inputTokens: 120,
            outputTokens: 48,
            estimatedInputTokensByComponent: new InputTokenComponentEstimate());

        using var detailRequest = new HttpRequestMessage(HttpMethod.Get, "/api/integration/sessions/sess-promote");
        detailRequest.Headers.Authorization = new AuthenticationHeaderValue("Bearer", harness.AuthToken);
        var detailResponse = await harness.Client.SendAsync(detailRequest);
        Assert.Equal(HttpStatusCode.OK, detailResponse.StatusCode);
        using var detailPayload = await ReadJsonAsync(detailResponse);
        Assert.Equal(1, detailPayload.RootElement.GetProperty("session").GetProperty("delegatedSessions").GetArrayLength());

        using var promoteAutomation = new HttpRequestMessage(HttpMethod.Post, "/admin/sessions/sess-promote/promote")
        {
            Content = JsonContent("""{"target":"automation","name":"Daily recap automation"}""")
        };
        promoteAutomation.Headers.Authorization = new AuthenticationHeaderValue("Bearer", harness.AuthToken);
        var promoteAutomationResponse = await harness.Client.SendAsync(promoteAutomation);
        Assert.Equal(HttpStatusCode.OK, promoteAutomationResponse.StatusCode);
        using var automationPayload = await ReadJsonAsync(promoteAutomationResponse);
        Assert.Equal("automation", automationPayload.RootElement.GetProperty("target").GetString());
        Assert.Equal("session-promotion", automationPayload.RootElement.GetProperty("automation").GetProperty("source").GetString());
        Assert.False(automationPayload.RootElement.GetProperty("automation").GetProperty("enabled").GetBoolean());

        using var promotePolicy = new HttpRequestMessage(HttpMethod.Post, "/admin/sessions/sess-promote/promote")
        {
            Content = JsonContent("""{"target":"provider_policy","scope":"actor"}""")
        };
        promotePolicy.Headers.Authorization = new AuthenticationHeaderValue("Bearer", harness.AuthToken);
        var promotePolicyResponse = await harness.Client.SendAsync(promotePolicy);
        Assert.Equal(HttpStatusCode.OK, promotePolicyResponse.StatusCode);
        using var policyPayload = await ReadJsonAsync(promotePolicyResponse);
        Assert.Equal("provider_policy", policyPayload.RootElement.GetProperty("target").GetString());
        Assert.Equal("openai", policyPayload.RootElement.GetProperty("providerPolicy").GetProperty("providerId").GetString());
        Assert.Equal("gpt-5.4", policyPayload.RootElement.GetProperty("providerPolicy").GetProperty("modelId").GetString());
        Assert.Equal("api", policyPayload.RootElement.GetProperty("providerPolicy").GetProperty("channelId").GetString());
        Assert.Equal("user-promote", policyPayload.RootElement.GetProperty("providerPolicy").GetProperty("senderId").GetString());

        using var promoteSkill = new HttpRequestMessage(HttpMethod.Post, "/admin/sessions/sess-promote/promote")
        {
            Content = JsonContent("""{"target":"skill_draft","name":"ops-recap-skill"}""")
        };
        promoteSkill.Headers.Authorization = new AuthenticationHeaderValue("Bearer", harness.AuthToken);
        var promoteSkillResponse = await harness.Client.SendAsync(promoteSkill);
        Assert.Equal(HttpStatusCode.OK, promoteSkillResponse.StatusCode);
        using var skillPayload = await ReadJsonAsync(promoteSkillResponse);
        Assert.Equal("skill_draft", skillPayload.RootElement.GetProperty("target").GetString());
        Assert.Equal("skill_draft", skillPayload.RootElement.GetProperty("proposal").GetProperty("kind").GetString());
        Assert.Equal("ops-recap-skill", skillPayload.RootElement.GetProperty("proposal").GetProperty("skillName").GetString());
    }

    [Fact]
    public async Task IntegrationApi_Dashboard_Approvals_Providers_Plugins_Audit_AndTimeline_AreServed()
    {
        await using var harness = await CreateHarnessAsync(nonLoopbackBind: true);
        var store = new FileFeatureStore(harness.StoragePath);

        var session = await harness.Runtime.SessionManager.GetOrCreateByIdAsync("sess-dashboard", "api", "user-dashboard", TestContext.Current.CancellationToken);
        session.History.Add(new ChatTurn { Role = "user", Content = "inspect me" });
        await harness.Runtime.SessionManager.PersistAsync(session, TestContext.Current.CancellationToken);

        var approval = harness.Runtime.ToolApprovalService.Create("sess-dashboard", "api", "user-dashboard", "shell", "{\"cmd\":\"pwd\"}", TimeSpan.FromMinutes(5));
        harness.Runtime.ApprovalAuditStore.RecordCreated(approval);
        harness.Runtime.Operations.OperatorAudit.Append(new OperatorAuditEntry
        {
            Id = "audit_dashboard_1",
            ActorId = "tester",
            AuthMode = "bearer",
            ActionType = "dashboard_test",
            TargetId = session.Id,
            Summary = "seeded",
            Success = true
        });
        harness.Runtime.Operations.RuntimeEvents.Append(new RuntimeEventEntry
        {
            Id = "evt_dashboard",
            SessionId = session.Id,
            ChannelId = session.ChannelId,
            SenderId = session.SenderId,
            Component = "dashboard-test",
            Action = "seeded",
            Severity = "info",
            Summary = "seeded"
        });
        await store.SaveAutomationAsync(new AutomationDefinition
        {
            Id = "auto-dashboard-legacy",
            Name = "Legacy failing automation",
            Enabled = true,
            Schedule = "@daily",
            Prompt = "Fail",
            DeliveryChannelId = "cron",
            RetryPolicy = new AutomationRetryPolicy()
        }, TestContext.Current.CancellationToken);
        await store.SaveRunStateAsync(new AutomationRunState
        {
            AutomationId = "auto-dashboard-legacy",
            Outcome = AutomationVerificationStatuses.Failed,
            LastRunAtUtc = DateTimeOffset.UtcNow.AddMinutes(-10),
            LastRunId = "legacy-run-1",
            FailureStreak = 1
        }, TestContext.Current.CancellationToken);

        using var dashboardRequest = new HttpRequestMessage(HttpMethod.Get, "/api/integration/dashboard");
        dashboardRequest.Headers.Authorization = new AuthenticationHeaderValue("Bearer", harness.AuthToken);
        var dashboardResponse = await harness.Client.SendAsync(dashboardRequest);
        Assert.Equal(HttpStatusCode.OK, dashboardResponse.StatusCode);
        using var dashboardPayload = await ReadJsonAsync(dashboardResponse);
        Assert.Equal("ok", dashboardPayload.RootElement.GetProperty("status").GetProperty("health").GetProperty("status").GetString());
        Assert.Equal(1, dashboardPayload.RootElement.GetProperty("approvals").GetProperty("items").GetArrayLength());
        Assert.True(dashboardPayload.RootElement.GetProperty("operator").GetProperty("sessions").GetProperty("uniqueTotal").GetInt32() >= 1);
        Assert.True(dashboardPayload.RootElement.GetProperty("operator").GetProperty("approvals").GetProperty("pending").GetInt32() >= 1);
        Assert.True(dashboardPayload.RootElement.GetProperty("operator").GetProperty("automations").GetProperty("failing").GetInt32() >= 1);
        Assert.True(dashboardPayload.RootElement.GetProperty("operator").GetProperty("automations").GetProperty("templates").GetArrayLength() >= 2);
        Assert.True(dashboardPayload.RootElement.GetProperty("operator").GetProperty("channels").GetProperty("items").GetArrayLength() >= 1);
        Assert.True(dashboardPayload.RootElement.GetProperty("operator").GetProperty("reliability").GetProperty("score").GetInt32() >= 0);

        using var approvalsRequest = new HttpRequestMessage(HttpMethod.Get, "/api/integration/approvals?channelId=api&senderId=user-dashboard");
        approvalsRequest.Headers.Authorization = new AuthenticationHeaderValue("Bearer", harness.AuthToken);
        var approvalsResponse = await harness.Client.SendAsync(approvalsRequest);
        Assert.Equal(HttpStatusCode.OK, approvalsResponse.StatusCode);
        using var approvalsPayload = await ReadJsonAsync(approvalsResponse);
        Assert.Equal(1, approvalsPayload.RootElement.GetProperty("items").GetArrayLength());

        using var approvalHistoryRequest = new HttpRequestMessage(HttpMethod.Get, "/api/integration/approval-history?limit=10&channelId=api");
        approvalHistoryRequest.Headers.Authorization = new AuthenticationHeaderValue("Bearer", harness.AuthToken);
        var approvalHistoryResponse = await harness.Client.SendAsync(approvalHistoryRequest);
        Assert.Equal(HttpStatusCode.OK, approvalHistoryResponse.StatusCode);
        using var approvalHistoryPayload = await ReadJsonAsync(approvalHistoryResponse);
        Assert.Equal("created", approvalHistoryPayload.RootElement.GetProperty("items")[0].GetProperty("eventType").GetString());

        using var providersRequest = new HttpRequestMessage(HttpMethod.Get, "/api/integration/providers?recentTurnsLimit=5");
        providersRequest.Headers.Authorization = new AuthenticationHeaderValue("Bearer", harness.AuthToken);
        var providersResponse = await harness.Client.SendAsync(providersRequest);
        Assert.Equal(HttpStatusCode.OK, providersResponse.StatusCode);
        using var providersPayload = await ReadJsonAsync(providersResponse);
        Assert.True(providersPayload.RootElement.TryGetProperty("routes", out _));

        using var pluginsRequest = new HttpRequestMessage(HttpMethod.Get, "/api/integration/plugins");
        pluginsRequest.Headers.Authorization = new AuthenticationHeaderValue("Bearer", harness.AuthToken);
        var pluginsResponse = await harness.Client.SendAsync(pluginsRequest);
        Assert.Equal(HttpStatusCode.OK, pluginsResponse.StatusCode);
        using var pluginsPayload = await ReadJsonAsync(pluginsResponse);
        Assert.True(pluginsPayload.RootElement.TryGetProperty("items", out _));

        using var compatibilityRequest = new HttpRequestMessage(HttpMethod.Get, "/api/integration/compatibility/catalog?category=js-tool-plugin");
        compatibilityRequest.Headers.Authorization = new AuthenticationHeaderValue("Bearer", harness.AuthToken);
        var compatibilityResponse = await harness.Client.SendAsync(compatibilityRequest);
        Assert.Equal(HttpStatusCode.OK, compatibilityResponse.StatusCode);
        using var compatibilityPayload = await ReadJsonAsync(compatibilityResponse);
        var compatibilityItems = compatibilityPayload.RootElement.GetProperty("catalog").GetProperty("items").EnumerateArray().ToArray();
        Assert.NotEmpty(compatibilityItems);
        Assert.All(compatibilityItems, static item => Assert.Equal("js-tool-plugin", item.GetProperty("category").GetString()));

        using var auditRequest = new HttpRequestMessage(HttpMethod.Get, "/api/integration/operator-audit?limit=10&actionType=dashboard_test");
        auditRequest.Headers.Authorization = new AuthenticationHeaderValue("Bearer", harness.AuthToken);
        var auditResponse = await harness.Client.SendAsync(auditRequest);
        Assert.Equal(HttpStatusCode.OK, auditResponse.StatusCode);
        using var auditPayload = await ReadJsonAsync(auditResponse);
        Assert.Equal(1, auditPayload.RootElement.GetProperty("items").GetArrayLength());

        using var detailRequest = new HttpRequestMessage(HttpMethod.Get, $"/api/integration/sessions/{Uri.EscapeDataString(session.Id)}");
        detailRequest.Headers.Authorization = new AuthenticationHeaderValue("Bearer", harness.AuthToken);
        var detailResponse = await harness.Client.SendAsync(detailRequest);
        Assert.Equal(HttpStatusCode.OK, detailResponse.StatusCode);
        using var detailPayload = await ReadJsonAsync(detailResponse);
        Assert.Equal(0, detailPayload.RootElement.GetProperty("branchCount").GetInt32());

        using var timelineRequest = new HttpRequestMessage(HttpMethod.Get, $"/api/integration/sessions/{Uri.EscapeDataString(session.Id)}/timeline?limit=10");
        timelineRequest.Headers.Authorization = new AuthenticationHeaderValue("Bearer", harness.AuthToken);
        var timelineResponse = await harness.Client.SendAsync(timelineRequest);
        Assert.Equal(HttpStatusCode.OK, timelineResponse.StatusCode);
        using var timelinePayload = await ReadJsonAsync(timelineResponse);
        Assert.Equal(session.Id, timelinePayload.RootElement.GetProperty("sessionId").GetString());
        Assert.Equal(1, timelinePayload.RootElement.GetProperty("events").GetArrayLength());
    }

    [Fact]
    public async Task AutomationTemplateEndpoints_And_Delete_Work()
    {
        await using var harness = await CreateHarnessAsync(nonLoopbackBind: true);

        using var templatesRequest = new HttpRequestMessage(HttpMethod.Get, "/admin/automations/templates");
        templatesRequest.Headers.Authorization = new AuthenticationHeaderValue("Bearer", harness.AuthToken);
        var templatesResponse = await harness.Client.SendAsync(templatesRequest);
        Assert.Equal(HttpStatusCode.OK, templatesResponse.StatusCode);
        using var templatesPayload = await ReadJsonAsync(templatesResponse);
        Assert.Contains(
            templatesPayload.RootElement.GetProperty("items").EnumerateArray(),
            item => item.GetProperty("key").GetString() == "repo_hygiene");

        using var saveRequest = new HttpRequestMessage(HttpMethod.Put, "/admin/automations/auto_template_delete")
        {
            Content = JsonContent("""
                {
                  "id": "auto_template_delete",
                  "name": "Repo hygiene review",
                  "enabled": false,
                  "schedule": "@daily",
                  "prompt": "Review repo hygiene and summarize urgent follow-ups.",
                  "deliveryChannelId": "cron",
                  "tags": ["repo", "ops"],
                  "isDraft": true,
                  "source": "managed",
                  "templateKey": "repo_hygiene"
                }
                """)
        };
        saveRequest.Headers.Authorization = new AuthenticationHeaderValue("Bearer", harness.AuthToken);
        var saveResponse = await harness.Client.SendAsync(saveRequest);
        Assert.Equal(HttpStatusCode.OK, saveResponse.StatusCode);

        using var deleteRequest = new HttpRequestMessage(HttpMethod.Delete, "/admin/automations/auto_template_delete");
        deleteRequest.Headers.Authorization = new AuthenticationHeaderValue("Bearer", harness.AuthToken);
        var deleteResponse = await harness.Client.SendAsync(deleteRequest);
        Assert.Equal(HttpStatusCode.OK, deleteResponse.StatusCode);
        using var deletePayload = await ReadJsonAsync(deleteResponse);
        Assert.True(deletePayload.RootElement.GetProperty("success").GetBoolean());

        using var detailRequest = new HttpRequestMessage(HttpMethod.Get, "/admin/automations/auto_template_delete");
        detailRequest.Headers.Authorization = new AuthenticationHeaderValue("Bearer", harness.AuthToken);
        var detailResponse = await harness.Client.SendAsync(detailRequest);
        Assert.Equal(HttpStatusCode.NotFound, detailResponse.StatusCode);
    }

    [Fact]
    public async Task AutomationEndpoints_PreserveExplicitDefaultResponseMode()
    {
        await using var harness = await CreateHarnessAsync(nonLoopbackBind: true);

        using var saveRequest = new HttpRequestMessage(HttpMethod.Put, "/admin/automations/auto_default_response_mode")
        {
            Content = JsonContent("""
                {
                  "id": "auto_default_response_mode",
                  "name": "Default response mode automation",
                  "enabled": true,
                  "schedule": "@daily",
                  "prompt": "Ping once a day.",
                  "deliveryChannelId": "cron",
                  "responseMode": "default",
                  "source": "managed"
                }
                """)
        };
        saveRequest.Headers.Authorization = new AuthenticationHeaderValue("Bearer", harness.AuthToken);
        var saveResponse = await harness.Client.SendAsync(saveRequest);
        saveResponse.EnsureSuccessStatusCode();

        using var detailRequest = new HttpRequestMessage(HttpMethod.Get, "/admin/automations/auto_default_response_mode");
        detailRequest.Headers.Authorization = new AuthenticationHeaderValue("Bearer", harness.AuthToken);
        var detailResponse = await harness.Client.SendAsync(detailRequest);
        detailResponse.EnsureSuccessStatusCode();
        using var detailPayload = await ReadJsonAsync(detailResponse);

        Assert.Equal(
            SessionResponseModes.Default,
            detailPayload.RootElement.GetProperty("automation").GetProperty("responseMode").GetString());
    }

    [Fact]
    public async Task AutomationRunEndpoints_Replay_And_ClearQuarantine_Work()
    {
        await using var harness = await CreateHarnessAsync(nonLoopbackBind: true);
        var store = new FileFeatureStore(harness.StoragePath);

        await store.SaveAutomationAsync(new AutomationDefinition
        {
            Id = "auto_run_history",
            Name = "Run history automation",
            Enabled = true,
            Schedule = "@daily",
            Prompt = "Summarize alerts.",
            DeliveryChannelId = "cron",
            RetryPolicy = new AutomationRetryPolicy()
        }, TestContext.Current.CancellationToken);

        await store.SaveRunStateAsync(new AutomationRunState
        {
            AutomationId = "auto_run_history",
            Outcome = AutomationVerificationStatuses.Failed,
            LifecycleState = AutomationLifecycleStates.Completed,
            VerificationStatus = AutomationVerificationStatuses.Failed,
            HealthState = AutomationHealthStates.Quarantined,
            LastRunAtUtc = DateTimeOffset.UtcNow.AddMinutes(-5),
            LastCompletedAtUtc = DateTimeOffset.UtcNow.AddMinutes(-4),
            LastRunId = "run-1",
            FailureStreak = 3,
            QuarantinedAtUtc = DateTimeOffset.UtcNow.AddMinutes(-4),
            QuarantineReason = "Repeated failures."
        }, TestContext.Current.CancellationToken);
        await store.SaveRunRecordAsync(new AutomationRunRecord
        {
            RunId = "run-1",
            AutomationId = "auto_run_history",
            TriggerSource = AutomationRunTriggerSources.Schedule,
            LifecycleState = AutomationLifecycleStates.Completed,
            VerificationStatus = AutomationVerificationStatuses.Failed,
            VerificationSummary = "Expected file does not exist.",
            StartedAtUtc = DateTimeOffset.UtcNow.AddMinutes(-5),
            CompletedAtUtc = DateTimeOffset.UtcNow.AddMinutes(-4)
        }, TestContext.Current.CancellationToken);

        using var runsRequest = new HttpRequestMessage(HttpMethod.Get, "/admin/automations/auto_run_history/runs");
        runsRequest.Headers.Authorization = new AuthenticationHeaderValue("Bearer", harness.AuthToken);
        var runsResponse = await harness.Client.SendAsync(runsRequest);
        Assert.Equal(HttpStatusCode.OK, runsResponse.StatusCode);
        using var runsPayload = await ReadJsonAsync(runsResponse);
        Assert.Equal(1, runsPayload.RootElement.GetProperty("items").GetArrayLength());

        using var runDetailRequest = new HttpRequestMessage(HttpMethod.Get, "/admin/automations/auto_run_history/runs/run-1");
        runDetailRequest.Headers.Authorization = new AuthenticationHeaderValue("Bearer", harness.AuthToken);
        var runDetailResponse = await harness.Client.SendAsync(runDetailRequest);
        Assert.Equal(HttpStatusCode.OK, runDetailResponse.StatusCode);
        using var runDetailPayload = await ReadJsonAsync(runDetailResponse);
        Assert.Equal("run-1", runDetailPayload.RootElement.GetProperty("run").GetProperty("runId").GetString());

        using var replayRequest = new HttpRequestMessage(HttpMethod.Post, "/admin/automations/auto_run_history/runs/run-1/replay");
        replayRequest.Headers.Authorization = new AuthenticationHeaderValue("Bearer", harness.AuthToken);
        var replayResponse = await harness.Client.SendAsync(replayRequest);
        Assert.Equal(HttpStatusCode.Accepted, replayResponse.StatusCode);
        using var replayPayload = await ReadJsonAsync(replayResponse);
        Assert.True(replayPayload.RootElement.GetProperty("success").GetBoolean());

        var replayed = await harness.Runtime.Pipeline.InboundReader.ReadAsync(TestContext.Current.CancellationToken);
        Assert.Equal("auto_run_history", replayed.CronJobName);
        Assert.Equal(AutomationRunTriggerSources.Replay, replayed.AutomationTriggerSource);
        Assert.False(string.IsNullOrWhiteSpace(replayed.AutomationRunId));

        using var clearRequest = new HttpRequestMessage(HttpMethod.Post, "/admin/automations/auto_run_history/quarantine/clear");
        clearRequest.Headers.Authorization = new AuthenticationHeaderValue("Bearer", harness.AuthToken);
        var clearResponse = await harness.Client.SendAsync(clearRequest);
        Assert.Equal(HttpStatusCode.OK, clearResponse.StatusCode);

        var clearedState = await store.GetRunStateAsync("auto_run_history", TestContext.Current.CancellationToken);
        Assert.NotNull(clearedState);
        Assert.Null(clearedState!.QuarantinedAtUtc);
        Assert.Equal(0, clearedState.FailureStreak);
    }

    [Fact]
    public async Task IntegrationAutomationRunEndpoints_Replay_And_ClearQuarantine_Work()
    {
        await using var harness = await CreateHarnessAsync(nonLoopbackBind: true);
        var store = new FileFeatureStore(harness.StoragePath);

        await store.SaveAutomationAsync(new AutomationDefinition
        {
            Id = "auto_integration_runs",
            Name = "Integration runs",
            Enabled = true,
            Schedule = "@daily",
            Prompt = "Summarize changes.",
            DeliveryChannelId = "cron",
            RetryPolicy = new AutomationRetryPolicy()
        }, TestContext.Current.CancellationToken);

        await store.SaveRunStateAsync(new AutomationRunState
        {
            AutomationId = "auto_integration_runs",
            Outcome = AutomationVerificationStatuses.Failed,
            LifecycleState = AutomationLifecycleStates.Completed,
            VerificationStatus = AutomationVerificationStatuses.Failed,
            HealthState = AutomationHealthStates.Quarantined,
            LastRunAtUtc = DateTimeOffset.UtcNow.AddMinutes(-6),
            LastCompletedAtUtc = DateTimeOffset.UtcNow.AddMinutes(-5),
            LastRunId = "run-int-1",
            FailureStreak = 3,
            QuarantinedAtUtc = DateTimeOffset.UtcNow.AddMinutes(-5),
            QuarantineReason = "Repeated failures."
        }, TestContext.Current.CancellationToken);
        await store.SaveRunRecordAsync(new AutomationRunRecord
        {
            RunId = "run-int-1",
            AutomationId = "auto_integration_runs",
            TriggerSource = AutomationRunTriggerSources.Schedule,
            LifecycleState = AutomationLifecycleStates.Completed,
            VerificationStatus = AutomationVerificationStatuses.Failed,
            VerificationSummary = "Expected endpoint returned 500.",
            StartedAtUtc = DateTimeOffset.UtcNow.AddMinutes(-6),
            CompletedAtUtc = DateTimeOffset.UtcNow.AddMinutes(-5)
        }, TestContext.Current.CancellationToken);

        using var runsRequest = new HttpRequestMessage(HttpMethod.Get, "/api/integration/automations/auto_integration_runs/runs");
        runsRequest.Headers.Authorization = new AuthenticationHeaderValue("Bearer", harness.AuthToken);
        var runsResponse = await harness.Client.SendAsync(runsRequest);
        Assert.Equal(HttpStatusCode.OK, runsResponse.StatusCode);
        using var runsPayload = await ReadJsonAsync(runsResponse);
        Assert.Equal(1, runsPayload.RootElement.GetProperty("items").GetArrayLength());

        using var runDetailRequest = new HttpRequestMessage(HttpMethod.Get, "/api/integration/automations/auto_integration_runs/runs/run-int-1");
        runDetailRequest.Headers.Authorization = new AuthenticationHeaderValue("Bearer", harness.AuthToken);
        var runDetailResponse = await harness.Client.SendAsync(runDetailRequest);
        Assert.Equal(HttpStatusCode.OK, runDetailResponse.StatusCode);
        using var runDetailPayload = await ReadJsonAsync(runDetailResponse);
        Assert.Equal("run-int-1", runDetailPayload.RootElement.GetProperty("run").GetProperty("runId").GetString());

        using var replayRequest = new HttpRequestMessage(HttpMethod.Post, "/api/integration/automations/auto_integration_runs/runs/run-int-1/replay");
        replayRequest.Headers.Authorization = new AuthenticationHeaderValue("Bearer", harness.AuthToken);
        var replayResponse = await harness.Client.SendAsync(replayRequest);
        Assert.Equal(HttpStatusCode.Accepted, replayResponse.StatusCode);
        using var replayPayload = await ReadJsonAsync(replayResponse);
        Assert.True(replayPayload.RootElement.GetProperty("success").GetBoolean());

        var replayed = await harness.Runtime.Pipeline.InboundReader.ReadAsync(TestContext.Current.CancellationToken);
        Assert.Equal("auto_integration_runs", replayed.CronJobName);
        Assert.Equal(AutomationRunTriggerSources.Replay, replayed.AutomationTriggerSource);
        Assert.False(string.IsNullOrWhiteSpace(replayed.AutomationRunId));

        using var clearRequest = new HttpRequestMessage(HttpMethod.Post, "/api/integration/automations/auto_integration_runs/quarantine/clear");
        clearRequest.Headers.Authorization = new AuthenticationHeaderValue("Bearer", harness.AuthToken);
        var clearResponse = await harness.Client.SendAsync(clearRequest);
        Assert.Equal(HttpStatusCode.OK, clearResponse.StatusCode);

        var clearedState = await store.GetRunStateAsync("auto_integration_runs", TestContext.Current.CancellationToken);
        Assert.NotNull(clearedState);
        Assert.Null(clearedState!.QuarantinedAtUtc);
        Assert.Equal(0, clearedState.FailureStreak);
    }

    [Fact]
    public async Task Mcp_Initialize_List_And_Call_AreServed()
    {
        await using var harness = await CreateHarnessAsync(nonLoopbackBind: true);

        var anonymousResponse = await harness.Client.PostAsync("/mcp", JsonContent("{}"));
        Assert.Equal(HttpStatusCode.Unauthorized, anonymousResponse.StatusCode);

        HttpRequestMessage McpRequest(string json)
        {
            var req = new HttpRequestMessage(HttpMethod.Post, "/mcp") { Content = JsonContent(json) };
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", harness.AuthToken);
            req.Headers.Accept.Add(new System.Net.Http.Headers.MediaTypeWithQualityHeaderValue("application/json"));
            req.Headers.Accept.Add(new System.Net.Http.Headers.MediaTypeWithQualityHeaderValue("text/event-stream"));
            return req;
        }

        using var initializeRequest = McpRequest("""
                {
                  "jsonrpc": "2.0",
                  "id": 1,
                  "method": "initialize",
                  "params": {
                    "protocolVersion": "2025-03-26",
                    "capabilities": {},
                    "clientInfo": { "name": "test-client", "version": "1.0.0" }
                  }
                }
                """);
        var initializeResponse = await harness.Client.SendAsync(initializeRequest);
        Assert.Equal(HttpStatusCode.OK, initializeResponse.StatusCode);
        using var initializePayload = await ReadMcpJsonAsync(initializeResponse);
        Assert.Equal("OpenClaw Gateway MCP", initializePayload.RootElement.GetProperty("result").GetProperty("serverInfo").GetProperty("name").GetString());

        using var toolsListRequest = McpRequest("""
                {
                  "jsonrpc": "2.0",
                  "id": 2,
                  "method": "tools/list",
                  "params": {}
                }
                """);
        var toolsListResponse = await harness.Client.SendAsync(toolsListRequest);
        Assert.Equal(HttpStatusCode.OK, toolsListResponse.StatusCode);
        using var toolsListPayload = await ReadMcpJsonAsync(toolsListResponse);
        Assert.Contains(toolsListPayload.RootElement.GetProperty("result").GetProperty("tools").EnumerateArray().Select(item => item.GetProperty("name").GetString()), name => name == "openclaw.get_dashboard");

        using var templatesListRequest = McpRequest("""
                {
                  "jsonrpc": "2.0",
                  "id": 22,
                  "method": "resources/templates/list",
                  "params": {}
                }
                """);
        var templatesListResponse = await harness.Client.SendAsync(templatesListRequest);
        Assert.Equal(HttpStatusCode.OK, templatesListResponse.StatusCode);
        using var templatesListPayload = await ReadMcpJsonAsync(templatesListResponse);
        Assert.Contains(templatesListPayload.RootElement.GetProperty("result").GetProperty("resourceTemplates").EnumerateArray().Select(item => item.GetProperty("uriTemplate").GetString()), template => template == "openclaw://sessions/{sessionId}");

        using var callToolRequest = McpRequest("""
                {
                  "jsonrpc": "2.0",
                  "id": 3,
                  "method": "tools/call",
                  "params": {
                    "name": "openclaw.get_status",
                    "arguments": {}
                  }
                }
                """);
        var callToolResponse = await harness.Client.SendAsync(callToolRequest);
        Assert.Equal(HttpStatusCode.OK, callToolResponse.StatusCode);
        using var callToolPayload = await ReadMcpJsonAsync(callToolResponse);
        var statusText = callToolPayload.RootElement.GetProperty("result").GetProperty("content")[0].GetProperty("text").GetString();
        Assert.Contains("activeSessions", statusText);

        using var resourceReadRequest = McpRequest("""
                {
                  "jsonrpc": "2.0",
                  "id": 4,
                  "method": "resources/read",
                  "params": {
                    "uri": "openclaw://dashboard"
                  }
                }
                """);
        var resourceReadResponse = await harness.Client.SendAsync(resourceReadRequest);
        Assert.Equal(HttpStatusCode.OK, resourceReadResponse.StatusCode);
        using var resourceReadPayload = await ReadMcpJsonAsync(resourceReadResponse);
        var dashboardText = resourceReadPayload.RootElement.GetProperty("result").GetProperty("contents")[0].GetProperty("text").GetString();
        Assert.Contains("status", dashboardText);

        using var promptGetRequest = McpRequest("""
                {
                  "jsonrpc": "2.0",
                  "id": 23,
                  "method": "prompts/get",
                  "params": {
                    "name": "openclaw_session_summary",
                    "arguments": {
                      "sessionId": "sess-dashboard"
                    }
                  }
                }
                """);
        var promptGetResponse = await harness.Client.SendAsync(promptGetRequest);
        Assert.Equal(HttpStatusCode.OK, promptGetResponse.StatusCode);
        using var promptGetPayload = await ReadMcpJsonAsync(promptGetResponse);
        var promptText = promptGetPayload.RootElement.GetProperty("result").GetProperty("messages")[0].GetProperty("content").GetProperty("text").GetString();
        Assert.Contains("sess-dashboard", promptText);
    }

    [Fact]
    public async Task OpenClawHttpClient_McpSurface_Works()
    {
        await using var harness = await CreateHarnessAsync(nonLoopbackBind: true);

        var session = await harness.Runtime.SessionManager.GetOrCreateByIdAsync("sess-client-mcp", "api", "sdk-user", TestContext.Current.CancellationToken);
        session.History.Add(new ChatTurn { Role = "user", Content = "hello from sdk" });
        await harness.Runtime.SessionManager.PersistAsync(session, TestContext.Current.CancellationToken);

        using var client = new OpenClawHttpClient(harness.Client.BaseAddress!.ToString(), harness.AuthToken, harness.Client);

        var initialize = await client.InitializeMcpAsync(new McpInitializeRequest { ProtocolVersion = "2025-03-26" }, TestContext.Current.CancellationToken);
        Assert.NotNull(initialize.ServerInfo);

        var tools = await client.ListMcpToolsAsync(TestContext.Current.CancellationToken);
        Assert.Contains(tools.Tools, item => item.Name == "openclaw.get_dashboard");

        var templates = await client.ListMcpResourceTemplatesAsync(TestContext.Current.CancellationToken);
        Assert.Contains(templates.ResourceTemplates, item => item.UriTemplate == "openclaw://sessions/{sessionId}");

        var prompt = await client.GetMcpPromptAsync(
            "openclaw_session_summary",
            new Dictionary<string, string> { ["sessionId"] = session.Id },
            TestContext.Current.CancellationToken);
        Assert.Contains(session.Id, prompt.Messages[0].Content.Text);

        var sessionResource = await client.ReadMcpResourceAsync($"openclaw://sessions/{Uri.EscapeDataString(session.Id)}", TestContext.Current.CancellationToken);
        Assert.Contains(session.Id, sessionResource.Contents[0].Text);

        using var emptyArguments = JsonDocument.Parse("{}");
        var toolResult = await client.CallMcpToolAsync("openclaw.get_status", emptyArguments.RootElement.Clone(), TestContext.Current.CancellationToken);
        Assert.False(toolResult.IsError);
        Assert.Contains("activeSessions", toolResult.Content[0].Text);
    }

    [Fact]
    public async Task OpenClawHttpClient_McpDiscover_Works()
    {
        await using var harness = await CreateHarnessAsync(nonLoopbackBind: true);
        using var client = new OpenClawHttpClient(harness.Client.BaseAddress!.ToString(), harness.AuthToken, harness.Client);

        var discover = await client.DiscoverMcpAsync(TestContext.Current.CancellationToken);

        Assert.NotNull(discover);
        Assert.True(
            !string.IsNullOrWhiteSpace(discover.ProtocolVersion) || discover.SupportedVersions.Count > 0,
            "discover response should contain protocolVersion or supportedVersions");
    }

    [Fact]
    public async Task OpenClawHttpClient_McpDiscover_SendsMetaAndRequiredHeaders()
    {
        HttpRequestMessage? discoverRequest = null;
        HttpRequestMessage? toolRequest = null;

        using var http = new HttpClient(new RecordingHttpMessageHandler(async request =>
        {
            if (request.Headers.TryGetValues("Mcp-Method", out var methods)
                && string.Equals(methods.Single(), "server/discover", StringComparison.Ordinal))
            {
                discoverRequest = await CloneRequestAsync(request);
                return CreateJsonResponse("""
                {"jsonrpc":"2.0","id":"1","result":{"supportedVersions":["2025-11-25","2026-07-28"],"capabilities":{}}}
                """);
            }

            toolRequest = await CloneRequestAsync(request);
            return CreateJsonResponse("""
            {"jsonrpc":"2.0","id":"2","result":{"content":[{"type":"text","text":"ok"}],"structuredContent":{"ok":true},"isError":false}}
            """);
        }))
        {
            BaseAddress = new Uri("http://localhost/")
        };

        using var client = new OpenClawHttpClient("http://localhost/", authToken: null, httpClient: http);

        var discover = await client.DiscoverMcpAsync(TestContext.Current.CancellationToken);
        using var emptyArguments = JsonDocument.Parse("{}");
        _ = await client.CallMcpToolAsync("demo_tool", emptyArguments.RootElement.Clone(), TestContext.Current.CancellationToken);

        Assert.NotNull(discoverRequest);
        Assert.NotNull(toolRequest);

        var discoverJson = JsonDocument.Parse(await discoverRequest!.Content!.ReadAsStringAsync());
        var discoverParams = discoverJson.RootElement.GetProperty("params");
        var discoverMeta = discoverParams.GetProperty("_meta");
        Assert.Equal("2026-07-28", discoverMeta.GetProperty("io.modelcontextprotocol/protocolVersion").GetString());
        Assert.Equal("openclaw-client", discoverMeta.GetProperty("io.modelcontextprotocol/clientInfo").GetProperty("name").GetString());
        Assert.Equal(JsonValueKind.Object, discoverMeta.GetProperty("io.modelcontextprotocol/clientCapabilities").ValueKind);
        Assert.Equal("server/discover", discoverRequest.Headers.GetValues("Mcp-Method").Single());
        Assert.Equal("2026-07-28", discoverRequest.Headers.GetValues("mcp-protocol-version").Single());

        Assert.Equal("tools/call", toolRequest!.Headers.GetValues("Mcp-Method").Single());
        Assert.Equal("demo_tool", toolRequest.Headers.GetValues("Mcp-Name").Single());
        Assert.Equal("2026-07-28", toolRequest.Headers.GetValues("mcp-protocol-version").Single());
        var toolJson = JsonDocument.Parse(await toolRequest.Content!.ReadAsStringAsync());
        var toolMeta = toolJson.RootElement.GetProperty("params").GetProperty("_meta");
        Assert.Equal("2026-07-28", toolMeta.GetProperty("io.modelcontextprotocol/protocolVersion").GetString());
    }

    [Fact]
    public async Task OpenClawHttpClient_McpDiscover_FallsBackOnMissingMethod_AndReusesNegotiatedVersion()
    {
        var seenMethods = new List<string>();
        string? toolProtocolVersion = null;

        using var http = new HttpClient(new RecordingHttpMessageHandler(async request =>
        {
            var method = request.Headers.GetValues("Mcp-Method").Single();
            seenMethods.Add(method);

            return method switch
            {
                "server/discover" => CreateJsonResponse("""
                {"jsonrpc":"2.0","id":"1","error":{"code":-32601,"message":"Method not found"}}
                """),
                "initialize" => CreateJsonResponse("""
                {"jsonrpc":"2.0","id":"2","result":{"protocolVersion":"2025-03-26","capabilities":{"tools":{"listChanged":false},"resources":{"listChanged":false,"supportsTemplates":false},"prompts":{"listChanged":false}},"serverInfo":{"name":"legacy","version":"1.0.0"}}}
                """),
                "tools/call" => await CaptureToolCallAsync(request),
                _ => throw new InvalidOperationException($"Unexpected MCP method {method}")
            };

            Task<HttpResponseMessage> CaptureToolCallAsync(HttpRequestMessage req)
            {
                toolProtocolVersion = req.Headers.GetValues("mcp-protocol-version").Single();
                return Task.FromResult(CreateJsonResponse("""
                {"jsonrpc":"2.0","id":"3","result":{"content":[{"type":"text","text":"ok"}],"structuredContent":{"ok":true},"isError":false}}
                """));
            }
        }))
        {
            BaseAddress = new Uri("http://localhost/")
        };

        using var client = new OpenClawHttpClient("http://localhost/", authToken: null, httpClient: http);

        var discover = await client.DiscoverMcpAsync(TestContext.Current.CancellationToken);
        using var emptyArguments = JsonDocument.Parse("{}");
        _ = await client.CallMcpToolAsync("demo_tool", emptyArguments.RootElement.Clone(), TestContext.Current.CancellationToken);

        Assert.Equal(["server/discover", "initialize", "tools/call"], seenMethods);
        Assert.Equal("2025-03-26", discover.ProtocolVersion);
        Assert.Equal("2025-03-26", toolProtocolVersion);
    }

    [Fact]
    public async Task OpenClawHttpClient_McpDiscover_FallsBackOnHttpNotFound()
    {
        var seenMethods = new List<string>();
        using var http = new HttpClient(new RecordingHttpMessageHandler(request =>
        {
            var method = request.Headers.GetValues("Mcp-Method").Single();
            seenMethods.Add(method);
            return Task.FromResult(method switch
            {
                "server/discover" => CreateJsonResponse("{}", HttpStatusCode.NotFound),
                "initialize" => CreateJsonResponse("""
                {"jsonrpc":"2.0","id":"2","result":{"protocolVersion":"2025-11-25","capabilities":{"tools":{"listChanged":false},"resources":{"listChanged":false,"supportsTemplates":false},"prompts":{"listChanged":false}},"serverInfo":{"name":"legacy","version":"1.0.0"}}}
                """),
                _ => throw new InvalidOperationException($"Unexpected MCP method {method}")
            });
        }))
        {
            BaseAddress = new Uri("http://localhost/")
        };

        using var client = new OpenClawHttpClient("http://localhost/", authToken: null, httpClient: http);

        var discover = await client.DiscoverMcpAsync(TestContext.Current.CancellationToken);

        Assert.Equal(["server/discover", "initialize"], seenMethods);
        Assert.Equal("2025-11-25", discover.ProtocolVersion);
    }

    [Fact]
    public async Task OpenClawHttpClient_AutomationAndLearningSurface_Works()
    {
        await using var harness = await CreateHarnessAsync(nonLoopbackBind: true);
        var proposalStore = new FileFeatureStore(harness.StoragePath);
        var session = await harness.Runtime.SessionManager.GetOrCreateByIdAsync("sess-client-promotion", "api", "sdk-user", TestContext.Current.CancellationToken);
        session.History.Add(new ChatTurn
        {
            Role = "user",
            Content = "Summarize SDK-visible state."
        });
        await harness.Runtime.SessionManager.PersistAsync(session, TestContext.Current.CancellationToken);
        await proposalStore.SaveProposalAsync(new LearningProposal
        {
            Id = "lp_client_detail",
            Kind = LearningProposalKind.ProfileUpdate,
            Status = LearningProposalStatus.Pending,
            ActorId = "api:sdk-user",
            Title = "SDK review proposal",
            Summary = "Generated for client coverage.",
            ProfileUpdate = new UserProfile
            {
                ActorId = "api:sdk-user",
                ChannelId = "api",
                SenderId = "sdk-user",
                Summary = "SDK test profile",
                Tone = "neutral"
            },
            SourceSessionIds = ["sess-client-proposal"],
            Confidence = 0.61f
        }, TestContext.Current.CancellationToken);

        using var client = new OpenClawHttpClient(harness.Client.BaseAddress!.ToString(), harness.AuthToken, harness.Client);

        var templates = await client.GetAdminAutomationTemplatesAsync(TestContext.Current.CancellationToken);
        Assert.Contains(templates.Items, item => item.Key == "daily_summary");

        var saved = await client.SaveAutomationAsync(
            "auto_client_surface",
            new AutomationDefinition
            {
                Id = "auto_client_surface",
                Name = "Client automation",
                Enabled = false,
                Schedule = "@daily",
                Prompt = "Summarize SDK-visible state.",
                DeliveryChannelId = "cron",
                IsDraft = true,
                Source = "managed",
                TemplateKey = "daily_summary"
            },
            TestContext.Current.CancellationToken);
        Assert.Equal("auto_client_surface", saved.Automation!.Id);

        var detail = await client.GetLearningProposalDetailAsync("lp_client_detail", TestContext.Current.CancellationToken);
        Assert.Equal("lp_client_detail", detail.Proposal!.Id);

        var promoted = await client.PromoteSessionAsync(
            "sess-client-promotion",
            new SessionPromotionRequest
            {
                Target = SessionPromotionTarget.Automation,
                Name = "SDK promoted automation"
            },
            TestContext.Current.CancellationToken);
        Assert.True(promoted.Success);
        Assert.Equal("automation", promoted.Target);
        Assert.NotNull(promoted.Automation);

        var deleted = await client.DeleteAdminAutomationAsync("auto_client_surface", TestContext.Current.CancellationToken);
        Assert.True(deleted.Success);
    }

    [Fact]
    public async Task IntegrationAccounts_And_AdminResolution_Work()
    {
        await using var harness = await CreateHarnessAsync(nonLoopbackBind: true);

        using var createRequest = new HttpRequestMessage(HttpMethod.Post, "/api/integration/accounts")
        {
            Content = JsonContent("""{"provider":"codex","displayName":"Local Codex","secret":"secret-value"}""")
        };
        createRequest.Headers.Authorization = new AuthenticationHeaderValue("Bearer", harness.AuthToken);
        var createResponse = await harness.Client.SendAsync(createRequest);
        var createText = await createResponse.Content.ReadAsStringAsync();
        Assert.True(createResponse.StatusCode == HttpStatusCode.OK, createText);
        using var createPayload = await ReadJsonAsync(createResponse);
        var createdAccount = createPayload.RootElement.GetProperty("account");
        var accountId = createdAccount.GetProperty("id").GetString();
        Assert.False(string.IsNullOrWhiteSpace(accountId));
        AssertRedactedOrMissing(createdAccount, "encryptedSecretJson");
        AssertRedactedOrMissing(createdAccount, "tokenFilePath");
        AssertRedactedOrMissing(createdAccount, "secretRef");

        using var listRequest = new HttpRequestMessage(HttpMethod.Get, "/api/integration/accounts");
        listRequest.Headers.Authorization = new AuthenticationHeaderValue("Bearer", harness.AuthToken);
        var listResponse = await harness.Client.SendAsync(listRequest);
        Assert.Equal(HttpStatusCode.OK, listResponse.StatusCode);
        using var listPayload = await ReadJsonAsync(listResponse);
        var listedAccount = listPayload.RootElement.GetProperty("items").EnumerateArray()
            .Single(item => item.GetProperty("id").GetString() == accountId);
        AssertRedactedOrMissing(listedAccount, "encryptedSecretJson");
        AssertRedactedOrMissing(listedAccount, "tokenFilePath");
        AssertRedactedOrMissing(listedAccount, "secretRef");

        using var probeRequest = new HttpRequestMessage(HttpMethod.Post, "/admin/accounts/test-resolution")
        {
            Content = JsonContent($"{{\"credentialSource\":{{\"connectedAccountId\":\"{accountId}\"}}}}")
        };
        probeRequest.Headers.Authorization = new AuthenticationHeaderValue("Bearer", harness.AuthToken);
        var probeResponse = await harness.Client.SendAsync(probeRequest);
        var probeText = await probeResponse.Content.ReadAsStringAsync();
        Assert.True(probeResponse.StatusCode == HttpStatusCode.OK, probeText);
        using var probePayload = await ReadJsonAsync(probeResponse);
        Assert.True(probePayload.RootElement.GetProperty("success").GetBoolean());
        Assert.True(probePayload.RootElement.GetProperty("hasSecret").GetBoolean());
        Assert.Equal(accountId, probePayload.RootElement.GetProperty("credential").GetProperty("accountId").GetString());
        AssertRedactedOrMissing(probePayload.RootElement.GetProperty("credential"), "secret");
        AssertRedactedOrMissing(probePayload.RootElement.GetProperty("credential"), "tokenFilePath");
    }

    [Fact]
    public async Task IntegrationBackends_FakeBackend_SessionLifecycle_Works()
    {
        await using var harness = await CreateHarnessAsync(
            nonLoopbackBind: true,
            configureServices: static (services, _) =>
            {
                services.AddSingleton<ICodingAgentBackend, FakeCodingAgentBackend>();
            });

        using var listRequest = new HttpRequestMessage(HttpMethod.Get, "/api/integration/backends");
        listRequest.Headers.Authorization = new AuthenticationHeaderValue("Bearer", harness.AuthToken);
        var listResponse = await harness.Client.SendAsync(listRequest);
        Assert.Equal(HttpStatusCode.OK, listResponse.StatusCode);
        using var listPayload = await ReadJsonAsync(listResponse);
        Assert.Contains(
            listPayload.RootElement.GetProperty("items").EnumerateArray().Select(item => item.GetProperty("backendId").GetString()),
            id => id == "fake-backend");

        using var startRequest = new HttpRequestMessage(HttpMethod.Post, "/api/integration/backends/fake-backend/sessions")
        {
            Content = JsonContent("""{"backendId":"fake-backend","prompt":"hello fake"}""")
        };
        startRequest.Headers.Authorization = new AuthenticationHeaderValue("Bearer", harness.AuthToken);
        var startResponse = await harness.Client.SendAsync(startRequest);
        Assert.Equal(HttpStatusCode.OK, startResponse.StatusCode);
        using var startPayload = await ReadJsonAsync(startResponse);
        var sessionId = startPayload.RootElement.GetProperty("session").GetProperty("sessionId").GetString()!;

        using var inputRequest = new HttpRequestMessage(HttpMethod.Post, $"/api/integration/backends/fake-backend/sessions/{Uri.EscapeDataString(sessionId)}/input")
        {
            Content = JsonContent("""{"text":"ping"}""")
        };
        inputRequest.Headers.Authorization = new AuthenticationHeaderValue("Bearer", harness.AuthToken);
        var inputResponse = await harness.Client.SendAsync(inputRequest);
        Assert.Equal(HttpStatusCode.OK, inputResponse.StatusCode);

        using var eventsRequest = new HttpRequestMessage(HttpMethod.Get, $"/api/integration/backends/fake-backend/sessions/{Uri.EscapeDataString(sessionId)}/events?afterSequence=0&limit=20");
        eventsRequest.Headers.Authorization = new AuthenticationHeaderValue("Bearer", harness.AuthToken);
        var eventsResponse = await harness.Client.SendAsync(eventsRequest);
        Assert.Equal(HttpStatusCode.OK, eventsResponse.StatusCode);
        using var eventsPayload = await ReadJsonAsync(eventsResponse);
        Assert.True(eventsPayload.RootElement.GetProperty("items").GetArrayLength() >= 2);

        using var deleteRequest = new HttpRequestMessage(HttpMethod.Delete, $"/api/integration/backends/fake-backend/sessions/{Uri.EscapeDataString(sessionId)}");
        deleteRequest.Headers.Authorization = new AuthenticationHeaderValue("Bearer", harness.AuthToken);
        var deleteResponse = await harness.Client.SendAsync(deleteRequest);
        Assert.Equal(HttpStatusCode.OK, deleteResponse.StatusCode);
    }

    [Fact]
    public async Task IntegrationBackends_EventStream_ReplaysSsePayload()
    {
        await using var harness = await CreateHarnessAsync(
            nonLoopbackBind: true,
            configureServices: static (services, _) =>
            {
                services.AddSingleton<ICodingAgentBackend, FakeCodingAgentBackend>();
            });

        var owner = await harness.Runtime.SessionManager.GetOrCreateByIdAsync("sess-backend-owner", "api", "owner", TestContext.Current.CancellationToken);
        await harness.Runtime.SessionManager.PersistAsync(owner, TestContext.Current.CancellationToken);

        using var startRequest = new HttpRequestMessage(HttpMethod.Post, "/api/integration/backends/fake-backend/sessions")
        {
            Content = JsonContent("""{"backendId":"fake-backend","ownerSessionId":"sess-backend-owner","prompt":"stream me"}""")
        };
        startRequest.Headers.Authorization = new AuthenticationHeaderValue("Bearer", harness.AuthToken);
        var startResponse = await harness.Client.SendAsync(startRequest);
        Assert.Equal(HttpStatusCode.OK, startResponse.StatusCode);
        using var startPayload = await ReadJsonAsync(startResponse);
        var sessionId = startPayload.RootElement.GetProperty("session").GetProperty("sessionId").GetString()!;

        using var stopRequest = new HttpRequestMessage(HttpMethod.Delete, $"/api/integration/backends/fake-backend/sessions/{Uri.EscapeDataString(sessionId)}");
        stopRequest.Headers.Authorization = new AuthenticationHeaderValue("Bearer", harness.AuthToken);
        var stopResponse = await harness.Client.SendAsync(stopRequest);
        Assert.Equal(HttpStatusCode.OK, stopResponse.StatusCode);

        using var streamRequest = new HttpRequestMessage(HttpMethod.Get, $"/api/integration/backends/fake-backend/sessions/{Uri.EscapeDataString(sessionId)}/events/stream?afterSequence=0&limit=20");
        streamRequest.Headers.Authorization = new AuthenticationHeaderValue("Bearer", harness.AuthToken);
        streamRequest.Headers.Accept.Add(new System.Net.Http.Headers.MediaTypeWithQualityHeaderValue("text/event-stream"));
        var streamResponse = await harness.Client.SendAsync(streamRequest);
        Assert.Equal(HttpStatusCode.OK, streamResponse.StatusCode);
        Assert.Equal("text/event-stream", streamResponse.Content.Headers.ContentType?.MediaType);
        var payload = await streamResponse.Content.ReadAsStringAsync();
        Assert.Contains("assistant_message", payload, StringComparison.Ordinal);
        Assert.Contains("session_completed", payload, StringComparison.Ordinal);
    }

    [Fact]
    public async Task IntegrationBackends_EventStream_SendsInitialComment_AndStopsCleanlyOnRequestAbort()
    {
        using var cts = new CancellationTokenSource();
        var channel = Channel.CreateUnbounded<BackendEvent>();
        var responseBody = new MemoryStream();
        var context = new DefaultHttpContext();
        context.RequestAborted = cts.Token;
        context.Response.Body = responseBody;
        context.Response.ContentType = "text/event-stream";

        var session = new BackendSessionRecord
        {
            SessionId = "backend-stream",
            BackendId = "fake-backend",
            Provider = "fake",
            State = BackendSessionState.Running
        };

        var streamTask = IntegrationBackendEndpoints.StreamSessionEventsAsync(context, session, [], channel.Reader, afterSequence: 0);

        await WaitForAsync(
            static state => ((MemoryStream)state!).Length > 0,
            responseBody,
            TimeSpan.FromSeconds(1));

        cts.Cancel();
        await streamTask;

        responseBody.Position = 0;
        using var reader = new StreamReader(responseBody, Encoding.UTF8, leaveOpen: true);
        var payload = await reader.ReadToEndAsync();
        Assert.StartsWith(": stream-open", payload, StringComparison.Ordinal);
        Assert.Equal("text/event-stream", context.Response.ContentType);
    }

    [Fact]
    public async Task WhatsAppSetup_GetPut_AndClientSurface_Work()
    {
        await using var harness = await CreateHarnessAsync(nonLoopbackBind: true, config =>
        {
            config.Channels.WhatsApp.Enabled = true;
            config.Channels.WhatsApp.Type = "official";
            config.Channels.WhatsApp.DmPolicy = "pairing";
            config.Channels.WhatsApp.WebhookPath = "/whatsapp/inbound";
            config.Channels.WhatsApp.WebhookPublicBaseUrl = "https://example.test";
            config.Channels.WhatsApp.WebhookVerifyToken = "verify-me";
            config.Channels.WhatsApp.WebhookVerifyTokenRef = "env:WA_VERIFY";
            config.Channels.WhatsApp.ValidateSignature = true;
            config.Channels.WhatsApp.WebhookAppSecretRef = "env:WA_SECRET";
            config.Channels.WhatsApp.CloudApiTokenRef = "env:WA_TOKEN";
            config.Channels.WhatsApp.PhoneNumberId = "phone-1";
            config.Channels.WhatsApp.BusinessAccountId = "biz-1";
        });

        using var client = new OpenClawHttpClient(harness.Client.BaseAddress!.ToString(), harness.AuthToken, harness.Client);

        var initial = await client.GetWhatsAppSetupAsync(TestContext.Current.CancellationToken);
        Assert.Equal("official", initial.ActiveBackend);
        Assert.True(initial.Enabled);
        Assert.Equal("phone-1", initial.PhoneNumberId);
        Assert.Equal("https://example.test/whatsapp/inbound", initial.DerivedWebhookUrl);
        Assert.Equal("", initial.WebhookVerifyToken);
        Assert.True(initial.WebhookVerifyTokenConfigured);
        Assert.False(initial.CloudApiTokenConfigured);
        Assert.Null(initial.CloudApiToken);
        Assert.Contains(initial.Warnings, warning => warning.Contains("redacted on read", StringComparison.OrdinalIgnoreCase));

        var updated = await client.SaveWhatsAppSetupAsync(new WhatsAppSetupRequest
        {
            Enabled = true,
            Type = "bridge",
            DmPolicy = "open",
            WebhookPath = "/wa/hook",
            WebhookPublicBaseUrl = "https://example.test/root",
            WebhookVerifyToken = "verify-2",
            WebhookVerifyTokenRef = "env:WA_VERIFY_2",
            ValidateSignature = false,
            BridgeUrl = "http://127.0.0.1:3001",
            BridgeToken = "bridge-token",
            BridgeTokenRef = "env:WA_BRIDGE_TOKEN",
            BridgeSuppressSendExceptions = true
        }, TestContext.Current.CancellationToken);

        Assert.Equal("bridge", updated.ConfiguredType);
        Assert.Equal("http://127.0.0.1:3001", updated.BridgeUrl);
        Assert.True(updated.BridgeSuppressSendExceptions);
        Assert.True(updated.RestartRequired);

        var reloaded = await client.GetWhatsAppSetupAsync(TestContext.Current.CancellationToken);
        Assert.Equal("bridge", reloaded.ConfiguredType);
        Assert.Equal("open", reloaded.DmPolicy);
        Assert.Equal("/wa/hook", reloaded.WebhookPath);
        Assert.Equal("https://example.test/root/wa/hook", reloaded.DerivedWebhookUrl);
        Assert.Null(reloaded.BridgeToken);
        Assert.True(reloaded.BridgeTokenConfigured);
    }

    [Fact]
    public async Task WhatsAppAuthEndpoints_ReturnPerAccountState_AndSupportFiltering()
    {
        await using var harness = await CreateHarnessAsync(nonLoopbackBind: true);
        harness.Runtime.ChannelAuthEvents.Record(new BridgeChannelAuthEvent
        {
            ChannelId = "whatsapp",
            AccountId = "acc-1",
            State = "qr_code",
            Data = "qr-one",
            UpdatedAtUtc = DateTimeOffset.UtcNow.AddMinutes(-1)
        });
        harness.Runtime.ChannelAuthEvents.Record(new BridgeChannelAuthEvent
        {
            ChannelId = "whatsapp",
            AccountId = "acc-2",
            State = "connected",
            UpdatedAtUtc = DateTimeOffset.UtcNow
        });

        using var allRequest = new HttpRequestMessage(HttpMethod.Get, "/admin/channels/whatsapp/auth");
        allRequest.Headers.Authorization = new AuthenticationHeaderValue("Bearer", harness.AuthToken);
        var allResponse = await harness.Client.SendAsync(allRequest);
        Assert.Equal(HttpStatusCode.OK, allResponse.StatusCode);
        using var allPayload = await ReadJsonAsync(allResponse);
        Assert.Equal(2, allPayload.RootElement.GetProperty("items").GetArrayLength());

        using var filteredRequest = new HttpRequestMessage(HttpMethod.Get, "/admin/channels/whatsapp/auth?accountId=acc-1");
        filteredRequest.Headers.Authorization = new AuthenticationHeaderValue("Bearer", harness.AuthToken);
        var filteredResponse = await harness.Client.SendAsync(filteredRequest);
        Assert.Equal(HttpStatusCode.OK, filteredResponse.StatusCode);
        using var filteredPayload = await ReadJsonAsync(filteredResponse);
        var filteredItems = filteredPayload.RootElement.GetProperty("items");
        Assert.Single(filteredItems.EnumerateArray());
        Assert.Equal("acc-1", filteredItems[0].GetProperty("accountId").GetString());
        Assert.Equal("qr_code", filteredItems[0].GetProperty("state").GetString());
    }

    [Fact]
    public async Task ChannelAuthStream_SendsInitialComment_AndStopsCleanlyOnRequestAbort()
    {
        var store = new ChannelAuthEventStore();
        using var cts = new CancellationTokenSource();
        var responseBody = new MemoryStream();
        var context = new DefaultHttpContext();
        context.RequestAborted = cts.Token;
        context.Response.Body = responseBody;

        var streamTask = AdminEndpoints.StreamChannelAuthEventsAsync(context, store, "whatsapp", accountId: null);

        await WaitForAsync(
            static state => ((MemoryStream)state!).Length > 0,
            responseBody,
            TimeSpan.FromSeconds(1));

        cts.Cancel();
        await streamTask;

        responseBody.Position = 0;
        using var reader = new StreamReader(responseBody, Encoding.UTF8, leaveOpen: true);
        var payload = await reader.ReadToEndAsync();
        Assert.StartsWith(": stream-open", payload, StringComparison.Ordinal);
        Assert.Equal("text/event-stream", context.Response.ContentType);
    }

    [Fact]
    public async Task WhatsAppSetup_PersistsFirstPartyWorkerConfigJson()
    {
        await using var harness = await CreateHarnessAsync(nonLoopbackBind: true, config =>
        {
            config.Channels.WhatsApp.Enabled = true;
            config.Channels.WhatsApp.Type = "official";
        });

        using var client = new OpenClawHttpClient(harness.Client.BaseAddress!.ToString(), harness.AuthToken, harness.Client);
        var updated = await client.SaveWhatsAppSetupAsync(new WhatsAppSetupRequest
        {
            Enabled = true,
            Type = "first_party_worker",
            DmPolicy = "pairing",
            FirstPartyWorkerConfigJson =
                """
                {
                  "driver": "simulated",
                  "executablePath": "/tmp/OpenClaw.WhatsApp.BaileysWorker.dll",
                  "accounts": [
                    {
                      "accountId": "primary",
                      "sessionPath": "./session/primary",
                      "pairingMode": "qr"
                    }
                  ]
                }
                """
        }, TestContext.Current.CancellationToken);

        Assert.Equal("first_party_worker", updated.ConfiguredType);
        Assert.NotNull(updated.FirstPartyWorker);
        Assert.Equal("simulated", updated.FirstPartyWorker!.Driver);
        Assert.Contains("\"accountId\":\"primary\"", updated.FirstPartyWorkerConfigJson);
        Assert.False(string.IsNullOrWhiteSpace(updated.FirstPartyWorkerConfigSchemaJson));
        Assert.Contains("\"whatsmeow\"", updated.FirstPartyWorkerConfigSchemaJson, StringComparison.Ordinal);

        var reloaded = await client.GetWhatsAppSetupAsync(TestContext.Current.CancellationToken);
        Assert.Equal("first_party_worker", reloaded.ConfiguredType);
        Assert.Equal("simulated", reloaded.FirstPartyWorker?.Driver);
    }

    [Fact]
    public async Task WhatsAppSetup_SaveBlankSecrets_PreservesExistingValues_UntilRefsAreCleared()
    {
        await using var harness = await CreateHarnessAsync(nonLoopbackBind: true, config =>
        {
            config.Channels.WhatsApp.Enabled = true;
            config.Channels.WhatsApp.Type = "official";
            config.Channels.WhatsApp.WebhookVerifyToken = "verify-existing";
            config.Channels.WhatsApp.WebhookVerifyTokenRef = "env:WA_VERIFY";
            config.Channels.WhatsApp.WebhookAppSecret = "secret-existing";
            config.Channels.WhatsApp.WebhookAppSecretRef = "env:WA_SECRET";
            config.Channels.WhatsApp.CloudApiToken = "cloud-existing";
            config.Channels.WhatsApp.CloudApiTokenRef = "env:WA_TOKEN";
            config.Channels.WhatsApp.BridgeToken = "bridge-existing";
            config.Channels.WhatsApp.BridgeTokenRef = "env:WA_BRIDGE";
        });

        using var client = new OpenClawHttpClient(harness.Client.BaseAddress!.ToString(), harness.AuthToken, harness.Client);

        var preserved = await client.SaveWhatsAppSetupAsync(new WhatsAppSetupRequest
        {
            Enabled = true,
            Type = "official",
            DmPolicy = "pairing",
            WebhookPath = "/whatsapp/inbound",
            WebhookVerifyToken = "",
            WebhookVerifyTokenRef = "env:WA_VERIFY",
            WebhookAppSecret = null,
            WebhookAppSecretRef = "env:WA_SECRET",
            CloudApiToken = null,
            CloudApiTokenRef = "env:WA_TOKEN",
            BridgeToken = null,
            BridgeTokenRef = "env:WA_BRIDGE"
        }, TestContext.Current.CancellationToken);

        Assert.True(preserved.WebhookVerifyTokenConfigured);
        Assert.True(preserved.WebhookAppSecretConfigured);
        Assert.True(preserved.CloudApiTokenConfigured);
        Assert.True(preserved.BridgeTokenConfigured);

        var cleared = await client.SaveWhatsAppSetupAsync(new WhatsAppSetupRequest
        {
            Enabled = true,
            Type = "official",
            DmPolicy = "pairing",
            WebhookPath = "/whatsapp/inbound",
            WebhookVerifyToken = "",
            WebhookVerifyTokenRef = "",
            WebhookAppSecret = null,
            WebhookAppSecretRef = "",
            CloudApiToken = null,
            CloudApiTokenRef = "",
            BridgeToken = null,
            BridgeTokenRef = ""
        }, TestContext.Current.CancellationToken);

        Assert.False(cleared.WebhookVerifyTokenConfigured);
        Assert.False(cleared.WebhookAppSecretConfigured);
        Assert.False(cleared.CloudApiTokenConfigured);
        Assert.False(cleared.BridgeTokenConfigured);
    }

    [Fact]
    public async Task WhatsAppWebhookVerification_AllowsRepeatedGetChallenges()
    {
        await using var harness = await CreateHarnessAsync(nonLoopbackBind: true, config =>
        {
            config.Channels.WhatsApp.Enabled = true;
            config.Channels.WhatsApp.Type = "official";
            config.Channels.WhatsApp.WebhookPath = "/whatsapp/inbound";
            config.Channels.WhatsApp.WebhookVerifyToken = "verify-me";
            config.Channels.WhatsApp.WebhookVerifyTokenRef = "";
        });

        const string path = "/whatsapp/inbound?hub.mode=subscribe&hub.verify_token=verify-me&hub.challenge=challenge-123";

        var firstResponse = await harness.Client.GetAsync(path);
        var secondResponse = await harness.Client.GetAsync(path);

        Assert.Equal(HttpStatusCode.OK, firstResponse.StatusCode);
        Assert.Equal("challenge-123", await firstResponse.Content.ReadAsStringAsync());
        Assert.Equal(HttpStatusCode.OK, secondResponse.StatusCode);
        Assert.Equal("challenge-123", await secondResponse.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task WhatsAppFirstPartyWorker_DoesNotRequireWebhookHandlerRegistration()
    {
        await using var harness = await CreateHarnessAsync(nonLoopbackBind: true, config =>
        {
            config.Channels.WhatsApp.Enabled = true;
            config.Channels.WhatsApp.Type = "first_party_worker";
            config.Channels.WhatsApp.WebhookPath = "/whatsapp/inbound";
        });

        var response = await harness.Client.GetAsync("/whatsapp/inbound");

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    [Fact]
    public async Task WhatsAppRestartEndpoint_RestartsAdapter_AndClearsAuthState()
    {
        await using var harness = await CreateHarnessAsync(nonLoopbackBind: true);
        var adapter = new RestartableTestChannelAdapter("whatsapp");
        ((Dictionary<string, IChannelAdapter>)harness.Runtime.ChannelAdapters)["whatsapp"] = adapter;
        harness.Runtime.ChannelAuthEvents.Record(new BridgeChannelAuthEvent
        {
            ChannelId = "whatsapp",
            AccountId = "acc-1",
            State = "qr_code",
            Data = "qr-one",
            UpdatedAtUtc = DateTimeOffset.UtcNow
        });

        using var request = new HttpRequestMessage(HttpMethod.Post, "/admin/channels/whatsapp/restart");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", harness.AuthToken);
        var response = await harness.Client.SendAsync(request);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var payload = await ReadJsonAsync(response);
        Assert.Equal(1, adapter.RestartCount);
        Assert.Equal(0, payload.RootElement.GetProperty("authStates").GetArrayLength());
        Assert.Empty(harness.Runtime.ChannelAuthEvents.GetAll("whatsapp"));
    }

    [Fact]
    public async Task AdminUi_ContainsDedicatedWhatsAppSetupControls()
    {
        var adminHtmlPath = Path.GetFullPath(Path.Join(AppContext.BaseDirectory, "../../../../../src/OpenClaw.Gateway/wwwroot/admin.html"));
        var html = await File.ReadAllTextAsync(adminHtmlPath);

        Assert.Contains("id=\"whatsapp-section\"", html, StringComparison.Ordinal);
        Assert.Contains("id=\"whatsapp-save-button\"", html, StringComparison.Ordinal);
        Assert.Contains("id=\"whatsapp-reload-button\"", html, StringComparison.Ordinal);
        Assert.Contains("id=\"whatsapp-restart-button\"", html, StringComparison.Ordinal);
        Assert.Contains("id=\"wa-plugin-config-json-input\"", html, StringComparison.Ordinal);
        Assert.Contains("id=\"wa-first-party-worker-config-json-input\"", html, StringComparison.Ordinal);
        Assert.Contains("value=\"first_party_worker\"", html, StringComparison.Ordinal);
        Assert.Contains("/admin/channels/whatsapp/setup", html, StringComparison.Ordinal);
        Assert.Contains("/admin/channels/whatsapp/auth/stream", html, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AdminUi_OperatorAccountRole_ShouldExplainViewerCannotChat()
    {
        var adminHtmlPath = Path.GetFullPath(Path.Join(AppContext.BaseDirectory, "../../../../../src/OpenClaw.Gateway/wwwroot/admin.html"));
        var html = await File.ReadAllTextAsync(adminHtmlPath);

        Assert.Contains("id=\"operator-account-role-hint\"", html, StringComparison.Ordinal);
        Assert.Contains("Read-only: can't chat or run the agent", html, StringComparison.Ordinal);
        Assert.Contains("operatorAccountRoleInput.addEventListener('change', updateOperatorAccountRoleHint)", html, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("ws://127.0.0.1:18789/ws", "http://127.0.0.1:18789")]
    [InlineData("wss://example.com/ws", "https://example.com")]
    [InlineData("wss://example.com/root/ws?x=1", "https://example.com/root")]
    public void GatewayEndpointResolver_MapsWebSocketUrlsToHttpBase(string input, string expected)
    {
        var success = GatewayEndpointResolver.TryResolveHttpBaseUrl(input, out var resolved);

        Assert.True(success);
        Assert.Equal(expected, resolved);
    }

    [Fact]
    public async Task CompanionViewModel_LoadWhatsAppSetupCommand_PopulatesSetupState()
    {
        await using var harness = await CreateHarnessAsync(nonLoopbackBind: true, config =>
        {
            config.Channels.WhatsApp.Enabled = true;
            config.Channels.WhatsApp.Type = "bridge";
            config.Channels.WhatsApp.DmPolicy = "open";
            config.Channels.WhatsApp.WebhookPublicBaseUrl = "https://example.test";
            config.Channels.WhatsApp.WebhookPath = "/whatsapp/inbound";
            config.Channels.WhatsApp.BridgeUrl = "http://127.0.0.1:3001";
        });
        harness.Runtime.ChannelAuthEvents.Record(new BridgeChannelAuthEvent
        {
            ChannelId = "whatsapp",
            AccountId = "acc-1",
            State = "qr_code",
            Data = "qr-payload",
            UpdatedAtUtc = DateTimeOffset.UtcNow
        });

        var settingsDir = Path.Combine(harness.StoragePath, "companion");
        var viewModel = new MainWindowViewModel(
            new SettingsStore(settingsDir),
            new GatewayWebSocketClient(),
            (_, token) => new OpenClawHttpClient(harness.Client.BaseAddress!.ToString(), token, harness.Client))
        {
            ServerUrl = "ws://127.0.0.1:18789/ws",
            AuthToken = harness.AuthToken
        };

        await viewModel.LoadWhatsAppSetupCommand.ExecuteAsync(null);

        Assert.Equal("bridge", viewModel.WhatsAppType);
        Assert.Equal("http://127.0.0.1:3001", viewModel.WhatsAppBridgeUrl);
        Assert.Equal("https://example.test/whatsapp/inbound", viewModel.WhatsAppDerivedWebhookUrl);
        Assert.Equal("qr-payload", viewModel.WhatsAppQrData);
        Assert.Contains("acc-1", viewModel.WhatsAppAuthSummary, StringComparison.Ordinal);
    }

    [Fact]
    public async Task CompanionViewModel_IssueOperatorTokenCommand_PersistsTokenAndLoadsRoleAwareStatus()
    {
        await using var harness = await CreateHarnessAsync(nonLoopbackBind: true);
        var operatorAccounts = harness.App.Services.GetRequiredService<OperatorAccountService>();
        operatorAccounts.Create(new OperatorAccountCreateRequest
        {
            Username = "ops-user",
            Password = "ops-pass",
            Role = OperatorRoleNames.Operator,
            DisplayName = "Ops User"
        });

        var settingsDir = Path.Combine(harness.StoragePath, "companion-token");
        var settingsStore = new SettingsStore(settingsDir, new ProtectedTokenStore(settingsDir, new InMemoryCompanionSecretStore()));
        var viewModel = new MainWindowViewModel(
            settingsStore,
            new GatewayWebSocketClient(),
            (_, token) => new OpenClawHttpClient(harness.Client.BaseAddress!.ToString(), token, harness.Client))
        {
            ServerUrl = "ws://127.0.0.1:18789/ws",
            Username = "ops-user",
            Password = "ops-pass",
            OperatorTokenLabel = "desktop"
        };

        await viewModel.IssueOperatorTokenCommand.ExecuteAsync(null);

        Assert.False(string.IsNullOrWhiteSpace(viewModel.AuthToken));
        Assert.Equal(OperatorRoleNames.Operator, viewModel.OperatorRole);
        Assert.Equal(OrganizationAuthModeNames.AccountToken, viewModel.OperatorAuthMode);
        Assert.False(viewModel.IsBootstrapAdmin);
        Assert.True(viewModel.CanManageAdmin);
        Assert.Contains("Ops User", viewModel.OperatorIdentity, StringComparison.Ordinal);
        Assert.Contains("Allowed auth modes", viewModel.DeploymentStatus, StringComparison.Ordinal);

        var persisted = settingsStore.Load();
        Assert.Equal(viewModel.AuthToken, persisted.AuthToken);
        Assert.Equal("ops-user", persisted.Username);
        Assert.Equal("desktop", persisted.OperatorTokenLabel);
    }

    [Fact]
    public void CompanionViewModel_ToolResultFailures_RenderStructuredGuidance_AndSuccessRemainsQuiet()
    {
        var settingsDir = Path.Combine(Path.GetTempPath(), "openclaw-companion-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(settingsDir);

        try
        {
            var viewModel = new MainWindowViewModel(new SettingsStore(settingsDir), new GatewayWebSocketClient());
            var inboundEnvelopeType = typeof(MainWindowViewModel).GetNestedType("InboundEnvelope", System.Reflection.BindingFlags.NonPublic);
            Assert.NotNull(inboundEnvelopeType);
            var inboundEnvelopeCtor = inboundEnvelopeType!
                .GetConstructors(System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Public)
                .Single(static ctor => ctor.GetParameters().Length == 8);

            var applyEnvelope = typeof(MainWindowViewModel).GetMethod("ApplyEnvelope", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
            Assert.NotNull(applyEnvelope);

            var failureEnvelope = inboundEnvelopeCtor.Invoke(
                [
                "tool_result",
                "Error: restricted tool call.",
                null,
                "browser",
                ToolResultStatuses.Blocked,
                ToolFailureCodes.OperatorAuthRequired,
                "Operator authentication required.",
                "Authenticate with an operator token and retry."
                ]);
            Assert.NotNull(failureEnvelope);

            applyEnvelope!.Invoke(viewModel, [failureEnvelope]);

            var failureMessage = Assert.Single(viewModel.Messages);
            Assert.Equal(OpenClaw.Companion.Models.ChatRole.System, failureMessage.Role);
            Assert.Contains("operator authentication", failureMessage.Text, StringComparison.OrdinalIgnoreCase);

            var successEnvelope = inboundEnvelopeCtor.Invoke(
                [
                "tool_result",
                "ok",
                null,
                "browser",
                ToolResultStatuses.Completed,
                null,
                null,
                null
                ]);
            Assert.NotNull(successEnvelope);

            applyEnvelope.Invoke(viewModel, [successEnvelope]);
            Assert.Single(viewModel.Messages);
        }
        finally
        {
            Directory.Delete(settingsDir, recursive: true);
        }
    }

    [Fact]
    public async Task OpenApi_Document_IsExposed()
    {
        await using var harness = await CreateHarnessAsync(nonLoopbackBind: false);

        var response = await harness.Client.GetAsync("/openapi/openclaw-integration.json");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        using var payload = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var openApiVersion = payload.RootElement.GetProperty("openapi").GetString();
        Assert.StartsWith("3.", openApiVersion);
        Assert.True(payload.RootElement.GetProperty("paths").TryGetProperty("/api/integration/dashboard", out _));
    }

    [Fact]
    public async Task AdminUiContract_ReferencedRoutes_AreMapped()
    {
        await using var harness = await CreateHarnessAsync(nonLoopbackBind: false);
        var dataSource = harness.App.Services.GetRequiredService<EndpointDataSource>();
        var routePatterns = dataSource.Endpoints
            .OfType<RouteEndpoint>()
            .Select(static endpoint => endpoint.RoutePattern.RawText)
            .Where(static pattern => !string.IsNullOrWhiteSpace(pattern))
            .ToHashSet(StringComparer.Ordinal);

        var expectedRoutes = new[]
        {
            "/auth/session",
            "/auth/operator-token",
            "/openapi/{documentName}.json",
            "/api/integration/dashboard",
            "/api/integration/status",
            "/api/integration/approvals",
            "/api/integration/approval-history",
            "/api/integration/providers",
            "/api/integration/plugins",
            "/api/integration/compatibility/catalog",
            "/api/integration/operator-audit",
            "/api/integration/sessions",
            "/api/integration/sessions/{id}",
            "/api/integration/sessions/{id}/timeline",
            "/api/integration/automations",
            "/api/integration/automations/templates",
            "/api/integration/automations/{id}",
            "/api/integration/automations/{id}/runs",
            "/api/integration/automations/{id}/runs/{runId}",
            "/api/integration/automations/{id}/run",
            "/api/integration/automations/{id}/runs/{runId}/replay",
            "/api/integration/automations/{id}/quarantine/clear",
            "/api/integration/runtime-events",
            "/api/integration/messages",
            "/mcp/",
            "/admin",
            "/admin/summary",
            "/admin/setup/status",
            "/admin/operator-accounts",
            "/admin/operator-accounts/{id}",
            "/admin/operator-accounts/{id}/tokens",
            "/admin/operator-accounts/{id}/tokens/{tokenId}",
            "/admin/organization-policy",
            "/admin/observability/summary",
            "/admin/observability/series",
            "/admin/audit/export",
            "/admin/trajectory/export",
            "/admin/providers",
            "/admin/providers/policies",
            "/admin/providers/{providerId}/circuit/reset",
            "/admin/events",
            "/admin/sessions",
            "/admin/sessions/{id}",
            "/admin/sessions/{id}/promote",
            "/admin/sessions/{id}/branches",
            "/admin/sessions/{id}/timeline",
            "/admin/sessions/{id}/diff",
            "/admin/sessions/{id}/metadata",
            "/admin/sessions/export",
            "/admin/sessions/{id}/export",
            "/admin/branches/{id}/restore",
            "/admin/plugins",
            "/admin/skills",
            "/admin/compatibility/catalog",
            "/admin/plugins/{id}",
            "/admin/plugins/{id}/disable",
            "/admin/plugins/{id}/enable",
            "/admin/plugins/{id}/review",
            "/admin/plugins/{id}/unreview",
            "/admin/plugins/{id}/quarantine",
            "/admin/plugins/{id}/clear-quarantine",
            "/admin/audit",
            "/admin/webhooks/dead-letter",
            "/admin/webhooks/dead-letter/{id}/replay",
            "/admin/webhooks/dead-letter/{id}/discard",
            "/admin/rate-limits",
            "/admin/rate-limits/{id}",
            "/admin/settings",
            "/admin/heartbeat",
            "/admin/heartbeat/preview",
            "/admin/heartbeat/status",
            "/admin/automations",
            "/admin/automations/templates",
            "/admin/automations/preview",
            "/admin/automations/{id}",
            "/admin/automations/{id}/runs",
            "/admin/automations/{id}/runs/{runId}",
            "/admin/automations/{id}/run",
            "/admin/automations/{id}/runs/{runId}/replay",
            "/admin/automations/{id}/quarantine/clear",
            "/admin/learning/proposals",
            "/admin/learning/proposals/{id}",
            "/admin/harness/contracts",
            "/admin/harness/contracts/{id}",
            "/admin/harness/contracts/{id}/status",
            "/admin/harness/evidence",
            "/admin/harness/evidence/{id}",
            "/admin/harness/evidence/{id}/items",
            "/admin/harness/evidence/{id}/checks",
            "/admin/harness/evidence/{id}/reviews",
            "/admin/harness/pev/runs",
            "/admin/harness/pev/runs/{id}",
            "/admin/harness/pev/runs/{id}/verify",
            "/admin/harness/pev/runs/{id}/cancel",
            "/admin/governance/ledger",
            "/admin/governance/ledger/{id}",
            "/admin/governance/ledger/{id}/revoke",
            "/admin/channels/auth",
            "/admin/channels/{channelId}/auth",
            "/admin/channels/{channelId}/auth/stream",
            "/admin/channels/whatsapp/setup",
            "/admin/channels/whatsapp/restart",
            "/admin/channels/whatsapp/auth",
            "/admin/channels/whatsapp/auth/stream",
            "/admin/channels/whatsapp/auth/qr.svg",
            "/tools/approvals",
            "/tools/approvals/history",
            "/tools/approval-policies",
            "/tools/approval-policies/{id}",
            "/pairing/list",
            "/allowlists/{channelId}",
            "/allowlists/{channelId}/add_latest",
            "/allowlists/{channelId}/tighten",
            "/memory/retention/status",
            "/memory/retention/sweep",
            "/doctor/text"
        };

        foreach (var route in expectedRoutes)
            Assert.Contains(route, routePatterns);
    }

    [Fact]
    public async Task AdminUi_StaticApiTargets_MapToKnownRoutes()
    {
        await using var harness = await CreateHarnessAsync(nonLoopbackBind: false);
        var dataSource = harness.App.Services.GetRequiredService<EndpointDataSource>();
        var routePatterns = dataSource.Endpoints
            .OfType<RouteEndpoint>()
            .Select(static endpoint => endpoint.RoutePattern.RawText)
            .Where(static pattern => !string.IsNullOrWhiteSpace(pattern))
            .ToHashSet(StringComparer.Ordinal);

        var adminHtmlPath = Path.GetFullPath(Path.Join(AppContext.BaseDirectory, "../../../../../src/OpenClaw.Gateway/wwwroot/admin.html"));
        var html = await File.ReadAllTextAsync(adminHtmlPath);
        var matches = Regex.Matches(html, @"(?:api|mutate)\('(?<route>/[^']+)'");
        var staticRoutes = matches
            .Select(match => match.Groups["route"].Value.Split('?', 2)[0])
            .Where(static route => !route.Contains('{', StringComparison.Ordinal))
            .Distinct(StringComparer.Ordinal)
            .ToArray();

        foreach (var route in staticRoutes)
            Assert.Contains(route, routePatterns);
    }

    [Fact]
    public async Task WebChat_ToolFailures_AreRenderedInTranscript()
    {
        var webChatHtmlPath = Path.GetFullPath(Path.Join(AppContext.BaseDirectory, "../../../../../src/OpenClaw.Gateway/wwwroot/webchat.html"));
        var html = await File.ReadAllTextAsync(webChatHtmlPath);
        var webChatJsPath = Path.Join(Path.GetDirectoryName(webChatHtmlPath)!, "webchat.js");
        var script = await File.ReadAllTextAsync(webChatJsPath);

        Assert.Contains("<script src=\"webchat.js\"></script>", html, StringComparison.Ordinal);
        Assert.Contains("id=\"chat-state-bar\"", html, StringComparison.Ordinal);
        Assert.Contains("function isToolFailureEnvelope", script, StringComparison.Ordinal);
        Assert.Contains("function explainToolFailure", script, StringComparison.Ordinal);
        Assert.Contains("refreshChatState()", script, StringComparison.Ordinal);
        Assert.Contains("case 'tool_result':", script, StringComparison.Ordinal);
        Assert.Contains("if (isToolFailureEnvelope(env))", script, StringComparison.Ordinal);
        Assert.Contains("appendToolFailure(explainToolFailure(env));", script, StringComparison.Ordinal);
    }

    [Fact]
    public async Task WebChat_ToolApprovalModal_RendersAndSendsDecisions()
    {
        var webChatHtmlPath = Path.GetFullPath(Path.Join(AppContext.BaseDirectory, "../../../../../src/OpenClaw.Gateway/wwwroot/webchat.html"));
        var html = await File.ReadAllTextAsync(webChatHtmlPath);
        var webChatJsPath = Path.Join(Path.GetDirectoryName(webChatHtmlPath)!, "webchat.js");
        var script = await File.ReadAllTextAsync(webChatJsPath);

        Assert.Contains("<script src=\"webchat.js\"></script>", html, StringComparison.Ordinal);
        Assert.Contains("id=\"approval-modal\"", html, StringComparison.Ordinal);
        Assert.Contains("case 'tool_approval_required':", script, StringComparison.Ordinal);
        Assert.Contains("enqueueToolApproval(env);", script, StringComparison.Ordinal);
        Assert.Contains("approvalRisk.textContent = activeApproval.riskHint || activeApproval.mutationHint || activeApproval.text || activeApproval.content", script, StringComparison.Ordinal);
        Assert.Contains("type: 'tool_approval_decision'", script, StringComparison.Ordinal);
        Assert.Contains("approvalId,", script, StringComparison.Ordinal);
        Assert.Contains("approved", script, StringComparison.Ordinal);
        Assert.Contains("approvalApproveButton.addEventListener('click', () => decideToolApproval(true));", script, StringComparison.Ordinal);
        Assert.Contains("approvalDenyButton.addEventListener('click', () => decideToolApproval(false));", script, StringComparison.Ordinal);
    }

    [Fact]
    public async Task WebChat_A2UiReset_ClearsAllSurfaces()
    {
        var webChatHtmlPath = Path.GetFullPath(Path.Join(AppContext.BaseDirectory, "../../../../../src/OpenClaw.Gateway/wwwroot/webchat.html"));
        var html = await File.ReadAllTextAsync(webChatHtmlPath);
        var webChatJsPath = Path.Join(Path.GetDirectoryName(webChatHtmlPath)!, "webchat.js");
        var script = await File.ReadAllTextAsync(webChatJsPath);

        Assert.Contains("<script src=\"webchat.js\"></script>", html, StringComparison.Ordinal);
        Assert.Contains("function resetA2ui()", script, StringComparison.Ordinal);
        Assert.Contains("canvasSurfaces.clear();", script, StringComparison.Ordinal);
        Assert.Contains("activeCanvasSurfaceId = null;", script, StringComparison.Ordinal);
        Assert.Contains("case 'a2ui_reset':", script, StringComparison.Ordinal);
        Assert.Contains("resetA2ui();", script, StringComparison.Ordinal);
        Assert.DoesNotContain("resetA2ui(env.surfaceId || 'main')", script, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AdminHtml_ExposesSetupVerifyAndFirstOperatorWizard()
    {
        var adminHtmlPath = Path.GetFullPath(Path.Join(AppContext.BaseDirectory, "../../../../../src/OpenClaw.Gateway/wwwroot/admin.html"));
        var html = await File.ReadAllTextAsync(adminHtmlPath);

        Assert.Contains("id=\"setup-verify-button\"", html, StringComparison.Ordinal);
        Assert.Contains("id=\"setup-wizard-run-button\"", html, StringComparison.Ordinal);
        Assert.Contains("loadSetupVerification()", html, StringComparison.Ordinal);
        Assert.Contains("runFirstOperatorWizard()", html, StringComparison.Ordinal);
        Assert.Contains("/admin/setup/verify", html, StringComparison.Ordinal);
    }

    [Fact]
    public async Task CliMigrate_Help_NotesBareAliasRemainsLegacy()
    {
        var previousOut = Console.Out;
        var previousErr = Console.Error;
        using var output = new StringWriter();
        using var error = new StringWriter();
        try
        {
            Console.SetOut(output);
            Console.SetError(error);

            var exitCode = await OpenClaw.Cli.Program.Main(["migrate", "--help"]);

            Assert.Equal(0, exitCode);
            Assert.Contains("Bare 'openclaw migrate' remains the legacy automation migration alias.", output.ToString(), StringComparison.Ordinal);
        }
        finally
        {
            Console.SetOut(previousOut);
            Console.SetError(previousErr);
        }
    }

    private static async Task<(string Cookie, string CsrfToken)> LoginAsync(HttpClient client, string authToken)
    {
        using var loginRequest = new HttpRequestMessage(HttpMethod.Post, "/auth/session")
        {
            Content = JsonContent("""{"remember":false}""")
        };
        loginRequest.Headers.Authorization = new AuthenticationHeaderValue("Bearer", authToken);
        var response = await client.SendAsync(loginRequest);
        response.EnsureSuccessStatusCode();
        var payload = await ReadJsonAsync(response);
        return (
            Assert.Single(response.Headers.GetValues("Set-Cookie")),
            payload.RootElement.GetProperty("csrfToken").GetString()!);
    }

    private static GovernanceLedgerService CreateGovernanceLedgerService(GatewayTestHarness harness)
        => new(
            new FileGovernanceLedgerStore(harness.StoragePath),
            harness.Runtime.Operations.RuntimeEvents,
            new RedactionPipeline([new BaselineSecretRedactor()]),
            NullLogger<GovernanceLedgerService>.Instance);

    private const string ShellApprovalArgumentsJson = """{"command":"pwd"}""";

    private static ChatTurn BuildAssistantToolTurn(params string[] toolNames)
        => new()
        {
            Role = "assistant",
            Content = "Used tools.",
            ToolCalls = toolNames.Select(static toolName => new ToolInvocation
            {
                ToolName = toolName,
                Arguments = "{}",
                Result = "{}"
            }).ToList()
        };

    private static Session BuildUserSession(string sessionId, string content)
        => new()
        {
            Id = sessionId,
            ChannelId = "web",
            SenderId = "operator",
            History =
            [
                new ChatTurn { Role = "user", Content = content },
                new ChatTurn { Role = "assistant", Content = "Acknowledged." }
            ]
        };

    private static string ComputeTestHash(string content)
        => Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(content)));

    private static StringContent JsonContent(string json)
        => new(json, Encoding.UTF8, "application/json");

    private static async Task<HttpResponseMessage> PostMetaInvocationAsync(
        GatewayTestHarness harness,
        string bearerToken,
        string idempotencyKey,
        string skill,
        string? input,
        string sessionId)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "/api/integration/meta-invocations")
        {
            Content = JsonContent(JsonSerializer.Serialize(new { skill, input, sessionId }))
        };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearerToken);
        request.Headers.Add("Idempotency-Key", idempotencyKey);
        return await harness.Client.SendAsync(request);
    }

    private static void ConfigureNoToolDefaultProfile(GatewayConfig config)
    {
        config.Models.DefaultProfile = "ollama-general";
        config.Models.Profiles =
        [
            new ModelProfileConfig
            {
                Id = "ollama-general",
                Provider = "ollama",
                Model = "llama3.2",
                BaseUrl = "http://127.0.0.1:11434",
                Capabilities = new ModelCapabilities
                {
                    SupportsTools = false,
                    SupportsStreaming = true,
                    SupportsSystemMessages = true,
                    MaxContextTokens = 131_072,
                    MaxOutputTokens = 4_096
                }
            }
        ];
    }

    private static async Task<HttpResponseMessage> PostWebhookAsync(HttpClient client, string name, string body, string secret)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, $"/webhooks/{name}")
        {
            Content = JsonContent(body)
        };
        request.Headers.Add("X-Hub-Signature-256", $"sha256={GatewaySecurity.ComputeHmacSha256Hex(secret, body)}");
        return await client.SendAsync(request);
    }

    private static async Task<JsonDocument> ReadJsonAsync(HttpResponseMessage response)
    {
        var payload = await response.Content.ReadAsStringAsync();
        return JsonDocument.Parse(payload);
    }

    private static async Task<string> WaitForToolApprovalAsync(
        ToolApprovalCallback? approvalCallback,
        CancellationToken ct,
        string approvedText,
        string deniedText)
    {
        Assert.NotNull(approvalCallback);
        var approved = await approvalCallback!("shell", ShellApprovalArgumentsJson, ct);
        return approved ? approvedText : deniedText;
    }

    private static async IAsyncEnumerable<AgentStreamEvent> StreamToolApprovalAsync(
        ToolApprovalCallback? approvalCallback,
        [EnumeratorCancellation] CancellationToken ct,
        string approvedText,
        string deniedText)
    {
        Assert.NotNull(approvalCallback);

        yield return new AgentStreamEvent
        {
            Type = AgentStreamEventType.ToolStart,
            Content = "shell",
            ToolName = "shell",
            ToolArguments = ShellApprovalArgumentsJson
        };

        var approved = await approvalCallback!("shell", ShellApprovalArgumentsJson, ct);
        var content = approved ? approvedText : deniedText;

        yield return new AgentStreamEvent
        {
            Type = AgentStreamEventType.ToolResult,
            Content = content,
            ToolName = "shell",
            ToolArguments = ShellApprovalArgumentsJson
        };

        yield return AgentStreamEvent.TextDelta(content);
        yield return AgentStreamEvent.Complete();
    }

    private static async Task<ToolApprovalRequest> WaitForPendingApprovalAsync(
        ToolApprovalService service,
        string channelId,
        TimeSpan? timeout = null)
    {
        var deadline = DateTime.UtcNow + (timeout ?? TimeSpan.FromSeconds(2));
        while (DateTime.UtcNow < deadline)
        {
            var pending = service.ListPending(channelId);
            if (pending.Count > 0)
                return pending[0];

            await Task.Delay(10);
        }

        throw new TimeoutException($"Pending approval for channel '{channelId}' was not created in time.");
    }

    private static async Task<HttpResponseMessage> SubmitApprovalDecisionAsync(
        HttpClient client,
        string authToken,
        ToolApprovalRequest approval,
        bool approved)
    {
        var requestUri =
            $"/tools/approve?approvalId={Uri.EscapeDataString(approval.ApprovalId)}" +
            $"&approved={(approved ? "true" : "false")}" +
            $"&requesterChannelId={Uri.EscapeDataString(approval.ChannelId)}" +
            $"&requesterSenderId={Uri.EscapeDataString(approval.SenderId)}";

        using var request = new HttpRequestMessage(HttpMethod.Post, requestUri);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", authToken);
        return await client.SendAsync(request);
    }

    private static HttpRequestMessage CreateStableChatCompletionRequest(string stableSessionId, string message, string? bearerToken = null)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, "/v1/chat/completions")
        {
            Content = JsonContent($$"""{"messages":[{"role":"user","content":"{{message}}"}]}""")
        };
        if (!string.IsNullOrWhiteSpace(bearerToken))
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearerToken);
        request.Headers.Add("X-OpenClaw-Session-Id", stableSessionId);
        return request;
    }

    private static string CreateHttpRequesterKey(string bearerToken)
    {
        var hash = System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(bearerToken));
        return "token:" + Convert.ToHexString(hash.AsSpan(0, 8));
    }

    private static StableSessionBindingInfo CreateStableSessionBinding(string stableSessionId, string requesterKey)
    {
        var namespaceHash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(requesterKey)).AsSpan(0, 8))
            .ToLowerInvariant();
        return new StableSessionBindingInfo
        {
            ExternalSessionId = stableSessionId,
            Namespace = namespaceHash,
            OwnerKey = requesterKey,
            BoundAtUtc = DateTimeOffset.UtcNow
        };
    }

    private static string BuildScopedStableSessionId(StableSessionBindingInfo binding)
        => $"openai-stable:{binding.Namespace}:{binding.ExternalSessionId}";

    private static string CreateOperatorToken(GatewayTestHarness harness, string role, string username)
    {
        var operatorAccounts = harness.App.Services.GetRequiredService<OperatorAccountService>();
        var account = operatorAccounts.Create(new OperatorAccountCreateRequest
        {
            Username = username,
            Password = "viewer-pass",
            Role = role
        });
        var token = operatorAccounts.CreateToken(account.Id, new OperatorAccountTokenCreateRequest { Label = username });
        Assert.NotNull(token);
        return token!.Token;
    }

    private static string CreateSafeTempDirectory(string prefix)
    {
        var folderName = Path.GetFileName($"{prefix}-{Guid.NewGuid():N}");
        if (string.IsNullOrWhiteSpace(folderName) || Path.IsPathRooted(folderName))
            throw new InvalidOperationException("Generated admin test directory name must be relative.");

        var path = Path.GetFullPath(Path.Join(Path.GetTempPath(), folderName));
        Directory.CreateDirectory(path);
        return path;
    }

    private static async Task<Session?> FindStableSessionAsync(GatewayTestHarness harness, string externalStableSessionId)
    {
        var sessions = await harness.Runtime.SessionManager.ListActiveAsync(TestContext.Current.CancellationToken);
        return sessions.FirstOrDefault(session =>
            string.Equals(session.StableSessionBinding?.ExternalSessionId, externalStableSessionId, StringComparison.Ordinal));
    }

    private static async Task AssertSessionLockReleasedAsync(GatewayTestHarness harness, string sessionId)
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(1));
        await using var sessionLock = await harness.Runtime.SessionManager.AcquireSessionLockAsync(sessionId, cts.Token);
    }

    private static async Task<Session> WaitForPersistedSessionAsync(IMemoryStore store, string sessionId, TimeSpan timeout)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < deadline)
        {
            var session = await store.GetSessionAsync(sessionId, TestContext.Current.CancellationToken);
            if (session is not null)
                return session;

            await Task.Delay(10);
        }

        throw new TimeoutException($"Session '{sessionId}' was not persisted in time.");
    }

    private static void UpdateMax(ref int target, int value)
    {
        while (true)
        {
            var current = Volatile.Read(ref target);
            if (value <= current)
                return;
            if (Interlocked.CompareExchange(ref target, value, current) == current)
                return;
        }
    }

    private static async Task WaitForAsync(Func<object?, bool> condition, object? state, TimeSpan timeout)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < deadline)
        {
            if (condition(state))
                return;

            await Task.Delay(10);
        }

        throw new TimeoutException("Condition was not met before timeout.");
    }

    private static void AssertRedactedOrMissing(JsonElement element, string propertyName)
    {
        if (!element.TryGetProperty(propertyName, out var value))
            return;

        Assert.Equal(JsonValueKind.Null, value.ValueKind);
    }

    private static async Task<JsonDocument> ReadMcpJsonAsync(HttpResponseMessage response)
    {
        var payload = await response.Content.ReadAsStringAsync();
        var contentType = response.Content.Headers.ContentType?.MediaType;

        if (string.Equals(contentType, "text/event-stream", StringComparison.OrdinalIgnoreCase))
        {
            foreach (var line in payload.Split('\n'))
            {
                if (line.StartsWith("data:", StringComparison.Ordinal))
                    return JsonDocument.Parse(line["data:".Length..].TrimStart());
            }

            throw new InvalidOperationException("SSE response did not contain a data line.");
        }

        return JsonDocument.Parse(payload);
    }

    private static async Task<GatewayTestHarness> CreateHarnessAsync(
        bool nonLoopbackBind,
        Action<GatewayConfig>? configure = null,
        Func<string, IMemoryStore>? memoryStoreFactory = null,
        Action<IServiceCollection, GatewayConfig>? configureServices = null,
        GatewayRuntimeState? runtimeStateOverride = null,
        Action<WebApplication>? configureApp = null,
        Action<WebApplication>? configureBeforeAuth = null)
    {
        return await CreateHarnessAsyncInternal(
            nonLoopbackBind,
            configure,
            memoryStoreFactory,
            configureServices,
            runtimeStateOverride,
            configureApp,
            configureBeforeAuth);
    }

    private static async Task<GatewayTestHarness> CreateHarnessAsyncInternal(
        bool nonLoopbackBind,
        Action<GatewayConfig>? configure,
        Func<string, IMemoryStore>? memoryStoreFactory,
        Action<IServiceCollection, GatewayConfig>? configureServices,
        GatewayRuntimeState? runtimeStateOverride,
        Action<WebApplication>? configureApp,
        Action<WebApplication>? configureBeforeAuth)
    {
        var storagePath = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "openclaw-admin-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(storagePath);

        var config = new GatewayConfig
        {
            BindAddress = nonLoopbackBind ? "0.0.0.0" : "127.0.0.1",
            AuthToken = "test-admin-token",
            Memory = new MemoryConfig
            {
                StoragePath = storagePath
            },
            Llm = new LlmProviderConfig
            {
                Provider = "openai",
                ApiKey = "test-key",
                Model = "gpt-4o",
                RetryCount = 0,
                TimeoutSeconds = 0
            },
            Tooling = new ToolingConfig
            {
                EnableBrowserTool = false,
                AllowBrowserEvaluate = false
            },
            Plugins = new OpenClaw.Core.Plugins.PluginsConfig
            {
                Enabled = false
            }
        };
        configure?.Invoke(config);

        var runtimeState = runtimeStateOverride ?? RuntimeModeResolver.Resolve(config.Runtime);

        var startup = new GatewayStartupContext
        {
            Config = config,
            RuntimeState = runtimeState,
            IsNonLoopbackBind = nonLoopbackBind,
            WorkspacePath = null
        };

        var builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.UseTestServer();
        builder.Services.AddOpenApi("openclaw-integration");
        builder.Services.ConfigureHttpJsonOptions(opts => opts.SerializerOptions.TypeInfoResolverChain.Add(CoreJsonContext.Default));
        builder.Services.AddSingleton(config);
        var memoryStore = memoryStoreFactory?.Invoke(storagePath) ?? new FileMemoryStore(storagePath, maxCachedSessions: 8);
        var sessionManager = new SessionManager(memoryStore, config, NullLogger.Instance);
        var heartbeatService = new HeartbeatService(config, memoryStore, sessionManager, NullLogger<HeartbeatService>.Instance);
        builder.Services.AddSingleton(new MetaInvocationStore(storagePath, config.MetaInvocations.RetentionDays));
        builder.Services.AddHostedService(sp => sp.GetRequiredService<MetaInvocationStore>());
        builder.Services.AddSingleton<IMemoryStore>(memoryStore);
        builder.Services.AddSingleton<ISessionAdminStore>(_ => (ISessionAdminStore)memoryStore);
        var featureStore = new FileFeatureStore(storagePath);
        builder.Services.AddSingleton<IConnectedAccountStore>(_ => featureStore);
        builder.Services.AddSingleton<IBackendSessionStore>(_ => featureStore);
        builder.Services.AddSingleton(sessionManager);
        builder.Services.AddSingleton(heartbeatService);
        builder.Services.AddSingleton(startup);
        builder.Services.AddSingleton(new RuntimeMetrics());
        builder.Services.AddSingleton(new MediaCacheStore(Path.Join(storagePath, "media")));
        builder.Services.AddSingleton(new BrowserSessionAuthService(config));
        builder.Services.AddSingleton(new OperatorAccountService(
            storagePath,
            NullLogger<OperatorAccountService>.Instance));
        builder.Services.AddSingleton(sp => new DeviceEnrollmentService(sp.GetRequiredService<OperatorAccountService>(), TimeProvider.System));
        builder.Services.AddSingleton(new OrganizationPolicyService(
            storagePath,
            NullLogger<OrganizationPolicyService>.Instance));
        builder.Services.AddSingleton(new AdminSettingsService(
            config,
            AdminSettingsService.CreateSnapshot(config),
            AdminSettingsService.GetSettingsPath(config),
            NullLogger<AdminSettingsService>.Instance));
        builder.Services.AddSingleton(new PluginAdminSettingsService(
            config,
            NullLogger<PluginAdminSettingsService>.Instance));
        if (!string.Equals(config.Channels.WhatsApp.Type, "first_party_worker", StringComparison.OrdinalIgnoreCase))
        {
            builder.Services.AddSingleton(new WhatsAppWebhookHandler(
                config.Channels.WhatsApp,
                new AllowlistManager(storagePath, NullLogger<AllowlistManager>.Instance),
                new RecentSendersStore(storagePath, NullLogger<RecentSendersStore>.Instance),
                AllowlistPolicy.ParseSemantics(config.Channels.AllowlistSemantics),
                NullLogger<WhatsAppWebhookHandler>.Instance));
        }
        builder.Services.AddSingleton(new ProviderUsageTracker());
        builder.Services.AddSingleton(new ToolUsageTracker());
        builder.Services.AddSingleton(new RuntimeEventStore(storagePath, NullLogger<RuntimeEventStore>.Instance));
        builder.Services.AddSingleton(_ => new McpConfigStore(storagePath, NullLogger<McpConfigStore>.Instance));
        builder.Services.AddSingleton<McpWatcherHolder>();
        builder.Services.AddSingleton<RuntimePulseService>();
        builder.Services.AddSingleton(new ContractStore(storagePath, NullLogger<ContractStore>.Instance));
        builder.Services.AddSingleton(sp =>
        {
            var contractStartup = new GatewayStartupContext
            {
                Config = config,
                RuntimeState = runtimeState,
                IsNonLoopbackBind = nonLoopbackBind,
                WorkspacePath = null
            };
            return new ContractGovernanceService(
                contractStartup,
                sp.GetRequiredService<ContractStore>(),
                sp.GetRequiredService<RuntimeEventStore>(),
                sp.GetRequiredService<ProviderUsageTracker>(),
                NullLogger<ContractGovernanceService>.Instance);
        });
        builder.Services.AddOpenClawMcpServices(startup);
        builder.Services.AddOpenClawBackendServices(startup);
        configureServices?.Invoke(builder.Services, config);

        var app = builder.Build();
        var runtime = CreateRuntime(config, storagePath, memoryStore, sessionManager, heartbeatService);
        app.InitializeMcpRuntime(runtime);
        configureBeforeAuth?.Invoke(app);
        app.UseOpenClawMcpAuth(startup, runtime);
        app.UseOpenClawA2AAuth(startup, runtime);
        configureApp?.Invoke(app);
        app.MapOpenApi("/openapi/{documentName}.json");
        app.MapOpenClawEndpoints(startup, runtime);
        app.MapMcp("/mcp");
        await app.StartAsync();

        return new GatewayTestHarness(app, app.GetTestClient(), runtime, config.AuthToken!, storagePath, memoryStore);
    }

    private static GatewayAppRuntime CreateRuntime(
        GatewayConfig config,
        string storagePath,
        IMemoryStore memoryStore,
        SessionManager sessionManager,
        HeartbeatService heartbeatService)
    {
        var allowlistSemantics = AllowlistPolicy.ParseSemantics(config.Channels.AllowlistSemantics);
        var allowlists = new AllowlistManager(storagePath, NullLogger<AllowlistManager>.Instance);
        var recentSenders = new RecentSendersStore(storagePath, NullLogger<RecentSendersStore>.Instance);
        var commandProcessor = new ChatCommandProcessor(sessionManager);
        var toolApprovalService = new ToolApprovalService();
        var approvalAuditStore = new ApprovalAuditStore(storagePath, NullLogger<ApprovalAuditStore>.Instance);
        var runtimeMetrics = new RuntimeMetrics();
        var providerUsage = new ProviderUsageTracker();
        var providerRegistry = new LlmProviderRegistry();
        var providerPolicies = new ProviderPolicyService(storagePath, NullLogger<ProviderPolicyService>.Instance);
        var runtimeEvents = new RuntimeEventStore(storagePath, NullLogger<RuntimeEventStore>.Instance);
        var operatorAudit = new OperatorAuditStore(storagePath, NullLogger<OperatorAuditStore>.Instance);
        var approvalGrants = new ToolApprovalGrantStore(storagePath, NullLogger<ToolApprovalGrantStore>.Instance);
        var webhookDeliveries = new WebhookDeliveryStore(storagePath, NullLogger<WebhookDeliveryStore>.Instance);
        var actorRateLimits = new ActorRateLimitService(storagePath, NullLogger<ActorRateLimitService>.Instance);
        var sessionMetadata = new SessionMetadataStore(storagePath, NullLogger<SessionMetadataStore>.Instance);
        var pluginHealth = new PluginHealthService(storagePath, NullLogger<PluginHealthService>.Instance);
        var llmExecution = new GatewayLlmExecutionService(
            config,
            providerRegistry,
            providerPolicies,
            runtimeEvents,
            runtimeMetrics,
            providerUsage,
            NullLogger<GatewayLlmExecutionService>.Instance);
        var retentionCoordinator = Substitute.For<IMemoryRetentionCoordinator>();
        retentionCoordinator.GetStatusAsync(Arg.Any<CancellationToken>())
            .Returns(ValueTask.FromResult(new RetentionRunStatus { Enabled = false, StoreSupportsRetention = false }));
        retentionCoordinator.SweepNowAsync(Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .Returns(ValueTask.FromResult(new RetentionSweepResult()));

        var agentRuntime = Substitute.For<IAgentRuntime>();
        agentRuntime.CircuitBreakerState.Returns(CircuitState.Closed);
        agentRuntime.LoadedSkillNames.Returns(Array.Empty<string>());
        agentRuntime.ReloadSkillsAsync(Arg.Any<CancellationToken>()).Returns(Task.FromResult<IReadOnlyList<string>>(Array.Empty<string>()));

        var pipeline = new MessagePipeline();
        var middleware = new MiddlewarePipeline([]);
        var wsChannel = new WebSocketChannel(config.WebSocket);
        var nativeRegistry = new NativePluginRegistry(config.Plugins.Native, NullLogger.Instance, config.Tooling);
        var skillWatcher = new SkillWatcherService(config.Skills, null, [], agentRuntime, NullLogger<SkillWatcherService>.Instance);

        return new GatewayAppRuntime
        {
            AgentRuntime = agentRuntime,
            OrchestratorId = RuntimeOrchestrator.Native,
            Pipeline = pipeline,
            MiddlewarePipeline = middleware,
            WebSocketChannel = wsChannel,
            ChannelAdapters = new Dictionary<string, OpenClaw.Core.Abstractions.IChannelAdapter>(StringComparer.Ordinal)
            {
                ["websocket"] = wsChannel
            },
            SessionManager = sessionManager,
            RetentionCoordinator = retentionCoordinator,
            PairingManager = new PairingManager(storagePath, NullLogger<PairingManager>.Instance),
            Allowlists = allowlists,
            AllowlistSemantics = allowlistSemantics,
            RecentSenders = recentSenders,
            CommandProcessor = commandProcessor,
            ToolApprovalService = toolApprovalService,
            ApprovalAuditStore = approvalAuditStore,
            RuntimeMetrics = runtimeMetrics,
            ProviderUsage = providerUsage,
            PaymentRuntime = new PaymentRuntimeService(
                [new MockPaymentProvider()],
                new InMemoryPaymentSecretVault(),
                new DefaultPaymentPolicy(),
                new InMemoryPaymentAuditSink(),
                defaultProviderId: "mock"),
            Heartbeat = heartbeatService,
            LoadedSkills = Array.Empty<SkillDefinition>(),
            SkillWatcher = skillWatcher,
            PluginReports = Array.Empty<PluginLoadReport>(),
            Operations = new RuntimeOperationsState
            {
                ModelProfiles = CreateModelProfiles(config),
                ProviderPolicies = providerPolicies,
                ProviderRegistry = providerRegistry,
                LlmExecution = llmExecution,
                PluginHealth = pluginHealth,
                ApprovalGrants = approvalGrants,
                RuntimeEvents = runtimeEvents,
                OperatorAudit = operatorAudit,
                WebhookDeliveries = webhookDeliveries,
                ActorRateLimits = actorRateLimits,
                SessionMetadata = sessionMetadata
            },
            EffectiveRequireToolApproval = false,
            EffectiveApprovalRequiredTools = Array.Empty<string>(),
            NativeRegistry = nativeRegistry,
            SessionLocks = new ConcurrentDictionary<string, SemaphoreSlim>(),
            LockLastUsed = new ConcurrentDictionary<string, DateTimeOffset>(),
            AllowedOriginsSet = null,
            DynamicProviderOwners = Array.Empty<string>(),
            EstimatedSkillPromptChars = 0,
            CronTask = null,
            TwilioSmsWebhookHandler = null,
            PluginHost = null,
            NativeDynamicPluginHost = null,
            ArtifactRuntime = new SkillArtifactRuntime(),
            RegisteredToolNames = System.Collections.Frozen.FrozenSet<string>.Empty,
            ChannelAuthEvents = new ChannelAuthEventStore(),
            AbortRegistry = new OpenClaw.Core.Pipeline.SessionAbortRegistry()
        };
    }

    private static ConfiguredModelProfileRegistry CreateModelProfiles(GatewayConfig config)
    {
        var registry = new ConfiguredModelProfileRegistry(
            config,
            NullLogger<ConfiguredModelProfileRegistry>.Instance);
        registry.SetDefaultProfileId();
        return registry;
    }

    private static HttpResponseMessage CreateJsonResponse(string json, HttpStatusCode statusCode = HttpStatusCode.OK)
        => new(statusCode)
        {
            Content = new StringContent(json, Encoding.UTF8, "application/json")
        };

    private static async Task<HttpRequestMessage> CloneRequestAsync(HttpRequestMessage request)
    {
        var clone = new HttpRequestMessage(request.Method, request.RequestUri);
        foreach (var header in request.Headers)
            clone.Headers.TryAddWithoutValidation(header.Key, header.Value);

        if (request.Content is not null)
        {
            var body = await request.Content.ReadAsStringAsync();
            clone.Content = new StringContent(body, Encoding.UTF8, request.Content.Headers.ContentType?.MediaType ?? "application/json");
            foreach (var header in request.Content.Headers)
            {
                clone.Content.Headers.Remove(header.Key);
                clone.Content.Headers.TryAddWithoutValidation(header.Key, header.Value);
            }
        }

        return clone;
    }

    private sealed record GatewayTestHarness(
        WebApplication App,
        HttpClient Client,
        GatewayAppRuntime Runtime,
        string AuthToken,
        string StoragePath,
        IMemoryStore MemoryStore) : IAsyncDisposable
    {
        public async ValueTask DisposeAsync()
        {
            Client.Dispose();
            await App.DisposeAsync();
        }
    }

    private sealed class RecordingHttpMessageHandler(Func<HttpRequestMessage, Task<HttpResponseMessage>> handler) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => handler(request);
    }

    private sealed class StaticSessionSearchStore(IReadOnlyList<SessionSearchHit> items) : ISessionSearchStore
    {
        public ValueTask<SessionSearchResult> SearchSessionsAsync(SessionSearchQuery query, CancellationToken ct)
            => ValueTask.FromResult(new SessionSearchResult
            {
                Query = query,
                Items = items
            });
    }

    private sealed class RestartableTestChannelAdapter(string channelId) : IChannelAdapter, IRestartableChannelAdapter
    {
        public string ChannelId { get; } = channelId;
        public int RestartCount { get; private set; }

        public event Func<InboundMessage, CancellationToken, ValueTask> OnMessageReceived
        {
            add { }
            remove { }
        }

        public Task StartAsync(CancellationToken ct) => Task.CompletedTask;

        public ValueTask SendAsync(OutboundMessage message, CancellationToken ct) => ValueTask.CompletedTask;

        public Task RestartAsync(CancellationToken ct)
        {
            RestartCount++;
            return Task.CompletedTask;
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class InMemoryCompanionSecretStore : ICompanionSecretStore
    {
        private string? _secret;

        public string StorageDescription => "memory";

        public bool IsAvailable => true;

        public string? LoadSecret(out string? warning)
        {
            warning = null;
            return _secret;
        }

        public bool SaveSecret(string secret, out string? warning)
        {
            _secret = secret;
            warning = null;
            return true;
        }

        public void ClearSecret()
        {
            _secret = null;
        }
    }

    private sealed class AdminFakeStructuredMemoryProvider : IStructuredMemoryProvider
    {
        public int LastSearchLimit { get; private set; }
        public int LastRecentLimit { get; private set; }

        public Task<StructuredMemoryStatusResponse> GetStatusAsync(CancellationToken ct)
            => Task.FromResult(new StructuredMemoryStatusResponse
            {
                Enabled = true,
                Mode = "mcp",
                ResolvedRepositoryRoot = "/tmp/fractal-admin",
                McpCommand = "fractalmem-mcp",
                AutoContextMode = "manual",
                Available = true,
                Status = "available"
            });

        public Task<StructuredMemorySearchResult> SearchAsync(string query, int limit, string? scope, CancellationToken ct)
        {
            LastSearchLimit = limit;
            return Task.FromResult(new StructuredMemorySearchResult
            {
                Success = true,
                Query = query,
                Scope = scope,
                Items =
                [
                    new StructuredMemorySourceRef
                    {
                        Path = "projects/admin",
                        Title = "Admin node"
                    }
                ]
            });
        }

        public Task<StructuredMemoryOpenResult> OpenAsync(string path, int depth, string view, CancellationToken ct)
            => Task.FromResult(new StructuredMemoryOpenResult { Success = true, Path = path, Depth = depth, View = view, Content = "admin node" });

        public Task<StructuredMemoryRecentResult> RecentAsync(int days, int limit, string? scope, CancellationToken ct)
        {
            LastRecentLimit = limit;
            return Task.FromResult(new StructuredMemoryRecentResult
            {
                Success = true,
                Days = days,
                Scope = scope,
                Items = [new StructuredMemorySourceRef { Path = "projects/admin" }]
            });
        }

        public Task<StructuredMemoryExportResult> ExportAsync(string path, string mode, CancellationToken ct)
            => Task.FromResult(new StructuredMemoryExportResult { Success = true, Path = path, Mode = mode, Content = "admin export" });

        public Task<StructuredMemoryHandoffResult> CreateHandoffAsync(string path, CancellationToken ct)
            => Task.FromResult(new StructuredMemoryHandoffResult { Success = true, Path = path, HandoffFilePath = $"{path}/handoff.md" });

        public Task<StructuredMemoryValidationResult> ValidateAsync(CancellationToken ct)
            => Task.FromResult(new StructuredMemoryValidationResult { Success = true, Summary = "ok" });

        public Task<StructuredMemoryValidationResult> RefreshIndexAsync(CancellationToken ct)
            => Task.FromResult(new StructuredMemoryValidationResult { Success = true, Summary = "refreshed" });
    }

    private sealed class FailingSaveMemoryStore(IMemoryStore inner) : IMemoryStore, ISessionAdminStore, ISessionSearchStore, IAsyncDisposable, IDisposable
    {
        public ValueTask<Session?> GetSessionAsync(string sessionId, CancellationToken ct) => inner.GetSessionAsync(sessionId, ct);
        public ValueTask SaveSessionAsync(Session session, CancellationToken ct) => throw new IOException("Simulated persistence failure.");
        public ValueTask DeleteSessionAsync(string sessionId, CancellationToken ct) => inner.DeleteSessionAsync(sessionId, ct);
        public ValueTask<string?> LoadNoteAsync(string key, CancellationToken ct) => inner.LoadNoteAsync(key, ct);
        public ValueTask SaveNoteAsync(string key, string content, CancellationToken ct) => inner.SaveNoteAsync(key, content, ct);
        public ValueTask DeleteNoteAsync(string key, CancellationToken ct) => inner.DeleteNoteAsync(key, ct);
        public ValueTask<IReadOnlyList<string>> ListNotesWithPrefixAsync(string prefix, CancellationToken ct) => inner.ListNotesWithPrefixAsync(prefix, ct);
        public ValueTask SaveBranchAsync(SessionBranch branch, CancellationToken ct) => inner.SaveBranchAsync(branch, ct);
        public ValueTask<SessionBranch?> LoadBranchAsync(string branchId, CancellationToken ct) => inner.LoadBranchAsync(branchId, ct);
        public ValueTask<IReadOnlyList<SessionBranch>> ListBranchesAsync(string sessionId, CancellationToken ct) => inner.ListBranchesAsync(sessionId, ct);
        public ValueTask DeleteBranchAsync(string branchId, CancellationToken ct) => inner.DeleteBranchAsync(branchId, ct);
        public ValueTask<PagedSessionList> ListSessionsAsync(int page, int pageSize, SessionListQuery query, CancellationToken ct)
            => ((ISessionAdminStore)inner).ListSessionsAsync(page, pageSize, query, ct);
        public ValueTask<SessionSearchResult> SearchSessionsAsync(SessionSearchQuery query, CancellationToken ct)
            => ((ISessionSearchStore)inner).SearchSessionsAsync(query, ct);

        public ValueTask DisposeAsync()
        {
            return inner switch
            {
                IAsyncDisposable asyncDisposable => asyncDisposable.DisposeAsync(),
                IDisposable disposable => new ValueTask(Task.Run(disposable.Dispose)),
                _ => ValueTask.CompletedTask
            };
        }

        public void Dispose()
        {
            switch (inner)
            {
                case IDisposable disposable:
                    disposable.Dispose();
                    break;
                case IAsyncDisposable asyncDisposable:
                    asyncDisposable.DisposeAsync().AsTask().GetAwaiter().GetResult();
                    break;
            }
        }
    }
}
