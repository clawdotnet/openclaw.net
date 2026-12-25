using System.Text.Json;
using System.Collections.Concurrent;
using OpenClaw.Gateway.Models;

namespace OpenClaw.Gateway;

public sealed class MetaInvocationStore : IHostedService, IDisposable
{
    private readonly string _path;
    private readonly string _lockPath;
    private readonly int _retentionDays;
    private readonly ConcurrentDictionary<Guid, FileStream> _activeLeases = new();
    private readonly ConcurrentDictionary<(string Caller, string Key), AdmissionLease> _admissions = new();

    public MetaInvocationStore(string storagePath, int retentionDays)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(storagePath);
        if (retentionDays < 1)
            throw new ArgumentOutOfRangeException(nameof(retentionDays), "Retention must be at least one day.");

        _path = Path.GetFullPath(Path.Combine(storagePath, "meta-invocations.json"));
        _lockPath = _path + ".lock";
        _retentionDays = retentionDays;
    }

    public async Task StartAsync(CancellationToken cancellationToken)
        => await MarkInterruptedInvocationsUncertainAsync(cancellationToken);

    public Task StopAsync(CancellationToken cancellationToken)
    {
        _ = cancellationToken;
        return Task.CompletedTask;
    }

    internal async ValueTask<IDisposable> AcquireAdmissionAsync(string callerId, string key, CancellationToken ct)
    {
        var identity = (callerId, key);
        var lease = new AdmissionLease(this, identity);
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            var current = _admissions.GetOrAdd(identity, lease);
            if (current == lease)
                return lease;
            await current.Released.Task.WaitAsync(ct);
        }
    }

    private sealed class AdmissionLease(MetaInvocationStore store, (string Caller, string Key) key) : IDisposable
    {
        public TaskCompletionSource Released { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public void Dispose()
        {
            if (store._admissions.TryRemove(new KeyValuePair<(string, string), AdmissionLease>(key, this)))
                Released.TrySetResult();
        }
    }

    public async Task<MetaInvocationClaim> BeginOrGetAsync(
        string callerId, string idempotencyKey, string requestHash, CancellationToken cancellationToken)
        => (await FindOrClaimAsync(callerId, idempotencyKey, requestHash, create: true, cancellationToken))!;

    internal Task<MetaInvocationClaim?> FindAsync(
        string callerId, string idempotencyKey, string requestHash, CancellationToken cancellationToken)
        => FindOrClaimAsync(callerId, idempotencyKey, requestHash, create: false, cancellationToken);

    private async Task<MetaInvocationClaim?> FindOrClaimAsync(
        string callerId, string idempotencyKey, string requestHash, bool create, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(callerId);
        ArgumentException.ThrowIfNullOrWhiteSpace(idempotencyKey);
        ArgumentException.ThrowIfNullOrWhiteSpace(requestHash);

        using var handle = await AcquireLockAsync(cancellationToken);
        var records = await LoadAsync(cancellationToken);
        var cutoff = DateTimeOffset.UtcNow.AddDays(-_retentionDays);
        var removed = records.RemoveAll(record =>
            record.Status != MetaInvocationStatus.Running && record.CreatedAtUtc <= cutoff) > 0;

        var existingIndex = records.FindIndex(record =>
            string.Equals(record.CallerId, callerId, StringComparison.Ordinal) &&
            string.Equals(record.IdempotencyKey, idempotencyKey, StringComparison.Ordinal));
        if (removed && (!create || existingIndex >= 0))
            await SaveAsync(records, cancellationToken);

        if (existingIndex >= 0)
        {
            var existing = records[existingIndex];
            var kind = string.Equals(existing.RequestHash, requestHash, StringComparison.Ordinal)
                ? MetaInvocationClaimKind.Existing
                : MetaInvocationClaimKind.Conflict;
            return new MetaInvocationClaim(kind, existing);
        }

        if (!create)
            return null;

        var record = new MetaInvocationRecord(
            callerId,
            idempotencyKey,
            requestHash,
            Guid.NewGuid(),
            MetaInvocationStatus.Running,
            Result: null,
            Error: null,
            DateTimeOffset.UtcNow);
        var lease = TryAcquireInvocationLease(record.InvocationId)
            ?? throw new IOException("Unable to acquire the meta invocation lease.");
        if (!_activeLeases.TryAdd(record.InvocationId, lease))
        {
            lease.Dispose();
            throw new InvalidOperationException("Meta invocation lease is already active in this process.");
        }

        try
        {
            records.Add(record);
            await SaveAsync(records, cancellationToken);
        }
        catch
        {
            ReleaseInvocationLease(record.InvocationId);
            throw;
        }

        return new MetaInvocationClaim(MetaInvocationClaimKind.Started, record);
    }

    public async Task CompleteAsync(
        string callerId,
        string idempotencyKey,
        string result,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(result);

        using var handle = await AcquireLockAsync(cancellationToken);
        var records = await LoadAsync(cancellationToken);
        var index = FindRecordIndex(records, callerId, idempotencyKey);
        if (index < 0)
            throw new InvalidOperationException("Meta invocation claim was not found.");

        var current = records[index];
        if (current.Status == MetaInvocationStatus.Completed && current.Result == result)
            return;
        if (current.Status != MetaInvocationStatus.Running)
            throw new InvalidOperationException("Only a running meta invocation can be completed.");

        records[index] = current with { Status = MetaInvocationStatus.Completed, Result = result, Error = null };
        await SaveAsync(records, cancellationToken);
        ReleaseInvocationLease(current.InvocationId);
    }

    public async Task MarkUncertainAsync(
        string callerId,
        string idempotencyKey,
        string error,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(error);

        using var handle = await AcquireLockAsync(cancellationToken);
        var records = await LoadAsync(cancellationToken);
        var index = FindRecordIndex(records, callerId, idempotencyKey);
        if (index < 0)
            throw new InvalidOperationException("Meta invocation claim was not found.");

        var current = records[index];
        if (current.Status == MetaInvocationStatus.Uncertain && current.Error == error)
            return;
        if (current.Status != MetaInvocationStatus.Running)
            throw new InvalidOperationException("Only a running meta invocation can be marked uncertain.");

        records[index] = current with { Status = MetaInvocationStatus.Uncertain, Error = error };
        await SaveAsync(records, cancellationToken);
        ReleaseInvocationLease(current.InvocationId);
    }

    public async Task MarkInterruptedInvocationsUncertainAsync(CancellationToken cancellationToken)
    {
        using var handle = await AcquireLockAsync(cancellationToken);
        var records = await LoadAsync(cancellationToken);
        var changed = false;
        for (var index = 0; index < records.Count; index++)
        {
            var record = records[index];
            if (record.Status != MetaInvocationStatus.Running || _activeLeases.ContainsKey(record.InvocationId))
                continue;

            var lease = TryAcquireInvocationLease(record.InvocationId);
            if (lease is null)
                continue;

            using (lease)
            {
                records[index] = record with
                {
                    Status = MetaInvocationStatus.Uncertain,
                    Error = "Invocation was interrupted before a terminal result was persisted."
                };
                changed = true;
            }
        }

        if (changed)
            await SaveAsync(records, cancellationToken);
    }

    private async Task<FileStream> AcquireLockAsync(CancellationToken cancellationToken)
    {
        var directory = Path.GetDirectoryName(_path)!;
        Directory.CreateDirectory(directory);

        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                return new FileStream(_lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            }
            catch (IOException ex) when (IsLockContention(ex))
            {
                // Deliberately not extended to UnauthorizedAccessException the way
                // TryAcquireInvocationLease is: this ledger lock is opened without DeleteOnClose, so
                // contention always arrives as a sharing violation, while access-denied here would
                // mean a real permission problem—and retrying that forever would hang every caller.
                await Task.Delay(50, cancellationToken);
            }
        }
    }

    private FileStream? TryAcquireInvocationLease(Guid invocationId)
    {
        var leasePath = Path.Combine(Path.GetDirectoryName(_path)!, $"meta-invocation-{invocationId:N}.lease");
        var options = new FileStreamOptions
        {
            Mode = FileMode.OpenOrCreate,
            Access = FileAccess.ReadWrite,
            Share = FileShare.None,
            Options = FileOptions.DeleteOnClose
        };
        if (!OperatingSystem.IsWindows())
            options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;

        try
        {
            return new FileStream(leasePath, options);
        }
        catch (IOException ex) when (IsLockContention(ex))
        {
            return null;
        }
        catch (UnauthorizedAccessException) when (OperatingSystem.IsWindows())
        {
            // On Windows a lease that another handle already owns is not reported as a sharing
            // violation: because the owner opened it with FileOptions.DeleteOnClose, the name is
            // delete-pending, so any second open by name fails with ERROR_ACCESS_DENIED (5) and
            // surfaces as UnauthorizedAccessException — which does not derive from IOException and
            // therefore slips past the filter above. Linux maps the same flock conflict to
            // IOException, which is why this only ever failed on Windows.
            //
            // Treating it as "held elsewhere" is both correct and fail-safe: the only way to reach
            // this line is after successfully opening the ledger lock in the same directory, so the
            // directory is writable and access-denied here means the lease itself is spoken for.
            // Returning null makes the sweep leave the invocation Running rather than declare a live
            // run Uncertain.
            return null;
        }
    }

    private static bool IsLockContention(IOException exception)
        => (exception.HResult & 0xffff) is 11 or 32 or 33 or 35;

    private void ReleaseInvocationLease(Guid invocationId)
    {
        if (_activeLeases.TryRemove(invocationId, out var lease))
            lease.Dispose();
    }

    private async Task<List<MetaInvocationRecord>> LoadAsync(CancellationToken cancellationToken)
    {
        if (!File.Exists(_path))
            return [];

        var json = await File.ReadAllTextAsync(_path, cancellationToken);
        var records = JsonSerializer.Deserialize(json, MetaInvocationJsonContext.Default.ListMetaInvocationRecord)
            ?? throw new InvalidDataException("Invalid meta invocation ledger.");
        if (records.Any(record => record is null ||
            string.IsNullOrWhiteSpace(record.CallerId) ||
            string.IsNullOrWhiteSpace(record.IdempotencyKey) ||
            string.IsNullOrWhiteSpace(record.RequestHash) ||
            record.InvocationId == Guid.Empty ||
            !Enum.IsDefined(record.Status) ||
            (record.Status == MetaInvocationStatus.Completed && record.Result is null)) ||
            records.Select(record => (record.CallerId, record.IdempotencyKey)).Distinct().Count() != records.Count)
        {
            throw new InvalidDataException("Invalid meta invocation ledger records.");
        }

        return records;
    }

    private async Task SaveAsync(List<MetaInvocationRecord> records, CancellationToken cancellationToken)
    {
        var temporaryPath = _path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            var options = new FileStreamOptions
            {
                Mode = FileMode.CreateNew,
                Access = FileAccess.Write,
                Share = FileShare.None
            };
            if (!OperatingSystem.IsWindows())
                options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;

            await using (var stream = new FileStream(temporaryPath, options))
            {
                await JsonSerializer.SerializeAsync(
                    stream,
                    records,
                    MetaInvocationJsonContext.Default.ListMetaInvocationRecord,
                    cancellationToken);
                await stream.FlushAsync(cancellationToken);
                stream.Flush(flushToDisk: true);
            }

            File.Move(temporaryPath, _path, overwrite: true);
        }
        finally
        {
            if (File.Exists(temporaryPath))
                File.Delete(temporaryPath);
        }
    }

    private static int FindRecordIndex(List<MetaInvocationRecord> records, string callerId, string idempotencyKey)
        => records.FindIndex(record =>
            string.Equals(record.CallerId, callerId, StringComparison.Ordinal) &&
            string.Equals(record.IdempotencyKey, idempotencyKey, StringComparison.Ordinal));

    public void Dispose()
    {
        foreach (var invocationId in _activeLeases.Keys)
            ReleaseInvocationLease(invocationId);
    }
}