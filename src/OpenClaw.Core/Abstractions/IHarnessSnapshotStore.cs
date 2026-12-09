using OpenClaw.Core.Models;

namespace OpenClaw.Core.Abstractions;

public enum HarnessSnapshotSaveResult
{
    Saved,
    AlreadyPresent,
    StoreFull
}

/// <summary>
/// Stores harness identity manifests. The ID does not authenticate creation time or source lengths;
/// these are descriptive hints, not evidence for retention or audit attribution.
/// </summary>
public interface IHarnessSnapshotStore
{
    ValueTask<HarnessSnapshotSaveResult> SaveAsync(HarnessSnapshot snapshot, CancellationToken ct);
    ValueTask<HarnessSnapshot?> GetAsync(string id, CancellationToken ct);

    /// <summary>Lists IDs whose manifests pass the store's read validation at enumeration time.</summary>
    ValueTask<IReadOnlyList<string>> ListIdsAsync(CancellationToken ct);
}
