using System.Collections.Concurrent;
using System.Threading;
using Microsoft.Extensions.Logging;
using OpenClaw.Core.Abstractions;
using OpenClaw.Core.Models;
using OpenClaw.Core.Observability;

namespace OpenClaw.Core.Sessions;

/// <summary>
/// Manages active sessions with automatic expiry. Thread-safe, allocation-light.
/// </summary>
public sealed class SessionManager : IAsyncDisposable, IDisposable
{
    private readonly ConcurrentDictionary<string, Session> _active = new();
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _sessionLocks = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, DateTimeOffset> _lockLastUsed = new(StringComparer.Ordinal);
    private readonly IMemoryStore _store;
    internal IMemoryStore Store => _store;
    private readonly OpenClaw.Core.Actions.DurableActionJournal? _actionJournal;
    private readonly ILogger? _logger;
    private readonly RuntimeMetrics? _metrics;
    private readonly TimeSpan _timeout;
    private readonly int _maxSessions;
    private readonly SemaphoreSlim _admissionGate = new(1, 1);
    // Admission serializes eviction. Cache hits on other sessions can proceed during the save.
    private Session? _evictingSession;
    private int _activeCount;
    private int _disposeStarted;

    public SessionManager(IMemoryStore store, GatewayConfig config, ILogger? logger = null, RuntimeMetrics? metrics = null)
    {
        _store = store;
        _actionJournal = config.Tooling.DurableActionJournal ? new(config.Memory.StoragePath) : null;
        _logger = logger;
        _metrics = metrics;
        _timeout = TimeSpan.FromMinutes(config.SessionTimeoutMinutes);
        _maxSessions = config.MaxConcurrentSessions;
    }

    public ConcurrentDictionary<string, SemaphoreSlim> SessionLocks => _sessionLocks;
    public ConcurrentDictionary<string, DateTimeOffset> LockLastUsed => _lockLastUsed;

    /// <summary>
    /// Get or create a session for the given channel+sender pair.
    /// Session key is deterministic: channelId:senderId
    /// </summary>
    public async ValueTask<Session> GetOrCreateAsync(string channelId, string senderId, CancellationToken ct, string? ownerAccountId = null)
    {
        var key = string.Concat(channelId, ":", senderId);
        return await GetOrCreateByIdAsync(key, channelId, senderId, ct, ownerAccountId);
    }

    /// <summary>
    /// Get or create a session for an explicit session id. Useful for cron jobs and webhooks
    /// that want stable, named sessions independent of channel+sender.
    /// </summary>
    public async ValueTask<Session> GetOrCreateByIdAsync(string sessionId, string channelId, string senderId, CancellationToken ct, string? ownerAccountId = null)
    {
        if (string.IsNullOrWhiteSpace(sessionId))
            throw new ArgumentException("sessionId must be set.", nameof(sessionId));

        ct.ThrowIfCancellationRequested();
        lock (_sessionLocks)
        {
            if (_active.TryGetValue(sessionId, out var resident) && !ReferenceEquals(_evictingSession, resident))
            {
                resident.LastActiveAt = DateTimeOffset.UtcNow;
                return resident;
            }
        }

        await _admissionGate.WaitAsync(ct);
        try
        {
            if (_active.TryGetValue(sessionId, out var active))
            {
                active.LastActiveAt = DateTimeOffset.UtcNow;
                return active;
            }

            var stored = await _store.GetSessionAsync(sessionId, ct);
            await EnsureCapacityForAdmissionAsync(ct);
            var session = stored ?? new Session
            {
                Id = sessionId,
                ChannelId = channelId,
                SenderId = senderId,
                OwnerAccountId = string.IsNullOrWhiteSpace(ownerAccountId) ? null : ownerAccountId
            };
            session.LastActiveAt = DateTimeOffset.UtcNow;
            session.State = SessionState.Active;
            _active[sessionId] = session;
            Interlocked.Increment(ref _activeCount);
            return session;
        }
        finally
        {
            _admissionGate.Release();
        }
    }

    public ValueTask PersistAsync(Session session, CancellationToken ct)
        => PersistAsync(session, ct, sessionLockHeld: false);

    public async ValueTask PersistAsync(Session session, CancellationToken ct, bool sessionLockHeld)
    {
        if (session is null)
            throw new ArgumentNullException(nameof(session));

        await using var sessionLock = sessionLockHeld
            ? null
            : await AcquireSessionLockAsync(session.Id, ct);

        const int MaxRetries = 3;
        var delay = TimeSpan.FromMilliseconds(100);

        for (var attempt = 1; attempt <= MaxRetries; attempt++)
        {
            try
            {
                await _store.SaveSessionAsync(session, ct);
                if (_actionJournal is not null) await _actionJournal.AcknowledgePersistedHistoryAsync(session, ct, _logger);
                return;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex) when (attempt < MaxRetries)
            {
                _logger?.LogWarning(ex, "Session persistence failed (attempt {Attempt}/{MaxRetries}) for {SessionId}", 
                    attempt, MaxRetries, session.Id);
                await Task.Delay(delay, ct);
                delay *= 2; // Exponential backoff
            }
            catch (Exception ex)
            {
                _logger?.LogError(ex, "Session persistence failed after {MaxRetries} attempts for {SessionId}", 
                    MaxRetries, session.Id);
                throw;
            }
        }
    }

    // ── Conversation Branching ─────────────────────────────────────────

    /// <summary>
    /// Create a named branch snapshot of the current session history.
    /// Returns the branch ID which can be used to restore later.
    /// </summary>
    public async ValueTask<string> BranchAsync(Session session, string branchName, CancellationToken ct)
    {
        await using var sessionLock = await AcquireSessionLockAsync(session.Id, ct);
        var branchId = $"{session.Id}:branch:{branchName}:{DateTimeOffset.UtcNow.Ticks}";
        var branch = new SessionBranch
        {
            BranchId = branchId,
            SessionId = session.Id,
            Name = branchName,
            History = session.History.ToList() // Deep copy of history
        };
        await _store.SaveBranchAsync(branch, ct);
        _logger?.LogInformation("Created branch '{Branch}' for session {SessionId} with {Turns} turns",
            branchName, session.Id, session.History.Count);
        return branchId;
    }

    /// <summary>
    /// Restore a session's history from a previously saved branch.
    /// </summary>
    public async ValueTask<bool> RestoreBranchAsync(Session session, string branchId, CancellationToken ct)
    {
        await using var sessionLock = await AcquireSessionLockAsync(session.Id, ct);
        var branch = await _store.LoadBranchAsync(branchId, ct);
        if (branch is null || branch.SessionId != session.Id)
            return false;

        session.History.Clear();
        session.History.AddRange(branch.History);
        session.LastActiveAt = DateTimeOffset.UtcNow;

        _logger?.LogInformation("Restored branch '{Branch}' for session {SessionId} ({Turns} turns)",
            branch.Name, session.Id, branch.History.Count);
        return true;
    }

    /// <summary>
    /// List all branches for a session.
    /// </summary>
    public ValueTask<IReadOnlyList<SessionBranch>> ListBranchesAsync(string sessionId, CancellationToken ct)
        => _store.ListBranchesAsync(sessionId, ct);

    public async ValueTask<SessionDiffResponse?> BuildBranchDiffAsync(
        Session session,
        string branchId,
        SessionMetadataSnapshot? metadata,
        CancellationToken ct)
    {
        await using var sessionLock = await AcquireSessionLockAsync(session.Id, ct);
        var branch = await _store.LoadBranchAsync(branchId, ct);
        if (branch is null || !string.Equals(branch.SessionId, session.Id, StringComparison.Ordinal))
            return null;

        var sharedPrefix = 0;
        var maxPrefix = Math.Min(session.History.Count, branch.History.Count);
        while (sharedPrefix < maxPrefix && TurnsEqual(session.History[sharedPrefix], branch.History[sharedPrefix]))
            sharedPrefix++;

        return new SessionDiffResponse
        {
            SessionId = session.Id,
            BranchId = branch.BranchId,
            BranchName = branch.Name,
            SharedPrefixTurns = sharedPrefix,
            CurrentTurnCount = session.History.Count,
            BranchTurnCount = branch.History.Count,
            CurrentOnlyTurnSummaries = session.History.Skip(sharedPrefix).Select(SummarizeTurn).ToArray(),
            BranchOnlyTurnSummaries = branch.History.Skip(sharedPrefix).Select(SummarizeTurn).ToArray(),
            Metadata = metadata
        };
    }

    /// <summary>
    /// Returns a list of all currently active sessions in memory.
    /// </summary>
    public Task<List<Session>> ListActiveAsync(CancellationToken ct)
    {
        return Task.FromResult(_active.Values.ToList());
    }

    /// <summary>
    /// Tries to get an active in-memory session by channel+sender pair. Returns null if not found in memory.
    /// This is a synchronous, lock-free check against the active session cache only (no disk I/O).
    /// </summary>
    public Session? TryGetActive(string channelId, string senderId)
    {
        var key = string.Concat(channelId, ":", senderId);
        return _active.TryGetValue(key, out var session) ? session : null;
    }

    /// <summary>
    /// Looks up an active session by its exact session ID.
    /// </summary>
    public Session? TryGetActiveById(string sessionId)
        => _active.TryGetValue(sessionId, out var session) ? session : null;

    public Session? TryGetActiveByContractId(string contractId)
    {
        foreach (var session in _active.Values)
        {
            if (string.Equals(session.ContractPolicy?.Id, contractId, StringComparison.Ordinal))
                return session;
        }

        return null;
    }

    /// <summary>
    /// Loads a specific session from memory or disk by its ID.
    /// </summary>
    public async ValueTask<Session?> LoadAsync(string sessionId, CancellationToken ct)
    {
        if (_active.TryGetValue(sessionId, out var session))
            return session;

        return await _store.GetSessionAsync(sessionId, ct);
    }

    /// <summary>
    /// Removes an active in-memory session by id.
    /// Useful for explicitly ephemeral request-scoped sessions.
    /// </summary>
    public bool RemoveActive(string sessionId)
    {
        if (string.IsNullOrWhiteSpace(sessionId))
            return false;

        if (_active.TryRemove(sessionId, out _))
        {
            Interlocked.Decrement(ref _activeCount);
            return true;
        }

        return false;
    }


    /// <summary>
    /// Returns true if the given session key is currently in the active sessions dictionary.
    /// </summary>
    public bool IsActive(string sessionKey) => _active.ContainsKey(sessionKey);

    /// <summary>
    /// Number of currently active sessions (for metrics).
    /// </summary>
    public int ActiveCount => Volatile.Read(ref _activeCount);

    /// <summary>
    /// Proactively evict expired sessions from the active in-memory dictionary.
    /// Returns the number of evicted sessions.
    /// </summary>
    public int SweepExpiredActiveSessions()
        => Task.Run(() => SweepExpiredActiveSessionsAsync(CancellationToken.None).AsTask()).GetAwaiter().GetResult();

    public async ValueTask<int> SweepExpiredActiveSessionsAsync(CancellationToken ct)
    {
        var cutoff = DateTimeOffset.UtcNow - _timeout;
        await _admissionGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var removed = 0;
            foreach (var entry in _active)
            {
                ct.ThrowIfCancellationRequested();
                try
                {
                    if (await TryEvictAsync(entry.Value, ct, cutoff).ConfigureAwait(false))
                        removed++;
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    _logger?.LogWarning(ex, "Keeping expired session {SessionId} resident after eviction failed.", entry.Key);
                }
            }
            return removed;
        }
        finally
        {
            _admissionGate.Release();
        }
    }

    private static bool TurnsEqual(ChatTurn left, ChatTurn right)
    {
        if (!string.Equals(left.Role, right.Role, StringComparison.Ordinal) ||
            !string.Equals(left.Content, right.Content, StringComparison.Ordinal))
            return false;

        var leftCalls = left.ToolCalls;
        var rightCalls = right.ToolCalls;
        if (ReferenceEquals(leftCalls, rightCalls))
            return true;
        if (leftCalls is null || rightCalls is null || leftCalls.Count != rightCalls.Count)
            return false;

        for (var i = 0; i < leftCalls.Count; i++)
        {
            var l = leftCalls[i];
            var r = rightCalls[i];
            if (!string.Equals(l.ToolName, r.ToolName, StringComparison.Ordinal) ||
                !string.Equals(l.Arguments, r.Arguments, StringComparison.Ordinal) ||
                !string.Equals(l.Result, r.Result, StringComparison.Ordinal))
            {
                return false;
            }
        }

        return true;
    }

    private static string SummarizeTurn(ChatTurn turn)
    {
        var content = string.IsNullOrWhiteSpace(turn.Content)
            ? turn.Role
            : turn.Content.Trim();
        if (content.Length > 180)
            content = content[..180] + "…";
        return $"{turn.Role}: {content}";
    }

    // Admission is serialized. Never wait for a turn while holding the admission gate:
    // the running turn may itself need to admit another session.
    private async ValueTask EnsureCapacityForAdmissionAsync(CancellationToken ct)
    {
        if (_maxSessions <= 0 || ActiveCount < _maxSessions) return;

        System.Runtime.ExceptionServices.ExceptionDispatchInfo? saveFailure = null;
        foreach (var candidate in _active.Values.OrderBy(static session => session.LastActiveAt))
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                if (await TryEvictAsync(candidate, ct).ConfigureAwait(false)) return;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                saveFailure ??= System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(ex);
            }
        }
        ct.ThrowIfCancellationRequested();
        _metrics?.IncrementSessionCapacityRejects();
        saveFailure?.Throw();
        throw new InvalidOperationException($"Maximum concurrent sessions limit ({_maxSessions}) has been reached.");
    }

    private async ValueTask<bool> TryEvictAsync(Session session, CancellationToken ct, DateTimeOffset? cutoff = null)
    {
        SemaphoreSlim gate;
        lock (_sessionLocks)
        {
            if (!_active.TryGetValue(session.Id, out var current) || !ReferenceEquals(current, session))
                return false;

            gate = _sessionLocks.GetOrAdd(session.Id, static _ => new SemaphoreSlim(1, 1));
            if (!gate.Wait(0)) return false;
            if (cutoff.HasValue && session.LastActiveAt >= cutoff.Value)
            {
                gate.Release();
                return false;
            }
            _evictingSession = session;
        }
        try
        {
            var previousState = session.State;
            session.State = SessionState.Expired;
            try
            {
                await PersistAsync(session, ct, sessionLockHeld: true).ConfigureAwait(false);
            }
            catch
            {
                session.State = previousState;
                throw;
            }
            if (!_active.TryRemove(new KeyValuePair<string, Session>(session.Id, session))) return false;
            Interlocked.Decrement(ref _activeCount);
            _metrics?.IncrementSessionEvictions();
            return true;
        }
        finally
        {
            lock (_sessionLocks)
            {
                _evictingSession = null;
                _lockLastUsed[session.Id] = DateTimeOffset.UtcNow;
                gate.Release();
            }
        }
    }

    public async ValueTask<IAsyncDisposable> AcquireSessionLockAsync(string sessionId, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(sessionId))
            throw new ArgumentException("sessionId must be set.", nameof(sessionId));

        SemaphoreSlim gate;
        Task wait;
        lock (_sessionLocks)
        {
            gate = _sessionLocks.GetOrAdd(sessionId, static _ => new SemaphoreSlim(1, 1));
            wait = gate.WaitAsync(ct);
        }
        await wait;
        _lockLastUsed[sessionId] = DateTimeOffset.UtcNow;
        return new SessionLockLease(this, sessionId, gate);
    }

    public void CleanupSessionLocksOnce(DateTimeOffset now, TimeSpan orphanThreshold)
    {
        lock (_sessionLocks)
        {
            foreach (var (id, gate) in _sessionLocks)
            {
                var lastUsed = _lockLastUsed.GetOrAdd(id, now);
                if (IsActive(id))
                {
                    _lockLastUsed[id] = now;
                    continue;
                }
                if (now - lastUsed <= orphanThreshold || !gate.Wait(0)) continue;
                _sessionLocks.TryRemove(id, out _);
                _lockLastUsed.TryRemove(id, out _);
                gate.Dispose();
            }
        }
    }

    public void DisposeSessionLocks()
    {
        foreach (var sessionKey in _sessionLocks.Keys)
        {
            if (!_sessionLocks.TryRemove(sessionKey, out var semaphore))
                continue;

            try
            {
                semaphore.Dispose();
            }
            catch (Exception ex)
            {
                _logger?.LogDebug(ex, "Failed to dispose session lock for {SessionKey}", sessionKey);
            }
        }

        _lockLastUsed.Clear();
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposeStarted, 1) != 0)
            return;

        DisposeSessionLocks();
        _admissionGate.Dispose();

        switch (_store)
        {
            case IAsyncDisposable asyncDisposable:
                await asyncDisposable.DisposeAsync();
                break;
            case IDisposable disposable:
                disposable.Dispose();
                break;
        }
    }

    public void Dispose()
        => DisposeAsync().AsTask().GetAwaiter().GetResult();

    private sealed class SessionLockLease(SessionManager owner, string sessionId, SemaphoreSlim gate) : IAsyncDisposable
    {
        private int _disposed;

        public ValueTask DisposeAsync()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
                return ValueTask.CompletedTask;

            owner._lockLastUsed[sessionId] = DateTimeOffset.UtcNow;
            try { gate.Release(); } catch { /* ignore */ }
            return ValueTask.CompletedTask;
        }
    }
}
