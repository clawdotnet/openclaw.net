using System.Text.Json.Nodes;
using OpenClaw.Core.Abstractions;
using OpenClaw.Core.Models;
using OpenClaw.Core.Observability;
using Xunit;

namespace OpenClaw.Tests;

public sealed class FileHarnessSnapshotStoreTests : IDisposable
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("openclaw-harness-");
    private string StorePath => Path.Join(_root.FullName, "snapshots");

    [Fact]
    public async Task SaveAsync_WhenSnapshotIsNew_ShouldRoundTripWithoutSourceText()
    {
        using var store = new FileHarnessSnapshotStore(StorePath);
        var snapshot = Snapshot();

        Assert.Equal(HarnessSnapshotSaveResult.Saved, await store.SaveAsync(snapshot, Ct));
        var restored = Assert.IsType<HarnessSnapshot>(await store.GetAsync(snapshot.Id, Ct));

        Assert.Equal(snapshot.Id, restored.Id);
        Assert.Equal(snapshot.CreatedAtUtc, restored.CreatedAtUtc);
        Assert.Equal(snapshot.Inputs[0].ContentSha256, restored.Inputs[0].ContentSha256);
        Assert.Equal([snapshot.Id], await store.ListIdsAsync(Ct));
        Assert.DoesNotContain("You are OpenClaw.", await File.ReadAllTextAsync(FilePath(snapshot), Ct));
    }

    [Fact]
    public async Task SaveAsync_WhenCalledConcurrentlyForSameId_ShouldPublishExactlyOneFile()
    {
        using var store = new FileHarnessSnapshotStore(StorePath);
        var snapshot = Snapshot();

        var results = await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => store.SaveAsync(snapshot, Ct).AsTask()));

        Assert.Single(results, result => result == HarnessSnapshotSaveResult.Saved);
        Assert.Equal(7, results.Count(result => result == HarnessSnapshotSaveResult.AlreadyPresent));
        Assert.Equal([FilePath(snapshot)], Directory.GetFiles(StorePath));
    }

    [Fact]
    public async Task SaveAsync_WhenConcurrentIdsCompeteForLastSlot_ShouldKeepOneAndReturnStoreFull()
    {
        using var store = new FileHarnessSnapshotStore(StorePath, maximumSnapshots: 1);
        var snapshots = new[] { Snapshot("one"), Snapshot("two") };

        var results = await Task.WhenAll(snapshots.Select(snapshot => store.SaveAsync(snapshot, Ct).AsTask()));

        Assert.Single(results, result => result == HarnessSnapshotSaveResult.Saved);
        Assert.Single(results, result => result == HarnessSnapshotSaveResult.StoreFull);
        var winner = snapshots[Array.IndexOf(results, HarnessSnapshotSaveResult.Saved)];
        Assert.Equal([winner.Id], await store.ListIdsAsync(Ct));
        Assert.Equal(HarnessSnapshotSaveResult.AlreadyPresent, await store.SaveAsync(winner, Ct));
        Assert.Equal([FilePath(winner)], Directory.GetFiles(StorePath));
    }

    [Fact]
    public async Task SaveAsync_WhenStoreContainsUnrelatedJson_ShouldLeaveLastManifestSlotAvailable()
    {
        using (var setup = new FileHarnessSnapshotStore(StorePath))
            await setup.SaveAsync(Snapshot(), Ct);
        await File.WriteAllTextAsync(Path.Join(StorePath, "notes.json"), "{}", Ct);

        using var store = new FileHarnessSnapshotStore(StorePath, maximumSnapshots: 2);
        Assert.Equal(HarnessSnapshotSaveResult.Saved, await store.SaveAsync(Snapshot("second"), Ct));
        Assert.Equal(HarnessSnapshotSaveResult.StoreFull, await store.SaveAsync(Snapshot("third"), Ct));
        Assert.Equal(2, (await store.ListIdsAsync(Ct)).Count);
    }

    [Fact]
    public async Task SaveAsync_WhenSnapshotIdIsForged_ShouldRejectBeforeCreatingDirectory()
    {
        using var store = new FileHarnessSnapshotStore(StorePath);
        var snapshot = new HarnessSnapshot { Id = EmptyId, Runtime = HarnessSnapshotRuntimes.Native, Inputs = Snapshot().Inputs };

        await Assert.ThrowsAsync<ArgumentException>(async () => await store.SaveAsync(snapshot, Ct));

        Assert.False(Directory.Exists(StorePath));
    }

    [Fact]
    public async Task SaveAsync_WhenManifestExceedsByteLimit_ShouldRejectBeforeCreatingDirectory()
    {
        using var store = new FileHarnessSnapshotStore(StorePath);
        var builder = new HarnessSnapshotBuilder(HarnessSnapshotRuntimes.Native);
        var kind = new string('x', 256);
        var namePrefix = new string('y', 252);
        for (var i = 1000; i < 3000; i++)
            builder.AddContent(kind, namePrefix + i.ToString(System.Globalization.CultureInfo.InvariantCulture), "x");

        await Assert.ThrowsAsync<ArgumentException>(async () => await store.SaveAsync(builder.Build(), Ct));

        Assert.False(Directory.Exists(StorePath));
    }

    [Theory]
    [InlineData("../../etc/passwd")]
    [InlineData("hs_short")]
    [InlineData("")]
    public async Task GetAsync_WhenIdIsMalformed_ShouldRejectBeforeCreatingDirectory(string id)
    {
        using var store = new FileHarnessSnapshotStore(StorePath);

        await Assert.ThrowsAsync<ArgumentException>(async () => await store.GetAsync(id, Ct));

        Assert.False(Directory.Exists(StorePath));
    }

    [Fact]
    public async Task GetAsync_WhenStoreIsAbsent_ShouldReturnNullWithoutCreatingDirectory()
    {
        using var store = new FileHarnessSnapshotStore(StorePath);

        Assert.Null(await store.GetAsync(EmptyId, Ct));
        Assert.Empty(await store.ListIdsAsync(Ct));
        Assert.False(Directory.Exists(StorePath));
    }

    [Theory]
    [InlineData("{")]
    [InlineData("""{"schemaVersion":2,"id":"ID","runtime":"native"}""")]
    [InlineData("""{"schemaVersion":1,"id":"ID","runtime":"maf"}""")]
    [InlineData("""{"schemaVersion":1,"schemaVersion":1,"id":"ID","runtime":"native"}""")]
    [InlineData("""{"id":"ID","runtime":"native"}""")]
    public async Task GetAsync_WhenFileIsTamperedOrUnsupported_ShouldRejectManifest(string template)
    {
        using var store = new FileHarnessSnapshotStore(StorePath);
        var snapshot = Snapshot();
        await store.SaveAsync(snapshot, Ct);
        var contents = template.Replace("ID", snapshot.Id, StringComparison.Ordinal);
        await File.WriteAllTextAsync(FilePath(snapshot), contents, Ct);

        await Assert.ThrowsAsync<InvalidDataException>(async () => await store.GetAsync(snapshot.Id, Ct));
        await Assert.ThrowsAsync<InvalidDataException>(async () => await store.SaveAsync(snapshot, Ct));
        Assert.Equal(contents, await File.ReadAllTextAsync(FilePath(snapshot), Ct));
    }

    [Fact]
    public async Task GetAsync_WhenFileExceedsByteLimit_ShouldRejectManifest()
    {
        using var store = new FileHarnessSnapshotStore(StorePath);
        var snapshot = Snapshot();
        await store.SaveAsync(snapshot, Ct);
        using (var stream = File.OpenWrite(FilePath(snapshot)))
        {
            stream.SetLength(1024 * 1024 + 1);
        }

        await Assert.ThrowsAsync<InvalidDataException>(async () => await store.GetAsync(snapshot.Id, Ct));
    }

    [Fact]
    public async Task GetAsync_WhenOnlyDescriptiveMetadataChanges_ShouldKeepSnapshotIdentity()
    {
        using var store = new FileHarnessSnapshotStore(StorePath);
        var snapshot = Snapshot();
        await store.SaveAsync(snapshot, Ct);
        var manifest = JsonNode.Parse(await File.ReadAllTextAsync(FilePath(snapshot), Ct))!.AsObject();
        var descriptiveTime = DateTimeOffset.UnixEpoch.AddDays(1);
        manifest["createdAtUtc"] = descriptiveTime;
        manifest["inputs"]![0]!["contentLength"] = 42;
        await File.WriteAllTextAsync(FilePath(snapshot), manifest.ToJsonString(), Ct);

        var loaded = Assert.IsType<HarnessSnapshot>(await store.GetAsync(snapshot.Id, Ct));
        Assert.Equal(snapshot.Id, loaded.Id);
        Assert.Equal(descriptiveTime, loaded.CreatedAtUtc);
        Assert.Equal(42, Assert.Single(loaded.Inputs).ContentLength);
    }

    [Fact]
    public async Task ListIdsAsync_WhenUnrelatedFilesExist_ShouldReturnSortedIdsOnly()
    {
        using var store = new FileHarnessSnapshotStore(StorePath);
        var first = Snapshot();
        var second = Snapshot("another prompt");
        await store.SaveAsync(first, Ct);
        await store.SaveAsync(second, Ct);
        await File.WriteAllTextAsync(Path.Join(StorePath, "notes.json"), "{}", Ct);
        await File.WriteAllTextAsync(Path.Join(StorePath, EmptyId + ".tmp"), "{}", Ct);

        Assert.Equal(new[] { first.Id, second.Id }.Order(StringComparer.Ordinal), await store.ListIdsAsync(Ct));
    }

    [Fact]
    public async Task ListIdsAsync_WhenNamedManifestIsCorrupt_ShouldOmitItWithoutFreeingItsSlot()
    {
        using var store = new FileHarnessSnapshotStore(StorePath, maximumSnapshots: 2);
        var valid = Snapshot();
        var corrupt = Snapshot("will not load");
        await store.SaveAsync(valid, Ct);
        await store.SaveAsync(corrupt, Ct);
        await File.WriteAllTextAsync(FilePath(corrupt), "{", Ct);

        Assert.Equal([valid.Id], await store.ListIdsAsync(Ct));
        await Assert.ThrowsAsync<InvalidDataException>(async () => await store.GetAsync(corrupt.Id, Ct));
        Assert.Equal(HarnessSnapshotSaveResult.StoreFull, await store.SaveAsync(Snapshot("another"), Ct));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(100_001)]
    public void Constructor_WhenCapacityIsOutOfRange_ShouldThrow(int maximum)
        => Assert.Throws<ArgumentOutOfRangeException>(() => new FileHarnessSnapshotStore(StorePath, maximum));

    [Fact]
    public async Task SaveAsync_WhenOnUnix_ShouldCreateUserOnlyDirectoryAndFile()
    {
        if (OperatingSystem.IsWindows())
        {
            Assert.Skip("Unix permission modes are not available on Windows.");
            return;
        }

        using var store = new FileHarnessSnapshotStore(StorePath);
        var snapshot = Snapshot();
        await store.SaveAsync(snapshot, Ct);

        Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute, File.GetUnixFileMode(StorePath));
        Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(FilePath(snapshot)));
    }

    [Fact]
    public async Task SaveAsync_WhenExistingDirectoryAllowsGroupAccess_ShouldRejectDirectory()
    {
        if (OperatingSystem.IsWindows())
        {
            Assert.Skip("Unix permission modes are not available on Windows.");
            return;
        }

        Directory.CreateDirectory(StorePath);
        File.SetUnixFileMode(StorePath, UnixFileMode.UserRead | UnixFileMode.UserWrite |
            UnixFileMode.UserExecute | UnixFileMode.GroupRead);
        using var store = new FileHarnessSnapshotStore(StorePath);

        await Assert.ThrowsAsync<IOException>(async () => await store.SaveAsync(Snapshot(), Ct));

        Assert.Empty(Directory.GetFiles(StorePath));
    }

    [Fact]
    public async Task GetAsync_WhenSnapshotFileIsLinked_ShouldRejectLink()
    {
        if (OperatingSystem.IsWindows())
        {
            Assert.Skip("Creating symbolic links may require additional privileges on Windows.");
            return;
        }

        using var store = new FileHarnessSnapshotStore(StorePath);
        var snapshot = Snapshot();
        await store.SaveAsync(snapshot, Ct);
        var external = Path.Join(_root.FullName, "other.json");
        File.Move(FilePath(snapshot), external);
        File.CreateSymbolicLink(FilePath(snapshot), external);

        await Assert.ThrowsAsync<InvalidDataException>(async () => await store.GetAsync(snapshot.Id, Ct));
        Assert.Empty(await store.ListIdsAsync(Ct));
    }

    [Fact]
    public async Task SaveAsync_WhenAlreadyCancelled_ShouldLeaveStoreAbsent()
    {
        using var store = new FileHarnessSnapshotStore(StorePath);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
            await store.SaveAsync(Snapshot(), new CancellationToken(canceled: true)));

        Assert.False(Directory.Exists(StorePath));
    }

    public void Dispose() => _root.Delete(recursive: true);

    private const string EmptyId = "hs_00000000000000000000000000000000";

    private static HarnessSnapshot Snapshot(string prompt = "You are OpenClaw.")
        => new HarnessSnapshotBuilder(HarnessSnapshotRuntimes.Native)
            .AddContent(HarnessSnapshotInputKinds.SystemPrompt, "base", prompt)
            .Build(DateTimeOffset.UnixEpoch);

    private string FilePath(HarnessSnapshot snapshot) => Path.Join(StorePath, snapshot.Id + ".json");
}
