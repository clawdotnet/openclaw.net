using OpenClaw.Core.Models;

namespace OpenClaw.Core.Abstractions;

public enum HarnessSnapshotSaveResult
{
    Saved,
    AlreadyPresent,
    StoreFull
}

public interface IHarnessSnapshotStore
{
    ValueTask<HarnessSnapshotSaveResult> SaveAsync(HarnessSnapshot snapshot, CancellationToken ct);
    ValueTask<HarnessSnapshot?> GetAsync(string id, CancellationToken ct);
    ValueTask<IReadOnlyList<string>> ListIdsAsync(CancellationToken ct);
}
