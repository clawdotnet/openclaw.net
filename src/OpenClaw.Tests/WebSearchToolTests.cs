using System.Net;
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

    [Fact]
    public async Task ExecuteAsync_WhenKeenableResponseHasNoResultsArray_ShouldReturnError()
    {
        using var tool = CreateTool("keenable", new RecordingHandler("{}"));

        var result = await tool.ExecuteAsync("""{"query":"q"}""", TestContext.Current.CancellationToken);

        Assert.StartsWith("Error:", result, StringComparison.Ordinal);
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
