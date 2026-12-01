using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using OpenClaw.Agent;
using OpenClaw.Core.Sessions;
using OpenClaw.Gateway.Models;

namespace OpenClaw.Gateway;

public sealed class MetaInvocationService(
    MetaInvocationStore store,
    SessionManager sessionManager,
    IAgentRuntime agentRuntime,
    ILogger<MetaInvocationService> logger)
{
    public async Task<MetaInvocationExecutionResult> InvokeAsync(
        string callerId,
        string? accountId,
        bool isAdmin,
        string idempotencyKey,
        MetaSkillInvocationRequest request,
        CancellationToken cancellationToken)
    {
        var session = await sessionManager.LoadAsync(request.SessionId, cancellationToken);
        if (session is null)
            return new MetaInvocationExecutionResult(StatusCodes.Status404NotFound, Error: "Session not found.");

        if (!SessionAccess.CanWrite(session, accountId, isAdmin))
            return new MetaInvocationExecutionResult(StatusCodes.Status403Forbidden, Error: SessionAccess.DeniedMessage);

        var requestJson = JsonSerializer.SerializeToUtf8Bytes(
            request,
            MetaInvocationJsonContext.Default.MetaSkillInvocationRequest);
        var requestHash = Convert.ToHexString(SHA256.HashData(requestJson));
        // Replays, including a running invocation, should return without waiting for its session lease.
        using var admission = await store.AcquireAdmissionAsync(callerId, idempotencyKey, cancellationToken);
        var existing = await store.FindAsync(callerId, idempotencyKey, requestHash, cancellationToken);
        if (existing is not null)
            return Replay(existing);

        await using var sessionLock = await sessionManager.AcquireSessionLockAsync(session.Id, cancellationToken);
        session = await sessionManager.GetOrCreateByIdAsync(
            session.Id, session.ChannelId, session.SenderId, cancellationToken, session.OwnerAccountId);
        if (!SessionAccess.CanWrite(session, accountId, isAdmin))
            return new MetaInvocationExecutionResult(StatusCodes.Status403Forbidden, Error: SessionAccess.DeniedMessage);

        // Only claim a key once execution is admitted. Another request can claim it during admission.
        var claim = await store.BeginOrGetAsync(callerId, idempotencyKey, requestHash, cancellationToken);
        // Wake duplicates as soon as the durable status is visible, while this turn still owns the session.
        admission.Dispose();
        if (claim.Kind != MetaInvocationClaimKind.Started)
            return Replay(claim);

        try
        {
            var authenticatedUserId = session.AuthenticatedUserId;
            string result;
            try
            {
                using var callerScope = new SessionWriteCaller(accountId, isAdmin).Enter();
                session.AuthenticatedUserId = accountId;
                result = await agentRuntime.InvokeMetaSkillAsync(session, request.Skill, request.Input, cancellationToken);
            }
            finally
            {
                session.AuthenticatedUserId = authenticatedUserId;
            }

            try
            {
                await sessionManager.PersistAsync(session, CancellationToken.None, sessionLockHeld: true);
                await store.CompleteAsync(callerId, idempotencyKey, result, CancellationToken.None);
            }
            catch (Exception exception)
            {
                logger.LogError(exception,
                    "Failed to persist the session or completed result for MetaSkill invocation {InvocationId}.",
                    claim.Record.InvocationId);
                const string error = "MetaSkill execution completed, but its session or result could not be persisted; do not retry automatically.";
                var persisted = await TryMarkUncertainAsync(callerId, idempotencyKey, error, claim.Record.InvocationId);
                var responseError = persisted
                    ? error
                    : $"{error} The uncertain state could not be persisted either.";
                return new MetaInvocationExecutionResult(
                    StatusCodes.Status409Conflict,
                    ToResponse(claim.Record with { Status = MetaInvocationStatus.Uncertain, Error = responseError }, result: null));
            }

            return new MetaInvocationExecutionResult(
                StatusCodes.Status200OK,
                ToResponse(claim.Record with { Status = MetaInvocationStatus.Completed, Result = result, Error = null }));
        }
        catch (Exception exception)
        {
            var error = exception is OperationCanceledException
                ? "MetaSkill execution was cancelled; this invocation will not be retried automatically."
                : $"MetaSkill execution failed ({exception.GetType().Name}); this invocation will not be retried automatically.";
            if (!await TryMarkUncertainAsync(callerId, idempotencyKey, error, claim.Record.InvocationId))
                error = $"{error} The uncertain state could not be persisted.";
            return new MetaInvocationExecutionResult(
                StatusCodes.Status409Conflict,
                ToResponse(claim.Record with { Status = MetaInvocationStatus.Uncertain, Error = error }, result: null));
        }
    }

    private static MetaInvocationExecutionResult Replay(MetaInvocationClaim claim)
    {
        if (claim.Kind == MetaInvocationClaimKind.Conflict)
        {
            return new MetaInvocationExecutionResult(
                StatusCodes.Status409Conflict,
                Error: "Idempotency-Key was already used for a different request.");
        }

        var statusCode = claim.Record.Status switch
        {
            MetaInvocationStatus.Running => StatusCodes.Status202Accepted,
            MetaInvocationStatus.Completed => StatusCodes.Status200OK,
            MetaInvocationStatus.Uncertain => StatusCodes.Status409Conflict,
            _ => throw new InvalidOperationException($"Unsupported meta invocation status '{claim.Record.Status}'.")
        };
        return new MetaInvocationExecutionResult(statusCode, ToResponse(claim.Record));
    }

    private async Task<bool> TryMarkUncertainAsync(
        string callerId,
        string idempotencyKey,
        string error,
        Guid invocationId)
    {
        try
        {
            await store.MarkUncertainAsync(callerId, idempotencyKey, error, CancellationToken.None);
            return true;
        }
        catch (Exception exception)
        {
            logger.LogError(exception,
                "Failed to persist the uncertain state for MetaSkill invocation {InvocationId}.",
                invocationId);
            return false;
        }
    }

    private static MetaInvocationResponse ToResponse(
        MetaInvocationRecord record,
        string? result = null,
        string? error = null)
        => new(
            record.InvocationId,
            record.Status,
            result ?? record.Result,
            error ?? record.Error,
            record.CreatedAtUtc);
}
