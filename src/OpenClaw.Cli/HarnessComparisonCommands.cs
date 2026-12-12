using System.ClientModel;
using System.ClientModel.Primitives;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using Microsoft.Extensions.AI;
using OpenClaw.Core.Features;
using OpenClaw.Core.Models;
using OpenClaw.Testing;

namespace OpenClaw.Cli;

internal static class HarnessComparisonCommands
{
    private static readonly CoreJsonContext StrictJson = new(new JsonSerializerOptions(CoreJsonContext.Default.Options)
    {
        AllowDuplicateProperties = false,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow
    });

    internal static async Task<int> RunAsync(string command, string[] args, TextWriter output, TextWriter error)
    {
        try
        {
            var recall = command.StartsWith("recall-", StringComparison.Ordinal);
            var recovery = command == "recovery-accept";
            var parsed = CliArgs.Parse(args);
            if (args.Length != 2 * parsed.Options.Count || parsed.Options.Keys.Any(key =>
                key is not ("--spec" or "--baseline" or "--candidate" or "--proposal" or "--signing-key") &&
                (recall ? key is not ("--slice" or "--worker") :
                    recovery ? key is not ("--mode" or "--output" or "--slice" or "--search-report") :
                    key is not ("--mode" or "--output"))))
                throw new InvalidDataException("Unknown or duplicate comparison option.");
            var json = HarnessExperimentJsonContext.Default;
            var spec = Read(parsed.GetOption("--spec"), json.HarnessEvaluationSpec);
            if (command == "comparison-manifest")
            {
                output.WriteLine(JsonSerializer.Serialize(HarnessExperiment.Manifest(spec), CoreJsonContext.Default.HarnessCandidateEvaluationSpec));
                return 0;
            }

            var baseline = Read(parsed.GetOption("--baseline"), json.HarnessBaseline);
            var proposal = Read(parsed.GetOption("--candidate"), StrictJson.LearningProposal);
            if (parsed.GetOption("--proposal") is { } id && id != proposal.Id)
                throw new InvalidDataException("Proposal ID mismatch.");

            if (recall)
                return await RecallAsync(command["recall-".Length..], parsed, new(baseline, proposal, spec), output, error);

            var mode = parsed.GetOption("--mode") ?? "simulated";
            if (recovery && (mode != "live" || spec.LiveModel is null))
            {
                error.WriteLine("Recovery acceptance requires explicit --mode live and a pinned model.");
                return 2;
            }
            if (mode is not ("live" or "simulated") || (mode == "live") != (spec.LiveModel is not null))
                throw new InvalidDataException("A live model spec requires explicit --mode live and vice versa.");

            using var signer = parsed.GetOption("--signing-key") is { } path ? ReadKey(path) : null;
            using var provider = spec.LiveModel is null ? null : OpenProvider(spec.LiveModel);
            using var stop = new CancellationTokenSource();
            void Cancel(object? sender, ConsoleCancelEventArgs e)
            {
                e.Cancel = true;
                stop.Cancel();
            }

            var experiment = new HarnessExperiment(baseline, proposal, spec);
            HarnessComparisonEnvelope envelope;
            if (recovery && (signer is null || provider is null || parsed.GetOption("--slice") is null ||
                parsed.GetOption("--output") is { } existing && File.Exists(existing)))
                throw new InvalidDataException("Recovery acceptance needs --mode live, --signing-key, --slice and a new output path.");
            Console.CancelKeyPress += Cancel;
            try
            {
                if (recovery)
                {
                    var search = Read(parsed.GetOption("--search-report"), StrictJson.HarnessComparisonEnvelope);
                    var accepted = await RecoveryEvaluation.AcceptAsync(experiment, search, parsed.GetOption("--slice")!,
                        signer!, provider!, stop.Token);
                    if (accepted is null)
                    {
                        error.WriteLine("Recovery holdout declined. No application evidence issued.");
                        return 1;
                    }
                    envelope = accepted;
                }
                else
                    envelope = HarnessComparison.Seal(await HarnessComparisonRunner.RunAsync(experiment, provider, stop.Token), signer);
            }
            finally
            {
                Console.CancelKeyPress -= Cancel;
            }

            var report = envelope.Report;
            var payload = JsonSerializer.Serialize(envelope, CoreJsonContext.Default.HarnessComparisonEnvelope);
            if (parsed.GetOption("--output") is { } destination)
            {
                await using var stream = new FileStream(destination, FileMode.CreateNew, FileAccess.Write, FileShare.None);
                await using var writer = new StreamWriter(stream);
                await writer.WriteLineAsync(payload);
            }
            else
                output.WriteLine(payload);

            return report.Completion == "complete" && report.Verdict is "improved" or "no_demonstrated_improvement" ? 0 : 1;
        }
        catch (OperationCanceledException)
        {
            error.WriteLine("Comparison cancelled or timed out. No evidence issued.");
            return 1;
        }
        catch (InvalidDataException ex)
        {
            error.WriteLine(command == "recovery-accept" ? "Recovery acceptance failed. Check the search, private slice and evaluator inputs." : ex.Message);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or JsonException or
            CryptographicException or InvalidOperationException or FormatException)
        {
            error.WriteLine("Unable to read comparison inputs, sign report or create output. Check options and file formats.");
        }
        return 2;
    }

    private static async Task<int> RecallAsync(string phase, CliArgs options, HarnessExperiment experiment,
        TextWriter output, TextWriter error)
    {
        if (options.GetOption("--worker") is not { } distribution || options.GetOption("--slice") is not { } slice ||
            options.GetOption("--signing-key") is not { } path)
            throw new InvalidDataException("Recall requires --worker, --slice and --signing-key (public PEM for verify).");

        using var stop = new CancellationTokenSource();
        void Cancel(object? sender, ConsoleCancelEventArgs e)
        {
            e.Cancel = true;
            stop.Cancel();
        }

        Console.CancelKeyPress += Cancel;
        try
        {
            using var key = ReadKey(path);
            if (phase == "authorize")
            {
                var request = await RecallEvaluation.AuthorizeAsync(experiment, slice, distribution, key, stop.Token);
                output.WriteLine(JsonSerializer.Serialize(request, CoreJsonContext.Default.HarnessApplyRequest));
                return 0;
            }
            var signed = await RecallEvaluation.RunAsync(phase, experiment, slice, distribution, key, stop.Token);
            if (phase == "pilot")
            {
                var result = signed.Report.Result;
                if (result.Verdict == "accepted")
                    result = result with { Verdict = "search_only" };
                output.WriteLine(JsonSerializer.Serialize(result, RecallJson.Default.RecallResult));
            }
            else
                output.WriteLine($"holdout={signed.Report.Binding.HoldoutDigest} attempts={signed.Report.Attempts}");
            return phase is "accept" or "verify" && signed.Report.Result.Verdict != "accepted" ? 1 : 0;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // Never echo holdout content, labels or detailed failures to shared terminals.
            error.WriteLine($"Recall {phase} failed ({ex.GetType().Name}). Check the private state, bindings, budget and sandbox. An attempted slice cannot be reused.");
            return 2;
        }
        finally
        {
            Console.CancelKeyPress -= Cancel;
        }
    }

    private static T Read<T>(string? path, JsonTypeInfo<T> type) where T : class
    {
        if (string.IsNullOrWhiteSpace(path))
            throw new InvalidDataException("Missing comparison input path.");
        using var stream = File.OpenRead(path);
        if (stream.Length > 4 * 1024 * 1024)
            throw new InvalidDataException("Comparison input exceeds 4 MiB.");
        return JsonSerializer.Deserialize(stream, type) ?? throw new InvalidDataException("Missing comparison input.");
    }

    private static ECDsa ReadKey(string path)
    {
        var key = ECDsa.Create();
        try
        {
            key.ImportFromPem(File.ReadAllText(path));
            if (key.KeySize != 256)
                throw new InvalidDataException("Use an ECDSA P-256 private key.");
            return key;
        }
        catch
        {
            key.Dispose();
            throw;
        }
    }

    private static IChatClient OpenProvider(HarnessEvaluationModel model)
    {
        var key = Environment.GetEnvironmentVariable("OPENCLAW_EVALUATION_API_KEY");
        if (string.IsNullOrWhiteSpace(key))
            throw new InvalidDataException("Live evaluation requires OPENCLAW_EVALUATION_API_KEY.");
        return new OpenAI.OpenAIClient(new ApiKeyCredential(key), new OpenAI.OpenAIClientOptions
        {
            RetryPolicy = new ClientRetryPolicy(0)
        }).GetChatClient(model.Name).AsIChatClient();
    }
}
