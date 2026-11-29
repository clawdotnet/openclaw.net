using System.Text.Json;
using OpenClaw.Core.Abstractions;
using OpenClaw.Core.Models;
using OpenClaw.Core.Pipeline;
using OpenClaw.Core.Sessions;

namespace OpenClaw.Gateway.Tools;

/// <summary>
/// Yield execution to another session. Sends a message and waits for the target session's response.
/// </summary>
internal sealed class SessionsYieldTool : IToolWithContext
{
    private readonly SessionManager _sessions;
    private readonly MessagePipeline _pipeline;

    public SessionsYieldTool(SessionManager sessions, MessagePipeline pipeline)
    {
        _sessions = sessions;
        _pipeline = pipeline;
    }

    public string Name => "sessions_yield";
    public string Description => "Yield execution to another session. Sends a message and waits for the target to respond, then returns the response.";
    public string ParameterSchema => """{"type":"object","properties":{"session_id":{"type":"string","description":"Target session ID to yield to"},"message":{"type":"string","description":"Message to send to the target session"},"timeout_seconds":{"type":"integer","description":"Max seconds to wait for response (default 60, max 300)"}},"required":["session_id","message"]}""";

    public ValueTask<string> ExecuteAsync(string argumentsJson, CancellationToken ct)
        => ValueTask.FromResult("Error: sessions_yield requires execution context.");

    public async ValueTask<string> ExecuteAsync(string argumentsJson, ToolExecutionContext context, CancellationToken ct)
    {
        using var args = JsonDocument.Parse(
            string.IsNullOrWhiteSpace(argumentsJson) ? "{}" : argumentsJson);
        var root = args.RootElement;

        var sessionId = GetString(root, "session_id");
        if (string.IsNullOrWhiteSpace(sessionId))
            return "Error: 'session_id' is required.";

        // Prevent self-yield deadlock
        if (string.Equals(sessionId, context.Session.Id, StringComparison.Ordinal))
            return "Error: Cannot yield to the current session (would deadlock).";

        var message = GetString(root, "message");
        if (string.IsNullOrWhiteSpace(message))
            return "Error: 'message' is required.";

        var timeoutSeconds = 60;
        if (root.TryGetProperty("timeout_seconds", out var ts) && ts.ValueKind == JsonValueKind.Number)
            timeoutSeconds = Math.Clamp(ts.GetInt32(), 5, 300);

        // Verify target session exists
        var caller = SessionWriteCaller.ForTool(context.Session);
        var target = _sessions.TryGetActiveById(sessionId);
        if (target is null)
            return $"Error: Session '{sessionId}' not found or not active.";
        if (!caller.CanWrite(target)) return SessionAccess.DeniedMessage;

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(timeoutSeconds));
        var reply = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var inbound = new InboundMessage
        {
            ChannelId = target.ChannelId,
            SenderId = "system",
            SessionId = sessionId,
            Text = message,
            MessageId = Guid.NewGuid().ToString("N"),
            TurnReply = reply,
            RequestCancellation = timeout.Token,
            IsSystem = true,
            CrossSessionCaller = caller,
            AuthenticatedUserId = caller.AccountId,
            AuthenticatedUserIsAdmin = caller.IsAdmin,
        };

        try
        {
            await _pipeline.InboundWriter.WriteAsync(inbound, timeout.Token);
            var response = await reply.Task.WaitAsync(timeout.Token);
            return $"[Session {sessionId} responded]:\n{response}";
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested && timeout.IsCancellationRequested)
        {
            return $"Timeout: Session '{sessionId}' did not respond within {timeoutSeconds} seconds.";
        }
    }

    private static string? GetString(JsonElement root, string property)
        => root.TryGetProperty(property, out var el) && el.ValueKind == JsonValueKind.String
            ? el.GetString()
            : null;
}
