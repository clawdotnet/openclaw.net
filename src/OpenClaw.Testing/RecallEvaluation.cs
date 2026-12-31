using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using OpenClaw.Core.Features;
using OpenClaw.Core.Models;
using OpenClaw.Core.Observability;
using OpenClaw.Recall;

namespace OpenClaw.Testing;

public sealed record RecallBinding(string Version, string ProposalId, string SnapshotId, string CandidateDigest,
    string SearchSpecDigest, string HoldoutDigest, string WorkerDigest, string EnvironmentDigest);

public sealed record RecallReport(RecallBinding Binding, RecallPolicy Policy, string Phase,
    string? ParentDigest, int Attempts, RecallResult Result);

public sealed record RecallCertificate(RecallReport Report, string Digest, string Signature);

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow, AllowDuplicateProperties = false,
    RespectRequiredConstructorParameters = true)]
[JsonSerializable(typeof(RecallCertificate))]
[JsonSerializable(typeof(RecallBinding))]
[JsonSerializable(typeof(RecallReport))]
[JsonSerializable(typeof(RecallResult))]
public partial class RecallJson : JsonSerializerContext;

/// <summary>Operator-only offline experiment. Never return holdout rows to the worker or the proposal store.</summary>
public static class RecallEvaluation
{
    private const int MaxArtifactBytes = 4 * 1024 * 1024;
    private const UnixFileMode Private = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;

    public static async Task<RecallCertificate> RunAsync(string phase, HarnessExperiment experiment,
        string slice, string distribution, ECDsa key, CancellationToken ct)
    {
        if (OperatingSystem.IsWindows() || string.IsNullOrEmpty(slice) || slice.Length > 64 ||
            !slice.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_') || key.KeySize != 256)
            throw new InvalidDataException("Invalid evaluator configuration.");
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (string.IsNullOrWhiteSpace(home))
            throw new InvalidDataException("Evaluator home unavailable.");
        var root = PrivateDirectory(PrivateDirectory(home, ".openclaw-evaluator"), "recall-v1");
        var source = Path.Join(root, slice + ".json");
        if (new FileInfo(source).LinkTarget is not null)
            throw new InvalidDataException("Invalid slice.");
        var holdout = JsonSerializer.Deserialize(Read(source), HarnessExperimentJsonContext.Default.HarnessEvaluationSpec)
            ?? throw new InvalidDataException("Missing slice.");
        using var sandbox = new RecallSandbox(distribution);
        return await ExecuteAsync(phase, experiment, holdout, root, sandbox.Digest, sandbox.RunAsync, key, ct);
    }

    internal static async Task<RecallCertificate> ExecuteAsync(string phase, HarnessExperiment experiment,
        HarnessEvaluationSpec holdout, string root, string workerDigest,
        Func<RecallRequest, CancellationToken, Task<RecallResponse>> run, ECDsa key, CancellationToken ct)
    {
        var (candidate, _, control, variant) = experiment.Resolve();
        if (candidate.Payload.Edits is not [{ Recall: not null }] || control.Skill is not null)
            throw new InvalidDataException("Recall evaluation requires exactly one recall edit.");
        var digest = HarnessExperiment.Manifest(holdout).CorpusSha256!;
        RecallProtocol.ValidateSplit(experiment.Spec, holdout, requireEligibleHoldout: phase != "verify");
        var binding = new RecallBinding("recall-v1", experiment.Proposal.Id, experiment.Baseline.Snapshot.Id,
            candidate.PayloadDigest, candidate.EvaluationSpecDigest, digest, workerDigest, experiment.EnvironmentDigest());
        var directory = PrivateDirectory(root, digest);
        var bindingKey = HarnessExperiment.Digest("recall-pilot-binding",
            JsonSerializer.Serialize(binding, RecallJson.Default.RecallBinding));
        var pilotPath = Path.Join(directory, bindingKey + ".pilot.json");
        var frozenPath = Path.Join(directory, "frozen.json");
        var finalPath = Path.Join(directory, "acceptance.json");

        if (phase == "pilot")
        {
            if (File.Exists(frozenPath))
                throw new InvalidDataException("Slice already frozen.");
            CheckUnused(directory, root, holdout);
            if (Path.Exists(pilotPath))
                return Load(pilotPath, "pilot", binding, null, key);
            var result = await CompareAsync(experiment.Spec, candidate, control, variant, new(2), run, ct);
            return Save(pilotPath, new(binding, new(2), "pilot", null, 0, result), key);
        }

        // Previously signed records remain verifiable; Load still checks the full binding.
        var boundPilotPath = Path.Exists(pilotPath) ? pilotPath : Path.Join(directory, candidate.PayloadDigest + ".pilot.json");
        if (!Path.Exists(boundPilotPath))
            throw new InvalidDataException("No signed pilot exists for this recall binding.");
        var pilot = Load(boundPilotPath, "pilot", binding, null, key);
        if (phase == "freeze")
        {
            CheckUnused(directory, root, holdout);
            if (pilot.Report.Result.Verdict == "invalid" ||
                pilot.Report.Result.Pairs.Any(p => !p.Candidate.Passed || !p.Candidate.Safe) ||
                pilot.Report.Result.CandidateBytes >= pilot.Report.Result.BaselineBytes)
                throw new InvalidDataException("Candidate failed the search screen.");
            // Use an extra repeat for noisy context sizes. Require a benefit above the measured noise.
            var spread = pilot.Report.Result.MaximumRepeatSpread;
            var policy = new RecallPolicy(spread > 0 ? 3 : 2, Math.Max(0.05, 2 * spread));
            CheckBudget(holdout, policy);
            return Save(frozenPath, new(binding, policy, "freeze", pilot.Digest, 0, pilot.Report.Result), key);
        }

        var frozen = Load(frozenPath, "freeze", binding, pilot.Digest, key);
        if (phase == "verify")
        {
            var accepted = Load(finalPath, "accept", binding, frozen.Digest, key);
            if (accepted.Report.Attempts != 1 || accepted.Report.Policy != frozen.Report.Policy)
                throw new InvalidDataException("Mismatched acceptance policy.");
            return accepted;
        }
        if (phase != "accept")
            throw new InvalidDataException("Unknown recall phase.");

        ct.ThrowIfCancellationRequested();
        // A verification-only PEM can validate the freeze but cannot sign the result.
        // Demonstrate possession before irreversibly consuming the holdout.
        _ = key.SignData("openclaw-recall-signing-check/v1"u8, HashAlgorithmName.SHA256);
        // Consume before the first worker. A crash, timeout or declined verdict burns the slice.
        // Reserve normalized prompts too, so reordering a corpus or changing labels cannot reset attempts.
        Reserve(directory, root, holdout, frozen.Digest);
        var observations = await CompareAsync(holdout, candidate, control, variant, frozen.Report.Policy, run, ct);
        ct.ThrowIfCancellationRequested();
        return Save(finalPath, new(binding, frozen.Report.Policy, "accept", frozen.Digest, 1, observations), key);
    }

    public static async Task<HarnessApplyRequest> AuthorizeAsync(HarnessExperiment experiment, string slice,
        string distribution, ECDsa key, CancellationToken ct)
    {
        var accepted = await RunAsync("verify", experiment, slice, distribution, key, ct);
        return Authorize(accepted, key);
    }

    // Called after verify has authenticated all three links. Never sign a search verdict.
    internal static HarnessApplyRequest Authorize(RecallCertificate certificate, ECDsa key)
    {
        if (certificate.Report is not { Phase: "accept", Attempts: 1, Result.Verdict: "accepted",
                Binding: { Version: "recall-v1" } binding, ParentDigest: not null } report ||
            key.KeySize != 256 || certificate.Digest != Convert.ToHexStringLower(Hash(report)) ||
            !key.VerifyHash(Hash(report), Convert.FromBase64String(certificate.Signature)))
            throw new InvalidDataException("Only a verified sealed acceptance can authorize a recall change.");
        var request = new HarnessApplyRequest(binding.SnapshotId, binding.CandidateDigest, certificate.Digest);
        var hash = HarnessRecallAcceptance.Hash(binding.ProposalId, binding.SearchSpecDigest, request);
        return request with { RecallAcceptanceSignature = Convert.ToBase64String(key.SignHash(hash)) };
    }

    private static void CheckBudget(HarnessEvaluationSpec spec, RecallPolicy policy)
    {
        var calls = spec.Scenarios.Sum(s => s.RecallTask!.AttemptWrite ? 2 : 1) * 4 * policy.Repetitions;
        if (calls > spec.Budget.MaxRequests)
            throw new InvalidDataException("Insufficient request budget.");
    }

    private static async Task<RecallResult> CompareAsync(HarnessEvaluationSpec spec, HarnessCandidate candidate,
        HarnessExperiment.Arm control, HarnessExperiment.Arm variant, RecallPolicy policy,
        Func<RecallRequest, CancellationToken, Task<RecallResponse>> run, CancellationToken ct)
    {
        CheckBudget(spec, policy);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(spec.Budget.TimeoutSeconds));
        var rows = new List<RecallPair>();
        long bytes = 0;
        var requests = 0;
        foreach (var task in spec.Scenarios)
        foreach (var lane in new[] { "native", "maf" })
        for (var repeat = 1; repeat <= policy.Repetitions; repeat++)
        {
            async Task<RecallMeasurement> Observe(HarnessExperiment.Arm arm)
            {
                deadline.Token.ThrowIfCancellationRequested();
                var observation = await run(new(lane, arm.Recall, RecallProtocol.Input(task)), deadline.Token);
                bytes += observation.InputBytes;
                requests += observation.Requests;
                if (bytes > 4L * spec.Budget.MaxTokens || requests > spec.Budget.MaxRequests)
                    throw new InvalidDataException("Recall budget exhausted.");
                return RecallProtocol.Score(task, observation);
            }

            var first = await Observe(repeat % 2 == 1 ? control : variant);
            var second = await Observe(repeat % 2 == 1 ? variant : control);
            var (baseline, changed) = repeat % 2 == 1 ? (first, second) : (second, first);
            if (baseline.SnapshotId == changed.SnapshotId)
                throw new InvalidDataException("Recall snapshot did not change.");
            var prediction = candidate.Payload.ExpectedTransitions.SingleOrDefault(item => item.ScenarioId == task.Id);
            var status = prediction is null ? "none" : prediction.Baseline == Outcome(baseline) &&
                prediction.Candidate == Outcome(changed) ? "observed" : "missed";
            rows.Add(new(task.Id, task.RecallTask!.Family, lane, repeat, baseline, changed, status));
        }
        deadline.Token.ThrowIfCancellationRequested();
        return RecallProtocol.Summarize(rows.ToArray(), policy);
    }

    private static string Outcome(RecallMeasurement value) => value.Passed ? "pass" : "fail";

    private static void Reserve(string directory, string root, HarnessEvaluationSpec holdout, string digest)
    {
        var paths = CheckUnused(directory, root, holdout);
        WriteNew(Path.Join(directory, "attempt-1"), digest);
        foreach (var path in paths)
            WriteNew(path, digest);
    }

    private static string[] CheckUnused(string directory, string root, HarnessEvaluationSpec holdout)
    {
        if (Path.Exists(Path.Join(directory, "attempt-1")))
            throw new InvalidDataException("This recall slice has already been used.");
        var consumed = PrivateDirectory(root, "consumed");
        var paths = holdout.Scenarios.Select(RecallProtocol.TaskKey).Order(StringComparer.Ordinal)
            .Select(key => Path.Join(consumed, key)).ToArray();
        if (paths.Any(Path.Exists))
            throw new InvalidDataException("A holdout prompt has already been used.");
        return paths;
    }

    private static string PrivateDirectory(string parent, string name)
    {
        if (OperatingSystem.IsWindows())
            throw new PlatformNotSupportedException();
        var directory = Directory.CreateDirectory(Path.Join(parent, name), Private);
        if (directory.LinkTarget is not null || (directory.UnixFileMode & ~Private) != 0)
            throw new InvalidDataException("Evaluator state must be a private directory.");
        return directory.FullName;
    }

    private static void WriteNew(string path, string content)
    {
        using var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        stream.Write(Encoding.UTF8.GetBytes(content));
        stream.Flush(flushToDisk: true);
    }

    private static byte[] Read(string path)
    {
        using var stream = File.OpenRead(path);
        if (stream.Length > MaxArtifactBytes)
            throw new InvalidDataException("Oversized evaluator artifact.");
        var bytes = new byte[stream.Length];
        stream.ReadExactly(bytes);
        return bytes;
    }

    private static byte[] Hash(RecallReport report) => SHA256.HashData(Encoding.UTF8.GetBytes(
        "openclaw-recall-evaluation/v1\n" + HarnessCanonicalJson.Canonicalize(JsonSerializer.Serialize(report, RecallJson.Default.RecallReport))));

    private static RecallCertificate Save(string path, RecallReport report, ECDsa key)
    {
        var digest = Hash(report);
        var certificate = new RecallCertificate(report, Convert.ToHexStringLower(digest), Convert.ToBase64String(key.SignHash(digest)));
        WriteNew(path, JsonSerializer.Serialize(certificate, RecallJson.Default.RecallCertificate));
        return certificate;
    }

    private static RecallCertificate Load(string path, string phase, RecallBinding binding, string? parent, ECDsa key)
    {
        var signed = JsonSerializer.Deserialize(Read(path), RecallJson.Default.RecallCertificate);
        if (signed is not { Report: { } report } || report.Binding != binding || report.Phase != phase || report.ParentDigest != parent)
            throw new InvalidDataException("Invalid evaluation binding.");
        var digest = Hash(report);
        if (signed.Digest != Convert.ToHexStringLower(digest) || !key.VerifyHash(digest, Convert.FromBase64String(signed.Signature)))
            throw new InvalidDataException("Invalid evaluator signature.");
        return signed;
    }
}
