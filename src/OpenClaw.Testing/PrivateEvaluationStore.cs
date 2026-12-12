using System.Text;

namespace OpenClaw.Testing;

/// <summary>Private evaluator files. Reserve a slice and normalized prompt identities before any dispatch.</summary>
internal static class PrivateEvaluationStore
{
    private const int MaxArtifactBytes = 4 * 1024 * 1024;
    private const UnixFileMode Private = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;

    internal static void Reserve(string directory, string root, HarnessEvaluationSpec holdout, string digest,
        Func<HarnessEvaluationScenario, string>? key = null)
    {
        key ??= RecallProtocol.TaskKey;
        var consumed = PrivateDirectory(root, "consumed");
        WriteNew(Path.Join(directory, "attempt-1"), digest);
        foreach (var task in holdout.Scenarios.OrderBy(key, StringComparer.Ordinal))
            WriteNew(Path.Join(consumed, key(task)), digest);
    }

    internal static string PrivateDirectory(string parent, string name)
    {
        if (OperatingSystem.IsWindows())
            throw new PlatformNotSupportedException();
        var directory = Directory.CreateDirectory(Path.Join(parent, name), Private);
        if (directory.LinkTarget is not null || (directory.UnixFileMode & ~Private) != 0)
            throw new InvalidDataException("Evaluator state must be a private directory.");
        return directory.FullName;
    }

    internal static void WriteNew(string path, string content)
    {
        using var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        stream.Write(Encoding.UTF8.GetBytes(content));
        stream.Flush(flushToDisk: true);
    }

    internal static byte[] Read(string path)
    {
        using var stream = File.OpenRead(path);
        if (stream.Length > MaxArtifactBytes)
            throw new InvalidDataException("Oversized evaluator artifact.");
        var bytes = new byte[stream.Length];
        stream.ReadExactly(bytes);
        return bytes;
    }
}
