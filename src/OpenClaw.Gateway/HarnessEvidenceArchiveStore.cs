using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using OpenClaw.Core.Models;

namespace OpenClaw.Gateway;

internal sealed class HarnessEvidenceArchiveStore : IDisposable
{
    internal const int MaxTraceBytes = 4 * 1024 * 1024;
    private const int MaxManifestBytes = 64 * 1024;
    // A 2,000 UTF-16 code-unit note can require 12,000 bytes after JSON escaping.
    private const int MaxOutcomeBytes = 1024 * 1024;
    private const int MaxOutcomes = 64;
    private const UnixFileMode FileModePrivate = UnixFileMode.UserRead | UnixFileMode.UserWrite;
    private const UnixFileMode DirectoryModePrivate = FileModePrivate | UnixFileMode.UserExecute;
    private const UnixFileMode NonOwnerMode = UnixFileMode.GroupRead | UnixFileMode.GroupWrite | UnixFileMode.GroupExecute |
        UnixFileMode.OtherRead | UnixFileMode.OtherWrite | UnixFileMode.OtherExecute;
    private static readonly CoreJsonContext Json = CoreJsonContext.Default;
    private static readonly CoreJsonContext TraceJson = new(new JsonSerializerOptions(Json.Options) { WriteIndented = true });
    private readonly string _root;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly TimeProvider _clock;
    private readonly int _capacity;
    private readonly TimeSpan _retention;
    private readonly string[] _servedRoots;
    private readonly ILogger<HarnessEvidenceArchiveStore>? _logger;

    public HarnessEvidenceArchiveStore(string root, TimeProvider? clock = null, int capacity = 200, TimeSpan? retention = null,
        string[]? servedRoots = null, ILogger<HarnessEvidenceArchiveStore>? logger = null)
    {
        _root = Path.GetFullPath(root);
        _clock = clock ?? TimeProvider.System;
        _capacity = capacity;
        _retention = retention ?? TimeSpan.FromDays(30);
        _servedRoots = servedRoots ?? [];
        _logger = logger;
    }

    public static bool IsId(string? value) =>
        value is { Length: 32 } && value.All(static c => c is >= '0' and <= '9' or >= 'a' and <= 'f');

    public async Task<HarnessEvidenceManifest?> SaveAsync(string sessionId, string turnId, string? snapshotId,
        IReadOnlyList<string> gaps, HarnessEvidenceTrace trace, HarnessEvidenceOutcome outcome, CancellationToken ct)
    {
        var traceBytes = Encode(trace, TraceJson.HarnessEvidenceTrace, MaxTraceBytes);
        var now = _clock.GetUtcNow();
        var manifest = new HarnessEvidenceManifest
        {
            Id = Guid.NewGuid().ToString("N"),
            SessionId = sessionId,
            TurnId = turnId,
            HarnessSnapshotId = snapshotId,
            CapturedAtUtc = now,
            ExpiresAtUtc = now + _retention,
            TraceSha256 = Convert.ToHexStringLower(SHA256.HashData(traceBytes)),
            Gaps = gaps
        };
        var manifestBytes = Encode(manifest, Json.HarnessEvidenceManifest, MaxManifestBytes);
        var outcomes = Encode<List<HarnessEvidenceOutcome>>([outcome], Json.ListHarnessEvidenceOutcome, MaxOutcomeBytes);

        await _gate.WaitAsync(ct);
        try
        {
            if (!HasPrivateRoot())
                CreatePrivateDirectory(_root);
            if (await PruneAndCountAsync(now, ct) >= _capacity)
                return null;

            var stage = Path.Join(_root, ".write-" + manifest.Id);
            CreatePrivateDirectory(stage);
            try
            {
                await WriteFileAsync(Path.Join(stage, "manifest.json"), manifestBytes, ct);
                await WriteFileAsync(Path.Join(stage, "trace.json"), traceBytes, ct);
                await WriteFileAsync(Path.Join(stage, "outcomes.json"), outcomes, ct);
                ct.ThrowIfCancellationRequested();
                Directory.Move(stage, Path.Join(_root, manifest.Id));
            }
            finally
            {
                if (Directory.Exists(stage))
                    DeleteRunDirectory(stage);
            }
            return manifest;
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<HarnessEvidenceRun?> ReadAsync(string id, CancellationToken ct)
    {
        var path = GetRunPath(id);
        await _gate.WaitAsync(ct);
        try
        {
            var manifest = await ReadCurrentManifestAsync(path, id, ct);
            if (manifest is null)
                return null;

            var traceBytes = await ReadFileAsync(Path.Join(path, "trace.json"), MaxTraceBytes, ct);
            if (!string.Equals(manifest.TraceSha256, Convert.ToHexStringLower(SHA256.HashData(traceBytes)), StringComparison.Ordinal))
                throw new InvalidDataException("Archive trace does not match its manifest.");

            return new HarnessEvidenceRun(manifest, Decode(traceBytes, Json.HarnessEvidenceTrace), await ReadOutcomesAsync(path, ct));
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<List<HarnessEvidenceManifest>> ListAsync(CancellationToken ct)
    {
        await _gate.WaitAsync(ct);
        try
        {
            if (!HasPrivateRoot())
                return [];

            var manifests = new List<HarnessEvidenceManifest>();
            foreach (var path in RunDirectories())
            {
                var manifest = await TryReadManifestAsync(path, ct);
                if (manifest is not null && manifest.ExpiresAtUtc > _clock.GetUtcNow())
                    manifests.Add(manifest);
            }
            return manifests.OrderByDescending(static manifest => manifest.CapturedAtUtc)
                .ThenBy(static manifest => manifest.Id, StringComparer.Ordinal).ToList();
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<HarnessEvidenceOutcome?> AppendAsync(string id, HarnessEvidenceOutcome outcome, CancellationToken ct)
    {
        var path = GetRunPath(id);
        await _gate.WaitAsync(ct);
        try
        {
            if (await ReadCurrentManifestAsync(path, id, ct) is null)
                return null;

            var outcomes = await ReadOutcomesAsync(path, ct);
            if (outcomes.Count >= MaxOutcomes)
                throw new HarnessEvidenceCapacityException("The archive run has reached its outcome limit.");

            outcomes.Add(outcome);
            var bytes = Encode(outcomes, Json.ListHarnessEvidenceOutcome, MaxOutcomeBytes);
            var temporary = Path.Join(path, Guid.NewGuid().ToString("N") + ".tmp");
            try
            {
                await WriteFileAsync(temporary, bytes, ct);
                ct.ThrowIfCancellationRequested();
                File.Move(temporary, Path.Join(path, "outcomes.json"), overwrite: true);
            }
            finally
            {
                File.Delete(temporary);
            }
            return outcome;
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task PruneAsync(CancellationToken ct)
    {
        await _gate.WaitAsync(ct);
        try
        {
            if (HasPrivateRoot())
                await PruneAndCountAsync(_clock.GetUtcNow(), ct);
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task<int> PruneAndCountAsync(DateTimeOffset now, CancellationToken ct)
    {
        var count = 0;
        foreach (var path in Directory.EnumerateDirectories(_root))
        {
            ct.ThrowIfCancellationRequested();
            var name = Path.GetFileName(path);
            if (name.StartsWith(".write-", StringComparison.Ordinal) && IsId(name[7..]) ||
                name.StartsWith(".expired-", StringComparison.Ordinal) && IsId(name[9..]))
            {
                if (!TryRemoveStagingDirectory(path, now))
                    count++;
            }
        }

        foreach (var path in RunDirectories())
        {
            var manifest = await TryReadManifestAsync(path, ct);
            if (manifest is not null && manifest.ExpiresAtUtc <= now)
            {
                // Moving the complete directory removes it from the index before deleting its files.
                var removed = Path.Join(_root, ".expired-" + manifest.Id);
                try
                {
                    Directory.Move(path, removed);
                    DeleteRunDirectory(removed);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    // Continue pruning other runs, but reserve capacity for the retained data.
                    _logger?.LogWarning("Unable to prune expired harness archive {ArchiveId} ({ErrorType}); retained for inspection.",
                        manifest.Id, ex.GetType().Name);
                    count++;
                }
            }
            else
            {
                count++;
            }
        }

        return count;
    }

    private bool TryRemoveStagingDirectory(string path, DateTimeOffset now)
    {
        try
        {
            if (!IsPrivate(path, directory: true))
                return true;
            if (Directory.GetLastWriteTimeUtc(path) >= now.UtcDateTime.AddDays(-1))
                return false;
            DeleteRunDirectory(path);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Preserve an unreadable or linked directory for operator inspection, but keep pruning other runs.
            _logger?.LogWarning("Unable to prune harness archive staging directory {ArchiveId} ({ErrorType}); retained for inspection.",
                Path.GetFileName(path), ex.GetType().Name);
            return false;
        }
    }

    private IEnumerable<string> RunDirectories() => Directory.EnumerateDirectories(_root)
        .Where(static item => IsId(Path.GetFileName(item)));

    private string GetRunPath(string id) => IsId(id)
        ? Path.Join(_root, id)
        : throw new ArgumentException("Invalid archive run ID.", nameof(id));

    private async Task<HarnessEvidenceManifest?> ReadCurrentManifestAsync(string path, string id, CancellationToken ct)
    {
        if (!HasPrivateRoot() || !IsPrivate(path, directory: true))
            return null;

        var manifest = await ReadManifestAsync(path, id, ct);
        return manifest.ExpiresAtUtc > _clock.GetUtcNow() ? manifest : null;
    }

    private static async Task<HarnessEvidenceManifest?> TryReadManifestAsync(string path, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        try
        {
            return IsPrivate(path, directory: true) ? await ReadManifestAsync(path, Path.GetFileName(path), ct) : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            return null;
        }
    }

    private static async Task<HarnessEvidenceManifest> ReadManifestAsync(string path, string id, CancellationToken ct)
    {
        var manifest = Decode(await ReadFileAsync(Path.Join(path, "manifest.json"), MaxManifestBytes, ct), Json.HarnessEvidenceManifest);
        if (manifest.Id != id || manifest.SchemaVersion != 1 || !IsId(manifest.TurnId) ||
            manifest.Gaps is null || manifest.ExpiresAtUtc <= manifest.CapturedAtUtc)
        {
            throw new InvalidDataException("Invalid evidence archive manifest.");
        }
        return manifest;
    }

    private static async Task<List<HarnessEvidenceOutcome>> ReadOutcomesAsync(string path, CancellationToken ct)
        => Decode(await ReadFileAsync(Path.Join(path, "outcomes.json"), MaxOutcomeBytes, ct), Json.ListHarnessEvidenceOutcome);

    private static byte[] Encode<T>(T value, JsonTypeInfo<T> info, int maxBytes)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(value, info);
        if (bytes.Length > maxBytes)
            throw new HarnessEvidenceCapacityException("The evidence exceeds the archive size limit.");

        return bytes;
    }

    private static T Decode<T>(byte[] bytes, JsonTypeInfo<T> info) where T : class
    {
        try
        {
            return JsonSerializer.Deserialize(bytes, info) ?? throw new InvalidDataException("Invalid evidence archive data.");
        }
        catch (JsonException ex)
        {
            throw new InvalidDataException("Invalid evidence archive data.", ex);
        }
    }

    private static async Task<byte[]> ReadFileAsync(string path, int maxBytes, CancellationToken ct)
    {
        if (!IsPrivate(path, directory: false))
            throw new InvalidDataException("An evidence archive file is missing.");

        await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 4096, useAsync: true);
        if (stream.Length is <= 0 || stream.Length > maxBytes)
            throw new InvalidDataException("Invalid evidence archive file size.");

        var bytes = new byte[(int)stream.Length];
        await stream.ReadExactlyAsync(bytes, ct);
        if (stream.ReadByte() != -1)
            throw new InvalidDataException("The evidence archive changed during the read.");

        return bytes;
    }

    private static async Task WriteFileAsync(string path, byte[] bytes, CancellationToken ct)
    {
        var options = new FileStreamOptions
        {
            Mode = FileMode.CreateNew, Access = FileAccess.Write, Options = FileOptions.Asynchronous
        };
        if (!OperatingSystem.IsWindows())
            options.UnixCreateMode = FileModePrivate;

        await using var stream = new FileStream(path, options);
        await stream.WriteAsync(bytes, ct);
        stream.Flush(flushToDisk: true);
    }

    private bool HasPrivateRoot()
    {
        var resolvedRoot = ResolveDirectory(new DirectoryInfo(_root));
        foreach (var servedRoot in _servedRoots)
        {
            var resolvedServedRoot = ResolveDirectory(new DirectoryInfo(servedRoot));
            var relative = Path.GetRelativePath(resolvedServedRoot, resolvedRoot);
            if (!Path.IsPathRooted(relative) && relative != ".." &&
                !relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal))
            {
                throw new IOException("Harness archive storage must be outside served directories.");
            }
        }
        return IsPrivate(_root, directory: true);
    }

    private static string ResolveDirectory(DirectoryInfo directory, int linkDepth = 0)
    {
        if (linkDepth > 16)
            throw new IOException("The harness archive directory has too many symbolic links.");
        if (directory.Parent is null)
            return directory.FullName;

        var physicalParent = ResolveDirectory(directory.Parent, linkDepth);
        var physical = new DirectoryInfo(Path.Join(physicalParent, directory.Name));
        if (physical.LinkTarget is not null)
        {
            var target = physical.ResolveLinkTarget(returnFinalTarget: true)
                ?? throw new IOException("Unable to resolve the harness archive directory.");
            return ResolveDirectory(new DirectoryInfo(target.FullName), linkDepth + 1);
        }
        return physical.FullName;
    }

    private static void CreatePrivateDirectory(string path)
    {
        if (OperatingSystem.IsWindows())
            Directory.CreateDirectory(path);
        else
            Directory.CreateDirectory(path, DirectoryModePrivate);

        IsPrivate(path, directory: true);
    }

    private static bool IsPrivate(string path, bool directory)
    {
        try
        {
            var attributes = File.GetAttributes(path);
            if ((attributes & FileAttributes.ReparsePoint) != 0 ||
                attributes.HasFlag(FileAttributes.Directory) != directory ||
                (!OperatingSystem.IsWindows() && (File.GetUnixFileMode(path) & NonOwnerMode) != 0))
            {
                throw new IOException("Evidence archives require private, non-linked storage.");
            }
            return true;
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return false;
        }
    }

    private static void DeleteRunDirectory(string path)
    {
        var files = Directory.GetFileSystemEntries(path);
        if (files.Any(file => !IsArchiveFileName(Path.GetFileName(file)) ||
            !IsPrivate(file, directory: false)))
        {
            throw new IOException("Archive directory contains unexpected data.");
        }
        foreach (var file in files)
            File.Delete(file);
        Directory.Delete(path);
    }

    // AppendAsync uses this exact name for its atomic outcome replacement.
    private static bool IsArchiveFileName(string name) =>
        name is "manifest.json" or "trace.json" or "outcomes.json" ||
        name.Length == 36 && name.EndsWith(".tmp", StringComparison.Ordinal) && IsId(name[..32]);

    public void Dispose() => _gate.Dispose();
}

internal sealed class HarnessEvidenceCapacityException(string message) : Exception(message);
