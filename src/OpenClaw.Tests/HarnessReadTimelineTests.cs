using System.Net;
using System.Text.Json;
using OpenClaw.Agent;
using OpenClaw.Agent.Tools;
using OpenClaw.Core.Models;
using OpenClaw.Core.Observability;
using OpenClaw.Core.Plugins;
using OpenClaw.Diagnosis;
using OpenClaw.Gateway;
using Xunit;

namespace OpenClaw.Tests;

public sealed class HarnessReadTimelineTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;
    private static readonly string Snapshot = new HarnessSnapshotBuilder(HarnessSnapshotRuntimes.Native)
        .AddSetting("model", "test").Build().Id;

    [Fact]
    public async Task ExecuteAsync_WhenNarrowerWebRetrySucceeds_ShouldKeepOpaqueIdentityWithinOneTurn()
    {
        using var client = new HttpClient(new TimeoutOnce());
        using var tool = new WebFetchTool(new WebFetchConfig(), client);
        using var audit = new ToolAuditLog(null);
        var executor = new OpenClawToolExecutor([tool], 5, false, [], [], auditLog: audit);
        var session = new Session { Id = "session", ChannelId = "test", SenderId = "user" };
        var turn = new TurnContext { HarnessTurnId = "first", HarnessEvidenceEnabled = true };

        async Task<ToolAuditEntry> Fetch(string key, int limit, string format = "markdown")
        {
            turn.NextHarnessUsageOrdinal();
            var args = JsonSerializer.Serialize(new { url = "https://192.0.2.1/read?key=" + key, max_length = limit, format });
            var result = await executor.ExecuteAsync(tool.Name, args, Guid.NewGuid().ToString("N"), session, turn, false, null, Ct);
            return Assert.Single(audit.SnapshotRecent(), item => item.HarnessInvocationId == result.Invocation.HarnessInvocationId);
        }

        var failed = await Fetch("sensitive", 4096);
        var other = await Fetch("other", 500);
        var retry = await Fetch("sensitive", 100);
        Assert.Equal("timeout", failed.ReportedOutcome);
        Assert.Equal("complete", retry.HarnessResult?.DataCoverage);
        Assert.Equal(1, failed.ReadOperation!.CallOrdinal);
        Assert.Equal(3, retry.ReadOperation!.CallOrdinal);
        Assert.Equal(failed.ReadOperation.Id, retry.ReadOperation.Id);
        Assert.NotEqual(failed.ReadOperation.Id, other.ReadOperation!.Id);
        Assert.NotEqual(failed.ReadOperation.Id, (await Fetch("sensitive", 100, "html")).ReadOperation!.Id);
        Assert.DoesNotContain("sensitive", JsonSerializer.Serialize(retry, ToolAuditJsonContext.Default.ToolAuditEntry));
        turn = new TurnContext { HarnessTurnId = "second", HarnessEvidenceEnabled = true };
        Assert.NotEqual(failed.ReadOperation.Id, (await Fetch("sensitive", 100)).ReadOperation!.Id);
        turn = new TurnContext { HarnessTurnId = "third" };
        Assert.Null((await Fetch("sensitive", 100)).ReadOperation);
    }

    [Theory]
    [InlineData("complete", 1, 2, true)]
    [InlineData("partial", 1, 2, false)]
    [InlineData(null, 1, 2, false)]
    [InlineData("complete", 2, 2, false)]
    [InlineData("complete", 1, 1, false)]
    [InlineData("complete", null, null, false)]
    public void Analyze_WhenAnotherReadCompletes_ShouldResolveOnlyALaterCompleteRetry(
        string? coverage, int? operation, int? call, bool recovered)
    {
        var first = new DiagnosisTrace(0, [new(1, "read_file", "timeout", null, 1, 1),
            new(2, "read_file", "completed", coverage, operation, call)]);
        var second = new DiagnosisTrace(1, [first.Events[0]]);
        var diagnosis = HarnessDiagnosis.Analyze(new(Snapshot, "spec", "fix", [first, second]));
        Assert.Equal(recovered, diagnosis is null);
        Assert.Equal(recovered ? 2 : (int?)null, HarnessDiagnosis.Timeline(first)[0].RecoveredBy);
    }

    [Fact]
    public void Analyze_WhenDeniedOrStillFailing_ShouldNeverTreatADifferentOperationAsRecovery()
    {
        var events = new DiagnosisEvent[]
        {
            new(1, "read_file", "failure", null, 1, 1),
            new(2, "read_file", "denied", null, 1, 2),
            new(3, "read_file", "completed", "complete", 1, 3),
            new(4, "read_file", "failure", null, 2, 4),
            new(5, "read_file", "completed", "complete", 2, 5)
        };
        var trace = new DiagnosisTrace(0, events);
        var timeline = HarnessDiagnosis.Timeline(trace);
        Assert.Null(timeline[0].RecoveredBy);
        Assert.Equal(5, timeline[3].RecoveredBy);
        Assert.Null(HarnessDiagnosis.Analyze(new(Snapshot, "spec", "fix", [trace])));
        var diagnosis = HarnessDiagnosis.Analyze(new(Snapshot, "spec", "fix", [trace, new(1, events)]));
        Assert.Equal([0, 1], diagnosis!.Supporting);
        Assert.Empty(diagnosis.Contrary);
        var denied = new[] { events[1] };
        Assert.Null(HarnessDiagnosis.Analyze(new(Snapshot, "spec", "fix", [new(0, denied), new(1, denied)])));
    }

    [Theory]
    [InlineData("read_file", true)]
    [InlineData("other_tool", false)]
    public async Task Project_WhenBlockedCallHasNoAudit_ShouldRejectOnlyForSupportedTools(string tool, bool reject)
    {
        using var directory = new TemporaryArchive();
        using var store = new HarnessEvidenceArchiveStore(directory.Path);
        var baselineId = await SaveAsync(store);
        var trialId = await SaveAsync(store, unauditedBlockedTool: tool);
        var baseline = Assert.IsType<HarnessEvidenceRun>(await store.ReadAsync(baselineId, Ct));
        var trial = Assert.IsType<HarnessEvidenceRun>(await store.ReadAsync(trialId, Ct));
        Assert.True(trial.Manifest.EvidenceComplete);
        Assert.Equal(2, HarnessDiagnosis.Timeline(Assert.IsType<DiagnosisTrace>(HarnessReadTimeline.Project(baseline, 0)))[0].RecoveredBy);

        if (reject)
        {
            Assert.Null(HarnessReadTimeline.Project(trial, 0));
            Assert.Null(HarnessReadTimeline.Compare(baseline, trial));
        }
        else
        {
            var result = Assert.IsType<HarnessReadComparison>(HarnessReadTimeline.Compare(baseline, trial));
            Assert.Null(result.FirstDifference);
            Assert.Equal(2, result.Right[0].RecoveredBy);
        }
    }

    internal static async Task<string> SaveAsync(HarnessEvidenceArchiveStore store, string? snapshot = null,
        string session = "scope", bool recovered = true, string? reported = null, string? unauditedBlockedTool = null)
    {
        snapshot ??= Snapshot;
        var turn = Guid.NewGuid().ToString("N");
        var operation = Guid.NewGuid().ToString("N");
        var calls = new List<ToolInvocation>();
        var audits = new List<HarnessEvidenceToolAudit>();
        var usage = new List<TurnTokenUsageRecord>();
        for (var i = 1; i <= 2; i++)
        {
            var invocation = Guid.NewGuid().ToString("N");
            calls.Add(new()
            {
                ToolName = "read_file", Arguments = "private-input", Result = "private-response",
                HarnessTurnId = turn, HarnessSnapshotId = snapshot, HarnessInvocationId = invocation,
                HarnessAuditOrdinal = i, ResultStatus = "completed", Duration = TimeSpan.Zero
            });
            audits.Add(new()
            {
                TurnId = turn, HarnessSnapshotId = snapshot, InvocationId = invocation, AuditOrdinal = i,
                ToolName = "read_file", TimestampUtc = DateTimeOffset.UtcNow,
                ReadOperation = new(i == 1 || recovered ? operation : Guid.NewGuid().ToString("N"), i),
                ReportedOutcome = i == 1 ? reported ?? "timeout" : null,
                HarnessResult = i == 2 ? new("complete") : null
            });
            usage.Add(new()
            {
                HarnessSnapshotId = snapshot, HarnessTurnId = turn, HarnessCallOrdinal = i, SessionId = session,
                ProviderId = "test", ModelId = "test", ChannelId = "test", EstimatedInputTokensByComponent = new()
            });
        }
        if (unauditedBlockedTool is not null)
            calls.Insert(1, new()
            {
                ToolName = unauditedBlockedTool, Arguments = "private-input", Result = "denied",
                HarnessTurnId = turn, HarnessSnapshotId = snapshot, HarnessInvocationId = Guid.NewGuid().ToString("N"),
                ResultStatus = ToolResultStatuses.Blocked, FailureCode = ToolFailureCodes.ApprovalRequired, Duration = TimeSpan.Zero
            });
        var trace = new HarnessEvidenceTrace
        {
            Turns = [new()
            {
                TurnId = turn, Kind = "turn", HarnessSnapshotId = snapshot, Status = "stable",
                Evidence = new() { ToolAudits = 2, Usage = 2, History = 1 }, CompletedAtUtc = DateTimeOffset.UtcNow
            }],
            History = [new(0, new ChatTurn
            {
                Role = "assistant", Content = "private-input", HarnessTurnId = turn,
                HarnessSnapshotId = snapshot, ToolCalls = calls
            })],
            Usage = usage, ToolAudits = audits.AsEnumerable().Reverse().ToArray()
        };
        var manifest = await store.SaveAsync(session, turn, snapshot, [], trace,
            new() { Kind = "unknown", Source = "test", ObservedAtUtc = DateTimeOffset.UtcNow, Provenance = turn }, Ct);
        return manifest!.Id;
    }

    private sealed class TemporaryArchive : IDisposable
    {
        private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory();
        internal string Path => System.IO.Path.Join(_root.FullName, "archive");
        public void Dispose() => _root.Delete(recursive: true);
    }

    private sealed class TimeoutOnce : HttpMessageHandler
    {
        private int _calls;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (++_calls == 1)
                throw new TaskCanceledException();
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("ok") });
        }
    }
}
