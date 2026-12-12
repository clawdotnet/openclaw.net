using OpenClaw.Core.Models;

namespace OpenClaw.Core.Abstractions;

/// <summary>Accepts captured definitions for asynchronous persistence.</summary>
public interface IHarnessSnapshotSink
{
    void Publish(HarnessSnapshot snapshot);
}
