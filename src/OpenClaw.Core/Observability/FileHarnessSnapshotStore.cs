using System.Text.Json;
using System.Text.Json.Serialization;
using OpenClaw.Core.Abstractions;
using OpenClaw.Core.Models;

namespace OpenClaw.Core.Observability;

/// <summary>
/// Stores manifests in a dedicated application-owned directory with one writer instance.
/// On Windows the caller must configure a private ACL; this store does not set or validate ACLs.
/// </summary>
public sealed class FileHarnessSnapshotStore : IHarnessSnapshotStore, IDisposable
{
    private const int MaximumManifestBytes = 1024 * 1024;
    private const string InvalidManifest = "Harness snapshot is unreadable or does not match its ID.";
    private const UnixFileMode PrivateFileMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
    private const UnixFileMode PrivateDirectoryMode = PrivateFileMode | UnixFileMode.UserExecute;
    private const UnixFileMode OtherAccess = UnixFileMode.GroupRead | UnixFileMode.GroupWrite | UnixFileMode.GroupExecute |
        UnixFileMode.OtherRead | UnixFileMode.OtherWrite | UnixFileMode.OtherExecute;

    private static readonly CoreJsonContext ReadContext = new(new JsonSerializerOptions(CoreJsonContext.Default.Options)
    {
        AllowDuplicateProperties = false,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow
    });

    private readonly string _directory;
    private readonly int _maximumSnapshots;
    private readonly SemaphoreSlim _writeGate = new(1, 1);

    public FileHarnessSnapshotStore(string directory, int maximumSnapshots = 1000)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(maximumSnapshots, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(maximumSnapshots, 100_000);
        _directory = Path.TrimEndingDirectorySeparator(Path.GetFullPath(directory));
        _maximumSnapshots = maximumSnapshots;
    }

    public async ValueTask<HarnessSnapshotSaveResult> SaveAsync(HarnessSnapshot snapshot, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (!HarnessSnapshotBuilder.VerifyId(snapshot))
            throw new ArgumentException(InvalidManifest, nameof(snapshot));

        var bytes = JsonSerializer.SerializeToUtf8Bytes(snapshot, CoreJsonContext.Default.HarnessSnapshot);
        if (bytes.Length > MaximumManifestBytes)
            throw new ArgumentException("Harness snapshot exceeds the storage size limit.", nameof(snapshot));

        var path = SnapshotPath(snapshot.Id);
        await _writeGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            EnsurePrivateDirectory();
            if (await ReadManifestAsync(path, snapshot.Id, ct).ConfigureAwait(false) is not null)
                return HarnessSnapshotSaveResult.AlreadyPresent;

            var count = 0;
            // Corrupt manifests still occupy storage until an operator removes them.
            foreach (var _ in EnumerateManifestPaths(ct))
            {
                if (++count == _maximumSnapshots)
                    return HarnessSnapshotSaveResult.StoreFull;
            }

            return await WriteManifestAsync(path, snapshot.Id, bytes, ct).ConfigureAwait(false);
        }
        finally
        {
            _writeGate.Release();
        }
    }

    public async ValueTask<HarnessSnapshot?> GetAsync(string id, CancellationToken ct)
    {
        if (!HarnessSnapshotBuilder.IsWellFormedId(id))
            throw new ArgumentException("Invalid harness snapshot ID.", nameof(id));

        ct.ThrowIfCancellationRequested();
        return HasPrivateDirectory()
            ? await ReadManifestAsync(SnapshotPath(id), id, ct).ConfigureAwait(false)
            : null;
    }

    public async ValueTask<IReadOnlyList<string>> ListIdsAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (!HasPrivateDirectory())
            return [];

        var ids = new List<string>();
        foreach (var (path, id) in EnumerateManifestPaths(ct))
        {
            try
            {
                if (await ReadManifestAsync(path, id, ct).ConfigureAwait(false) is not null)
                    ids.Add(id);
            }
            catch (Exception ex) when (ex is InvalidDataException or UnauthorizedAccessException)
            {
                // A direct lookup still reports the bad file; inventory returns loadable manifests only.
            }
        }

        ids.Sort(StringComparer.Ordinal);
        return ids;
    }

    private IEnumerable<(string Path, string Id)> EnumerateManifestPaths(CancellationToken ct)
    {
        foreach (var path in Directory.EnumerateFiles(_directory, "*.json"))
        {
            ct.ThrowIfCancellationRequested();
            var id = Path.GetFileNameWithoutExtension(path);
            if (HarnessSnapshotBuilder.IsWellFormedId(id) &&
                string.Equals(Path.GetExtension(path), ".json", StringComparison.Ordinal))
            {
                yield return (path, id);
            }
        }
    }

    private async Task<HarnessSnapshotSaveResult> WriteManifestAsync(string path, string id, byte[] bytes, CancellationToken ct)
    {
        var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        var created = false;
        try
        {
            var options = new FileStreamOptions
            {
                Mode = FileMode.CreateNew,
                Access = FileAccess.Write,
                Share = FileShare.None,
                Options = FileOptions.Asynchronous
            };
            if (!OperatingSystem.IsWindows())
                options.UnixCreateMode = PrivateFileMode;

            using (var stream = new FileStream(temporary, options))
            {
                created = true;
                await stream.WriteAsync(bytes, ct).ConfigureAwait(false);
                stream.Flush(flushToDisk: true);
            }

            ct.ThrowIfCancellationRequested();
            try
            {
                File.Move(temporary, path, overwrite: false);
                return HarnessSnapshotSaveResult.Saved;
            }
            catch (IOException)
            {
                if (await ReadManifestAsync(path, id, ct).ConfigureAwait(false) is not null)
                    return HarnessSnapshotSaveResult.AlreadyPresent;

                throw;
            }
        }
        finally
        {
            if (created)
                File.Delete(temporary);
        }
    }

    private static async Task<HarnessSnapshot?> ReadManifestAsync(string path, string id, CancellationToken ct)
    {
        try
        {
            var attributes = File.GetAttributes(path);
            if ((attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0 || !IsPrivateOnUnix(path))
                throw new InvalidDataException(InvalidManifest);

            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, bufferSize: 4096, useAsync: true);
            var length = stream.Length;
            if (length <= 0 || length > MaximumManifestBytes)
                throw new InvalidDataException(InvalidManifest);

            var bytes = new byte[(int)length];
            await stream.ReadExactlyAsync(bytes, ct).ConfigureAwait(false);
            if (stream.ReadByte() != -1)
                throw new InvalidDataException(InvalidManifest);

            var snapshot = JsonSerializer.Deserialize(bytes, ReadContext.HarnessSnapshot);
            if (snapshot is null || snapshot.Id != id || !HarnessSnapshotBuilder.VerifyId(snapshot))
                throw new InvalidDataException(InvalidManifest);

            return snapshot;
        }
        catch (FileNotFoundException)
        {
            return null;
        }
        catch (DirectoryNotFoundException)
        {
            return null;
        }
        catch (Exception ex) when (ex is JsonException or EndOfStreamException)
        {
            throw new InvalidDataException(InvalidManifest, ex);
        }
    }

    // Callers validate the ID before using it as a filename. Join retains the configured base path.
    private string SnapshotPath(string id) => Path.Join(_directory, id + ".json");

    private void EnsurePrivateDirectory()
    {
        if (HasPrivateDirectory())
            return;

        if (OperatingSystem.IsWindows())
            Directory.CreateDirectory(_directory);
        else
            Directory.CreateDirectory(_directory, PrivateDirectoryMode);

        HasPrivateDirectory();
    }

    private bool HasPrivateDirectory()
    {
        try
        {
            var attributes = File.GetAttributes(_directory);
            if ((attributes & FileAttributes.Directory) == 0 || (attributes & FileAttributes.ReparsePoint) != 0 ||
                !IsPrivateOnUnix(_directory))
            {
                throw new IOException("Harness snapshot storage requires a private, non-linked directory.");
            }

            return true;
        }
        catch (FileNotFoundException)
        {
            return false;
        }
        catch (DirectoryNotFoundException)
        {
            return false;
        }
    }

    private static bool IsPrivateOnUnix(string path)
        => OperatingSystem.IsWindows() || (File.GetUnixFileMode(path) & OtherAccess) == 0;

    public void Dispose() => _writeGate.Dispose();
}
