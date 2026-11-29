using System.Text.Json;
using NSubstitute;
using OpenClaw.Agent.Tools;
using OpenClaw.Core.Abstractions;
using OpenClaw.Core.Memory;
using OpenClaw.Core.Models;
using OpenClaw.Core.Pipeline;
using OpenClaw.Core.Sessions;
using OpenClaw.Gateway.Extensions;
using OpenClaw.Gateway.Tools;
using Xunit;

namespace OpenClaw.Tests;

public sealed class SessionTurnIsolationTests
{
    [Fact]
    public async Task GetOrCreateAsync_WhenOnlyResidentIsBusy_ShouldRetainItsHistoryThroughEviction()
    {
        var ct = TestContext.Current.CancellationToken;
        var root = Directory.CreateTempSubdirectory();
        try
        {
            var store = new FileMemoryStore(root.FullName, 4);
            await using var manager = new SessionManager(store, new GatewayConfig
            {
                MaxConcurrentSessions = 1,
                SessionTimeoutMinutes = 1,
                Memory = new() { StoragePath = root.FullName }
            });
            var original = await manager.GetOrCreateAsync("test", "first", ct);
            await using (await manager.AcquireSessionLockAsync(original.Id, ct))
            {
                original.History.Add(new ChatTurn { Role = "user", Content = "first message" });
                original.LastActiveAt = DateTimeOffset.UtcNow.AddHours(-1);
                Assert.Equal(0, await manager.SweepExpiredActiveSessionsAsync(ct));
                await Assert.ThrowsAsync<InvalidOperationException>(() => manager.GetOrCreateAsync("test", "second", ct).AsTask());
                Assert.Same(original, manager.TryGetActiveById(original.Id));
            }
            await manager.GetOrCreateAsync("test", "second", ct);
            Assert.Null(manager.TryGetActiveById(original.Id));
            var restored = await manager.GetOrCreateAsync("test", "first", ct);
            Assert.Equal("first message", Assert.Single(restored.History).Content);
            Assert.Equal(1, manager.ActiveCount);
        }
        finally
        {
            root.Delete(true);
        }
    }

    [Fact]
    public async Task GetOrCreateAsync_WhenEvictionSaveIsPending_ShouldWaitBeforeAdmittingAnotherSession()
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(10));
        var ct = timeout.Token;
        var saving = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var finish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var store = Substitute.For<IMemoryStore>();
        store.SaveSessionAsync(Arg.Any<Session>(), Arg.Any<CancellationToken>()).Returns(_ =>
        {
            saving.TrySetResult();
            return new ValueTask(finish.Task.WaitAsync(ct));
        });
        await using var manager = new SessionManager(store, new GatewayConfig
        {
            MaxConcurrentSessions = 2,
            Tooling = new() { DurableActionJournal = false }
        });
        var resident = await manager.GetOrCreateAsync("test", "first", ct);
        var unrelated = await manager.GetOrCreateAsync("test", "unrelated", ct);
        resident.LastActiveAt = DateTimeOffset.UtcNow.AddHours(-1);
        var admission = manager.GetOrCreateAsync("test", "second", ct).AsTask();
        await saving.Task.WaitAsync(ct);
        Assert.Same(unrelated, await manager.GetOrCreateAsync("test", "unrelated", ct));
        Assert.False(admission.IsCompleted);
        Assert.Same(resident, manager.TryGetActiveById(resident.Id));
        Assert.Null(manager.TryGetActiveById("test:second"));
        finish.SetResult();
        Assert.Equal("test:second", (await admission).Id);
        Assert.Null(manager.TryGetActiveById(resident.Id));
    }

    [Fact]
    public async Task RunAsync_WhenShutdownInterruptsSweep_ShouldWaitUntilTheEvictionLeaseIsReleased()
    {
        var ct = TestContext.Current.CancellationToken;
        var saving = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var finish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var store = Substitute.For<IMemoryStore>();
        store.SaveSessionAsync(Arg.Any<Session>(), Arg.Any<CancellationToken>()).Returns(_ =>
        {
            saving.TrySetResult();
            return new ValueTask(finish.Task.WaitAsync(ct));
        });
        await using var manager = new SessionManager(store, new GatewayConfig
        {
            SessionTimeoutMinutes = 1, Tooling = new() { DurableActionJournal = false }
        });
        var session = await manager.GetOrCreateAsync("test", "idle", ct);
        session.LastActiveAt = DateTimeOffset.UtcNow.AddHours(-1);
        using var stopping = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var loop = GatewaySessionCleanupWorker.RunAsync(Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance,
            manager, stopping.Token, TimeSpan.FromMilliseconds(1));
        await saving.Task.WaitAsync(ct);
        stopping.Cancel();
        Assert.False(loop.IsCompleted);
        finish.SetResult();
        await loop.WaitAsync(ct);
        Assert.Equal(1, manager.SessionLocks[session.Id].CurrentCount);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task EvictAsync_WhenOneSaveFails_ShouldKeepThatSessionAndEvictAnother(bool sweep)
    {
        var ct = TestContext.Current.CancellationToken;
        var store = Substitute.For<IMemoryStore>();
        store.SaveSessionAsync(Arg.Is<Session>(s => s.SenderId == "bad"), ct)
            .Returns(_ => ValueTask.FromException(new IOException("save failed")));
        await using var manager = new SessionManager(store, new GatewayConfig
        {
            MaxConcurrentSessions = 2, SessionTimeoutMinutes = 1,
            Tooling = new() { DurableActionJournal = false }
        });
        var bad = await manager.GetOrCreateAsync("test", "bad", ct);
        var good = await manager.GetOrCreateAsync("test", "good", ct);
        bad.LastActiveAt = DateTimeOffset.UtcNow.AddHours(-2);
        good.LastActiveAt = DateTimeOffset.UtcNow.AddHours(-1);
        if (sweep)
            Assert.Equal(1, await manager.SweepExpiredActiveSessionsAsync(ct));
        else
            await manager.GetOrCreateAsync("test", "new", ct);
        Assert.Same(bad, manager.TryGetActiveById(bad.Id));
        Assert.Equal(SessionState.Active, bad.State);
        Assert.Null(manager.TryGetActiveById(good.Id));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("another-account")]
    public async Task ExecuteAsync_WhenCallerCannotWriteOwnedSession_ShouldDeclineEveryDispatch(string? account)
    {
        var ct = TestContext.Current.CancellationToken;
        await using var sessions = new SessionManager(Substitute.For<IMemoryStore>(), new GatewayConfig());
        await using var pipeline = new MessagePipeline();
        var source = await sessions.GetOrCreateAsync("test", "source", ct);
        await sessions.GetOrCreateByIdAsync("owned", "test", "target", ct, "owner");
        var context = new ToolExecutionContext { Session = source, TurnContext = new() };
        using var caller = new SessionWriteCaller(account, false).Enter();
        const string send = """{"session_id":"owned","message":"hello"}""";
        Assert.Equal(SessionAccess.DeniedMessage, await new SessionsSendTool(sessions, pipeline).ExecuteAsync(send, context, ct));
        Assert.Equal(SessionAccess.DeniedMessage, await new SessionsYieldTool(sessions, pipeline).ExecuteAsync(send, context, ct));
        Assert.Equal(SessionAccess.DeniedMessage, await new SessionsSpawnTool(sessions, pipeline).ExecuteAsync("""{"session_id":"owned","prompt":"hello"}""", context, ct));
        Assert.Equal(SessionAccess.DeniedMessage, await new SessionsTool(sessions, pipeline.InboundWriter).ExecuteAsync("""{"action":"send","sessionId":"owned","message":"hello"}""", ct));
        Assert.False(pipeline.InboundReader.TryRead(out _));
    }

    [Theory]
    [InlineData("owner", false)]
    [InlineData("operator", true)]
    public async Task ExecuteAsync_WhenYieldingToAuthorizedSession_ShouldReturnOnlyTheRequestedTurn(string account, bool admin)
    {
        var ct = TestContext.Current.CancellationToken;
        await using var sessions = new SessionManager(Substitute.For<IMemoryStore>(), new GatewayConfig());
        await using var pipeline = new MessagePipeline();
        var source = await sessions.GetOrCreateAsync("test", "source", ct);
        var target = await sessions.GetOrCreateByIdAsync("owned", "test", "target", ct, "owner");
        var context = new ToolExecutionContext { Session = source, TurnContext = new() };
        var caller = new SessionWriteCaller(account, admin);
        using var scope = caller.Enter();
        var tool = new SessionsYieldTool(sessions, pipeline);
        const string request = """{"session_id":"owned","message":"hello"}""";
        var first = tool.ExecuteAsync(request, context, ct).AsTask();
        var second = tool.ExecuteAsync(request, context, ct).AsTask();
        Assert.True(pipeline.InboundReader.TryRead(out var a));
        Assert.True(pipeline.InboundReader.TryRead(out var b));
        Assert.Equal(caller, a.CrossSessionCaller);
        Assert.NotEqual(a.MessageId, b.MessageId);
        Assert.False(a.RequestCancellation.CanBeCanceled);
        target.History.Add(new ChatTurn { Role = "assistant", Content = "unrelated" });
        b.TurnReply!.SetResult("second turn");
        Assert.EndsWith("second turn", await second);
        Assert.False(first.IsCompleted);
        a.TurnReply!.SetResult("first turn");
        Assert.EndsWith("first turn", await first);

        await new SessionsSpawnTool(sessions, pipeline).ExecuteAsync("""{"session_id":"child","prompt":"start"}""", context, ct);
        Assert.Equal(account, sessions.TryGetActiveById("child")!.OwnerAccountId);
    }

    [Fact]
    public void Apply_WhenCrossSessionCallerIsAnonymous_ShouldClearPreviousToolIdentity()
    {
        var target = new Session { Id = "unowned", ChannelId = "test", SenderId = "target", AuthenticatedUserId = "previous" };
        var message = new InboundMessage
        {
            ChannelId = "test", SenderId = "system", Text = "hello", IsSystem = true,
            CrossSessionCaller = new SessionWriteCaller(null, false)
        };
        Assert.True(TurnIdentity.Apply(target, message));
        Assert.Null(target.AuthenticatedUserId);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("original")]
    public void Apply_WhenContinuationFollowsAnotherWriter_ShouldRestoreOriginatingIdentity(string? account)
    {
        var session = new Session { Id = "thread", ChannelId = "test", SenderId = "user", AuthenticatedUserId = "later" };
        var continuation = new InboundMessage
        {
            ChannelId = "test", SenderId = "user", Text = "continue", IsSystem = true,
            ContinuationCaller = new SessionWriteCaller(account, false)
        };
        Assert.True(TurnIdentity.Apply(session, continuation));
        Assert.Equal(account, session.AuthenticatedUserId);
    }

    [Theory]
    [InlineData("4", "Blocked")]
    [InlineData("\"BudgetLimited\"", "BudgetLimited")]
    [InlineData("999", null)]
    public void Read_WhenRunStateComesFromSessionJson_ShouldDecodeDashboardLabel(string wireValue, string? expected)
    {
        using var json = JsonDocument.Parse($"{{\"runState\":{wireValue}}}");
        Assert.Equal(expected, SessionRunStateReader.Read(json.RootElement));
    }
}
