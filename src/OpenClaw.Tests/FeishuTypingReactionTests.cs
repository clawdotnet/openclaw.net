using System.Net;
using System.Reflection;
using Microsoft.Extensions.Logging.Abstractions;
using OpenClaw.Channels;
using OpenClaw.Core.Models;
using Xunit;

namespace OpenClaw.Tests;

public sealed class FeishuTypingReactionTests
{
    [Fact]
    public async Task TypingReaction_WhenStartAndStop_ShouldPostThenDelete()
    {
        var calls = new List<(string Method, string Path)>();
        using var http = new HttpClient(new RecordingHandler(req =>
        {
            calls.Add((req.Method.Method, req.RequestUri!.AbsolutePath));
            if (req.Method == HttpMethod.Post &&
                req.RequestUri!.AbsolutePath.Contains("/reactions", StringComparison.Ordinal))
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(
                        """{"code":0,"data":{"reaction_id":"react_typing_1"}}""")
                };
            }

            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""{"code":0}""")
            };
        }));

        await using var channel = CreateChannelWithCredentials(http, typingIndicator: true);

        await channel.SetTypingReactionAsync("om_msg_1", true, CancellationToken.None);
        channel.SetRuntimeConfig(new FeishuChannelConfig { Enabled = true, TypingIndicator = false });
        await channel.SetTypingReactionAsync("om_msg_1", false, CancellationToken.None);

        Assert.Equal(2, calls.Count);
        Assert.Equal("POST", calls[0].Method);
        Assert.Contains("/im/v1/messages/om_msg_1/reactions", calls[0].Path, StringComparison.Ordinal);
        Assert.Equal("DELETE", calls[1].Method);
        Assert.Contains(
            "/im/v1/messages/om_msg_1/reactions/react_typing_1",
            calls[1].Path,
            StringComparison.Ordinal);
    }

    [Fact]
    public async Task TypingReaction_WhenDispose_ShouldClearOutstanding()
    {
        var calls = new List<(string Method, string Path)>();
        using var http = new HttpClient(new RecordingHandler(req =>
        {
            calls.Add((req.Method.Method, req.RequestUri!.AbsolutePath));
            if (req.Method == HttpMethod.Post &&
                req.RequestUri!.AbsolutePath.Contains("/reactions", StringComparison.Ordinal))
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(
                        """{"code":0,"data":{"reaction_id":"react_dispose_1"}}""")
                };
            }

            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""{"code":0}""")
            };
        }));

        var channel = CreateChannelWithCredentials(http, typingIndicator: true);

        await channel.SetTypingReactionAsync("om_dispose", true, CancellationToken.None);
        await channel.DisposeAsync();

        Assert.Contains(
            calls,
            c => c.Method == "DELETE" &&
                 c.Path.Contains("/im/v1/messages/om_dispose/reactions/react_dispose_1", StringComparison.Ordinal));
    }

    [Fact]
    public async Task SendTyping_WhenTypingIndicatorDisabled_ShouldNoOp()
    {
        var calls = new List<(string Method, string Path)>();
        using var http = new HttpClient(new RecordingHandler(req =>
        {
            calls.Add((req.Method.Method, req.RequestUri!.AbsolutePath));
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""{"code":0}""")
            };
        }));

        await using var channel = CreateChannelWithCredentials(http, typingIndicator: false);

        await channel.SendTypingAsync(
            "ou_user",
            isTyping: true,
            accountId: null,
            messageId: "om_disabled",
            CancellationToken.None);

        Assert.Empty(calls);
    }

    [Fact]
    public async Task SendTyping_WhenMessageIdMissing_ShouldNoOp()
    {
        var calls = new List<(string Method, string Path)>();
        using var http = new HttpClient(new RecordingHandler(req =>
        {
            calls.Add((req.Method.Method, req.RequestUri!.AbsolutePath));
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""{"code":0}""")
            };
        }));

        await using var channel = CreateChannelWithCredentials(http, typingIndicator: true);

        await channel.SendTypingAsync(
            "ou_user",
            isTyping: true,
            accountId: null,
            messageId: null,
            CancellationToken.None);

        Assert.Empty(calls);
    }

    [Theory]
    [InlineData(HttpStatusCode.ServiceUnavailable, 0)]
    [InlineData(HttpStatusCode.OK, 230001)]
    public async Task SendTypingAsync_WhenDeleteFails_ShouldRetryOnDispose(HttpStatusCode status, int code)
    {
        var deletes = new List<string>();
        using var http = new HttpClient(new RecordingHandler(req =>
        {
            if (req.Method == HttpMethod.Post)
                return JsonResponse("""{"code":0,"data":{"reaction_id":"retry-id"}}""");

            deletes.Add(req.RequestUri!.AbsolutePath);
            return deletes.Count == 1 ? JsonResponse($$"""{"code":{{code}}}""", status) : JsonResponse("""{"code":0}""");
        }));
        var channel = CreateChannelWithCredentials(http, typingIndicator: true);

        await channel.SendTypingAsync("ou_user", true, null, "om_retry", CancellationToken.None);
        await channel.SendTypingAsync("ou_user", false, null, "om_retry", CancellationToken.None);
        await channel.DisposeAsync();

        Assert.Equal(2, deletes.Count);
        Assert.All(deletes, path => Assert.EndsWith("/om_retry/reactions/retry-id", path, StringComparison.Ordinal));
    }

    [Fact]
    public async Task SendTypingAsync_WhenTurnEndsDuringCreate_ShouldDeleteTheLateReaction()
    {
        var postStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var postResponse = new TaskCompletionSource<HttpResponseMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        var deletes = new List<string>();
        using var http = new HttpClient(new RecordingHandler((req, ct) =>
        {
            if (req.Method == HttpMethod.Post)
            {
                postStarted.TrySetResult();
                return postResponse.Task.WaitAsync(ct);
            }

            deletes.Add(req.RequestUri!.AbsolutePath);
            return Task.FromResult(JsonResponse("""{"code":0}"""));
        }));
        await using var channel = CreateChannelWithCredentials(http, typingIndicator: true);
        using var turn = new CancellationTokenSource();

        var start = channel.SendTypingAsync("ou_user", true, null, "om_late", turn.Token).AsTask();
        await postStarted.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        turn.Cancel();
        var stop = channel.SendTypingAsync("ou_user", false, null, "om_late", CancellationToken.None).AsTask();
        postResponse.SetResult(JsonResponse("""{"code":0,"data":{"reaction_id":"late-id"}}"""));
        await Task.WhenAll(start, stop).WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);

        Assert.EndsWith("/om_late/reactions/late-id", Assert.Single(deletes), StringComparison.Ordinal);
    }

    [Fact]
    public async Task RestartAsync_WhenCreateIsInFlight_ShouldCleanUpAfterItCompletes()
    {
        var postStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var postResponse = new TaskCompletionSource<HttpResponseMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        var deletes = new List<string>();
        using var http = new HttpClient(new RecordingHandler((req, ct) =>
        {
            if (req.Method == HttpMethod.Post)
            {
                postStarted.TrySetResult();
                return postResponse.Task.WaitAsync(ct);
            }

            deletes.Add(req.RequestUri!.AbsolutePath);
            return Task.FromResult(JsonResponse("""{"code":0}"""));
        }));
        await using var channel = CreateChannelWithCredentials(http, typingIndicator: true);
        var ct = TestContext.Current.CancellationToken;
        var start = channel.SendTypingAsync("ou_user", true, null, "om_restart", ct).AsTask();
        await postStarted.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
        channel.SetRuntimeConfig(new FeishuChannelConfig { Enabled = false });
        var restart = channel.RestartAsync(ct);
        postResponse.SetResult(JsonResponse("""{"code":0,"data":{"reaction_id":"restart-id"}}"""));
        await Task.WhenAll(start, restart).WaitAsync(TimeSpan.FromSeconds(5), ct);

        Assert.EndsWith("/om_restart/reactions/restart-id", Assert.Single(deletes), StringComparison.Ordinal);
    }

    [Fact]
    public async Task RestartAsync_WhenAppChangesWithFailedDelete_ShouldDiscardOldTracking()
    {
        var deletes = new List<string>();
        using var http = new HttpClient(new RecordingHandler(req =>
        {
            if (req.Method == HttpMethod.Post)
                return JsonResponse("""{"code":0,"data":{"reaction_id":"old-id"}}""");

            deletes.Add(req.RequestUri!.AbsolutePath);
            return JsonResponse("""{"code":0}""", HttpStatusCode.ServiceUnavailable);
        }));
        await using var channel = CreateChannelWithCredentials(http, typingIndicator: true);
        // Prevent the replacement config from opening a real WebSocket.
        typeof(FeishuChannel)
            .GetField("_appLifetime", BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(channel, new CancellationToken(canceled: true));

        var ct = TestContext.Current.CancellationToken;
        await channel.SendTypingAsync("ou_user", true, null, "om_old", ct);
        await channel.UpdateConfigAsync(
            new FeishuChannelConfig { Enabled = true, AppId = "replacement-app", AppSecret = "replacement-secret" }, ct);
        await channel.UpdateConfigAsync(
            new FeishuChannelConfig { Enabled = true, AppId = "fixture-app", AppSecret = "fixture-secret" }, ct);
        await channel.SendTypingAsync("ou_user", false, null, "om_old", ct);

        Assert.EndsWith("/om_old/reactions/old-id", Assert.Single(deletes), StringComparison.Ordinal);
    }

    private static FeishuChannel CreateChannelWithCredentials(HttpClient http, bool typingIndicator)
    {
        var channel = new FeishuChannel(
            new FeishuChannelConfig { Enabled = true, TypingIndicator = typingIndicator },
            NullLogger<FeishuChannel>.Instance,
            http);

        typeof(FeishuChannel)
            .GetField("_appId", BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(channel, "fixture-app");
        typeof(FeishuChannel)
            .GetField("_appSecret", BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(channel, "fixture-secret");

        return channel;
    }

    private static HttpResponseMessage JsonResponse(string json, HttpStatusCode status = HttpStatusCode.OK)
        => new(status) { Content = new StringContent(json) };

    private sealed class RecordingHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send)
        : HttpMessageHandler
    {
        public RecordingHandler(Func<HttpRequestMessage, HttpResponseMessage> send)
            : this((request, _) => Task.FromResult(send(request)))
        {
        }

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            if (request.RequestUri!.AbsolutePath.EndsWith("/auth/v3/tenant_access_token/internal", StringComparison.Ordinal))
            {
                Assert.Equal(HttpMethod.Post, request.Method);
                Assert.Equal(
                    """{"app_id":"fixture-app","app_secret":"fixture-secret"}""",
                    await request.Content!.ReadAsStringAsync(cancellationToken));
                return JsonResponse("""{"code":0,"tenant_access_token":"fixture-tenant-token","expire":7200}""");
            }

            Assert.Equal("Bearer fixture-tenant-token", request.Headers.Authorization?.ToString());
            if (request.Method == HttpMethod.Post)
                Assert.Equal(
                    """{"reaction_type":{"emoji_type":"Typing"}}""",
                    await request.Content!.ReadAsStringAsync(cancellationToken));
            return await send(request, cancellationToken);
        }
    }
}
