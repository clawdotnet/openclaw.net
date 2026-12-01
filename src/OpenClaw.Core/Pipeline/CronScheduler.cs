using System.Threading.Channels;
using Microsoft.Extensions.Logging;
using NCrontab;
using OpenClaw.Core.Abstractions;
using OpenClaw.Core.Models;
using OpenClaw.Core.Observability;
using TickerQ.Utilities;

namespace OpenClaw.Core.Pipeline;

/// <summary>
/// Dispatches configured cron jobs when invoked by the host scheduler.
/// </summary>
public sealed class CronScheduler
{
    private static readonly TimeSpan MaxRunningDuration = TimeSpan.FromHours(6);

    private readonly ICronJobSource _jobSource;
    private readonly ILogger<CronScheduler> _logger;
    private readonly IStartupNoticeSink _startupNoticeSink;
    private readonly ChannelWriter<InboundMessage> _pipelineChannel;
    private readonly IAutomationRunDispatcher? _runDispatcher;
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, DateTimeOffset> _runningJobs = new(StringComparer.OrdinalIgnoreCase);

    public CronScheduler(
        ICronJobSource jobSource,
        ILogger<CronScheduler> logger,
        IStartupNoticeSink startupNoticeSink,
        ChannelWriter<InboundMessage> pipelineChannel,
        IAutomationRunDispatcher? runDispatcher = null)
    {
        _jobSource = jobSource;
        _logger = logger;
        _startupNoticeSink = startupNoticeSink;
        _pipelineChannel = pipelineChannel;
        _runDispatcher = runDispatcher;
    }

    public async Task RunStartupJobsAsync(CancellationToken stoppingToken)
    {
        var initialJobs = _jobSource.GetJobs();
        if (initialJobs.Count == 0)
        {
            _logger.LogInformation("Cron scheduler startup dispatch found no initial jobs.");
            return;
        }

        _logger.LogInformation(
            "Cron scheduler startup dispatch inspecting {Count} initial jobs for RunOnStartup execution.",
            initialJobs.Count);

        foreach (var job in initialJobs)
        {
            if (!job.RunOnStartup)
                continue;

            try
            {
                var now = DateTimeOffset.UtcNow;
                _logger.LogInformation("Triggering cron job '{JobName}' on startup at {Time}", job.Name, now);
                await EnqueueJobIfNotRunningAsync(job, stoppingToken);
            }
            catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
            {
                _logger.LogWarning(ex, "Failed to run cron job '{JobName}' on startup", job.Name);
            }
        }
    }

    public async Task RunTickAsync(CancellationToken stoppingToken)
    {
        CleanupStaleRunningJobs(DateTimeOffset.UtcNow);
        var jobs = _jobSource.GetJobs();
        if (jobs.Count == 0)
            return;

        var utcNow = DateTimeOffset.UtcNow;

        foreach (var job in jobs)
        {
            var now = utcNow;
            if (!string.IsNullOrWhiteSpace(job.Timezone))
            {
                try
                {
                    var tz = TimeZoneInfo.FindSystemTimeZoneById(job.Timezone);
                    now = TimeZoneInfo.ConvertTime(utcNow, tz);
                }
                catch (TimeZoneNotFoundException)
                {
                    _logger.LogWarning("Cron job '{JobName}' has invalid timezone '{Timezone}', falling back to UTC.",
                        job.Name, job.Timezone);
                }
            }

            if (!IsTime(job.CronExpression, now))
                continue;

            _logger.LogInformation("Triggering cron job '{JobName}' at {Time}", job.Name, now);
            await EnqueueJobIfNotRunningAsync(job, stoppingToken);
        }
    }

    public void MarkJobCompleted(string? jobName)
    {
        if (string.IsNullOrWhiteSpace(jobName))
            return;

        _runningJobs.TryRemove(jobName, out _);
    }

    public void MarkScheduledDispatchCompleted(string jobId, DateTimeOffset dispatchedAt)
        => _runningJobs.TryRemove(new KeyValuePair<string, DateTimeOffset>(jobId, dispatchedAt));

    public ValueTask<InboundMessage?> RunNowAsync(CronJobConfig job, CancellationToken ct)
        => EnqueueJobIfNotRunningAsync(job, ct, AutomationRunTriggerSources.Manual);

    private async ValueTask<InboundMessage?> EnqueueJobIfNotRunningAsync(CronJobConfig job, CancellationToken ct, string? triggerSource = null)
    {
        var jobName = !string.IsNullOrWhiteSpace(job.AutomationId)
            ? job.AutomationId
            : string.IsNullOrWhiteSpace(job.Name) ? "unnamed" : job.Name;
        var now = DateTimeOffset.UtcNow;
        if (_runningJobs.TryGetValue(jobName, out var runningSince))
        {
            if ((now - runningSince) <= MaxRunningDuration)
            {
                LogOverlap(jobName);
                return null;
            }

            _logger.LogWarning("Reaping stale running state for cron job '{JobName}' after {Duration}.", jobName, now - runningSince);
            MarkScheduledDispatchCompleted(jobName, runningSince);
        }

        if (!_runningJobs.TryAdd(jobName, now))
        {
            LogOverlap(jobName);
            return null;
        }

        try
        {
            var queued = await EnqueueJobAsync(job, jobName, now, triggerSource, ct);
            if (queued is null)
                MarkScheduledDispatchCompleted(jobName, now);
            return queued;
        }
        catch
        {
            MarkScheduledDispatchCompleted(jobName, now);
            throw;
        }
    }

    private async ValueTask<InboundMessage?> EnqueueJobAsync(CronJobConfig job, string jobId, DateTimeOffset dispatchedAt, string? triggerSource, CancellationToken ct)
    {
        var sessionId = string.IsNullOrWhiteSpace(job.SessionId)
            ? $"cron:{(string.IsNullOrWhiteSpace(job.Name) ? "system" : job.Name)}"
            : job.SessionId;
        var channelId = job.ChannelId ?? "cron";

        // If a delivery RecipientId is explicitly set, send responses to that recipient.
        // Otherwise, set a stable "pseudo recipient" so the cron channel can bucket outputs per job/session.
        var senderId = job.RecipientId ?? sessionId ?? job.Name ?? "system";

        InboundMessage? msg = null;
        if (_runDispatcher is not null && !string.IsNullOrWhiteSpace(job.AutomationId))
        {
            msg = await _runDispatcher.PrepareDispatchAsync(new AutomationDispatchRequest
            {
                AutomationId = job.AutomationId!,
                TriggerSource = triggerSource ?? (string.IsNullOrWhiteSpace(job.AutomationTriggerSource)
                    ? AutomationRunTriggerSources.Schedule
                    : job.AutomationTriggerSource!),
                SessionId = sessionId!,
                ChannelId = channelId,
                SenderId = senderId!,
                Prompt = job.Prompt,
                Subject = job.Subject ?? (string.IsNullOrWhiteSpace(job.Name) ? null : $"OpenClaw Cron: {job.Name}")
            }, ct);

            if (msg is null)
                return null;
        }

        msg ??= new InboundMessage
        {
            IsSystem = true,
            SessionId = sessionId,
            CronJobName = jobId,
            ChannelId = channelId,
            SenderId = senderId,
            Subject = job.Subject ?? (string.IsNullOrWhiteSpace(job.Name) ? null : $"OpenClaw Cron: {job.Name}"),
            Text = job.Prompt
        };

        var dispatch = msg with { CronJobName = jobId, ScheduledDispatchAt = dispatchedAt };
        if (_runDispatcher is not null && dispatch.AutomationRunId is not null)
            await _runDispatcher.EnqueuePreparedAsync(_pipelineChannel, dispatch, ct);
        else
            await _pipelineChannel.WriteAsync(dispatch, ct);
        return dispatch;
    }

    /// <summary>
    /// Evaluates a cron expression against a given time using TickerQ parsing semantics.
    /// </summary>
    public static bool IsTime(string expression, DateTimeOffset time)
    {
        if (string.IsNullOrWhiteSpace(expression))
            return false;

        var normalizedExpression = NormalizeExpression(expression, time);
        if (!CronExpression.TryParse(normalizedExpression, out var cronExpression))
            return false;

        var schedule = CrontabSchedule.Parse(cronExpression.Value, new CrontabSchedule.ParseOptions
        {
            IncludingSeconds = true
        });

        var truncatedTime = time.AddTicks(-(time.Ticks % TimeSpan.TicksPerSecond));
        var localTime = DateTime.SpecifyKind(truncatedTime.DateTime, DateTimeKind.Unspecified);
        var previousSecond = localTime.AddSeconds(-1);
        var nextOccurrence = schedule.GetNextOccurrence(previousSecond);

        return nextOccurrence == localTime;
    }

    private static string NormalizeExpression(string expression, DateTimeOffset time)
    {
        var normalized = expression.Trim().ToLowerInvariant() switch
        {
            "@hourly" => "0 * * * *",
            "@daily" => "0 0 * * *",
            "@weekly" => "0 0 * * 0",
            "@monthly" => "0 0 1 * *",
            _ => expression
        };

        var parts = normalized.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        var dayOfMonthIndex = parts.Length switch
        {
            5 => 2,
            6 => 3,
            _ => -1
        };

        if (dayOfMonthIndex >= 0 && string.Equals(parts[dayOfMonthIndex], "l", StringComparison.OrdinalIgnoreCase))
            parts[dayOfMonthIndex] = DateTime.DaysInMonth(time.Year, time.Month).ToString();

        return string.Join(' ', parts);
    }

    private void CleanupStaleRunningJobs(DateTimeOffset nowUtc)
    {
        foreach (var kvp in _runningJobs)
        {
            if ((nowUtc - kvp.Value) <= MaxRunningDuration)
                continue;

            if (_runningJobs.TryRemove(kvp))
            {
                _logger.LogWarning(
                    "Removed stale running marker for cron job '{JobName}' after {Duration}.",
                    kvp.Key,
                    nowUtc - kvp.Value);
            }
        }
    }

    private void LogOverlap(string jobName)
    {
        const string Template = "Background job '{JobName}' is still running from an earlier trigger; this tick was skipped.";
        _logger.LogWarning(Template, jobName);
        _startupNoticeSink.Record($"Background job '{jobName}' is still running from an earlier trigger; this tick was skipped.");
    }
}
