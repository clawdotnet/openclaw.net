using System.Diagnostics;

namespace OpenClaw.Core.Observability;

/// <summary>
/// Lightweight per-request context for correlation IDs and turn-level metrics.
/// No external dependency — uses <see cref="Activity"/> when available,
/// falls back to a simple GUID-based correlation ID.
/// Thread-safe: all mutable counters use <see cref="Interlocked"/> for safe concurrent updates
/// during parallel tool execution.
/// </summary>
public sealed class TurnContext
{
    /// <summary>
    /// Correlation ID that ties all log entries for a single user turn together.
    /// Can be set externally (e.g. from an HTTP <c>X-Request-Id</c> header) to enable
    /// end-to-end distributed tracing. Falls back to <see cref="Activity.Current"/> or
    /// a short GUID when not explicitly provided.
    /// </summary>
    public string CorrelationId { get; init; } = Activity.Current?.TraceId.ToString()
                                           ?? Guid.NewGuid().ToString("N")[..16];

    public string SessionId { get; init; } = "";
    public string ChannelId { get; init; } = "";

    public string? HarnessSnapshotId { get; init; }
    public string? HarnessTurnId { get; init; }

    public bool HarnessEvidenceEnabled { get; init; }
    public IReadOnlyList<string>? HarnessVisibleSkillIds { get; private set; }

    public void RecordHarnessSkillIndex(IEnumerable<string> visibleNames)
    {
        if (!HarnessEvidenceEnabled || HarnessVisibleSkillIds is not null)
            return;

        var ids = visibleNames.Take(Models.HarnessCallExposure.MaxEntries + 1)
            .Select(Models.HarnessCallExposure.Digest).ToArray();
        if (ids.Length <= Models.HarnessCallExposure.MaxEntries)
            HarnessVisibleSkillIds = Array.AsReadOnly(ids);
    }

    private byte[]? _readKey;

    // Keep the random key and resource within this turn. No cross-turn resource fingerprint is persisted.
    internal Models.HarnessReadOperation? IdentifyRead(string tool, string resource)
    {
        var call = Volatile.Read(ref _harnessUsageCount);
        if (!HarnessEvidenceEnabled || call == 0)
            return null;

        var key = LazyInitializer.EnsureInitialized(ref _readKey, static () =>
            System.Security.Cryptography.RandomNumberGenerator.GetBytes(32));
        var digest = System.Security.Cryptography.HMACSHA256.HashData(key,
            System.Text.Encoding.UTF8.GetBytes(tool + "\0" + resource));
        return new(Convert.ToHexStringLower(digest.AsSpan(0, 16)), call);
    }

    private int _harnessUsageCount;
    private int _harnessHistoryCount;
    private int _harnessAuditCount;
    private int _harnessUnauditedSkillExecution;
    private int _harnessDelegatedRun;
    private int _harnessChildCount;
    private int _harnessOpenToolDispatches;

    public int? NextHarnessUsageOrdinal() =>
        HarnessEvidenceEnabled ? Interlocked.Increment(ref _harnessUsageCount) : null;

    public void RecordHarnessHistory()
    {
        if (HarnessEvidenceEnabled)
            Interlocked.Increment(ref _harnessHistoryCount);
    }

    public int? NextHarnessAuditOrdinal() =>
        HarnessEvidenceEnabled ? Interlocked.Increment(ref _harnessAuditCount) : null;

    public void MarkUnauditedHarnessSkillExecution()
    {
        if (HarnessEvidenceEnabled)
            Volatile.Write(ref _harnessUnauditedSkillExecution, 1);
    }

    /// <summary>A delegated sub-agent runs without capture, so the parent turn's evidence cannot be complete.</summary>
    public void MarkDelegatedHarnessRun()
    {
        if (HarnessEvidenceEnabled)
            Volatile.Write(ref _harnessDelegatedRun, 1);
    }

    /// <summary>A dispatch that never reaches its audit, such as one cut off by a step timeout, leaves a gap.</summary>
    public void BeginHarnessToolDispatch()
    {
        if (HarnessEvidenceEnabled)
            Interlocked.Increment(ref _harnessOpenToolDispatches);
    }

    public void CompleteHarnessToolDispatch()
    {
        if (HarnessEvidenceEnabled)
            Interlocked.Decrement(ref _harnessOpenToolDispatches);
    }

    public void RecordHarnessChild()
    {
        if (HarnessEvidenceEnabled)
            Interlocked.Increment(ref _harnessChildCount);
    }

    public Models.HarnessEvidenceCounts? GetHarnessEvidence(TimeSpan elapsed, bool cancellationObserved) => HarnessEvidenceEnabled
        ? new Models.HarnessEvidenceCounts
        {
            History = Volatile.Read(ref _harnessHistoryCount),
            Usage = Volatile.Read(ref _harnessUsageCount),
            ToolAudits = Volatile.Read(ref _harnessAuditCount),
            HasUnauditedSkillExecution = Volatile.Read(ref _harnessUnauditedSkillExecution) != 0,
            HasDelegatedRun = Volatile.Read(ref _harnessDelegatedRun) != 0,
            HasUnauditedToolDispatch = Volatile.Read(ref _harnessOpenToolDispatches) != 0,
            Children = Volatile.Read(ref _harnessChildCount),
            CancellationObserved = cancellationObserved,
            ElapsedMs = elapsed.TotalMilliseconds,
            ModelTimeMs = LlmCallCount == 0 ? null : TotalLlmLatency.TotalMilliseconds
        }
        : null;

    // ── LLM metrics (single-threaded: only called from the sequential agent loop) ──
    private int _llmCallCount;
    private long _totalInputTokens;
    private long _totalOutputTokens;
    private long _totalLlmLatencyTicks;
    private int _retryCount;

    public int LlmCallCount => Volatile.Read(ref _llmCallCount);
    public long TotalInputTokens => Interlocked.Read(ref _totalInputTokens);
    public long TotalOutputTokens => Interlocked.Read(ref _totalOutputTokens);
    public TimeSpan TotalLlmLatency => new(Interlocked.Read(ref _totalLlmLatencyTicks));
    public int RetryCount => Volatile.Read(ref _retryCount);

    // ── Tool metrics (concurrent: parallel tool execution writes simultaneously) ──
    private int _toolCallCount;
    private long _totalToolDurationTicks;
    private int _toolFailureCount;
    private int _toolTimeoutCount;

    public int ToolCallCount => Volatile.Read(ref _toolCallCount);
    public TimeSpan TotalToolDuration => new(Interlocked.Read(ref _totalToolDurationTicks));
    public int ToolFailureCount => Volatile.Read(ref _toolFailureCount);
    public int ToolTimeoutCount => Volatile.Read(ref _toolTimeoutCount);

    public void RecordLlmCall(TimeSpan latency, long inputTokens, long outputTokens)
    {
        Interlocked.Increment(ref _llmCallCount);
        Interlocked.Add(ref _totalLlmLatencyTicks, latency.Ticks);
        Interlocked.Add(ref _totalInputTokens, inputTokens);
        Interlocked.Add(ref _totalOutputTokens, outputTokens);
    }

    public void RecordRetry() => Interlocked.Increment(ref _retryCount);

    public void RecordToolCall(TimeSpan duration, bool failed, bool timedOut)
    {
        Interlocked.Increment(ref _toolCallCount);
        Interlocked.Add(ref _totalToolDurationTicks, duration.Ticks);
        if (failed) Interlocked.Increment(ref _toolFailureCount);
        if (timedOut) Interlocked.Increment(ref _toolTimeoutCount);
    }

    /// <summary>
    /// Returns a summary suitable for structured logging.
    /// </summary>
    public override string ToString() =>
        $"Turn[{CorrelationId}] session={SessionId} llm={LlmCallCount} retries={RetryCount} " +
        $"tokens={TotalInputTokens}in/{TotalOutputTokens}out " +
        $"tools={ToolCallCount} toolFails={ToolFailureCount} toolTimeouts={ToolTimeoutCount} " +
        $"llmLatency={TotalLlmLatency.TotalMilliseconds:F0}ms toolDuration={TotalToolDuration.TotalMilliseconds:F0}ms";
}
