using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using OpenClaw.Core.Abstractions;
using OpenClaw.Core.Models;
using OpenClaw.Core.Observability;
using OpenClaw.Gateway;
using Xunit;

namespace OpenClaw.Tests;

public sealed class HarnessSnapshotPersistenceSinkTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task StopAsync_WhenManifestsAreQueued_ShouldDrainAndStoreUniqueIds()
    {
        var directory = Path.Combine(Path.GetTempPath(), "openclaw-snapshot-" + Guid.NewGuid().ToString("N"));
        try
        {
            using var store = new FileHarnessSnapshotStore(directory);
            using var sink = new HarnessSnapshotPersistenceSink(store, NullLogger<HarnessSnapshotPersistenceSink>.Instance);
            var snapshot = Create("one");
            sink.Publish(snapshot);
            sink.Publish(snapshot);

            await sink.StartAsync(Ct);
            await sink.StopAsync(Ct);

            Assert.Equal([snapshot.Id], await store.ListIdsAsync(Ct));
            Assert.Equal(snapshot.Id, (await store.GetAsync(snapshot.Id, Ct))?.Id);
        }
        finally
        {
            if (Directory.Exists(directory))
                Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public async Task Publish_WhenQueueIsFull_ShouldDropAndWarnOnceForAnId()
    {
        var logger = new RecordingWorkflowLogger<HarnessSnapshotPersistenceSink>();
        var store = Substitute.For<IHarnessSnapshotStore>();
        store.SaveAsync(Arg.Any<HarnessSnapshot>(), Arg.Any<CancellationToken>())
            .Returns(ValueTask.FromResult(HarnessSnapshotSaveResult.Saved));
        using var sink = new HarnessSnapshotPersistenceSink(store, logger);
        for (var i = 0; i < HarnessSnapshotPersistenceSink.QueueCapacity; i++)
            sink.Publish(Create(i.ToString(System.Globalization.CultureInfo.InvariantCulture)));
        var dropped = Create("dropped");
        sink.Publish(dropped);
        sink.Publish(dropped);

        await sink.StartAsync(Ct);
        await sink.StopAsync(Ct);

        Assert.Single(logger.Messages);
        await store.Received(HarnessSnapshotPersistenceSink.QueueCapacity)
            .SaveAsync(Arg.Any<HarnessSnapshot>(), Arg.Any<CancellationToken>());
        await store.DidNotReceive().SaveAsync(dropped, Arg.Any<CancellationToken>());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Publish_WhenSaveFails_ShouldWarnOnceAndAllowRetry(bool storeFull)
    {
        var logger = new RecordingWorkflowLogger<HarnessSnapshotPersistenceSink>();
        var store = Substitute.For<IHarnessSnapshotStore>();
        var snapshot = Create("retry");
        var barrier = Create("barrier");
        var firstCompleted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var saveAttempts = 0;
        store.SaveAsync(snapshot, Arg.Any<CancellationToken>()).Returns(_ =>
        {
            if (++saveAttempts == 1)
            {
                if (!storeFull)
                    throw new UnauthorizedAccessException("private-path");
                return ValueTask.FromResult(HarnessSnapshotSaveResult.StoreFull);
            }

            return ValueTask.FromResult(HarnessSnapshotSaveResult.Saved);
        });
        store.SaveAsync(barrier, Arg.Any<CancellationToken>()).Returns(_ =>
        {
            firstCompleted.TrySetResult();
            return ValueTask.FromResult(HarnessSnapshotSaveResult.Saved);
        });
        using var sink = new HarnessSnapshotPersistenceSink(store, logger);
        sink.Publish(snapshot);
        sink.Publish(barrier);
        await sink.StartAsync(Ct);
        await firstCompleted.Task.WaitAsync(TimeSpan.FromSeconds(10), Ct);

        sink.Publish(snapshot);
        await sink.StopAsync(Ct);

        Assert.Equal(2, saveAttempts);
        var warning = Assert.Single(logger.Messages);
        Assert.DoesNotContain("private-path", warning);
    }

    private static HarnessSnapshot Create(string value) =>
        new HarnessSnapshotBuilder(HarnessSnapshotRuntimes.Native).AddSetting("test", value).Build();
}
