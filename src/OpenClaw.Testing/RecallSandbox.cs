using System.Text.Json;
using OpenClaw.Isolation;
using OpenClaw.Recall;

namespace OpenClaw.Testing;

internal sealed class RecallSandbox(string distribution) : IDisposable
{
    private readonly OfflineWorkerSandbox _sandbox = new(Resolve(distribution), "OpenClaw.RecallWorker");

    // The evaluator operator chooses this directory, so a link such as `current` is allowed. The sandbox hashes its files.
    internal static string Resolve(string distribution)
    {
        var path = Path.GetFullPath(distribution);
        return new DirectoryInfo(path).ResolveLinkTarget(returnFinalTarget: true)?.FullName ?? path;
    }

    internal string Digest => _sandbox.Digest;

    internal async Task<RecallResponse> RunAsync(RecallRequest request, CancellationToken ct)
    {
        var input = JsonSerializer.Serialize(request, RecallWireJson.Default.RecallRequest);
        var output = await _sandbox.RunAsync(input, ct);
        return JsonSerializer.Deserialize(output, RecallWireJson.Default.RecallResponse)
            ?? throw new InvalidDataException("Missing worker response.");
    }

    public void Dispose() => _sandbox.Dispose();
}
