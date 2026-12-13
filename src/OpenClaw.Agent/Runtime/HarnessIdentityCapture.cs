using System.Diagnostics;
using System.Reflection;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using OpenClaw.Core.Abstractions;
using OpenClaw.Core.Models;
using OpenClaw.Core.Observability;

namespace OpenClaw.Agent;

/// <summary>Tracks the observed definition across the runtime's live catalog changes.</summary>
internal sealed class HarnessIdentityCapture(IHarnessSnapshotSink sink, ILogger? logger, bool captureEvidence = false)
{
    private static readonly AsyncLocal<ParentTurn?> Parent = new();

    private readonly object _gate = new();
    private Generation _generation = new(null);

    public string? CurrentSnapshotId => Volatile.Read(ref _generation).SnapshotId;

    public void Update(Action mutate, Func<HarnessSnapshot> capture)
    {
        lock (_gate)
        {
            // Publish an incomplete generation before exposing any new prompt, catalog or adapter state.
            Volatile.Write(ref _generation, new Generation(null));
            try
            {
                mutate();
            }
            catch (Exception ex) when (ex is not OutOfMemoryException and not StackOverflowException)
            {
                // A failed reload may already have changed part of the catalog. Do not attribute it to the old definition.
                logger?.LogWarning(ex, "Harness definition reload failed. Attribution is incomplete until a later successful capture.");
                throw;
            }
            try
            {
                var snapshot = capture();
                sink.Publish(snapshot);
                Volatile.Write(ref _generation, new Generation(snapshot.Id));
            }
            catch (Exception ex) when (ex is not OutOfMemoryException and not StackOverflowException)
            {
                logger?.LogWarning(ex, "Harness definition capture or publication failed. Attribution is incomplete until a later successful capture.");
            }
        }
    }

    public Generation ObserveGeneration() => Volatile.Read(ref _generation);

    public Turn Begin(Session session, string kind, CancellationToken ct, TurnContext? parentContext = null, Generation? observedGeneration = null)
    {
        var parent = Parent.Value;
        parentContext ??= parent is not null && ReferenceEquals(parent.Session, session) ? parent.Context : null;
        parentContext?.RecordHarnessChild();
        return new Turn(this, session, kind, observedGeneration ?? ObserveGeneration(), parentContext?.HarnessTurnId, ct, captureEvidence);
    }

    public static IDisposable? LinkChildWork(Session session, TurnContext context)
    {
        if (context.HarnessTurnId is null)
            return null;

        var prior = Parent.Value;
        Parent.Value = new ParentTurn(session, context);
        return new RestoreParent(prior);
    }

    public static string? ResolveVersion(Type runtimeType)
        => runtimeType.Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;

    public static string SerializeHistoryForModel(List<ChatTurn> history)
    {
        if (!history.Any(static turn => turn.HarnessTurnId is not null || turn.HarnessSnapshotId is not null ||
            turn.ToolCalls?.Any(static call => call.HarnessInvocationId is not null ||
                call.HarnessTurnId is not null || call.HarnessSnapshotId is not null || call.HarnessAuditOrdinal is not null) == true))
        {
            return JsonSerializer.Serialize(history, CoreJsonContext.Default.ListChatTurn);
        }

        var safe = history.Select(static turn => turn with
        {
            HarnessTurnId = null,
            HarnessSnapshotId = null,
            ToolCalls = turn.ToolCalls?.Select(static call => call with
            {
                HarnessInvocationId = null,
                HarnessAuditOrdinal = null,
                HarnessTurnId = null,
                HarnessSnapshotId = null
            }).ToList()
        }).ToList();
        return JsonSerializer.Serialize(safe, CoreJsonContext.Default.ListChatTurn);
    }

    // Reference identity distinguishes different publications, including A -> B -> A.
    internal sealed record Generation(string? SnapshotId);

    private sealed record ParentTurn(Session Session, TurnContext Context);

    private sealed class RestoreParent(ParentTurn? prior) : IDisposable
    {
        public void Dispose() => Parent.Value = prior;
    }

    internal sealed class Turn(
        HarnessIdentityCapture capture, Session session, string kind, Generation start, string? parentTurnId,
        CancellationToken ct, bool captureEvidence) : IDisposable
    {
        private readonly long _startedAt = captureEvidence ? Stopwatch.GetTimestamp() : 0;
        private int _completed;
        private TurnContext? _context;
        public bool CaptureEvidence => captureEvidence;
        public void AttachContext(TurnContext context) => _context = context;

        public string Id { get; } = Guid.NewGuid().ToString("N");
        public string? SnapshotId => start.SnapshotId;
        public string? ResumeCheckpointId { get; set; }
        public bool ResumedFromMetaCheckpoint { get; set; }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _completed, 1) != 0)
                return;

            var status = start.SnapshotId is null
                ? HarnessTurnAttributionStatuses.Incomplete
                : ReferenceEquals(start, Volatile.Read(ref capture._generation))
                    ? HarnessTurnAttributionStatuses.Stable
                    : HarnessTurnAttributionStatuses.Mixed;

            var elapsed = captureEvidence ? Stopwatch.GetElapsedTime(_startedAt) : TimeSpan.Zero;
            session.RecordHarnessTurnAttribution(new HarnessTurnAttribution
            {
                TurnId = Id,
                ParentTurnId = parentTurnId,
                HarnessSnapshotId = SnapshotId,
                Kind = kind,
                ResumeCheckpointId = ResumeCheckpointId,
                ResumedFromMetaCheckpoint = ResumedFromMetaCheckpoint,
                Status = status,
                Evidence = captureEvidence
                    ? _context?.GetHarnessEvidence(elapsed, ct.IsCancellationRequested) ?? new HarnessEvidenceCounts
                    {
                        ElapsedMs = elapsed.TotalMilliseconds,
                        CancellationObserved = ct.IsCancellationRequested
                    }
                    : null,
                CompletedAtUtc = DateTimeOffset.UtcNow
            });
        }
    }
}
