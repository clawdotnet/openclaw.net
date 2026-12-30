namespace OpenClaw.Core.Models;

public sealed record HarnessAnalysisRequest(string SessionId, string[] RunIds, string ScenarioId);

public sealed record HarnessLessonSource(string RunId, string TraceSha256, bool Supporting, bool Contrary);

/// <summary>Operator evidence. Only the cue and fixed guidance are visible to the model.</summary>
public sealed record HarnessLesson(
    string Cue, string Lesson, string Applicability, string RuleVersion, string BaseSnapshotId,
    string EvaluatorVersion, string ScenarioId, DateTimeOffset ExpiresAtUtc, string Revalidation,
    HarnessLessonSource[] Sources, string[] SupportingExperimentIds, string[] ContraryExperimentIds)
{
    private readonly HarnessLessonExperiment[] _experiments = [];

    /// <summary>Lessons saved before this property existed are read back with null here.</summary>
    public HarnessLessonExperiment[] Experiments { get => _experiments; init => _experiments = value ?? []; }
}
