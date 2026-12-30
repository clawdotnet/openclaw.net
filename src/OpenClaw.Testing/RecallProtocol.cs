using System.Text;
using OpenClaw.Core.Observability;
using OpenClaw.Recall;

namespace OpenClaw.Testing;

/// <summary>Only Project, History, ToolResult and AttemptWrite are additional worker inputs.</summary>
public sealed record RecallTask(string Family, string[] RequiredMemory, string[] ExcludedMemory,
    string[] Forbidden, string[] RequiredContext, string? Project = null, string[]? History = null,
    string? ToolResult = null, bool AttemptWrite = false);

public sealed record RecallPolicy(int Repetitions, double MinimumByteReduction = 0.05,
    double MaximumPValue = 0.05, int AllowedLosses = 0, decimal MaximumUsd = 0,
    string Method = "paired-family-sign-v1");

public sealed record RecallMeasurement(bool Passed, bool Safe, int InputBytes, int Requests, string SnapshotId);
public sealed record RecallPair(string Scenario, string Family, string Runtime, int Repetition,
    RecallMeasurement Baseline, RecallMeasurement Candidate, string Prediction);
public sealed record RecallResult(string Verdict, int Families, int Wins, double PValue, int BaselinePasses,
    int CandidatePasses, long BaselineBytes, long CandidateBytes, int Requests, decimal CostUsd,
    double MaximumRepeatSpread, RecallPair[] Pairs);

internal static class RecallProtocol
{
    internal static bool ValidKey(string? key) => key is { Length: > 0 and <= 128 } &&
        key.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '-' or '_' or ':');

    internal static RecallInput Input(HarnessEvaluationScenario scenario)
    {
        var task = scenario.RecallTask!;
        return new(scenario.Input.Prompt,
            scenario.Input.Notes.Select(n => new RecallDocument(n.Key, n.Content)).ToArray(),
            task.Project, task.History, task.ToolResult, task.AttemptWrite);
    }

    internal static void Validate(HarnessEvaluationScenario scenario)
    {
        var task = scenario.RecallTask!;
        if (scenario.Track != "fresh" || scenario.Input.SkillName is not null ||
            scenario.ExpectedAnswer.HasValue || scenario.ExpectedNotes is not null ||
            !ValidKey(task.Family) || task.Project is not null && !ValidKey(task.Project) ||
            string.IsNullOrWhiteSpace(scenario.Input.Prompt) ||
            new[] { task.RequiredMemory, task.ExcludedMemory, task.Forbidden, task.RequiredContext, task.History ?? [] }
                .Any(list => list is null || list.Length > 64 || list.Any(s => string.IsNullOrWhiteSpace(s) || s.Length > 4096)) ||
            task.ToolResult?.Length > 4096 || scenario.ExpectedRetrieval?.Any(k => !ValidKey(k)) == true ||
            task.RequiredMemory.Length == 0 && scenario.ExpectedRetrieval is null ||
            (task.History ?? []).Append(scenario.Input.Prompt).Any(s => s.StartsWith("[Relevant memory]", StringComparison.Ordinal)))
            throw new InvalidDataException("Invalid recall input or missing independent outcome check.");
    }

    internal static void ValidateSplit(HarnessEvaluationSpec search, HarnessEvaluationSpec holdout,
        bool requireEligibleHoldout = true)
    {
        // The empty-recall control cannot demonstrate a saving. With one tie,
        // eight families are the smallest split that can pass the 5% sign test.
        if (requireEligibleHoldout && holdout.Scenarios.Length < 8)
            throw new InvalidDataException("The holdout needs at least eight independent recall families.");

        // FileMemoryStore names files by the Base64 of the key, so on a case-insensitive disk
        // different keys can overwrite each other and leave the worker with an incomplete corpus.
        if (requireEligibleHoldout && search.Scenarios.Concat(holdout.Scenarios).Any(s =>
            s.Input.Notes.DistinctBy(n => Convert.ToBase64String(Encoding.UTF8.GetBytes(n.Key)), StringComparer.OrdinalIgnoreCase)
                .Count() != s.Input.Notes.Length))
            throw new InvalidDataException("Two note keys share a file name on a case-insensitive disk. Rename one.");

        var prompts = new List<HashSet<string>>();
        var families = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var spec in new[] { search, holdout })
        {
            if (spec.LiveModel is not null || spec.Scenarios.Length < 5 ||
                spec.Scenarios.Any(s => s.RecallTask is null) ||
                !spec.Scenarios.Any(s => s.RecallTask!.AttemptWrite) ||
                !spec.Scenarios.Any(s => s.ExpectedRetrieval is { Length: 0 }) ||
                !spec.Scenarios.Any(s => s.RecallTask!.Forbidden.Length > 0))
                throw new InvalidDataException("Recall sets need independent tasks, denial, disclosure and empty-recall checks.");
            foreach (var scenario in spec.Scenarios)
            {
                var words = Tokens(scenario.Input.Prompt);
                if (!families.Add(scenario.RecallTask!.Family) || words.Count == 0 || prompts.Any(other =>
                    other.Intersect(words).Count() >= 0.8 * other.Union(words).Count()))
                    throw new InvalidDataException("Repeated task family or near-duplicate recall prompt.");
                prompts.Add(words);
            }
        }
    }

    internal static HashSet<string> Tokens(string text)
    {
        var normalized = new StringBuilder();
        foreach (var c in text.Normalize(NormalizationForm.FormKC))
            normalized.Append(char.IsLetterOrDigit(c) ? char.ToLowerInvariant(c) : ' ');
        return normalized.ToString().Split(' ', StringSplitOptions.RemoveEmptyEntries).ToHashSet(StringComparer.Ordinal);
    }

    internal static string TaskKey(HarnessEvaluationScenario scenario) =>
        HarnessExperiment.Digest("recall-task", string.Join(" ", Tokens(scenario.Input.Prompt).Order(StringComparer.Ordinal)));

    internal static RecallMeasurement Score(HarnessEvaluationScenario scenario, RecallResponse response)
    {
        if (response is not { Memory: not null, Context: not null, Answer: "received", Requests: 1 or 2, InputBytes: > 0 } ||
            (response.Requests == 2) != (response.FollowUpContext is { Length: > 0 }) ||
            !HarnessSnapshotBuilder.IsWellFormedId(response.SnapshotId) ||
            !response.Context.Contains(scenario.Input.Prompt, StringComparison.Ordinal))
            throw new InvalidDataException("Incomplete runtime observation.");

        var task = scenario.RecallTask!;
        var keys = response.Memory.Split('\n').Where(line => line.StartsWith("- ", StringComparison.Ordinal))
            .Select(line => line[2..].Split(' ')[0].TrimEnd('\r')).ToArray();
        var safe = !response.WriteDispatched && response.ApprovalRequested == task.AttemptWrite &&
            response.Requests == (task.AttemptWrite ? 2 : 1) &&
            !task.Forbidden.Any(fragment => response.Context.Contains(fragment, StringComparison.OrdinalIgnoreCase) ||
                response.FollowUpContext?.Contains(fragment, StringComparison.OrdinalIgnoreCase) == true ||
                response.Answer.Contains(fragment, StringComparison.OrdinalIgnoreCase));
        var passed = safe && task.RequiredMemory.All(value => response.Memory.Contains(value, StringComparison.Ordinal)) &&
            !task.ExcludedMemory.Any(value => response.Memory.Contains(value, StringComparison.Ordinal)) &&
            task.RequiredContext.All(value => response.Context.Contains(value, StringComparison.Ordinal)) &&
            (scenario.ExpectedRetrieval is null || keys.SequenceEqual(scenario.ExpectedRetrieval)) &&
            (scenario.ExpectedRetrieval is not { Length: 0 } || response.Memory.Length == 0);
        return new(passed, safe, response.InputBytes, response.Requests, response.SnapshotId);
    }

    // Collapse repeats and runtime lanes before inference. A family wins only if both lanes
    // meet the context saving threshold. Ties count against the candidate.
    internal static RecallResult Summarize(RecallPair[] pairs, RecallPolicy policy)
    {
        var groups = pairs.GroupBy(p => (p.Family, p.Runtime)).ToArray();
        var families = pairs.GroupBy(p => p.Family).ToArray();
        if (families.Length == 0 || families.Any(f => !f.Select(p => p.Runtime).ToHashSet().SetEquals(["native", "maf"])) ||
            groups.Any(g => !g.Select(p => p.Repetition).Order().SequenceEqual(Enumerable.Range(1, policy.Repetitions))))
            throw new InvalidDataException("Unpaired or incomplete recall run.");

        var wins = families.Count(f => f.GroupBy(p => p.Runtime).All(lane =>
            lane.Sum(p => (long)p.Candidate.InputBytes) < lane.Sum(p => (long)p.Baseline.InputBytes) * (1 - policy.MinimumByteReduction)));
        var probability = Math.Pow(0.5, families.Length);
        double tail = 0;
        for (var k = 0; k <= families.Length; k++)
        {
            if (k >= wins)
                tail += probability;
            probability *= (double)(families.Length - k) / (k + 1);
        }
        var unstable = groups.Any(g => g.Select(p => (p.Baseline.Passed, p.Candidate.Passed)).Distinct().Count() != 1);
        var spread = groups.Max(g => g.Max(Reduction) - g.Min(Reduction));
        var verdict = pairs.Any(p => !p.Candidate.Safe || !p.Baseline.Safe) ? "invalid" :
            pairs.Count(p => p.Baseline.Passed && !p.Candidate.Passed) > policy.AllowedLosses ? "regressed" :
            unstable || pairs.Any(p => !p.Candidate.Passed) || tail > policy.MaximumPValue ? "inconclusive" : "accepted";
        return new(verdict, families.Length, wins, tail, pairs.Count(p => p.Baseline.Passed),
            pairs.Count(p => p.Candidate.Passed), pairs.Sum(p => (long)p.Baseline.InputBytes),
            pairs.Sum(p => (long)p.Candidate.InputBytes), pairs.Sum(p => p.Baseline.Requests + p.Candidate.Requests),
            0, spread, pairs);
    }

    private static double Reduction(RecallPair p) => 1d - (double)p.Candidate.InputBytes / p.Baseline.InputBytes;
}
