using Microsoft.Extensions.Logging;
using OpenClaw.Core.Sessions;

namespace OpenClaw.Gateway.Extensions;

internal static class GatewaySessionCleanupWorker
{
    public static async Task RunAsync(ILogger logger, SessionManager sessionManager, CancellationToken stopping,
        TimeSpan? interval = null)
    {
        using var timer = new PeriodicTimer(interval ?? TimeSpan.FromMinutes(5));
        try
        {
            while (await timer.WaitForNextTickAsync(stopping))
            {
                try
                {
                    var evicted = await sessionManager.SweepExpiredActiveSessionsAsync(stopping);
                    if (evicted > 0)
                        logger.LogDebug("Proactive active-session sweep evicted {Count} expired sessions", evicted);

                    sessionManager.CleanupSessionLocksOnce(DateTimeOffset.UtcNow, TimeSpan.FromHours(2));
                }
                catch (Exception ex) when (!stopping.IsCancellationRequested)
                {
                    logger.LogError(ex, "Error during session lock cleanup");
                }
            }
        }
        catch (OperationCanceledException) when (stopping.IsCancellationRequested)
        {
            // The shutdown coordinator awaits this loop before disposing session resources.
        }
    }
}
