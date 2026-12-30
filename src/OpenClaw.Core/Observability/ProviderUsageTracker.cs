using System.Collections.Concurrent;
using System.Threading;
using OpenClaw.Core.Models;

namespace OpenClaw.Core.Observability;

public sealed class ProviderUsageTracker
{
    private readonly ConcurrentDictionary<(string ProviderId, string ModelId), UsageCounter> _usage = new();
    private readonly ConcurrentQueue<TurnTokenUsageRecord> _recentTurns = new();
    private const int MaxRecentTurns = 256;

    public void RecordRequest(string providerId, string modelId)
        => GetCounter(providerId, modelId).IncrementRequests();

    public void RecordRetry(string providerId, string modelId)
        => GetCounter(providerId, modelId).IncrementRetries();

    public void RecordError(string providerId, string modelId)
        => GetCounter(providerId, modelId).IncrementErrors();

    public void AddTokens(string providerId, string modelId, long inputTokens, long outputTokens)
    {
        var counter = GetCounter(providerId, modelId);
        if (inputTokens > 0)
            counter.AddInputTokens(inputTokens);
        if (outputTokens > 0)
            counter.AddOutputTokens(outputTokens);
    }

    public void AddCacheTokens(string providerId, string modelId, long cacheReadTokens, long cacheWriteTokens)
    {
        var counter = GetCounter(providerId, modelId);
        if (cacheReadTokens > 0)
            counter.AddCacheReadTokens(cacheReadTokens);
        if (cacheWriteTokens > 0)
            counter.AddCacheWriteTokens(cacheWriteTokens);
    }

    public IReadOnlyList<ProviderUsageSnapshot> Snapshot()
        => _usage
            .Select(static kvp => kvp.Value.Snapshot(kvp.Key.ProviderId, kvp.Key.ModelId))
            .OrderBy(static item => item.ProviderId, StringComparer.OrdinalIgnoreCase)
            .ThenBy(static item => item.ModelId, StringComparer.OrdinalIgnoreCase)
            .ToArray();

    public void RecordTurn(
        string sessionId,
        string channelId,
        string providerId,
        string modelId,
        long inputTokens,
        long outputTokens,
        long cacheReadTokens,
        long cacheWriteTokens,
        InputTokenComponentEstimate estimatedInputTokensByComponent)
        => RecordTurn(new TurnTokenUsageRecord
        {
            SessionId = sessionId,
            ChannelId = channelId,
            ProviderId = providerId,
            ModelId = modelId,
            InputTokens = inputTokens,
            OutputTokens = outputTokens,
            CacheReadTokens = cacheReadTokens,
            CacheWriteTokens = cacheWriteTokens,
            EstimatedInputTokensByComponent = estimatedInputTokensByComponent
        });

    public void RecordTurn(TurnTokenUsageRecord record)
    {
        if (string.IsNullOrWhiteSpace(record.SessionId) || string.IsNullOrWhiteSpace(record.ChannelId) ||
            string.IsNullOrWhiteSpace(record.ProviderId) || string.IsNullOrWhiteSpace(record.ModelId))
        {
            record = record with
            {
                SessionId = string.IsNullOrWhiteSpace(record.SessionId) ? "unknown" : record.SessionId,
                ChannelId = string.IsNullOrWhiteSpace(record.ChannelId) ? "unknown" : record.ChannelId,
                ProviderId = string.IsNullOrWhiteSpace(record.ProviderId) ? "unknown" : record.ProviderId,
                ModelId = string.IsNullOrWhiteSpace(record.ModelId) ? "default" : record.ModelId
            };
        }

        _recentTurns.Enqueue(record);
        while (_recentTurns.Count > MaxRecentTurns && _recentTurns.TryDequeue(out _))
        {
        }
    }

    public void RecordTurn(
        string sessionId,
        string channelId,
        string providerId,
        string modelId,
        long inputTokens,
        long outputTokens,
        InputTokenComponentEstimate estimatedInputTokensByComponent)
        => RecordTurn(
            sessionId,
            channelId,
            providerId,
            modelId,
            inputTokens,
            outputTokens,
            cacheReadTokens: 0,
            cacheWriteTokens: 0,
            estimatedInputTokensByComponent);

    public IReadOnlyList<TurnTokenUsageRecord> RecentTurns(string? sessionId = null, int limit = 50)
        => ReadRecentTurns(sessionId, limit, includeHarnessExposure: false);

    internal IReadOnlyList<TurnTokenUsageRecord> RecentHarnessTurns(string sessionId, int limit = 50)
        => ReadRecentTurns(sessionId, limit, includeHarnessExposure: true);

    private IReadOnlyList<TurnTokenUsageRecord> ReadRecentTurns(string? sessionId, int limit, bool includeHarnessExposure)
    {
        var normalizedLimit = Math.Clamp(limit, 1, MaxRecentTurns);
        var items = _recentTurns.ToArray()
            .Where(item => string.IsNullOrWhiteSpace(sessionId)
                || string.Equals(item.SessionId, sessionId, StringComparison.Ordinal))
            .OrderByDescending(static item => item.TimestampUtc)
            .Take(normalizedLimit)
            .Select(item => includeHarnessExposure || item.HarnessExposure is null ? item : item with { HarnessExposure = null })
            .ToArray();

        return items;
    }

    public (long CacheReadTokens, long CacheWriteTokens) GetLatestSessionCacheTotals(string? sessionId)
    {
        var latest = _recentTurns.ToArray()
            .Where(item =>
                !string.IsNullOrWhiteSpace(sessionId) &&
                string.Equals(item.SessionId, sessionId, StringComparison.Ordinal) &&
                (item.CacheReadTokens > 0 || item.CacheWriteTokens > 0))
            .OrderByDescending(static item => item.TimestampUtc)
            .FirstOrDefault();

        return latest is null
            ? (0, 0)
            : (latest.CacheReadTokens, latest.CacheWriteTokens);
    }

    private UsageCounter GetCounter(string providerId, string modelId)
    {
        var normalizedProviderId = string.IsNullOrWhiteSpace(providerId) ? "unknown" : providerId.Trim();
        var normalizedModelId = string.IsNullOrWhiteSpace(modelId) ? "default" : modelId.Trim();
        return _usage.GetOrAdd((normalizedProviderId, normalizedModelId), static _ => new UsageCounter());
    }

    private sealed class UsageCounter
    {
        private long _requests;
        private long _retries;
        private long _errors;
        private long _inputTokens;
        private long _outputTokens;
        private long _cacheReadTokens;
        private long _cacheWriteTokens;

        public void IncrementRequests() => Interlocked.Increment(ref _requests);
        public void IncrementRetries() => Interlocked.Increment(ref _retries);
        public void IncrementErrors() => Interlocked.Increment(ref _errors);
        public void AddInputTokens(long value) => Interlocked.Add(ref _inputTokens, value);
        public void AddOutputTokens(long value) => Interlocked.Add(ref _outputTokens, value);
        public void AddCacheReadTokens(long value) => Interlocked.Add(ref _cacheReadTokens, value);
        public void AddCacheWriteTokens(long value) => Interlocked.Add(ref _cacheWriteTokens, value);

        public ProviderUsageSnapshot Snapshot(string providerId, string modelId)
            => new()
            {
                ProviderId = providerId,
                ModelId = modelId,
                Requests = Interlocked.Read(ref _requests),
                Retries = Interlocked.Read(ref _retries),
                Errors = Interlocked.Read(ref _errors),
                InputTokens = Interlocked.Read(ref _inputTokens),
                OutputTokens = Interlocked.Read(ref _outputTokens),
                CacheReadTokens = Interlocked.Read(ref _cacheReadTokens),
                CacheWriteTokens = Interlocked.Read(ref _cacheWriteTokens)
            };
    }
}

public sealed class ProviderUsageSnapshot
{
    public required string ProviderId { get; init; }
    public required string ModelId { get; init; }
    public long Requests { get; init; }
    public long Retries { get; init; }
    public long Errors { get; init; }
    public long InputTokens { get; init; }
    public long OutputTokens { get; init; }
    public long CacheReadTokens { get; init; }
    public long CacheWriteTokens { get; init; }
}
