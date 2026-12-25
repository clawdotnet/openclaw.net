using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using OpenClaw.Agent;
using OpenClaw.Core.Abstractions;
using OpenClaw.Core.Models;
using OpenClaw.Core.Sessions;
using OpenClaw.Gateway;
using OpenClaw.Gateway.Models;
using Xunit;

namespace OpenClaw.Tests;

public sealed class MetaInvocationStoreTests
{
    [Fact]
    public async Task InvokeAsync_WhenAdmissionFails_ShouldAllowRetryWithTheSameKey()
    {
        var ct = TestContext.Current.CancellationToken;
        var path = CreateStoragePath();
        try
        {
            using var claims = new MetaInvocationStore(path, 30);
            var memory = Substitute.For<IMemoryStore>();
            var session = new Session { Id = "target", ChannelId = "test", SenderId = "user" };
            memory.GetSessionAsync(session.Id, ct).Returns(session);
            await using var sessions = new SessionManager(memory, new GatewayConfig
            {
                MaxConcurrentSessions = 1, Tooling = new() { DurableActionJournal = false }
            });
            var busy = await sessions.GetOrCreateAsync("test", "busy", ct);
            var runtime = Substitute.For<IAgentRuntime>();
            runtime.InvokeMetaSkillAsync(session, "skill", "input", ct).Returns("done");
            var service = new MetaInvocationService(claims, sessions, runtime, NullLogger<MetaInvocationService>.Instance);
            var request = new MetaSkillInvocationRequest("skill", "input", session.Id);
            await using (await sessions.AcquireSessionLockAsync(busy.Id, ct))
                await Assert.ThrowsAsync<InvalidOperationException>(() => service.InvokeAsync("caller", null, false, "key", request, ct));

            var retry = await service.InvokeAsync("caller", null, false, "key", request, ct);
            Assert.Equal(200, retry.StatusCode);
            Assert.Equal("done", retry.Response!.Result);
            await runtime.Received(1).InvokeMetaSkillAsync(session, "skill", "input", ct);
        }
        finally
        {
            Directory.Delete(path, recursive: true);
        }
    }

    [Theory]
    [InlineData("current")]
    [InlineData("missing")]
    public async Task FindAsync_WhenRetentionExpires_ShouldPersistPruningOnHitAndMiss(string key)
    {
        var ct = TestContext.Current.CancellationToken;
        var path = CreateStoragePath();
        try
        {
            using var store = new MetaInvocationStore(path, 1);
            var now = DateTimeOffset.UtcNow;
            var record = new MetaInvocationRecord("caller", "current", "hash", Guid.NewGuid(),
                MetaInvocationStatus.Completed, "result", null, now);
            List<MetaInvocationRecord> records = [record, record with
            {
                IdempotencyKey = "expired", InvocationId = Guid.NewGuid(), CreatedAtUtc = now.AddDays(-2)
            }];
            var ledger = Path.Join(path, "meta-invocations.json");
            await File.WriteAllTextAsync(ledger, JsonSerializer.Serialize(records, MetaInvocationJsonContext.Default.ListMetaInvocationRecord), ct);
            var found = await store.FindAsync("caller", key, "hash", ct);
            Assert.Equal(key == "current", found is not null);
            var remaining = JsonSerializer.Deserialize(await File.ReadAllTextAsync(ledger, ct), MetaInvocationJsonContext.Default.ListMetaInvocationRecord);
            Assert.Equal(record, Assert.Single(remaining!));
        }
        finally
        {
            Directory.Delete(path, recursive: true);
        }
    }

    [Fact]
    public async Task InvokeAsync_WhenDuplicatesArriveBeforeAdmission_ShouldReturnRunningDuringExecution()
    {
        var ct = TestContext.Current.CancellationToken;
        var path = CreateStoragePath();
        try
        {
            using var store = new MetaInvocationStore(path, 30);
            await using var sessions = new SessionManager(Substitute.For<IMemoryStore>(),
                new GatewayConfig { Tooling = new() { DurableActionJournal = false } });
            var target = await sessions.GetOrCreateAsync("test", "target", ct);
            var finish = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
            var runtime = Substitute.For<IAgentRuntime>();
            runtime.InvokeMetaSkillAsync(target, "skill", "input", ct).Returns(finish.Task);
            var service = new MetaInvocationService(store, sessions, runtime, NullLogger<MetaInvocationService>.Instance);
            var request = new MetaSkillInvocationRequest("skill", "input", target.Id);
            Task<MetaInvocationExecutionResult>[] calls;
            await using (await sessions.AcquireSessionLockAsync(target.Id, ct))
            {
                calls = [service.InvokeAsync("caller", null, false, "key", request, ct),
                    service.InvokeAsync("caller", null, false, "key", request, ct)];
                Assert.All(calls, call => Assert.False(call.IsCompleted));
            }
            try
            {
                var first = await Task.WhenAny(calls).WaitAsync(TimeSpan.FromSeconds(5), ct);
                Assert.Equal(202, (await first).StatusCode);
            }
            finally
            {
                finish.TrySetResult("done");
            }
            var results = await Task.WhenAll(calls);
            Assert.Single(results, result => result.StatusCode == 200);
            Assert.Equal(results[0].Response!.InvocationId, results[1].Response!.InvocationId);
            await runtime.Received(1).InvokeMetaSkillAsync(target, "skill", "input", ct);
        }
        finally
        {
            Directory.Delete(path, recursive: true);
        }
    }

    [Fact]
    public async Task BeginOrGetAsync_WhenKeyAndRequestMatch_ShouldReturnExistingRecord()
    {
        var storagePath = CreateStoragePath();

        try
        {
            using var store = new MetaInvocationStore(storagePath, retentionDays: 30);
            var started = await store.BeginOrGetAsync("caller", "key", "hash", TestContext.Current.CancellationToken);
            var existing = await store.BeginOrGetAsync("caller", "key", "hash", TestContext.Current.CancellationToken);

            Assert.Equal(MetaInvocationClaimKind.Started, started.Kind);
            Assert.Equal(MetaInvocationClaimKind.Existing, existing.Kind);
            Assert.Equal(started.Record.InvocationId, existing.Record.InvocationId);
            Assert.Equal(MetaInvocationStatus.Running, existing.Record.Status);
        }
        finally
        {
            Directory.Delete(storagePath, recursive: true);
        }
    }

    [Fact]
    public async Task BeginOrGetAsync_WhenKeyMatchesButRequestDiffers_ShouldReturnConflict()
    {
        var storagePath = CreateStoragePath();

        try
        {
            using var store = new MetaInvocationStore(storagePath, retentionDays: 30);
            await store.BeginOrGetAsync("caller", "key", "first-hash", TestContext.Current.CancellationToken);

            var conflict = await store.BeginOrGetAsync("caller", "key", "second-hash", TestContext.Current.CancellationToken);

            Assert.Equal(MetaInvocationClaimKind.Conflict, conflict.Kind);
            Assert.Equal("first-hash", conflict.Record.RequestHash);
        }
        finally
        {
            Directory.Delete(storagePath, recursive: true);
        }
    }

    [Fact]
    public async Task BeginOrGetAsync_WhenCalledConcurrently_ShouldCreateOnlyOneInvocation()
    {
        var storagePath = CreateStoragePath();

        try
        {
            using var store = new MetaInvocationStore(storagePath, retentionDays: 30);
            var claims = await Task.WhenAll(Enumerable.Range(0, 20).Select(_ =>
                store.BeginOrGetAsync("caller", "key", "hash", TestContext.Current.CancellationToken)));

            Assert.Single(claims, claim => claim.Kind == MetaInvocationClaimKind.Started);
            Assert.Single(claims.Select(claim => claim.Record.InvocationId).Distinct());
        }
        finally
        {
            Directory.Delete(storagePath, recursive: true);
        }
    }

    [Fact]
    public async Task MarkInterruptedInvocationsUncertainAsync_WhenStoreIsReopened_ShouldNotMakeRunningInvocationRunnable()
    {
        var storagePath = CreateStoragePath();

        try
        {
            using var originalStore = new MetaInvocationStore(storagePath, retentionDays: 30);
            var started = await originalStore.BeginOrGetAsync("caller", "key", "hash", TestContext.Current.CancellationToken);
            originalStore.Dispose();

            using var reopenedStore = new MetaInvocationStore(storagePath, retentionDays: 30);
            await reopenedStore.MarkInterruptedInvocationsUncertainAsync(TestContext.Current.CancellationToken);
            var existing = await reopenedStore.BeginOrGetAsync("caller", "key", "hash", TestContext.Current.CancellationToken);

            Assert.Equal(MetaInvocationClaimKind.Existing, existing.Kind);
            Assert.Equal(started.Record.InvocationId, existing.Record.InvocationId);
            Assert.Equal(MetaInvocationStatus.Uncertain, existing.Record.Status);
        }
        finally
        {
            Directory.Delete(storagePath, recursive: true);
        }
    }

    [Fact]
    public async Task MarkInterruptedInvocationsUncertainAsync_WhenAnotherProcessOwnsLease_ShouldKeepInvocationRunning()
    {
        var storagePath = CreateStoragePath();

        try
        {
            using var activeStore = new MetaInvocationStore(storagePath, retentionDays: 30);
            var started = await activeStore.BeginOrGetAsync("caller", "key", "hash", TestContext.Current.CancellationToken);
            using var startupStore = new MetaInvocationStore(storagePath, retentionDays: 30);

            await startupStore.MarkInterruptedInvocationsUncertainAsync(TestContext.Current.CancellationToken);
            var existing = await startupStore.BeginOrGetAsync("caller", "key", "hash", TestContext.Current.CancellationToken);

            Assert.Equal(MetaInvocationClaimKind.Existing, existing.Kind);
            Assert.Equal(started.Record.InvocationId, existing.Record.InvocationId);
            Assert.Equal(MetaInvocationStatus.Running, existing.Record.Status);
        }
        finally
        {
            Directory.Delete(storagePath, recursive: true);
        }
    }

    [Fact]
    public async Task CompleteAsync_WhenStoreIsReopened_ShouldReplayPersistedResult()
    {
        var storagePath = CreateStoragePath();

        try
        {
            using var store = new MetaInvocationStore(storagePath, retentionDays: 30);
            var started = await store.BeginOrGetAsync("caller", "key", "hash", TestContext.Current.CancellationToken);
            await store.CompleteAsync("caller", "key", "persisted result", TestContext.Current.CancellationToken);

            using var reopenedStore = new MetaInvocationStore(storagePath, retentionDays: 30);
            var existing = await reopenedStore.BeginOrGetAsync("caller", "key", "hash", TestContext.Current.CancellationToken);

            Assert.Equal(MetaInvocationClaimKind.Existing, existing.Kind);
            Assert.Equal(started.Record.InvocationId, existing.Record.InvocationId);
            Assert.Equal(MetaInvocationStatus.Completed, existing.Record.Status);
            Assert.Equal("persisted result", existing.Record.Result);
        }
        finally
        {
            Directory.Delete(storagePath, recursive: true);
        }
    }

    [Fact]
    public async Task MarkInterruptedInvocationsUncertainAsync_WhenItRacesLiveClaims_ShouldNeverThrowAndKeepRunsRunning()
    {
        var storagePath = CreateStoragePath();
        var cancellationToken = TestContext.Current.CancellationToken;

        try
        {
            using var liveStore = new MetaInvocationStore(storagePath, retentionDays: 30);
            using var sweeperStore = new MetaInvocationStore(storagePath, retentionDays: 30);

            var claimed = await liveStore.BeginOrGetAsync("caller", "key", "hash", cancellationToken);

            // Two store instances over one ledger reproduce the cross-handle lease open that Windows
            // reports as UnauthorizedAccessException: the sweep probes every Running record it did not
            // lease itself, which includes the lease liveStore is still holding. Interleaving it with
            // fresh claims keeps those probes landing on a held lease rather than on a file that was
            // already released.
            var sweep = Task.Run(async () =>
            {
                for (var index = 0; index < 20; index++)
                    await sweeperStore.MarkInterruptedInvocationsUncertainAsync(cancellationToken);
            }, cancellationToken);
            var claims = Task.Run(async () =>
            {
                for (var index = 0; index < 20; index++)
                    await liveStore.BeginOrGetAsync("caller", $"live-{index}", "hash", cancellationToken);
            }, cancellationToken);

            await Task.WhenAll(sweep, claims);

            var existing = await sweeperStore.BeginOrGetAsync("caller", "key", "hash", cancellationToken);

            Assert.Equal(MetaInvocationClaimKind.Existing, existing.Kind);
            Assert.Equal(claimed.Record.InvocationId, existing.Record.InvocationId);
            Assert.Equal(MetaInvocationStatus.Running, existing.Record.Status);
        }
        finally
        {
            Directory.Delete(storagePath, recursive: true);
        }
    }

    [Fact]
    public async Task MarkInterruptedInvocationsUncertainAsync_WhenLeaseFileIsNotWritableOnUnix_ShouldReportTheFailure()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows() || Environment.IsPrivilegedProcess, "Needs enforced Unix file permissions.");
        var storagePath = CreateStoragePath();
        var cancellationToken = TestContext.Current.CancellationToken;
        try
        {
            Guid invocationId;
            using (var store = new MetaInvocationStore(storagePath, retentionDays: 30))
                invocationId = (await store.BeginOrGetAsync("caller", "key", "hash", cancellationToken)).Record.InvocationId;
            var ledger = Assert.Single(Directory.GetFiles(storagePath, "*.json", SearchOption.AllDirectories));
            var lease = Path.Join(Path.GetDirectoryName(ledger), $"meta-invocation-{invocationId:N}.lease");
            await File.WriteAllTextAsync(lease, "", cancellationToken);
            if (!OperatingSystem.IsWindows())
                File.SetUnixFileMode(lease, UnixFileMode.UserRead);

            using var sweeper = new MetaInvocationStore(storagePath, retentionDays: 30);
            await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
                sweeper.MarkInterruptedInvocationsUncertainAsync(cancellationToken));
        }
        finally
        {
            Directory.Delete(storagePath, recursive: true);
        }
    }

    private static string CreateStoragePath()
    {
        var path = Path.Join(Path.GetTempPath(), "openclaw-meta-invocation-store-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(path);
        return path;
    }
}