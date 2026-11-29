using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using OpenClaw.Core.Abstractions;
using OpenClaw.Core.Models;
using OpenClaw.Core.Pipeline;

namespace OpenClaw.Gateway.Extensions;

internal sealed class GatewayOutboundDeliveryWorker
{
    private static readonly TimeSpan MaximumRetryDelay = TimeSpan.FromMinutes(5);

    public void Start(
        IHostApplicationLifetime lifetime,
        ILogger logger,
        int workerCount,
        MessagePipeline pipeline,
        IReadOnlyDictionary<string, IChannelAdapter> channelAdapters,
        HeartbeatService heartbeatService,
        GatewayAutomationService? automations = null)
    {
        for (var j = 0; j < workerCount; j++)
        {
            _ = Task.Run(async () =>
            {
                while (await pipeline.OutboundReader.WaitToReadAsync(lifetime.ApplicationStopping))
                {
                    while (pipeline.OutboundReader.TryRead(out var outbound))
                    {
                        if (!channelAdapters.TryGetValue(outbound.ChannelId, out var adapter))
                        {
                            logger.LogWarning("Unknown channel {ChannelId} for outbound message to {RecipientId}", outbound.ChannelId, outbound.RecipientId);
                            continue;
                        }

                        try
                        {
                            if (!await DeliverAsync(adapter, outbound, logger, lifetime.ApplicationStopping))
                                continue;

                            var deliveredAt = DateTimeOffset.UtcNow;
                            if (heartbeatService.IsManagedHeartbeatJob(outbound.CronJobName))
                            {
                                try
                                {
                                    heartbeatService.RecordDeliverySucceeded(outbound.SessionId, outbound.AutomationRunId);
                                }
                                catch (Exception ex) when (ex is not OperationCanceledException)
                                {
                                    logger.LogError(ex,
                                        "Failed to persist heartbeat delivery for session {SessionId}", outbound.SessionId);
                                }
                            }
                            if (automations is not null && outbound.CronJobName is { } automationId && outbound.AutomationRunId is { } runId)
                                await automations.RecordDeliveryAsync(automationId, runId, deliveredAt, CancellationToken.None);
                        }
                        catch (OperationCanceledException) when (lifetime.ApplicationStopping.IsCancellationRequested)
                        {
                            return;
                        }
                        catch (Exception ex)
                        {
                            logger.LogError(ex, "Failed to persist confirmed delivery for run {RunId}", outbound.AutomationRunId);
                        }
                    }
                }
            }, lifetime.ApplicationStopping);
        }
    }

    internal static async Task<bool> DeliverAsync(
        IChannelAdapter adapter, OutboundMessage outbound, ILogger logger, CancellationToken ct,
        Func<TimeSpan, CancellationToken, Task>? retryDelay = null)
    {
        const int maxDeliveryAttempts = 2;
        for (var attempt = 1; attempt <= maxDeliveryAttempts; attempt++)
        {
            try
            {
                await adapter.SendAsync(outbound, ct);
                return true;
            }
            catch (ChannelDeliverySuppressedException ex)
            {
                logger.LogInformation("Outbound send suppressed for {ChannelId}: {Reason}", outbound.ChannelId, ex.Message);
                return false;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (OperationCanceledException ex)
            {
                logger.LogError(ex,
                    "Outbound send for {ChannelId} was canceled without shutdown. Outcome unknown; not retrying.",
                    outbound.ChannelId);
                return false;
            }
            catch (ChannelDeliveryException ex) when (!ex.CanRetry)
            {
                logger.LogError(ex,
                    "Outbound delivery stopped for {ChannelId}. Delivered parts: {DeliveredParts}; outcome unknown: {OutcomeUnknown}. Automatic retry is unsafe or the rejection is permanent.",
                    outbound.ChannelId, ex.DeliveredParts, ex.OutcomeUnknown);
                return false;
            }
            catch (ChannelDeliveryException ex) when (ex.CanRetry)
            {
                if (attempt == maxDeliveryAttempts)
                {
                    logger.LogError(ex, "Outbound send failed for channel {ChannelId} after {Attempts} attempts", outbound.ChannelId, attempt);
                    return false;
                }
                logger.LogWarning(ex, "Outbound send failed for channel {ChannelId}, retrying…", outbound.ChannelId);
                var delay = ex.RetryAfter is { } retryAfter && retryAfter > TimeSpan.Zero
                    ? retryAfter
                    : TimeSpan.FromMilliseconds(500);
                if (delay > MaximumRetryDelay)
                {
                    logger.LogError(ex,
                        "Outbound send for channel {ChannelId} requested a retry delay of {RetryDelay}, exceeding the {MaximumRetryDelay} safety limit; not retrying.",
                        outbound.ChannelId, delay, MaximumRetryDelay);
                    return false;
                }
                if (retryDelay is not null)
                    await retryDelay(delay, ct);
                else
                    await DelayWithCancellationAsync(delay, ct);
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Unclassified outbound failure for {ChannelId}; outcome unknown, not retrying.", outbound.ChannelId);
                return false;
            }
        }
        return false;
    }

    private static async Task DelayWithCancellationAsync(TimeSpan delay, CancellationToken ct)
    {
        var remaining = delay;
        var maximumChunk = TimeSpan.FromDays(20);
        while (remaining > maximumChunk)
        {
            await Task.Delay(maximumChunk, ct);
            remaining -= maximumChunk;
        }
        await Task.Delay(remaining, ct);
    }
}
