using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using OpenClaw.Core.Models;
using OpenClaw.Core.Observability;

namespace OpenClaw.Core.Features;

/// <summary>Validates and canonically binds a candidate to an operator-owned corpus manifest.</summary>
public static class HarnessCandidateValidator
{
    private const int MaximumScenarioIds = 512;
    private const int MaximumPredictions = 64;
    private const int MaximumSkillChars = 16_000;

    public static (HarnessCandidate? Candidate, HarnessCandidateValidationResult Result) Validate(
        HarnessCandidateRequest request,
        HarnessCandidateEvaluationSpec? spec)
    {
        var issues = new List<HarnessCandidateValidationIssue>();
        if (!HarnessSnapshotBuilder.IsWellFormedId(request.BaseSnapshotId))
            issues.Add(new("invalid_base_snapshot", "A valid harness snapshot ID is required."));

        var scenarioIds = ValidateSpec(request.EvaluationSpecId, spec, issues);
        ValidateEdits(request, issues);
        ValidateScenarios(request, scenarioIds, issues);

        if (issues.Count != 0)
            return (null, new HarnessCandidateValidationResult(issues));

        var canonical = request with
        {
            Edits = request.Edits.OrderBy(static edit => edit.Component, StringComparer.Ordinal)
                .Select(static edit => edit.Skill is { } skill
                    ? edit with { Skill = skill with { Markdown = NormalizeMarkdown(skill.Markdown) } }
                    : edit)
                .ToArray(),
            ExpectedTransitions = request.ExpectedTransitions.OrderBy(static item => item.ScenarioId, StringComparer.Ordinal).ToArray(),
            AtRiskScenarioIds = (request.AtRiskScenarioIds ?? []).Order(StringComparer.Ordinal).ToArray()
        };
        var canonicalSpec = spec! with { ScenarioIds = scenarioIds.Order(StringComparer.Ordinal).ToArray() };
        var candidate = new HarnessCandidate
        {
            Payload = canonical,
            PayloadDigest = Digest("openclaw-harness-candidate/v1", JsonSerializer.Serialize(canonical, CoreJsonContext.Default.HarnessCandidateRequest)),
            EvaluationSpecDigest = Digest("openclaw-harness-candidate-evaluation/v1", JsonSerializer.Serialize(canonicalSpec, CoreJsonContext.Default.HarnessCandidateEvaluationSpec)),
            EvaluatorVersion = canonicalSpec.EvaluatorVersion!
        };
        return (candidate, new HarnessCandidateValidationResult([]));
    }

    private static HashSet<string> ValidateSpec(string? id, HarnessCandidateEvaluationSpec? spec, List<HarnessCandidateValidationIssue> issues)
    {
        var scenarios = new HashSet<string>(StringComparer.Ordinal);
        if (spec is null || !IsIdentifier(id) || !string.Equals(id, spec.Id, StringComparison.Ordinal))
        {
            issues.Add(new("evaluation_spec_unavailable", "The candidate must name the configured evaluation spec."));
            return scenarios;
        }

        if (!string.Equals(spec.EvaluatorVersion, HarnessCandidateEvaluationSpec.SupportedEvaluatorVersion, StringComparison.Ordinal))
            issues.Add(new("evaluator_version_unsupported", "The configured evaluation spec uses an incompatible evaluator version."));
        if (!IsSha256(spec.CorpusSha256))
            issues.Add(new("evaluation_corpus_invalid", "The configured evaluation spec requires a SHA-256 corpus digest."));

        if (spec.ScenarioIds is not { Length: > 0 and <= MaximumScenarioIds } ||
            spec.ScenarioIds.Any(scenarioId => !IsIdentifier(scenarioId) || !scenarios.Add(scenarioId)))
        {
            issues.Add(new("evaluation_scenarios_invalid", "The configured evaluation spec must list unique, valid scenario IDs."));
        }
        return scenarios;
    }

    private static void ValidateEdits(HarnessCandidateRequest request, List<HarnessCandidateValidationIssue> issues)
    {
        if (request.Edits is not { Count: > 0 and <= 2 })
        {
            issues.Add(new("edit_count_invalid", "A candidate requires one edit or an explicit two-component intervention."));
            return;
        }

        if (request.IsMultiComponent != (request.Edits.Count > 1))
            issues.Add(new("multi_component_flag_mismatch", "Multiple edits require isMultiComponent and must affect different components."));

        var targets = new HashSet<string>(StringComparer.Ordinal);
        foreach (var edit in request.Edits)
        {
            if (edit is { ApplyMode: HarnessEvolutionApplyModes.SkillUpdate, Component: HarnessEvolutionComponents.Skills,
                    Skill: { } skill, Recall: null })
            {
                if (!IsSkillName(skill.Name) || string.IsNullOrWhiteSpace(skill.Markdown) ||
                    skill.Markdown.Length > MaximumSkillChars || skill.Markdown.Contains('\0'))
                {
                    issues.Add(new("invalid_skill_payload", "A skill edit requires a portable name and bounded Markdown."));
                }

                if (!targets.Add(HarnessEvolutionApplyModes.SkillUpdate))
                    issues.Add(new("duplicate_edit", "Only one managed skill edit is allowed in a candidate."));
            }
            else if (edit is { ApplyMode: HarnessEvolutionApplyModes.ConfigPatch, Skill: null, Recall: { } recall } &&
                     IsRecallComponent(edit.Component))
            {
                if ((recall.MaxNotes is null && recall.MaxChars is null) ||
                    recall.MaxNotes is < 1 or > 32 || recall.MaxChars is < 256 or > 100_000)
                {
                    issues.Add(new("recall_value_invalid", "Set MaxNotes to 1–32 or MaxChars to 256–100000."));
                }

                if (!targets.Add(HarnessEvolutionApplyModes.ConfigPatch))
                    issues.Add(new("duplicate_edit", "Only one recall configuration edit is allowed in a candidate."));
            }
            else
            {
                issues.Add(new("unsupported_edit", "Only text-only managed skills and the two recall limits are supported."));
            }
        }
    }

    private static void ValidateScenarios(HarnessCandidateRequest request, HashSet<string> scenarios, List<HarnessCandidateValidationIssue> issues)
    {
        if (request.ExpectedTransitions is not { Count: > 0 and <= MaximumPredictions } ||
            request.AtRiskScenarioIds is { Count: > MaximumPredictions })
        {
            issues.Add(new("predictions_invalid", "Provide one to 64 expected transitions and at most 64 at-risk scenarios."));
            return;
        }

        var expected = new HashSet<string>(StringComparer.Ordinal);
        foreach (var item in request.ExpectedTransitions)
        {
            if (item is null || !IsIdentifier(item.ScenarioId) || !scenarios.Contains(item.ScenarioId))
            {
                issues.Add(new("unknown_scenario", "An expected transition names a scenario outside the configured evaluation spec."));
                continue;
            }

            if (!expected.Add(item.ScenarioId))
                issues.Add(new("duplicate_prediction", "A scenario can have only one expected transition."));
            if (!IsOutcome(item.Baseline) || !IsOutcome(item.Candidate) || item.Baseline == item.Candidate)
                issues.Add(new("invalid_transition", "An expected transition must change between pass and fail."));
        }

        var atRisk = new HashSet<string>(StringComparer.Ordinal);
        foreach (var id in request.AtRiskScenarioIds ?? [])
        {
            if (!IsIdentifier(id) || !scenarios.Contains(id))
                issues.Add(new("unknown_scenario", "An at-risk scenario is outside the configured evaluation spec."));
            else if (!atRisk.Add(id))
                issues.Add(new("duplicate_at_risk_scenario", "Each at-risk scenario may be listed only once."));
        }
    }

    internal static bool HasTextOnlyFrontmatter(string markdown)
    {
        var lines = markdown.Split('\n');
        var end = Array.IndexOf(lines, "---", 1);
        if (lines[0] != "---" || end < 3)
            return false;

        var keys = new HashSet<string>(StringComparer.Ordinal);
        foreach (var line in lines.AsSpan(1, end - 1))
        {
            if (string.IsNullOrWhiteSpace(line))
                continue;
            var colon = line.IndexOf(':');
            if (colon < 1 || line[..colon] is not ("name" or "description") ||
                !keys.Add(line[..colon]) || string.IsNullOrWhiteSpace(line[(colon + 1)..]))
            {
                return false;
            }
        }
        return keys.Count == 2;
    }

    internal static bool ContainsResourceReference(string markdown)
    {
        var normalized = markdown.Replace('\\', '/');
        if (normalized.Contains("../", StringComparison.Ordinal) ||
            normalized.Contains("{baseDir}", StringComparison.OrdinalIgnoreCase) ||
            normalized.Contains("references/", StringComparison.OrdinalIgnoreCase) ||
            normalized.Contains("scripts/", StringComparison.OrdinalIgnoreCase) ||
            normalized.Contains("](", StringComparison.Ordinal) ||
            normalized.Contains("][", StringComparison.Ordinal) ||
            normalized.Contains("]:", StringComparison.Ordinal) ||
            normalized.Contains("<a ", StringComparison.OrdinalIgnoreCase) ||
            normalized.Contains("<img", StringComparison.OrdinalIgnoreCase) ||
            normalized.Contains("<script", StringComparison.OrdinalIgnoreCase) ||
            normalized.Contains("://", StringComparison.Ordinal))
            return true;

        return normalized.Split([' ', '\r', '\n', '\t', '"', '\'', '(', ')', '[', ']', '<', '>', '='],
                StringSplitOptions.RemoveEmptyEntries)
            .Any(static item =>
            {
                // Markdown code and emphasis marks must not hide a path prefix.
                var token = item.AsSpan().Trim("`*_");
                // A single word such as `/help` is a command; a path has another separator or an extension.
                return token.Length > 1 && token[0] == '/' && token[1..].TrimEnd(".,;:!?").ContainsAny('/', '.') ||
                    token.StartsWith("./", StringComparison.Ordinal) ||
                    token.StartsWith("www.", StringComparison.OrdinalIgnoreCase) ||
                    token.Length > 3 && char.IsAsciiLetter(token[0]) && token[1] == ':' && token[2] == '/';
            });
    }

    private static string NormalizeMarkdown(string value) => value.ReplaceLineEndings("\n");

    private static string Digest(string domain, string json) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(domain + "\n" + HarnessCanonicalJson.Canonicalize(json))));

    private static bool IsRecallComponent(string? component) =>
        component is HarnessEvolutionComponents.ContextBudget or HarnessEvolutionComponents.Retrieval or HarnessEvolutionComponents.Memory;

    private static bool IsOutcome(string? outcome) => outcome is HarnessCandidateScenarioOutcomes.Pass or HarnessCandidateScenarioOutcomes.Fail;

    private static bool IsSha256(string? value) =>
        value is { Length: 64 } && value.All(static c => c is >= '0' and <= '9' or >= 'a' and <= 'f');

    private static bool IsIdentifier(string? value) => value is { Length: > 0 and <= 128 } &&
        value.All(static c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.');

    private static bool IsSkillName(string? value) => value is { Length: > 0 and <= 64 } &&
        value[0] != '-' && value[^1] != '-' && value.All(static c => c is >= 'a' and <= 'z' or >= '0' and <= '9' or '-');
}
