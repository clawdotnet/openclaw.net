using System.Text.Json.Serialization;

namespace OpenClaw.Core.Models;

public static class HarnessSnapshotInputKinds
{
    public const string SystemPrompt = "system_prompt";
    public const string Skill = "skill";
    public const string Tool = "tool";
    public const string Hook = "hook";
    public const string Setting = "setting";
}

public static class HarnessSnapshotCoverage
{
    public const string Complete = "complete";
    public const string Incomplete = "incomplete";
}

public static class HarnessSnapshotRuntimes
{
    public const string Native = "native";
    public const string Maf = "maf";
}

public sealed class HarnessSnapshotInput
{
    public required string Kind { get; init; }
    public required string Name { get; init; }
    public required string ContentSha256 { get; init; }

    /// <summary>Number of UTF-16 code units in the source text.</summary>
    public int ContentLength { get; init; }
}

public sealed class HarnessSnapshot
{
    internal const int CurrentSchemaVersion = 1;

    [JsonRequired]
    public int SchemaVersion { get; init; } = CurrentSchemaVersion;

    public required string Id { get; init; }
    public required string Runtime { get; init; }
    public string Coverage { get; init; } = HarnessSnapshotCoverage.Complete;
    public IReadOnlyList<HarnessSnapshotInput> Inputs { get; init; } = [];
    public IReadOnlyList<string> MissingInputs { get; init; } = [];
    public DateTimeOffset CreatedAtUtc { get; init; }
}

public static class HarnessTurnAttributionStatuses
{
    public const string Stable = "stable";
    public const string Mixed = "mixed";
    public const string Incomplete = "incomplete";
}

/// <summary>Terminal record of the harness definition observed during execution.</summary>
public sealed record HarnessTurnAttribution
{
    public required string TurnId { get; init; }
    public string? ParentTurnId { get; init; }
    public string? ResumeCheckpointId { get; init; }
    public bool ResumedFromMetaCheckpoint { get; init; }
    public string? HarnessSnapshotId { get; init; }
    public required string Kind { get; init; }
    public required string Status { get; init; }
    public HarnessEvidenceCounts? Evidence { get; init; }
    public DateTimeOffset CompletedAtUtc { get; init; }
}
