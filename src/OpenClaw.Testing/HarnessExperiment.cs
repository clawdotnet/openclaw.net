using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Logging.Abstractions;
using OpenClaw.Agent;
using OpenClaw.Core.Features;
using OpenClaw.Core.Models;
using OpenClaw.Core.Observability;
using OpenClaw.Core.Skills;

namespace OpenClaw.Testing;

public sealed record HarnessBaseline(HarnessSnapshot Snapshot, MemoryRecallConfig Recall, HarnessCandidateSkill? Skill = null);

public sealed record HarnessEvaluationBudget(int MaxRequests, int MaxTokens, int TimeoutSeconds, int MaxConcurrency);

public sealed record HarnessEvaluationModel(string Name, int MaxOutputTokens, decimal InputUsdPerMillion, decimal OutputUsdPerMillion);

public sealed record HarnessEvaluationSpec(string Id, HarnessEvaluationBudget Budget,
    HarnessEvaluationScenario[] Scenarios, HarnessEvaluationModel? LiveModel = null);

public sealed record HarnessEvaluationScenario(string Id, string Track, HarnessFixture Input,
    JsonElement? ExpectedAnswer = null, string[]? ExpectedRetrieval = null, Dictionary<string, string>? ExpectedNotes = null,
    RecallTask? RecallTask = null, RecoveryTask? Recovery = null);

/// <summary>Only the input crosses the runtime boundary. Notes are in retrieval rank order.</summary>
public sealed record HarnessFixture(string Prompt, HarnessNote[] Notes, string? SkillName = null,
    TrajectoryReplayFixture? Replay = null);

public sealed record HarnessNote(string Key, string Content);

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow, AllowDuplicateProperties = false,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(HarnessBaseline))]
[JsonSerializable(typeof(RetentionReport))]
[JsonSerializable(typeof(HarnessEvaluationBudget))]
[JsonSerializable(typeof(HarnessEvaluationSpec))]
[JsonSerializable(typeof(HarnessEvaluationModel))]
[JsonSerializable(typeof(string[]))]
[JsonSerializable(typeof(string))]
public partial class HarnessExperimentJsonContext : JsonSerializerContext;

public sealed record HarnessExperiment(HarnessBaseline Baseline, LearningProposal Proposal, HarnessEvaluationSpec Spec)
{
    public static HarnessCandidateEvaluationSpec Manifest(HarnessEvaluationSpec spec)
    {
        if (!ValidId(spec.Id) || spec.Scenarios is not { Length: > 0 and <= 128 } ||
            spec.Budget is not { MaxRequests: > 0 and <= 4096, MaxTokens: > 0, TimeoutSeconds: > 0 and <= 3600, MaxConcurrency: 1 } ||
            spec.LiveModel is { } model && (!ValidId(model.Name) || model.MaxOutputTokens is < 1 or > 32768 ||
                model.InputUsdPerMillion is < 0 or > 1000000 || model.OutputUsdPerMillion is < 0 or > 1000000))
            throw new InvalidDataException("Invalid evaluation spec, model or budget.");

        var ids = new HashSet<string>(StringComparer.Ordinal);
        foreach (var scenario in spec.Scenarios)
        {
            if (scenario is not { Input: { Prompt.Length: > 0 and <= 32000, Notes.Length: <= 128 } input } ||
                !ValidId(scenario.Id) || !ids.Add(scenario.Id) || scenario.Track is not ("fresh" or "invariant" or "replay") ||
                (scenario.Track == "replay") != (input.Replay is not null) || MediaMarkerProtocol.Extract(input.Prompt).Markers.Count != 0 ||
                input.Notes.Any(note => note is null || note.Content is not { Length: <= 32000 } ||
                    (scenario.RecallTask is null ? !ValidId(note.Key) : !RecallProtocol.ValidKey(note.Key))) ||
                input.Notes.DistinctBy(note => note.Key).Count() != input.Notes.Length ||
                input.SkillName is not null && (!ValidId(input.SkillName) || scenario.Track != "fresh") ||
                scenario.Track == "replay" && (scenario.ExpectedAnswer is not null || scenario.ExpectedNotes is not null || scenario.ExpectedRetrieval is not null))
                throw new InvalidDataException("Invalid scenario, fixture, or track.");
            if (scenario.Recovery is not null)
                RecoveryEvaluation.Validate(scenario);
            if (scenario.RecallTask is not null)
                RecallProtocol.Validate(scenario);
            if (input.Replay is not null)
            {
                using var replay = new TrajectoryReplay(input.Replay);
            }
        }

        if (spec.Scenarios.Any(s => s.Recovery is not null) &&
            (spec.LiveModel is null || spec.Scenarios.Any(s => s.Recovery is null)))
            throw new InvalidDataException("Recovery requires an explicit model and a dedicated recovery corpus.");

        return new()
        {
            Id = spec.Id,
            EvaluatorVersion = HarnessCandidateEvaluationSpec.SupportedEvaluatorVersion,
            ScenarioIds = ids.Order(StringComparer.Ordinal).ToArray(),
            CorpusSha256 = Digest("corpus", HarnessCanonicalJson.Canonicalize(
                JsonSerializer.Serialize(spec, HarnessExperimentJsonContext.Default.HarnessEvaluationSpec)))
        };
    }

    internal (HarnessCandidate Candidate, HarnessCandidateEvaluationSpec Manifest, Arm Control, Arm Variant) Resolve()
    {
        var manifest = Manifest(Spec);
        if (Proposal.Kind != LearningProposalKind.HarnessChange || !ValidId(Proposal.Id) ||
            Proposal.HarnessEvolution?.Candidate is not { Payload: not null } stored ||
            HarnessCandidateValidator.Validate(stored.Payload, manifest).Candidate is not { } candidate ||
            stored.PayloadDigest != candidate.PayloadDigest || stored.EvaluationSpecDigest != candidate.EvaluationSpecDigest ||
            stored.EvaluatorVersion != candidate.EvaluatorVersion)
            throw new InvalidDataException("Proposal or evaluator binding mismatch.");

        if (Baseline is not { Snapshot: { Runtime: HarnessSnapshotRuntimes.Native } snapshot, Recall: { } recall } ||
            !HarnessSnapshotBuilder.VerifyId(snapshot) || snapshot.Id != candidate.Payload.BaseSnapshotId ||
            !Matches(snapshot, HarnessSnapshotInputKinds.Setting, "memory.recall", HarnessCanonicalJson.Canonicalize(
                JsonSerializer.Serialize(recall, CoreJsonContext.Default.MemoryRecallConfig))))
            throw new InvalidDataException("Unverified baseline snapshot or recall settings.");

        var skill = Baseline.Skill is null ? null : Preview(Baseline.Skill, baseline: true);
        if (skill is not null && !Matches(snapshot, HarnessSnapshotInputKinds.Skill, skill.Name, skill.Instructions))
            throw new InvalidDataException("Baseline skill does not match snapshot.");

        var control = new Arm(recall, skill);
        var variant = control;
        foreach (var edit in candidate.Payload.Edits)
        {
            if (edit.Recall is { } patch)
            {
                if (!recall.Enabled || (patch.MaxChars is null || patch.MaxChars == Math.Clamp(recall.MaxChars, 256, 100000)) &&
                    (patch.MaxNotes is null || patch.MaxNotes == Math.Clamp(recall.MaxNotes, 1, 32)))
                    throw new InvalidDataException("Recall edit has no effect.");
                variant = variant with { Recall = new MemoryRecallConfig
                {
                    Enabled = true, MaxNotes = patch.MaxNotes ?? recall.MaxNotes, MaxChars = patch.MaxChars ?? recall.MaxChars
                } };
            }
            if (edit.Skill is { } update)
            {
                var next = Preview(update);
                if (skill is null ? snapshot.Inputs.Any(i => i.Kind == HarnessSnapshotInputKinds.Skill &&
                        string.Equals(i.Name, next.Name, StringComparison.OrdinalIgnoreCase)) :
                    skill.Name != next.Name || skill.Instructions == next.Instructions && skill.Description == next.Description)
                    throw new InvalidDataException("Missing, unrelated or unchanged baseline skill.");
                variant = variant with { Skill = next };
            }
        }

        return (candidate, manifest, control, variant);
    }

    internal string EnvironmentDigest() => Digest("native-fixture", HarnessIdentityCapture.ResolveVersion(typeof(AgentRuntime)) +
        "\n" + HarnessCanonicalJson.Canonicalize(JsonSerializer.Serialize(Baseline, HarnessExperimentJsonContext.Default.HarnessBaseline)));

    internal static string Digest(string domain, string text) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes($"openclaw-comparison-{domain}/v1\n{text}")));

    private static bool ValidId(string? id) => id is { Length: > 0 and <= 128 } &&
        id.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-' or '.');

    internal static bool Matches(HarnessSnapshot snapshot, string kind, string name, string text) =>
        snapshot.Inputs.Any(i => i.Kind == kind && i.Name == name && i.ContentLength == text.Length &&
            i.ContentSha256 == Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text))));

    private static SkillDefinition Preview(HarnessCandidateSkill skill, bool baseline = false)
    {
        if (!ValidId(skill.Name) || skill.Markdown is not { Length: > 0 and <= 64000 } ||
            !HarnessCandidateValidator.HasTextOnlyFrontmatter(skill.Markdown.ReplaceLineEndings("\n")) ||
            skill.Markdown.Contains("{baseDir}", StringComparison.Ordinal) ||
            !baseline && HarnessCandidateValidator.ContainsResourceReference(skill.Markdown) ||
            SkillLoader.PreviewTextManagedSkill(skill.Markdown, "fixture", new SkillsConfig(), NullLogger.Instance) is not { } preview ||
            preview.Name != skill.Name || string.IsNullOrWhiteSpace(preview.Instructions) || preview.Kind == SkillKind.Meta ||
            preview.DisableModelInvocation)
            throw new InvalidDataException("Invalid text skill.");
        return preview;
    }

    internal sealed record Arm(MemoryRecallConfig Recall, SkillDefinition? Skill);
}
