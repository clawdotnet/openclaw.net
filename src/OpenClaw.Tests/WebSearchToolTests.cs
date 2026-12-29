using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using OpenClaw.Agent.Tools;
using OpenClaw.Core.Plugins;
using Xunit;

namespace OpenClaw.Tests;

public sealed class WebSearchToolTests
{
    [Fact]
    public async Task ExecuteAsync_WhenProviderIsKeenable_ShouldSendKeyedRequestAndFormatResults()
    {
        var handler = new RecordingHandler("""
            {"results":[
              {"title":"First","url":"https://first.example","snippet":"First snippet"},
              {"title":"Second","url":"https://second.example"}
            ]}
            """);
        using var tool = CreateTool("Keenable", handler);

        var result = await tool.ExecuteAsync("""{"query":"native aot","max_results":2}""", TestContext.Current.CancellationToken);

        Assert.Equal("https://api.keenable.ai/v1/search", handler.Url);
        Assert.Equal("test-key", handler.KeenableKey);
        Assert.Null(handler.Authorization);
        using var body = JsonDocument.Parse(handler.Body!);
        Assert.Equal("native aot", body.RootElement.GetProperty("query").GetString());
        Assert.Equal(2, body.RootElement.GetProperty("max_results").GetInt32());
        Assert.Equal("realtime", body.RootElement.GetProperty("mode").GetString());
        Assert.Contains("[1] First", result, StringComparison.Ordinal);
        Assert.Contains("https://first.example", result, StringComparison.Ordinal);
        Assert.Contains("First snippet", result, StringComparison.Ordinal);
        Assert.Contains("[2] Second", result, StringComparison.Ordinal);
        Assert.Contains("https://second.example", result, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ExecuteAsync_WhenConfigIsReusedForAnotherProvider_ShouldNotSendItsKeyToKeenable()
    {
        var config = new WebSearchConfig { Enabled = true, Provider = "keenable", ApiKey = "raw:original-key" };
        var handler = new RecordingHandler("""{"results":[]}""");
        using var tool = new WebSearchTool(config, new HttpClient(handler));
        config.Provider = "tavily";
        config.ApiKey = "raw:replacement-key";

        await tool.ExecuteAsync("""{"query":"q"}""", TestContext.Current.CancellationToken);

        Assert.Equal("original-key", handler.KeenableKey);
        Assert.Null(handler.Authorization);
    }

    [Fact]
    public async Task ExecuteAsync_WhenProviderIsNotSet_ShouldStillUseTavily()
    {
        var handler = new RecordingHandler("""{"results":[{"title":"T","url":"https://t.example","content":"Text"}]}""");
        using var tool = CreateTool(provider: null, handler);

        var result = await tool.ExecuteAsync("""{"query":"q"}""", TestContext.Current.CancellationToken);

        Assert.Equal("https://api.tavily.com/search", handler.Url);
        Assert.Equal("Bearer test-key", handler.Authorization);
        Assert.Null(handler.KeenableKey);
        Assert.Contains("Text", result, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ExecuteAsync_WhenKeenableRejectsTheRequest_ShouldReturnError()
    {
        var handler = new RecordingHandler("{}", HttpStatusCode.Unauthorized);
        using var tool = CreateTool("keenable", handler);

        var result = await tool.ExecuteAsync("""{"query":"q"}""", TestContext.Current.CancellationToken);

        Assert.StartsWith("Error: Search request failed", result, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("[]")]
    [InlineData("not JSON")]
    [InlineData("{\"results\":[null]}")]
    [InlineData("{\"results\":[{\"title\":42}]}")]
    public async Task ExecuteAsync_WhenKeenableResponseIsMalformed_ShouldReturnError(string response)
    {
        using var tool = CreateTool("keenable", new RecordingHandler(response));

        var result = await tool.ExecuteAsync("""{"query":"q"}""", TestContext.Current.CancellationToken);

        Assert.StartsWith("Error:", result, StringComparison.Ordinal);
    }

    [Fact]
    public async Task CreateHttpClient_WhenProviderIsKeenable_ShouldNotSendTheKeyToARedirectTarget()
    {
        using var origin = StartListener();
        using var target = StartListener();
        var ct = TestContext.Current.CancellationToken;
        var location = $"http://localhost:{((IPEndPoint)target.LocalEndpoint).Port}/";
        var serve = RespondOnceAsync(origin, $"HTTP/1.1 307 Temporary Redirect\r\nLocation: {location}\r\nContent-Length: 0\r\nConnection: close\r\n\r\n", ct);

        using var client = WebSearchTool.CreateHttpClient("Keenable");
        using var request = new HttpRequestMessage(HttpMethod.Get, $"http://127.0.0.1:{((IPEndPoint)origin.LocalEndpoint).Port}/");
        request.Headers.Add("X-API-Key", "test-key");
        using var response = await client.SendAsync(request, ct);
        await serve;

        Assert.Equal(HttpStatusCode.TemporaryRedirect, response.StatusCode);
        Assert.False(target.Pending());
    }

    [Fact]
    public async Task CreateHttpClient_WhenProviderIsNotKeenable_ShouldStillFollowRedirects()
    {
        using var origin = StartListener();
        using var target = StartListener();
        var ct = TestContext.Current.CancellationToken;
        var location = $"http://127.0.0.1:{((IPEndPoint)target.LocalEndpoint).Port}/";
        var redirect = RespondOnceAsync(origin, $"HTTP/1.1 307 Temporary Redirect\r\nLocation: {location}\r\nContent-Length: 0\r\nConnection: close\r\n\r\n", ct);
        var final = RespondOnceAsync(target, "HTTP/1.1 200 OK\r\nContent-Length: 0\r\nConnection: close\r\n\r\n", ct);

        using var client = WebSearchTool.CreateHttpClient("tavily");
        using var response = await client.GetAsync($"http://127.0.0.1:{((IPEndPoint)origin.LocalEndpoint).Port}/", ct);
        await Task.WhenAll(redirect, final);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    private static TcpListener StartListener()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return listener;
    }

    private static async Task RespondOnceAsync(TcpListener listener, string response, CancellationToken ct)
    {
        using var connection = await listener.AcceptTcpClientAsync(ct);
        await using var stream = connection.GetStream();
        var buffer = new byte[4096];
        _ = await stream.ReadAsync(buffer, ct);
        await stream.WriteAsync(Encoding.ASCII.GetBytes(response), ct);
    }

    private static WebSearchTool CreateTool(string? provider, HttpMessageHandler handler)
    {
        var config = new WebSearchConfig { Enabled = true, ApiKey = "raw:test-key" };
        if (provider is not null)
            config.Provider = provider;

        return new WebSearchTool(config, new HttpClient(handler));
    }

    private sealed class RecordingHandler(string response, HttpStatusCode status = HttpStatusCode.OK) : HttpMessageHandler
    {
        public string? Url { get; private set; }
        public string? KeenableKey { get; private set; }
        public string? Authorization { get; private set; }
        public string? Body { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Url = request.RequestUri?.ToString();
            KeenableKey = request.Headers.TryGetValues("X-API-Key", out var values) ? values.Single() : null;
            Authorization = request.Headers.Authorization?.ToString();
            Body = request.Content is null ? null : await request.Content.ReadAsStringAsync(cancellationToken);
            return new HttpResponseMessage(status)
            {
                Content = new StringContent(response, Encoding.UTF8, "application/json")
            };
        }
    }
}
