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

    private static string CreateStoragePath()
    {
        var path = Path.Join(Path.GetTempPath(), "openclaw-meta-invocation-store-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(path);
        return path;
    }
}