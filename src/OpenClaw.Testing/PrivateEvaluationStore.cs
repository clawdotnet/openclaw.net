using System.Text;

namespace OpenClaw.Testing;

/// <summary>Private evaluator files. Reserve a slice and normalized prompt identities before any dispatch.</summary>
internal static class PrivateEvaluationStore
{
    private const string SliceUsed = "This holdout slice has already been used.";
    private const string PromptUsed = "A holdout prompt has already been used.";
    private const int MaxArtifactBytes = 4 * 1024 * 1024;
    private const UnixFileMode Private = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;

    internal static void Reserve(string directory, string root, HarnessEvaluationSpec holdout, string digest,
        Func<HarnessEvaluationScenario, string>? key = null)
    {
        var paths = CheckUnused(directory, root, holdout, key);
        Claim(Path.Join(directory, "attempt-1"), digest, SliceUsed);
        foreach (var path in paths)
            Claim(path, digest, PromptUsed);
    }

    /// <summary>Find reuse before the first write, so that a rejected attempt leaves its fresh prompts unspent.</summary>
    internal static string[] CheckUnused(string directory, string root, HarnessEvaluationSpec holdout,
        Func<HarnessEvaluationScenario, string>? key = null)
    {
        if (Path.Exists(Path.Join(directory, "attempt-1")))
            throw new InvalidDataException(SliceUsed);
        var consumed = PrivateDirectory(root, "consumed");
        var paths = holdout.Scenarios.Select(key ?? RecallProtocol.TaskKey).Order(StringComparer.Ordinal)
            .Select(name => Path.Join(consumed, name)).ToArray();
        if (paths.Any(Path.Exists))
            throw new InvalidDataException(PromptUsed);
        return paths;
    }

    /// <summary>An exclusive write. Another evaluator that got there first is reported as reuse, not as a file error.</summary>
    internal static void Claim(string path, string content, string used)
    {
        try
        {
            WriteNew(path, content);
        }
        catch (IOException) when (Path.Exists(path))
        {
            throw new InvalidDataException(used);
        }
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
