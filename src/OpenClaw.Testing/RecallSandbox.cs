using System.Text;
using System.Text.Json;
using OpenClaw.Isolation;
using OpenClaw.Recall;

namespace OpenClaw.Testing;

internal sealed class RecallSandbox(string distribution) : IDisposable
{
    private readonly OfflineWorkerSandbox _sandbox = new(Resolve(distribution), "OpenClaw.RecallWorker");

    // Admitted inputs must fit, because an oversize response would waste a reserved holdout. The validated limits
    // allow about 100,000 memory, 262,000 history and 36,000 prompt and tool characters. Memory is returned up to
    // three times and the rest twice, and JSON can escape each character as six: about 5.5 million in total.
    internal const int MaxResponseChars = 8 * 1024 * 1024;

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
        var output = await _sandbox.RunAsync(input, ct, ReadBoundedAsync);
        return JsonSerializer.Deserialize(output, RecallWireJson.Default.RecallResponse)
            ?? throw new InvalidDataException("Missing worker response.");
    }

    internal static async Task<string> ReadBoundedAsync(StreamReader reader, CancellationToken ct)
    {
        var output = new StringBuilder();
        var buffer = new char[64 * 1024];
        int count;
        while ((count = await reader.ReadAsync(buffer.AsMemory(), ct)) > 0)
        {
            if (output.Length + count > MaxResponseChars)
                throw new InvalidDataException("Oversize worker response.");
            output.Append(buffer, 0, count);
        }
        return output.ToString();
    }

    public void Dispose() => _sandbox.Dispose();
}
