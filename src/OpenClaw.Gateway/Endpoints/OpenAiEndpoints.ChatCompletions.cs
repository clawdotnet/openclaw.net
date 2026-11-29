using System.Text.Json;
using OpenClaw.Agent;
using OpenClaw.Core.Middleware;
using OpenClaw.Core.Models;
using OpenClaw.Core.Sessions;
using OpenClaw.Gateway.Bootstrap;
using OpenClaw.Gateway.Composition;

namespace OpenClaw.Gateway.Endpoints;

internal static partial class OpenAiEndpoints
{
    private static void MapChatCompletionsEndpoint(
        WebApplication app,
        GatewayStartupContext startup,
        GatewayAppRuntime runtime)
    {
        app.MapPost("/v1/chat/completions", async (HttpContext ctx) =>
        {
            if (!EndpointHelpers.IsAuthorizedRequest(ctx, startup.Config, startup.IsNonLoopbackBind))
            {
                ctx.Response.StatusCode = StatusCodes.Status401Unauthorized;
                return;
            }

            if (await TryRejectBelowOperatorAsync(ctx, startup))
                return;

            if (!runtime.Operations.ActorRateLimits.TryConsume("ip", EndpointHelpers.GetRemoteIpKey(ctx), "openai_http", out var blockedByPolicyId))
            {
                ctx.Response.StatusCode = StatusCodes.Status429TooManyRequests;
                await ctx.Response.WriteAsync($"Rate limit exceeded by policy '{blockedByPolicyId}'.", ctx.RequestAborted);
                return;
            }

            OpenAiChatCompletionRequest? req;
            try
            {
                var (bodyOk, bodyText) = await EndpointHelpers.TryReadBodyTextAsync(ctx, MaxChatCompletionRequestBytes, ctx.RequestAborted);
                if (!bodyOk)
                {
                    ctx.Response.StatusCode = StatusCodes.Status413PayloadTooLarge;
                    await ctx.Response.WriteAsync("Request too large.", ctx.RequestAborted);
                    return;
                }

                req = JsonSerializer.Deserialize(
                    bodyText,
                    CoreJsonContext.Default.OpenAiChatCompletionRequest);
            }
            catch
            {
                ctx.Response.StatusCode = StatusCodes.Status400BadRequest;
                await ctx.Response.WriteAsync("Invalid JSON request body.", ctx.RequestAborted);
                return;
            }

            if (req is null || req.Messages.Count == 0)
            {
                ctx.Response.StatusCode = StatusCodes.Status400BadRequest;
                await ctx.Response.WriteAsync("Request must include at least one message.", ctx.RequestAborted);
                return;
            }

            var lastUserMsg = req.Messages.FindLast(m =>
                string.Equals(m.Role, "user", StringComparison.OrdinalIgnoreCase));
            var userText = (lastUserMsg?.Content ?? req.Messages[^1].Content).ToPromptText();

            var requesterKey = EndpointHelpers.GetHttpRateLimitKey(ctx, startup.Config);
            if (!TryGetOptionalStableSessionId(ctx, out var stableSessionId, out var stableSessionError))
            {
                ctx.Response.StatusCode = StatusCodes.Status400BadRequest;
                await ctx.Response.WriteAsync(stableSessionError ?? "Invalid stable session id.", ctx.RequestAborted);
                return;
            }
            var stableBinding = !string.IsNullOrWhiteSpace(stableSessionId)
                ? CreateStableSessionBinding(stableSessionId!, requesterKey)
                : null;
            var requestId = $"oai-http:{Guid.NewGuid():N}";
            var caller = EndpointHelpers.ResolveCaller(ctx, startup);
            var accountId = caller.AccountId;
            var sessionKey = stableBinding is null ? $"openai-http:{requestId}" : BuildScopedStableSessionId(stableBinding);
            await using var turnLock = await runtime.SessionManager.AcquireSessionLockAsync(sessionKey, ctx.RequestAborted);
            var session = await runtime.SessionManager.GetOrCreateByIdAsync(sessionKey, "openai-http",
                stableBinding is null ? requestId : requesterKey, ctx.RequestAborted, accountId, sessionLockHeld: true);
            using var callerScope = new SessionWriteCaller(accountId, caller.IsAdmin).Enter();
            var persistStableSessionOnExit = false;
            ToolApprovalCallback? approvalCallback = null;

            try
            {
                if (stableBinding is not null)
                {
                    if (!TryEnsureStableSessionBinding(session, stableBinding, out var bindingError))
                    {
                        ctx.Response.StatusCode = StatusCodes.Status409Conflict;
                        await ctx.Response.WriteAsync(bindingError ?? "Stable session binding is inconsistent with the current requester scope.", ctx.RequestAborted);
                        return;
                    }

                    if (await TryRejectOtherAccountsSessionAsync(ctx, session, caller))
                        return;

                    persistStableSessionOnExit = true;
                }

                // The turn runs as the signed-in account: it scopes per-user capability bindings and is the
                // userId MCP servers see. Callers without an account (open loopback, bootstrap) run without one.
                session.AuthenticatedUserId = accountId;

                var httpMwCtx = new MessageContext
                {
                    ChannelId = "openai-http",
                    SenderId = requesterKey,
                    SessionId = session.Id,
                    Text = userText ?? "",
                    SessionInputTokens = session.TotalInputTokens,
                    SessionOutputTokens = session.TotalOutputTokens
                };
                var allow = await runtime.MiddlewarePipeline.ExecuteAsync(httpMwCtx, ctx.RequestAborted);
                if (!allow)
                {
                    ctx.Response.StatusCode = StatusCodes.Status429TooManyRequests;
                    await ctx.Response.WriteAsync(httpMwCtx.ShortCircuitResponse ?? "Request blocked.", ctx.RequestAborted);
                    return;
                }
                if (req.Model is not null)
                {
                    if (runtime.Operations.ModelProfiles.TryGet(req.Model, out _))
                    {
                        session.ModelProfileId = req.Model;
                        session.ModelOverride = null;
                    }
                    else
                    {
                        session.ModelOverride = req.Model;
                        session.ModelProfileId = null;
                    }
                }
                var presetHeader = ctx.Request.Headers.TryGetValue("X-OpenClaw-Preset", out var presetValues)
                    ? presetValues.ToString()
                    : null;
                if (!string.IsNullOrWhiteSpace(presetHeader))
                {
                    runtime.Operations.SessionMetadata.Set(session.Id, new SessionMetadataUpdateRequest
                    {
                        ActivePresetId = presetHeader.Trim()
                    });
                }
                ApplyImplicitToolPolicy(session, runtime, presetHeader);
                approvalCallback = ToolApprovalCallbackFactory.Create(
                    startup.Config,
                    runtime,
                    session,
                    approvalChannelId: "openai-http",
                    senderId: requesterKey,
                    FeatureFallbackServices.ResolveGovernanceLedgerService(startup, app.Services));

                if (ShouldHydrateRequestHistory(stableSessionId, session))
                {
                    var lastUserIndex = req.Messages.FindLastIndex(m =>
                        string.Equals(m.Role, "user", StringComparison.OrdinalIgnoreCase));
                    var excludeIndex = lastUserIndex >= 0 ? lastUserIndex : req.Messages.Count - 1;

                    for (var i = 0; i < req.Messages.Count; i++)
                    {
                        if (i == excludeIndex)
                            continue;

                        var message = req.Messages[i];
                        if (string.Equals(message.Role, "system", StringComparison.OrdinalIgnoreCase)
                            || string.Equals(message.Role, "user", StringComparison.OrdinalIgnoreCase)
                            || string.Equals(message.Role, "assistant", StringComparison.OrdinalIgnoreCase))
                        {
                            session.History.Add(new ChatTurn
                            {
                                Role = message.Role.ToLowerInvariant(),
                                Content = message.Content.ToPromptText()
                            });
                        }
                    }
                }

                var completionId = $"chatcmpl-{Guid.NewGuid():N}"[..29];
                var created = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
                var model = req.Model ?? startup.Config.Llm.Model;

                // Accept an external trace/correlation ID from the caller for end-to-end distributed tracing.
                var correlationId = ctx.Request.Headers.TryGetValue("X-Request-Id", out var requestIdValues)
                    && requestIdValues.Count > 0
                    && !string.IsNullOrWhiteSpace(requestIdValues.ToString())
                    ? requestIdValues.ToString()
                    : ctx.Request.Headers.TryGetValue("X-Trace-Id", out var traceIdValues)
                        && traceIdValues.Count > 0
                        && !string.IsNullOrWhiteSpace(traceIdValues.ToString())
                        ? traceIdValues.ToString()
                        : null;

                if (req.Stream)
                {
                    ctx.Response.ContentType = "text/event-stream";
                    ctx.Response.Headers.CacheControl = "no-cache";
                    ctx.Response.Headers.Connection = "keep-alive";
                    var activeToolCalls = new Dictionary<string, Queue<(int Index, string CallId)>>(StringComparer.Ordinal);
                    var nextToolCallIndex = 0;

                    (int Index, string CallId) RegisterToolCall(string toolName)
                    {
                        var state = (Index: nextToolCallIndex, CallId: $"call_openclaw_{nextToolCallIndex + 1}");
                        nextToolCallIndex++;
                        if (!activeToolCalls.TryGetValue(toolName, out var queue))
                        {
                            queue = new Queue<(int Index, string CallId)>();
                            activeToolCalls[toolName] = queue;
                        }

                        queue.Enqueue(state);
                        return state;
                    }

                    (int Index, string CallId) GetOrCreateToolCall(string toolName)
                    {
                        if (activeToolCalls.TryGetValue(toolName, out var queue) && queue.Count > 0)
                            return queue.Peek();

                        return RegisterToolCall(toolName);
                    }

                    void CompleteToolCall(string toolName)
                    {
                        if (!activeToolCalls.TryGetValue(toolName, out var queue) || queue.Count == 0)
                            return;

                        queue.Dequeue();
                        if (queue.Count == 0)
                            activeToolCalls.Remove(toolName);
                    }

                    Task WriteChunkAsync(OpenAiDelta delta, string? finishReason = null)
                    {
                        var chunk = new OpenAiStreamChunk
                        {
                            Id = completionId,
                            Created = created,
                            Model = model,
                            Choices = [new OpenAiStreamChoice { Index = 0, Delta = delta, FinishReason = finishReason }]
                        };
                        var json = JsonSerializer.Serialize(chunk, CoreJsonContext.Default.OpenAiStreamChunk);
                        return ctx.Response.WriteAsync($"data: {json}\n\n", ctx.RequestAborted);
                    }

                    var roleChunk = new OpenAiStreamChunk
                    {
                        Id = completionId,
                        Created = created,
                        Model = model,
                        Choices = [new OpenAiStreamChoice { Index = 0, Delta = new OpenAiDelta { Role = "assistant" } }]
                    };
                    var roleJson = JsonSerializer.Serialize(roleChunk, CoreJsonContext.Default.OpenAiStreamChunk);
                    await ctx.Response.WriteAsync($"data: {roleJson}\n\n", ctx.RequestAborted);
                    await ctx.Response.Body.FlushAsync(ctx.RequestAborted);

                    await foreach (var evt in runtime.AgentRuntime.RunStreamingAsync(
                        session,
                        userText ?? "",
                        ctx.RequestAborted,
                        approvalCallback: approvalCallback,
                        correlationId: correlationId,
                        callerCredentialContext: EndpointHelpers.ResolveMcpCallerCredentialContext(ctx, startup)))
                    {
                        if (evt.Type == AgentStreamEventType.TextDelta && !string.IsNullOrEmpty(evt.Content))
                        {
                            await WriteChunkAsync(new OpenAiDelta { Content = evt.Content });
                            await ctx.Response.Body.FlushAsync(ctx.RequestAborted);
                        }
                        else if (evt.Type == AgentStreamEventType.ToolStart && !string.IsNullOrWhiteSpace(evt.ToolName))
                        {
                            var toolCall = RegisterToolCall(evt.ToolName);
                            await WriteChunkAsync(new OpenAiDelta
                            {
                                ToolCalls =
                                [
                                    new OpenAiToolCallDelta
                                    {
                                        Index = toolCall.Index,
                                        Id = toolCall.CallId,
                                        Function = new OpenAiFunctionCallDelta
                                        {
                                            Name = evt.ToolName,
                                            Arguments = ""
                                        }
                                    }
                                ]
                            });
                            await ctx.Response.Body.FlushAsync(ctx.RequestAborted);
                        }
                        else if (evt.Type == AgentStreamEventType.ToolDelta && !string.IsNullOrWhiteSpace(evt.ToolName))
                        {
                            var toolCall = GetOrCreateToolCall(evt.ToolName);
                            await WriteChunkAsync(new OpenAiDelta
                            {
                                ToolDelta = new OpenAiToolOutputDelta
                                {
                                    CallId = toolCall.CallId,
                                    ToolName = evt.ToolName,
                                    Content = evt.Content
                                }
                            });
                            await ctx.Response.Body.FlushAsync(ctx.RequestAborted);
                        }
                        else if (evt.Type == AgentStreamEventType.ToolResult && !string.IsNullOrWhiteSpace(evt.ToolName))
                        {
                            var toolCall = GetOrCreateToolCall(evt.ToolName);
                            await WriteChunkAsync(new OpenAiDelta
                            {
                                ToolResult = new OpenAiToolResultDelta
                                {
                                    CallId = toolCall.CallId,
                                    ToolName = evt.ToolName,
                                    Content = evt.Content,
                                    ResultStatus = evt.ResultStatus ?? ToolResultStatuses.Completed,
                                    FailureCode = evt.FailureCode,
                                    FailureMessage = evt.FailureMessage,
                                    NextStep = evt.NextStep
                                },
                                ToolCalls =
                                [
                                    new OpenAiToolCallDelta
                                    {
                                        Index = toolCall.Index,
                                        Id = toolCall.CallId
                                    }
                                ]
                            });
                            CompleteToolCall(evt.ToolName);
                            await ctx.Response.Body.FlushAsync(ctx.RequestAborted);
                        }
                        else if (evt.Type == AgentStreamEventType.Error)
                        {
                            await WriteChunkAsync(new OpenAiDelta { Content = evt.Content });
                            await ctx.Response.Body.FlushAsync(ctx.RequestAborted);
                        }
                    }
                    // Drain the iterator so checkpoint/contract finalization after Error or Done
                    // runs, and terminate once even when an early rejection yields only Error.
                    await WriteChunkAsync(new OpenAiDelta(), "stop");
                    await ctx.Response.WriteAsync("data: [DONE]\n\n", ctx.RequestAborted);
                    await ctx.Response.Body.FlushAsync(ctx.RequestAborted);
                }
                else
                {
                    var result = await runtime.AgentRuntime.RunAsync(
                        session,
                        userText ?? "",
                        ctx.RequestAborted,
                        approvalCallback: approvalCallback,
                        correlationId: correlationId,
                        callerCredentialContext: EndpointHelpers.ResolveMcpCallerCredentialContext(ctx, startup));

                    var response = new OpenAiChatCompletionResponse
                    {
                        Id = completionId,
                        Created = created,
                        Model = model,
                        Choices =
                        [
                            new OpenAiChoice
                            {
                                Index = 0,
                                Message = new OpenAiResponseMessage { Role = "assistant", Content = result },
                                FinishReason = "stop"
                            }
                        ],
                        Usage = new OpenAiUsage
                        {
                            PromptTokens = (int)session.TotalInputTokens,
                            CompletionTokens = (int)session.TotalOutputTokens,
                            TotalTokens = (int)(session.TotalInputTokens + session.TotalOutputTokens)
                        }
                    };

                    ctx.Response.ContentType = "application/json";
                    await ctx.Response.WriteAsync(
                        JsonSerializer.Serialize(response, CoreJsonContext.Default.OpenAiChatCompletionResponse),
                        ctx.RequestAborted);
                }
            }
            finally
            {
                await FinalizeOpenAiSessionAsync(
                    runtime.SessionManager,
                    session,
                    isStableSession: stableBinding is not null,
                    persistStableSession: persistStableSessionOnExit);
            }
        });
    }
}
