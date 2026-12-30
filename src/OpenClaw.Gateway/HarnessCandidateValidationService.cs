using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using OpenClaw.Agent;
using OpenClaw.Core.Abstractions;
using OpenClaw.Core.Features;
using OpenClaw.Core.Models;
using OpenClaw.Core.Observability;
using OpenClaw.Core.Security;
using OpenClaw.Core.Skills;

namespace OpenClaw.Gateway;

internal sealed class HarnessCandidateValidationService(
    GatewayConfig config,
    IMemoryStore memory,
    IHarnessSnapshotStore? snapshots = null,
    IRedactionPipeline? redaction = null)
{
    private const int MaximumExistingSkillChars = 64_000;
    private static readonly HashSet<string> ProtectedSkillNames = new(StringComparer.Ordinal)
    {
        "agents", "soul", "identity", "memory",
        "con", "prn", "aux", "nul",
        "com1", "com2", "com3", "com4", "com5", "com6", "com7", "com8", "com9",
        "lpt1", "lpt2", "lpt3", "lpt4", "lpt5", "lpt6", "lpt7", "lpt8", "lpt9"
    };
    private static readonly BaselineSecretRedactor BaselineRedaction = new();

    public async ValueTask<(HarnessCandidate? Candidate, HarnessCandidateValidationResult Result)> ValidateAsync(
        HarnessCandidateRequest request, IAgentRuntime runtime, CancellationToken ct)
    {
        var structural = HarnessCandidateValidator.Validate(request, config.Learning.HarnessCandidateEvaluation);
        if (structural.Candidate is not { } candidate)
            return structural;

        if (!string.Equals(candidate.Payload.BaseSnapshotId, runtime.CurrentHarnessSnapshotId, StringComparison.Ordinal))
            return Reject("stale_base_snapshot", "The candidate base must be the active harness snapshot.");

        var snapshot = await LoadSnapshotAsync(candidate.Payload.BaseSnapshotId!, ct);
        if (snapshot is null)
            return Reject("base_snapshot_unavailable", "The active harness snapshot could not be verified in the private store.");

        var issues = new List<HarnessCandidateValidationIssue>();
        foreach (var edit in candidate.Payload.Edits)
        {
            ct.ThrowIfCancellationRequested();
            if (edit.Skill is { } skill)
                ValidateSkill(skill, runtime, snapshot, issues);
            else
                ValidateRecall(edit.Recall!, snapshot, issues);
        }

        if (!string.Equals(snapshot.Id, runtime.CurrentHarnessSnapshotId, StringComparison.Ordinal))
            issues.Add(new("stale_base_snapshot", "The active harness snapshot changed during validation."));

        return issues.Count == 0 ? structural : (null, new HarnessCandidateValidationResult(issues));
    }

    public async ValueTask<HarnessCandidateValidationResult> RevalidateAsync(
        HarnessCandidate stored, IAgentRuntime runtime, CancellationToken ct)
    {
        if (stored.Payload is null)
            return Reject("payload_digest_mismatch", "The stored candidate payload is missing.").Result;

        var current = await ValidateAsync(stored.Payload, runtime, ct);
        if (current.Candidate is not { } candidate)
            return current.Result;

        if (candidate.PayloadDigest != stored.PayloadDigest)
            return Reject("payload_digest_mismatch", "The stored candidate no longer matches its payload digest.").Result;
        if (candidate.EvaluationSpecDigest != stored.EvaluationSpecDigest || candidate.EvaluatorVersion != stored.EvaluatorVersion)
            return Reject("evaluation_spec_changed", "The configured evaluator or corpus differs from the reviewed candidate binding.").Result;

        return current.Result;
    }

    private async ValueTask<HarnessSnapshot?> LoadSnapshotAsync(string id, CancellationToken ct)
    {
        if (snapshots is null)
            return null;

        try
        {
            var snapshot = await snapshots.GetAsync(id, ct);
            return snapshot is not null && snapshot.Id == id && HarnessSnapshotBuilder.VerifyId(snapshot) ? snapshot : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or JsonException)
        {
            return null;
        }
    }

    private void ValidateRecall(HarnessCandidateRecall edit, HarnessSnapshot snapshot, List<HarnessCandidateValidationIssue> issues)
    {
        var recall = config.Memory.Recall;
        if (recall is not { Enabled: true } || memory is not IMemoryNoteSearch)
        {
            issues.Add(new("recall_unavailable", "Recall must be enabled and the active memory store must support note search."));
            return;
        }

        var effectiveRecall = HarnessCanonicalJson.Canonicalize(
            JsonSerializer.Serialize(recall, CoreJsonContext.Default.MemoryRecallConfig));
        if (!ContainsInput(snapshot, HarnessSnapshotInputKinds.Setting, "memory.recall", effectiveRecall))
            issues.Add(new("recall_base_unverified", "The snapshot does not match the current recall configuration."));

        if ((edit.MaxNotes is null || edit.MaxNotes == Math.Clamp(recall.MaxNotes, 1, 32)) &&
            (edit.MaxChars is null || edit.MaxChars == Math.Clamp(recall.MaxChars, 256, 100_000)))
        {
            issues.Add(new("no_effective_change", "The recall edit must change at least one effective limit."));
        }
    }

    private void ValidateSkill(HarnessCandidateSkill edit, IAgentRuntime runtime,
        HarnessSnapshot snapshot, List<HarnessCandidateValidationIssue> issues)
    {
        if (ProtectedSkillNames.Contains(edit.Name))
        {
            issues.Add(new("protected_skill_name", "The managed skill name is reserved."));
            return;
        }

        if (edit.Markdown.Length > config.Learning.MaxDraftChars)
        {
            issues.Add(new("skill_payload_too_large", "The skill exceeds Learning.MaxDraftChars."));
            return;
        }

        if (!HasTextOnlyFrontmatter(edit.Markdown))
        {
            issues.Add(new("skill_frontmatter_unsupported", "Provide exactly one name and description in the skill frontmatter."));
            return;
        }

        if (ContainsResourceReference(edit.Markdown))
        {
            issues.Add(new("skill_resource_unsupported", "Managed skill candidates cannot depend on other files, links, or scripts."));
            return;
        }

        if (BaselineRedaction.Redact(edit.Markdown) != edit.Markdown ||
            (redaction is not null && redaction.Redact(edit.Markdown) != edit.Markdown))
        {
            issues.Add(new("skill_contains_sensitive_content", "The redaction pipeline detected sensitive content in the skill."));
            return;
        }

        try
        {
            ValidateManagedSkillLocation(edit, runtime, snapshot, issues);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            issues.Add(new("skill_location_unavailable", "The managed skill location or index could not be validated."));
        }
    }

    private void ValidateManagedSkillLocation(HarnessCandidateSkill edit, IAgentRuntime runtime,
        HarnessSnapshot snapshot, List<HarnessCandidateValidationIssue> issues)
    {
        var configuredRoot = SkillLoader.ResolveManagedRoot(config.Skills.Load, NullLogger.Instance);
        if (configuredRoot is null)
        {
            issues.Add(new("skill_location_unavailable", "The managed skill location is unavailable."));
            return;
        }

        var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(configuredRoot));
        var directory = Path.Join(root, edit.Name);
        var active = runtime.LoadedSkills.FirstOrDefault(skill => string.Equals(skill.Name, edit.Name, StringComparison.OrdinalIgnoreCase));
        if (runtime.IsManagedSkillShadowed(edit.Name) || active is not null && (active.Source != SkillSource.Managed ||
            !string.Equals(Path.GetFullPath(active.Location), directory, StringComparison.Ordinal)))
        {
            issues.Add(new("protected_skill_name", "The target is already claimed by a skill outside the managed location."));
            return;
        }

        var rootAttributes = TryGetAttributes(root);
        var directoryAttributes = TryGetAttributes(directory);
        if (!IsDirectoryOrMissing(rootAttributes) || !IsDirectoryOrMissing(directoryAttributes))
        {
            issues.Add(new("skill_path_escape", "The managed root and target must be ordinary directories without symbolic links."));
            return;
        }

        if (SkillLoader.HasOtherManagedSkill(edit.Name, root, directory, config.Skills.Load, NullLogger.Instance))
        {
            issues.Add(new("protected_skill_name", "The target is already claimed by another managed skill directory."));
            return;
        }

        var existing = false;
        if (directoryAttributes is not null)
        {
            foreach (var entry in Directory.EnumerateFileSystemEntries(directory))
            {
                var attributes = File.GetAttributes(entry);
                var name = Path.GetFileName(entry);
                if ((attributes & FileAttributes.ReparsePoint) != 0)
                {
                    issues.Add(new("skill_path_escape", "The existing managed skill contains a symbolic link."));
                    return;
                }

                if ((attributes & FileAttributes.Directory) != 0 || name is not ("SKILL.md" or ".openclaw-learning.json"))
                {
                    issues.Add(new("skill_resource_unsupported", "Only an existing text-only managed skill may be updated."));
                    return;
                }

                existing |= name == "SKILL.md";
            }
        }

        var captured = snapshot.Inputs.Any(input => input.Kind == HarnessSnapshotInputKinds.Skill &&
            string.Equals(input.Name, edit.Name, StringComparison.OrdinalIgnoreCase));
        if (existing != (active is not null) || captured != existing || (active is not null &&
            (!ContainsInput(snapshot, HarnessSnapshotInputKinds.Skill, active.Name, active.Instructions) ||
             !MatchesManagedSkillOnDisk(directory, active))))
        {
            issues.Add(new("skill_base_unverified", "The managed skill, active catalog, and base snapshot disagree."));
            return;
        }

        var preview = SkillLoader.PreviewTextManagedSkill(edit.Markdown, directory, config.Skills, NullLogger.Instance);
        if (preview is null || preview.Name != edit.Name || string.IsNullOrWhiteSpace(preview.Description) ||
            string.IsNullOrWhiteSpace(preview.Instructions) ||
            string.IsNullOrEmpty(SkillPromptBuilder.BuildIndex([preview], config.Skills.InstructionPrompt)))
        {
            issues.Add(new("skill_not_discoverable", "The skill must match its target name and appear in the configured skill index."));
            return;
        }

        if (active is not null && active.Description == preview.Description &&
            active.Instructions.ReplaceLineEndings("\n") == preview.Instructions.ReplaceLineEndings("\n"))
            issues.Add(new("no_effective_change", "The skill edit must change the active description or instructions."));
    }

    private bool MatchesManagedSkillOnDisk(string directory, SkillDefinition active)
    {
        var path = Path.Join(directory, "SKILL.md");
        if (TryGetAttributes(path) is not { } attributes ||
            (attributes & (FileAttributes.ReparsePoint | FileAttributes.Directory)) != 0 ||
            new FileInfo(path).Length == 0)
        {
            return false;
        }

        using var reader = File.OpenText(path);
        var text = new char[MaximumExistingSkillChars + 1];
        var length = reader.ReadBlock(text.AsSpan());
        if (length > MaximumExistingSkillChars)
            return false;

        var markdown = new string(text, 0, length);
        if (!HasTextOnlyFrontmatter(markdown.ReplaceLineEndings("\n")))
            return false;

        var current = SkillLoader.PreviewTextManagedSkill(markdown, directory, config.Skills, NullLogger.Instance);
        return current is not null && current.Name == active.Name && current.Description == active.Description &&
            current.Instructions == active.Instructions;
    }

    private static bool HasTextOnlyFrontmatter(string markdown)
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

    private static bool ContainsResourceReference(string markdown)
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

    private static FileAttributes? TryGetAttributes(string path)
    {
        try
        {
            return File.GetAttributes(path);
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return null;
        }
    }

    private static bool IsDirectoryOrMissing(FileAttributes? attributes) =>
        attributes is null || (attributes.Value & (FileAttributes.Directory | FileAttributes.ReparsePoint)) == FileAttributes.Directory;

    private static bool ContainsInput(HarnessSnapshot snapshot, string kind, string name, string content)
    {
        var hash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(content)));
        return snapshot.Inputs.Any(input => input.Kind == kind && input.Name == name && input.ContentSha256 == hash);
    }

    private static (HarnessCandidate? Candidate, HarnessCandidateValidationResult Result) Reject(string code, string message)
        => (null, new HarnessCandidateValidationResult([new(code, message)]));
}
