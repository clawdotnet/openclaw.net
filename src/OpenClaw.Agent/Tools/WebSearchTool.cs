using System.Text;
using System.Text.Json;
using OpenClaw.Core.Abstractions;
using OpenClaw.Core.Http;
using OpenClaw.Core.Plugins;
using OpenClaw.Core.Security;

namespace OpenClaw.Agent.Tools;

/// <summary>
/// Native replica of the OpenClaw web-search plugin.
/// Supports Tavily, Keenable, Brave Search, and SearXNG backends.
/// </summary>
public sealed class WebSearchTool : ITool, IDisposable
{
    private const int KeenableSnippetMaxLength = 1000;

    private readonly WebSearchConfig _config;
    private readonly HttpClient _http;
    private readonly string? _provider;
    private readonly string? _apiKeyRef;

    /// <summary>
    /// Creates a web search tool. The provider and its key reference are fixed at construction.
    /// The referenced secret is still resolved for each request.
    /// </summary>
    /// <param name="config">The web search configuration.</param>
    /// <param name="httpClient">
    /// An optional transport owned by the tool. When the provider is Keenable, the supplied
    /// client must not follow redirects (for example, set <c>AllowAutoRedirect</c> to
    /// <see langword="false"/>), because redirects can forward the Keenable API key to another host.
    /// If omitted, the tool creates a transport appropriate for the configured provider.
    /// </param>
    public WebSearchTool(WebSearchConfig config, HttpClient? httpClient = null)
    {
        _config = config;
        _provider = ParseProvider(config.Provider);
        _apiKeyRef = config.ApiKey;
        _http = httpClient ?? CreateHttpClientForProvider(_provider);
    }

    /// <summary>
    /// Keenable's key travels in a custom header, which .NET keeps when it follows a
    /// redirect to another host, so redirects are off for that provider.
    /// </summary>
    internal static HttpClient CreateHttpClient(string provider)
        => CreateHttpClientForProvider(ParseProvider(provider));

    private static HttpClient CreateHttpClientForProvider(string? provider)
        => HttpClientFactory.Create(allowAutoRedirect: provider != "keenable");

    private static string? ParseProvider(string? provider)
    {
        if (provider is null) return null;
        foreach (var known in KnownProviders)
        {
            if (string.Equals(provider, known, StringComparison.OrdinalIgnoreCase))
                return known;
        }
        return string.Empty;
    }

    private static readonly string[] KnownProviders = ["tavily", "keenable", "brave", "searxng"];

    public string Name => "web_search";
    public string Description =>
        "Search the web for current information. Returns titles, URLs, and snippets.";
    public string ParameterSchema => """
        {
          "type": "object",
          "properties": {
            "query": { "type": "string", "description": "Search query" },
            "max_results": { "type": "integer", "default": 5, "description": "Maximum results to return" }
          },
          "required": ["query"]
        }
        """;

    public async ValueTask<string> ExecuteAsync(string argumentsJson, CancellationToken ct)
    {
        using var args = JsonDocument.Parse(argumentsJson);
        var query = args.RootElement.GetProperty("query").GetString()!;
        var maxResults = args.RootElement.TryGetProperty("max_results", out var mr)
            ? mr.GetInt32()
            : _config.MaxResults;

        maxResults = Math.Clamp(maxResults, 1, 20);

        try
        {
            return _provider switch
            {
                "tavily" => await SearchTavilyAsync(query, maxResults, ct),
                "keenable" => await SearchKeenableAsync(query, maxResults, ct),
                "brave" => await SearchBraveAsync(query, maxResults, ct),
                "searxng" => await SearchSearxngAsync(query, maxResults, ct),
                _ => $"Error: Unsupported search provider '{_config.Provider}'. Use tavily, keenable, brave, or searxng."
            };
        }
        catch (HttpRequestException ex)
        {
            return $"Error: Search request failed — {ex.Message}";
        }
        catch (TaskCanceledException)
        {
            return "Error: Search request timed out.";
        }
    }

    private async Task<string> SearchTavilyAsync(string query, int maxResults, CancellationToken ct)
    {
        var apiKey = ResolveKey()
            ?? throw new InvalidOperationException("web-search: Tavily API key not configured.");

        using var request = new HttpRequestMessage(HttpMethod.Post, "https://api.tavily.com/search");
        request.Headers.Add("Authorization", $"Bearer {apiKey}");

        var body = new Dictionary<string, object?>
        {
            ["query"] = query,
            ["max_results"] = maxResults,
            ["include_answer"] = false
        };

        // Build JSON manually for AOT safety
        using var content = BuildSearchJsonContent(body);
        request.Content = content;

        using var response = await _http.SendAsync(request, ct);
        response.EnsureSuccessStatusCode();

        using var doc = await JsonDocument.ParseAsync(await response.Content.ReadAsStreamAsync(ct), cancellationToken: ct);
        return FormatResults(doc.RootElement, "results", "title", "url", "content");
    }

    private async Task<string> SearchKeenableAsync(string query, int maxResults, CancellationToken ct)
    {
        var apiKey = ResolveKey()
            ?? throw new InvalidOperationException("web-search: Keenable API key not configured.");

        using var request = new HttpRequestMessage(HttpMethod.Post, "https://api.keenable.ai/v1/search");
        request.Headers.Add("X-API-Key", apiKey);

        var body = new Dictionary<string, object?>
        {
            ["query"] = query,
            ["max_results"] = maxResults,
            ["mode"] = "realtime",
            ["snippet_max_length"] = KeenableSnippetMaxLength,
            ["disable_cards"] = true
        };

        using var content = BuildSearchJsonContent(body);
        request.Content = content;

        using var response = await _http.SendAsync(request, ct);
        response.EnsureSuccessStatusCode();

        await using var stream = await response.Content.ReadAsStreamAsync(ct);
        try
        {
            using var doc = await JsonDocument.ParseAsync(stream, cancellationToken: ct);
            if (doc.RootElement.TryGetProperty("results", out var results) && results.ValueKind == JsonValueKind.Array)
                return FormatResultsFromArray(results, "title", "url", "snippet", maxResults);
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException)
        {
            // Invalid JSON or unexpected result field types are provider errors, not agent failures.
        }

        return "Error: Keenable returned an unexpected response.";
    }

    private async Task<string> SearchBraveAsync(string query, int maxResults, CancellationToken ct)
    {
        var apiKey = ResolveKey()
            ?? throw new InvalidOperationException("web-search: Brave API key not configured.");

        var url = $"https://api.search.brave.com/res/v1/web/search?q={Uri.EscapeDataString(query)}&count={maxResults}";

        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.Add("Accept", "application/json");
        request.Headers.Add("X-Subscription-Token", apiKey);

        using var response = await _http.SendAsync(request, ct);
        response.EnsureSuccessStatusCode();

        using var doc = await JsonDocument.ParseAsync(await response.Content.ReadAsStreamAsync(ct), cancellationToken: ct);

        if (doc.RootElement.TryGetProperty("web", out var web)
            && web.TryGetProperty("results", out var results))
        {
            return FormatResultsFromArray(results, "title", "url", "description");
        }

        return "No results found.";
    }

    private async Task<string> SearchSearxngAsync(string query, int maxResults, CancellationToken ct)
    {
        var endpoint = _config.Endpoint?.TrimEnd('/')
            ?? throw new InvalidOperationException("web-search: SearXNG endpoint not configured.");

        var url = $"{endpoint}/search?q={Uri.EscapeDataString(query)}&format=json&pageno=1";

        using var response = await _http.GetAsync(url, ct);
        response.EnsureSuccessStatusCode();

        using var doc = await JsonDocument.ParseAsync(await response.Content.ReadAsStreamAsync(ct), cancellationToken: ct);
        return FormatResults(doc.RootElement, "results", "title", "url", "content", maxResults);
    }

    private static string FormatResults(
        JsonElement root,
        string arrayProp,
        string titleProp,
        string urlProp,
        string snippetProp,
        int? limit = null)
    {
        if (!root.TryGetProperty(arrayProp, out var results) || results.GetArrayLength() == 0)
            return "No results found.";

        return FormatResultsFromArray(results, titleProp, urlProp, snippetProp, limit);
    }

    private static string FormatResultsFromArray(
        JsonElement results,
        string titleProp,
        string urlProp,
        string snippetProp,
        int? limit = null)
    {
        var sb = new StringBuilder();
        var count = 0;

        foreach (var item in results.EnumerateArray())
        {
            if (limit.HasValue && count >= limit.Value) break;

            var title = item.TryGetProperty(titleProp, out var t) ? t.GetString() : "(no title)";
            var url = item.TryGetProperty(urlProp, out var u) ? u.GetString() : "";
            var snippet = item.TryGetProperty(snippetProp, out var s) ? s.GetString() : "";

            count++;
            sb.AppendLine($"[{count}] {title}");
            if (!string.IsNullOrEmpty(url))
                sb.AppendLine($"    {url}");
            if (!string.IsNullOrEmpty(snippet))
                sb.AppendLine($"    {snippet}");
            sb.AppendLine();
        }

        return count > 0 ? sb.ToString() : "No results found.";
    }

    private string? ResolveKey() => SecretResolver.Resolve(_apiKeyRef);

    public void Dispose() => _http.Dispose();

    /// <summary>AOT-safe JSON builder for simple search request bodies.</summary>
    private static Utf8JsonContent BuildSearchJsonContent(Dictionary<string, object?> data)
    {
        var ms = new System.IO.MemoryStream();
        using (var writer = new System.Text.Json.Utf8JsonWriter(ms))
        {
            writer.WriteStartObject();
            foreach (var (key, value) in data)
            {
                writer.WritePropertyName(key);
                switch (value)
                {
                    case null: writer.WriteNullValue(); break;
                    case string s: writer.WriteStringValue(s); break;
                    case int i: writer.WriteNumberValue(i); break;
                    case bool b: writer.WriteBooleanValue(b); break;
                    default: writer.WriteStringValue(value.ToString()); break;
                }
            }
            writer.WriteEndObject();
        }
        ms.Position = 0L;
        return new Utf8JsonContent(ms);
    }
}
