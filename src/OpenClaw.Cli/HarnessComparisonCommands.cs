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
            var parsed = CliArgs.Parse(args);
            if (args.Length != 2 * parsed.Options.Count || parsed.Options.Keys.Any(key => command == "comparison-manifest"
                ? key != "--spec"
                : key is not ("--spec" or "--baseline" or "--candidate" or "--proposal" or "--mode" or "--signing-key" or "--output")))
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

            var mode = parsed.GetOption("--mode") ?? "simulated";
            if (mode is not ("live" or "simulated") || (mode == "live") != (spec.LiveModel is not null))
                throw new InvalidDataException("A live model spec requires explicit --mode live and vice versa.");

            var destination = parsed.GetOption("--output");
            if (destination is not null && (File.Exists(destination) || Directory.Exists(destination) ||
                !Directory.Exists(Path.GetDirectoryName(Path.GetFullPath(destination)))))
            {
                throw new InvalidDataException("The output must be a new file in an existing directory.");
            }

            using var signer = parsed.GetOption("--signing-key") is { } path ? ReadKey(path) : null;
            using var provider = spec.LiveModel is null ? null : OpenProvider(spec.LiveModel);
            using var stop = new CancellationTokenSource();
            void Cancel(object? sender, ConsoleCancelEventArgs e)
            {
                e.Cancel = true;
                stop.Cancel();
            }

            HarnessComparisonReport report;
            Console.CancelKeyPress += Cancel;
            try
            {
                report = await HarnessComparisonRunner.RunAsync(new(baseline, proposal, spec), provider, stop.Token);
            }
            finally
            {
                Console.CancelKeyPress -= Cancel;
            }

            var payload = JsonSerializer.Serialize(HarnessComparison.Seal(report, signer), CoreJsonContext.Default.HarnessComparisonEnvelope);
            if (destination is not null)
            {
                try
                {
                    await using var stream = new FileStream(destination, FileMode.CreateNew, FileAccess.Write, FileShare.None);
                    await using var writer = new StreamWriter(stream);
                    await writer.WriteLineAsync(payload);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    error.WriteLine("Could not write the output file. The completed report follows on stdout.");
                    output.WriteLine(payload);
                    return 2;
                }
            }
            else
                output.WriteLine(payload);

            return report.Completion == "complete" && report.Verdict is "improved" or "no_demonstrated_improvement" ? 0 : 1;
        }
        catch (InvalidDataException ex)
        {
            error.WriteLine(ex.Message);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or JsonException or
            CryptographicException or InvalidOperationException or FormatException)
        {
            error.WriteLine("Unable to read comparison inputs, sign report or create output. Check options and file formats.");
        }
        return 2;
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
            if (key.ExportParameters(false).Curve.Oid.Value != ECCurve.NamedCurves.nistP256.Oid.Value)
                throw new InvalidDataException("Use an ECDSA P-256 private key.");
            _ = key.SignData(ReadOnlySpan<byte>.Empty, HashAlgorithmName.SHA256);
            return key;
        }
        catch (CryptographicException ex)
        {
            key.Dispose();
            throw new InvalidDataException("Use an ECDSA P-256 private key.", ex);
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
