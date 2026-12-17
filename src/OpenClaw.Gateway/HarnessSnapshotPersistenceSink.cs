using System.Threading.Channels;
using OpenClaw.Core.Abstractions;
using OpenClaw.Core.Models;

namespace OpenClaw.Gateway;

internal sealed class HarnessSnapshotPersistenceSink(
    IHarnessSnapshotStore store,
    ILogger<HarnessSnapshotPersistenceSink> logger) : BackgroundService, IHarnessSnapshotSink
{
    internal const int QueueCapacity = 64;
    private const int RecentIdCapacity = 128;

    private readonly Channel<HarnessSnapshot> _queue = Channel.CreateBounded<HarnessSnapshot>(
        new BoundedChannelOptions(QueueCapacity) { SingleReader = true });
    private readonly object _gate = new();
    private readonly HashSet<string> _pending = new(StringComparer.Ordinal);
    private readonly RecentIds _saved = new();
    private readonly RecentIds _warned = new();

    public void Publish(HarnessSnapshot snapshot)
    {
        bool warn;
        lock (_gate)
        {
            if (_saved.Contains(snapshot.Id) || !_pending.Add(snapshot.Id))
                return;

            if (_queue.Writer.TryWrite(snapshot))
                return;

            _pending.Remove(snapshot.Id);
            warn = _warned.Remember(snapshot.Id);
        }

        if (warn)
            logger.LogWarning("Harness snapshot {SnapshotId} could not be queued because the writer is full or stopped.", snapshot.Id);
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await foreach (var snapshot in _queue.Reader.ReadAllAsync(stoppingToken))
        {
            string? failure = null;
            try
            {
                if (await store.SaveAsync(snapshot, stoppingToken) == HarnessSnapshotSaveResult.StoreFull)
                    failure = "store full";
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex) when (ex is not OutOfMemoryException and not StackOverflowException)
            {
                // Exception messages can contain private filesystem paths.
                failure = ex.GetType().Name;
            }

            bool warn;
            lock (_gate)
            {
                _pending.Remove(snapshot.Id);
                if (failure is null)
                    _saved.Remember(snapshot.Id);
                warn = failure is not null && _warned.Remember(snapshot.Id);
            }

            if (warn)
                logger.LogWarning("Harness snapshot {SnapshotId} could not be saved ({Failure}).", snapshot.Id, failure);
        }
    }

    public override async Task StopAsync(CancellationToken cancellationToken)
    {
        _queue.Writer.TryComplete();
        try
        {
            if (ExecuteTask is { } worker)
                await worker.WaitAsync(cancellationToken);
        }
        finally
        {
            await base.StopAsync(cancellationToken);
        }
    }

    private sealed class RecentIds
    {
        private readonly HashSet<string> _ids = new(StringComparer.Ordinal);
        private readonly Queue<string> _order = new();

        public bool Contains(string id) => _ids.Contains(id);

        public bool Remember(string id)
        {
            if (!_ids.Add(id))
                return false;

            _order.Enqueue(id);
            if (_order.Count > RecentIdCapacity)
                _ids.Remove(_order.Dequeue());
            return true;
        }
    }
}
