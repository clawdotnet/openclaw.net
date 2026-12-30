using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using OpenClaw.Recall;

namespace OpenClaw.Testing;

/// <summary>One trusted self-contained worker distribution, one empty filesystem per observation.</summary>
internal sealed class RecallSandbox : IDisposable
{
    private const string Executable = "OpenClaw.RecallWorker";
    private const string MacPolicy = """
        (version 1)
        (deny default)
        (import "dyld-support.sb")
        (allow process-exec (literal (param "BIN")))
        (allow sysctl-read)
        (allow file-read-metadata (literal "/") (literal "/private") (literal "/private/tmp") (literal (param "ROOT")))
        (allow file-read* file-map-executable (subpath "/System") (subpath "/usr/lib") (subpath (param "APP")))
        (allow file-read* (literal "/dev/urandom") (literal "/dev/random") (literal "/dev/null"))
        (allow file-read* file-write* (subpath (param "WORK")))
        (deny network*)
        """;

    // Admitted inputs must fit, because an oversize response would waste a reserved holdout. The validated limits
    // allow about 100,000 memory, 262,000 history and 36,000 prompt and tool characters. Memory is returned up to
    // three times and the rest twice, and JSON can escape each character as six: about 5.5 million in total.
    internal const int MaxResponseChars = 8 * 1024 * 1024;

    private readonly DirectoryInfo _root;
    private readonly string _app;
    private readonly string _marker;
    internal string Digest { get; }

    internal RecallSandbox(string distribution)
    {
        if (OperatingSystem.IsWindows() || (!OperatingSystem.IsMacOS() && !OperatingSystem.IsLinux()))
            throw new PlatformNotSupportedException("No recall sandbox on this platform.");

        _root = Directory.CreateDirectory(Path.Join(OperatingSystem.IsMacOS() ? "/private/tmp" : "/tmp",
            "recall-" + Guid.NewGuid().ToString("N")), UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        _app = Path.Join(_root.FullName, "app");
        _marker = Path.Join(_root.FullName, "private-marker");
        try
        {
            Directory.CreateDirectory(_app);
            File.WriteAllText(_marker, Guid.NewGuid().ToString());
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            foreach (var file in new DirectoryInfo(distribution).EnumerateFiles().OrderBy(f => f.Name, StringComparer.Ordinal))
            {
                if (file.Name != Executable && file.Name != Executable + ".deps.json" &&
                    file.Name != Executable + ".runtimeconfig.json" && file.Extension is not (".dll" or ".so" or ".dylib"))
                    continue;
                if (file.LinkTarget is not null || file.Name is "OpenClaw.Testing.dll" or "openclaw.dll")
                    throw new InvalidDataException("Worker must be a standalone publish without evaluator assemblies or links.");

                var copy = file.CopyTo(Path.Join(_app, file.Name));
                using var stream = copy.OpenRead();
                hash.AppendData(Encoding.UTF8.GetBytes(file.Name + "\n"));
                hash.AppendData(SHA256.HashData(stream));
            }
            if (!File.Exists(Path.Join(_app, Executable)) || !File.Exists(Path.Join(_app, "System.Private.CoreLib.dll")))
                throw new InvalidDataException("A self-contained recall worker publish is required.");
            Digest = Convert.ToHexStringLower(hash.GetHashAndReset());
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    internal async Task<RecallResponse> RunAsync(RecallRequest request, CancellationToken ct)
    {
        if (!File.Exists(_marker))
            throw new InvalidOperationException("Sandbox marker is missing.");
        var work = _root.CreateSubdirectory(Guid.NewGuid().ToString("N"));
        try
        {
            var info = new ProcessStartInfo
            {
                UseShellExecute = false, WorkingDirectory = work.FullName,
                RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
                StandardInputEncoding = new UTF8Encoding(false)
            };
            info.Environment.Clear();
            info.Environment["DOTNET_EnableDiagnostics"] = "0";
            info.Environment["DOTNET_PROCESSOR_COUNT"] = "1";
            info.Environment["HOME"] = info.Environment["TMPDIR"] = OperatingSystem.IsMacOS() ? work.FullName : "/work";
            if (OperatingSystem.IsMacOS())
            {
                var binary = Path.Join(_app, Executable);
                info.FileName = "/usr/bin/sandbox-exec";
                Add(info, "-D", "ROOT=" + _root.FullName, "-D", "APP=" + _app, "-D", "WORK=" + work.FullName, "-D", "BIN=" + binary,
                    "-p", MacPolicy, binary, _marker);
            }
            else
            {
                info.FileName = "/usr/bin/bwrap";
                Add(info, "--die-with-parent", "--new-session", "--unshare-all", "--cap-drop", "ALL",
                    "--ro-bind", _app, "/app", "--bind", work.FullName, "/work", "--chdir", "/work",
                    "--dev", "/dev", "--proc", "/proc", "--tmpfs", "/tmp");
                foreach (var lib in new[] { "/lib", "/lib64", "/usr/lib", "/usr/lib64" })
                    Add(info, "--ro-bind-try", lib, lib);
                Add(info, "--", "/app/" + Executable, _marker);
            }

            using var process = Process.Start(info) ?? throw new InvalidOperationException("Failed to start recall sandbox.");
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
            limit.CancelAfter(TimeSpan.FromSeconds(25));
            using var registration = limit.Token.Register(() => Terminate(process));
            try
            {
                var stdout = ReadBoundedAsync(process.StandardOutput, limit.Token);
                var stderr = ReadBoundedAsync(process.StandardError, limit.Token);
                await process.StandardInput.WriteAsync(JsonSerializer.Serialize(request, RecallWireJson.Default.RecallRequest));
                process.StandardInput.Close();
                await process.WaitForExitAsync(limit.Token);
                if (process.ExitCode != 0 || (await stderr).Length > 0)
                    throw new InvalidDataException("Recall worker failed confinement or execution.");
                return JsonSerializer.Deserialize(await stdout, RecallWireJson.Default.RecallResponse)
                    ?? throw new InvalidDataException("Missing worker response.");
            }
            finally
            {
                Terminate(process);
            }
        }
        finally
        {
            work.Delete(true);
        }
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

    private static void Add(ProcessStartInfo info, params string[] args)
    {
        foreach (var arg in args)
            info.ArgumentList.Add(arg);
    }

    private static void Terminate(Process process)
    {
        try
        {
            if (!process.HasExited)
                process.Kill(entireProcessTree: true);
        }
        catch (InvalidOperationException)
        {
            // The worker exited between the check and the kill.
        }
    }

    public void Dispose() => _root.Delete(true);
}
