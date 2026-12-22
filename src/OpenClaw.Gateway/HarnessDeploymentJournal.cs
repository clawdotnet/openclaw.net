using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using OpenClaw.Core.Models;

namespace OpenClaw.Gateway;

internal sealed record HarnessVersion(string ProposalId, HarnessApplication Application, string? Before, string After);

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow, AllowDuplicateProperties = false,
    RespectRequiredConstructorParameters = true)]
[JsonSerializable(typeof(HarnessVersion))]
internal partial class HarnessVersionJson : JsonSerializerContext;

/// <summary>One replaceable file per version. The proposal is a recoverable projection of this journal.</summary>
internal sealed class HarnessDeploymentJournal(string storage)
{
    private readonly string _directory = Path.Combine(Path.GetFullPath(storage), "harness-deployments");

    internal static string Digest(string? text) => Convert.ToHexStringLower(
        SHA256.HashData(Encoding.UTF8.GetBytes(text is null ? "absent" : "present\n" + text)));

    public bool Exists => Directory.Exists(_directory);

    public FileStream Lock()
    {
        if (OperatingSystem.IsWindows())
            Directory.CreateDirectory(_directory);
        else
            Directory.CreateDirectory(_directory, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);

        var path = Path.Join(_directory, ".lock");
        if (new DirectoryInfo(_directory).LinkTarget is not null || new FileInfo(path).LinkTarget is not null ||
            !OperatingSystem.IsWindows() && (File.GetUnixFileMode(_directory) &
                (UnixFileMode.GroupRead | UnixFileMode.GroupWrite | UnixFileMode.GroupExecute |
                 UnixFileMode.OtherRead | UnixFileMode.OtherWrite | UnixFileMode.OtherExecute)) != 0)
            throw new InvalidDataException("Invalid harness deployment location.");
        return new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
    }

    private string PathFor(string id) => Path.Join(_directory, Digest(id) + ".json");

    public IEnumerable<HarnessVersion> Read()
    {
        foreach (var path in Directory.EnumerateFiles(_directory, "*.json"))
        {
            var file = new FileInfo(path);
            if (file.LinkTarget is not null || file.Length > 1024 * 1024)
                throw new InvalidDataException("Invalid deployment record.");
            HarnessVersion? version;
            try
            {
                version = JsonSerializer.Deserialize(File.ReadAllBytes(path), HarnessVersionJson.Default.HarnessVersion);
            }
            catch (JsonException ex)
            {
                throw new InvalidDataException("Damaged harness deployment.", ex);
            }
            if (version is not { Application: { Approval: not null } receipt, After: not null } ||
                PathFor(version.ProposalId) != path || Digest(version.Before) != receipt.BeforeDigest ||
                Digest(version.After) != receipt.AfterDigest)
                throw new InvalidDataException("Damaged harness deployment.");
            yield return version;
        }
    }

    public void Commit(HarnessVersion version)
    {
        var destination = PathFor(version.ProposalId);
        var temp = destination + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                JsonSerializer.Serialize(stream, version, HarnessVersionJson.Default.HarnessVersion);
                stream.Flush(flushToDisk: true);
            }
            File.Move(temp, destination, overwrite: true);
        }
        finally
        {
            File.Delete(temp);
        }
    }
}
