using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using OpenClaw.Core.Models;
using OpenClaw.Core.Observability;
using OpenClaw.Core.Security;
using OpenClaw.Gateway;
using OpenClaw.Gateway.Bootstrap;
using OpenClaw.Gateway.Composition;
using Xunit;

namespace OpenClaw.Tests;

public sealed class HarnessEvidenceArchiveTests : IDisposable
{
    private readonly string _root = Path.Join(Path.GetTempPath(), "openclaw-evidence-" + Guid.NewGuid().ToString("N"));
    private static CancellationToken Ct => TestContext.Current.CancellationToken;
    private static readonly string TurnId = new('a', 32);
    private static readonly string InvocationId = new('b', 32);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CaptureAsync_WhenReadingAuditFiles_ShouldKeepOnlyValidExposureAndCoverage(bool malformed)
    {
        using var store = new HarnessEvidenceArchiveStore(Path.Join(_root, "archive"));
        using var snapshots = new FileHarnessSnapshotStore(Path.Join(_root, "snapshots"));
        var snapshot = new HarnessSnapshotBuilder(HarnessSnapshotRuntimes.Native).AddSetting("test", "one").Build();
        await snapshots.SaveAsync(snapshot, Ct);
        var session = BuildSession(snapshot.Id);
        var digest = HarnessCallExposure.Digest("fixture");
        var tools = new[] { new HarnessAdvertisedTool(digest, digest, digest, null) };
        var exposure = new HarnessCallExposure(HarnessCallExposure.ToolsetDigest(tools), tools, [digest],
            malformed ? "/private/model" : digest);
        using (var usage = new TurnTokenUsageAuditLog(Path.Join(_root, "audit", "turn-token-usage.jsonl")))
        {
            usage.RecordTurn(Usage(snapshot.Id, TurnId, 1) with { HarnessExposure = exposure });
            usage.RecordTurn(Usage(snapshot.Id, TurnId, 2));
        }
        using (var audit = new ToolAuditLog(Path.Join(_root, "audit", "tool-audit.jsonl")))
            audit.Record(Audit(snapshot.Id, TurnId, InvocationId) with
            {
                ToolName = "read_file",
                HarnessResult = new(malformed ? "/private/output" : "partial"),
                ReadOperation = new(malformed ? "/private/url" : new string('f', 32), 1)
            });

        using var empty = new ToolAuditLog(null);
        var service = CreateService(store, snapshots, new ProviderUsageTracker(), empty);
        var manifest = Assert.IsType<HarnessEvidenceManifest>(await service.CaptureAsync(session, TurnId, Ct));
        var run = Assert.IsType<HarnessEvidenceRun>(await store.ReadAsync(manifest.Id, Ct));
        Assert.Equal(malformed ? null : exposure.ToolsetSha256, run.Trace.Usage[0].HarnessExposure?.ToolsetSha256);
        Assert.Null(run.Trace.Usage[1].HarnessExposure);
        if (malformed)
            Assert.Null(run.Trace.Toolsets);
        else
            Assert.Equal(digest, Assert.Single(Assert.Single(run.Trace.Toolsets!).Tools).NameSha256);
        var archivedAudit = Assert.Single(run.Trace.ToolAudits);
        Assert.Equal(malformed ? null : "partial", archivedAudit.HarnessResult?.DataCoverage);
        Assert.Equal(malformed ? null : new HarnessReadOperation(new string('f', 32), 1), archivedAudit.ReadOperation);
        Assert.DoesNotContain("/private/", JsonSerializer.Serialize(run, CoreJsonContext.Default.HarnessEvidenceRun));
        Assert.Equal(HarnessEvidenceOutcomeKinds.Unknown, Assert.Single(run.Outcomes).Kind);
    }

    private static HarnessCallExposure Exposure(int tools, int seed, int skills = 0)
    {
        var list = Enumerable.Range(0, tools).Select(index =>
        {
            var digest = HarnessCallExposure.Digest($"{seed}:{index}");
            return new HarnessAdvertisedTool(digest, digest, digest, null);
        }).ToArray();
        return new(HarnessCallExposure.ToolsetDigest(list), list,
            Enumerable.Range(0, skills).Select(index => HarnessCallExposure.Digest("skill" + index)).ToArray(), null);
    }

    [Fact]
    public async Task RecordTurn_WhenToolsetRepeats_ShouldWriteItOnceAndKeepUsageRecordsSmall()
    {
        var directory = Path.Join(_root, "audit");
        using (var log = new TurnTokenUsageAuditLog(Path.Join(directory, "turn-token-usage.jsonl")))
        {
            for (var call = 1; call <= 20; call++)
                log.RecordTurn(Usage("snapshot", TurnId, call) with { HarnessExposure = Exposure(100, call % 2) });
        }

        var usage = await File.ReadAllLinesAsync(Path.Join(directory, "turn-token-usage.jsonl"), Ct);
        Assert.Equal(20, usage.Length);
        Assert.All(usage, line => Assert.InRange(line.Length, 1, 1024));
        Assert.Equal(2, (await File.ReadAllLinesAsync(Path.Join(directory, "harness-toolsets.jsonl"), Ct)).Length);
    }

    [Fact]
    public async Task CaptureAsync_WhenReusedToolsetWasPushedOutOfTheAuditTail_ShouldStillResolveItsDetail()
    {
        using var store = new HarnessEvidenceArchiveStore(Path.Join(_root, "archive"));
        using var snapshots = new FileHarnessSnapshotStore(Path.Join(_root, "snapshots"));
        var snapshot = new HarnessSnapshotBuilder(HarnessSnapshotRuntimes.Native).AddSetting("test", "one").Build();
        await snapshots.SaveAsync(snapshot, Ct);
        var directory = Path.Join(_root, "audit");
        var reused = Exposure(100, 0);
        using (var log = new TurnTokenUsageAuditLog(Path.Join(directory, "turn-token-usage.jsonl")))
        {
            var other = new string('d', 32);
            log.RecordTurn(Usage(snapshot.Id, other, 1) with { HarnessExposure = reused });
            for (var call = 2; call <= 200; call++)
                log.RecordTurn(Usage(snapshot.Id, other, call) with { HarnessExposure = Exposure(256, call) });
            log.RecordTurn(Usage(snapshot.Id, TurnId, 1) with { HarnessExposure = reused });
            log.RecordTurn(Usage(snapshot.Id, TurnId, 2) with { HarnessExposure = reused });
        }
        var lists = Path.Join(directory, "harness-toolsets.jsonl");
        Assert.True(new FileInfo(lists).Length > TurnTokenUsageAuditLog.ToolsetTailBytes);
        Assert.Equal(2, (await File.ReadAllLinesAsync(lists, Ct)).Count(line => line.Contains(reused.ToolsetSha256, StringComparison.Ordinal)));

        using var audits = new ToolAuditLog(null);
        var service = CreateService(store, snapshots, new ProviderUsageTracker(), audits);
        var manifest = Assert.IsType<HarnessEvidenceManifest>(await service.CaptureAsync(BuildSession(snapshot.Id), TurnId, Ct));

        var run = Assert.IsType<HarnessEvidenceRun>(await store.ReadAsync(manifest.Id, Ct));
        var detail = Assert.Single(run.Trace.Toolsets!);
        Assert.Equal(reused.ToolsetSha256, detail.ToolsetSha256);
        Assert.Equal(100, detail.Tools.Length);
    }

    [Fact]
    public async Task CaptureAsync_WhenCallDetailExceedsTheLimit_ShouldDropItAndRecordAGap()
    {
        using var store = new HarnessEvidenceArchiveStore(Path.Join(_root, "archive"));
        using var snapshots = new FileHarnessSnapshotStore(Path.Join(_root, "snapshots"));
        var snapshot = new HarnessSnapshotBuilder(HarnessSnapshotRuntimes.Native).AddSetting("test", "one").Build();
        await snapshots.SaveAsync(snapshot, Ct);
        var usage = new ProviderUsageTracker();
        for (var call = 1; call <= 80; call++)
            usage.RecordTurn(Usage(snapshot.Id, TurnId, call) with { HarnessExposure = Exposure(256, call, skills: 4) });
        using var audits = new ToolAuditLog(null);
        var service = CreateService(store, snapshots, usage, audits);

        var manifest = Assert.IsType<HarnessEvidenceManifest>(await service.CaptureAsync(BuildSession(snapshot.Id), TurnId, Ct));

        Assert.Contains("call_detail_omitted_for_size:" + TurnId, manifest.Gaps);
        var run = Assert.IsType<HarnessEvidenceRun>(await store.ReadAsync(manifest.Id, Ct));
        Assert.Null(run.Trace.Toolsets);
        Assert.Equal(80, run.Trace.Usage.Count);
        Assert.All(run.Trace.Usage, item => Assert.Null(item.HarnessExposure!.VisibleSkillIds));
        Assert.Equal(Exposure(256, 1).ToolsetSha256, run.Trace.Usage[0].HarnessExposure!.ToolsetSha256);
    }

    [Fact]
    public async Task CaptureAsync_WhenRetainedSourcesOverlap_ShouldJoinExactIdsAndKeepRawEvidenceSanitized()
    {
        using var store = new HarnessEvidenceArchiveStore(Path.Join(_root, "archive"));
        using var snapshots = new FileHarnessSnapshotStore(Path.Join(_root, "snapshots"));
        var snapshot = new HarnessSnapshotBuilder(HarnessSnapshotRuntimes.Native).AddSetting("test", "one").Build();
        await snapshots.SaveAsync(snapshot, Ct);
        var auditPath = Path.Join(_root, "audit", "tool-audit.jsonl");
        using var audits = new ToolAuditLog(auditPath);
        var usage = new ProviderUsageTracker();
        var service = CreateService(store, snapshots, usage, audits);
        var session = BuildSession(snapshot.Id);
        var record = Usage(snapshot.Id, TurnId, 1);
        using (var durable = new TurnTokenUsageAuditLog(Path.Join(_root, "audit", "turn-token-usage.jsonl")))
        {
            durable.RecordTurn(record);
            durable.RecordTurn(Usage(snapshot.Id, new string('d', 32), 1));
        }
        usage.RecordTurn(record);
        var exposure = new HarnessCallExposure(HarnessCallExposure.ToolsetDigest([]), [], [], null);
        usage.RecordTurn(Usage(snapshot.Id, TurnId, 2) with
        {
            IsEstimated = true, ModelId = "fallback", HarnessExposure = exposure
        });
        audits.Record(Audit(snapshot.Id, TurnId, InvocationId));
        audits.Record(Audit(snapshot.Id, new string('d', 32), new string('e', 32)));

        var manifest = Assert.IsType<HarnessEvidenceManifest>(await service.CaptureAsync(session, TurnId, Ct));
        Assert.True(manifest.EvidenceComplete, string.Join(", ", manifest.Gaps));
        var run = Assert.IsType<HarnessEvidenceRun>(await store.ReadAsync(manifest.Id, Ct));
        Assert.Equal([0, 1, 2], run.Trace.History.Select(item => item.Position));
        Assert.Equal([1, 2], run.Trace.Usage.Select(item => item.HarnessCallOrdinal!.Value));
        Assert.False(run.Trace.Usage[0].IsEstimated);
        Assert.True(run.Trace.Usage[1].IsEstimated);
        Assert.Equal("fallback", run.Trace.Usage[1].ModelId);
        Assert.Equal(exposure.ToolsetSha256, run.Trace.Usage[1].HarnessExposure?.ToolsetSha256);
        Assert.Equal(InvocationId, Assert.Single(run.Trace.ToolAudits).InvocationId);
        Assert.Equal(1, run.Trace.ToolAudits[0].AuditOrdinal);
        Assert.Equal(25, run.Trace.ToolAudits[0].DurationMs);
        Assert.Equal(50, Assert.Single(run.Trace.Turns).Evidence!.ModelTimeMs);
        Assert.Equal(100, run.Trace.Turns[0].Evidence!.ElapsedMs);
        Assert.Equal(HarnessEvidenceOutcomeKinds.Unknown, Assert.Single(run.Outcomes).Kind);
        var json = JsonSerializer.Serialize(run, CoreJsonContext.Default.HarnessEvidenceRun);
        Assert.DoesNotContain("example-secret", json);
        Assert.Contains("REDACTED", json);

        await service.AppendFeedbackAsync(manifest.Id, "test-operator", "Review the fallback choice.", Ct);
        var updated = Assert.IsType<HarnessEvidenceRun>(await store.ReadAsync(manifest.Id, Ct));
        Assert.Equal(manifest.TraceSha256, updated.Manifest.TraceSha256);
        Assert.Collection(updated.Outcomes,
            item => Assert.Equal(HarnessEvidenceOutcomeKinds.Unknown, item.Kind),
            item =>
            {
                Assert.Equal(HarnessEvidenceOutcomeKinds.OperatorFeedback, item.Kind);
                Assert.Equal("test-operator", item.Provenance);
                Assert.Null(item.EvaluatorVersion);
            });
    }

    [Fact]
    public async Task CaptureAsync_WhenPayloadCannotBeRedacted_ShouldOmitItAndMarkEvidenceIncomplete()
    {
        using var store = new HarnessEvidenceArchiveStore(Path.Join(_root, "archive"));
        using var snapshots = new FileHarnessSnapshotStore(Path.Join(_root, "snapshots"));
        using var audits = new ToolAuditLog(null);
        var service = CreateService(store, snapshots, new ProviderUsageTracker(), audits);
        var snapshot = new HarnessSnapshotBuilder(HarnessSnapshotRuntimes.Native).AddSetting("test", "one").Build();
        var session = BuildSession(snapshot.Id);
        var calls = Assert.IsType<List<ToolInvocation>>(session.History[1].ToolCalls);
        calls[0] = calls[0] with { Arguments = """{"key":"private-example","key":"private-example"}""", Result = "\"\\ud800\"" };

        var manifest = Assert.IsType<HarnessEvidenceManifest>(await service.CaptureAsync(session, TurnId, Ct));
        var run = Assert.IsType<HarnessEvidenceRun>(await store.ReadAsync(manifest.Id, Ct));

        Assert.False(manifest.EvidenceComplete);
        Assert.Contains("tool_payload_redaction_failed:" + TurnId, manifest.Gaps);
        var archived = Assert.Single(run.Trace.History.SelectMany(item => item.Turn.ToolCalls ?? []));
        Assert.Equal("[REDACTED: payload unavailable]", archived.Arguments);
        Assert.Equal("[REDACTED: payload unavailable]", archived.Result);
    }

    [Theory]
    [InlineData("Page text \ud83d", "Page text \ufffd")]
    [InlineData("{\"password\":\"private-example\",\"text\":\"cut \ud83d\"}", "cut ")]
    public async Task CaptureAsync_WhenPayloadHasUnpairedSurrogate_ShouldArchiveRedactedPayload(string result, string expected)
    {
        using var store = new HarnessEvidenceArchiveStore(Path.Join(_root, "archive"));
        using var snapshots = new FileHarnessSnapshotStore(Path.Join(_root, "snapshots"));
        using var audits = new ToolAuditLog(null);
        var snapshot = new HarnessSnapshotBuilder(HarnessSnapshotRuntimes.Native).AddSetting("test", "one").Build();
        var session = BuildSession(snapshot.Id);
        var calls = Assert.IsType<List<ToolInvocation>>(session.History[1].ToolCalls);
        calls[0] = calls[0] with { Result = result };

        var manifest = Assert.IsType<HarnessEvidenceManifest>(await CreateService(store, snapshots, new(), audits)
            .CaptureAsync(session, TurnId, Ct));
        var run = Assert.IsType<HarnessEvidenceRun>(await store.ReadAsync(manifest.Id, Ct));

        Assert.DoesNotContain("tool_payload_redaction_failed:" + TurnId, manifest.Gaps);
        var archived = Assert.Single(run.Trace.History.SelectMany(item => item.Turn.ToolCalls ?? [])).Result;
        Assert.Contains(expected, archived);
        Assert.DoesNotContain("private-example", archived);
    }

    [Theory]
    [InlineData("{\"user\":\"visible\",\"password\":\"private-example\",\n[2 more lines]", "visible", "[2 more lines]")]
    [InlineData("\"visible\",\n  \"client_secret\" : \"private-example\",\n  \"port\": 80", "visible", "\"port\": 80")]
    [InlineData("{\"user\":\"visible\",\"Api-Key\":\"private-exam", "visible", "user")]
    [InlineData("{\"user\":\"visible\",\"pass\\u0077ord\":\"private-1\",\n[more lines]", "visible", "user")]
    [InlineData("[{\"\\u0074oken\":\"private-2", "[REDACTED]", "[{")]
    [InlineData("{\"user\":\"visible\",\"token\":\"private-\\\"example\\", "visible", "user")]
    [InlineData("{\"password\":\"private-1\"}\n{\"password\":\"private-2\",\"user\":\"visible\"}", "visible", "user")]
    [InlineData("{\"user\":\"visible\",\"cookie\":[\"private-1\",{\"a\":\"private-2\"},", "visible", "user")]
    [InlineData("{\"user\":\"visible\",\"token\":private-5,\"port\":80", "visible", "\"port\":80")]
    [InlineData("[exit 0] visible \"token\" count: 4", "visible", "[exit 0] visible \"token\" count: 4")]
    [InlineData("{\"user\":\"visible\",\"\\u0061\\u0075\\u0074\\u0068\\u006f\\u0072\\u0069\\u007a\\u0061\\u0074\\u0069\\u006f\\u006e\":\"private-1\",\n[more lines]", "visible", "[more lines]")]
    public void RedactPayload_WhenJsonIsPartial_ShouldMaskSensitiveFieldsAndKeepTheRest(string payload, string kept, string alsoKept)
    {
        var redacted = TrajectorySanitizer.RedactPayload(payload, new NoopRedactionPipeline());

        Assert.DoesNotContain("private-", redacted);
        Assert.Contains(kept, redacted);
        Assert.Contains(alsoKept, redacted);
    }

    [Theory]
    [InlineData("{\"user\":\"visible\",\"password\":\"private-1\",\"port\":80}", "\"port\":80")]
    [InlineData("visible {\"client_secret\": \"private-\\\"1\"} then \"port\": 80", "\"port\": 80")]
    [InlineData("{\n  \"user\": \"visible\",\n  \"token\":\n    \"private-1\"\n}", "visible")]
    [InlineData("[1,  2] visible", "[1,  2] visible")]
    [InlineData("C:\\visible\\token: \"kept\"", "C:\\visible\\token: \"kept\"")]
    public void RedactPayload_WhenStringHoldsJson_ShouldMaskItAtEveryNestingLevel(string content, string alsoKept)
    {
        static string Wrap(string text, System.Text.Encodings.Web.JavaScriptEncoder encoder) =>
            "{\"content\":" + JsonSerializer.Serialize(text, new JsonSerializerOptions { Encoder = encoder }) + "}";
        // The default encoder writes quotes as \\u0022; the relaxed encoder writes them as \\".
        foreach (var encoder in new[] { System.Text.Encodings.Web.JavaScriptEncoder.Default, System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping })
        {
            var once = Wrap(content, encoder);
            var twice = Wrap(once, encoder);
            using var redacted = JsonDocument.Parse(TrajectorySanitizer.RedactPayload(once, new NoopRedactionPipeline()));
            var kept = redacted.RootElement.GetProperty("content").GetString()!;
            Assert.DoesNotContain("private-", kept);
            Assert.Contains("visible", kept);
            Assert.Contains(alsoKept, kept);

            foreach (var payload in new[] { twice, once[..^2], twice[..^4], once[..^2] + "\nvisible \"port\": 80" })
            {
                var partial = TrajectorySanitizer.RedactPayload(payload, new NoopRedactionPipeline());
                Assert.DoesNotContain("private-", partial);
                Assert.Contains("visible", partial);
            }
            Assert.EndsWith("\nnext \"port\": 80",
                TrajectorySanitizer.RedactPayload(once[..^2] + "\nnext \"port\": 80", new NoopRedactionPipeline()));
        }
    }

    [Fact]
    public void RedactPayload_WhenPartialJsonIsHeavilyEscaped_ShouldFinishQuickly()
    {
        var started = System.Diagnostics.Stopwatch.StartNew();
        foreach (var unit in new[] { "\\\"", "\\u0061", "\\", "\"a", "\"\\u0061" })
            TrajectorySanitizer.RedactPayload("{" + string.Concat(Enumerable.Repeat(unit, 1_000_000 / unit.Length)), new NoopRedactionPipeline());
        Assert.True(started.Elapsed < TimeSpan.FromSeconds(20), $"Took {started.Elapsed}.");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CaptureAsync_WhenTurnDelegated_ShouldReportDelegatedRunGap(bool delegated)
    {
        using var store = new HarnessEvidenceArchiveStore(Path.Join(_root, "archive"));
        using var snapshots = new FileHarnessSnapshotStore(Path.Join(_root, "snapshots"));
        using var audits = new ToolAuditLog(null);
        var usage = new ProviderUsageTracker();
        var snapshot = new HarnessSnapshotBuilder(HarnessSnapshotRuntimes.Native).Build();
        await snapshots.SaveAsync(snapshot, Ct);
        var session = BuildSession(snapshot.Id, delegated: delegated);
        usage.RecordTurn(Usage(snapshot.Id, TurnId, 1));
        usage.RecordTurn(Usage(snapshot.Id, TurnId, 2));
        audits.Record(Audit(snapshot.Id, TurnId, InvocationId));

        var manifest = Assert.IsType<HarnessEvidenceManifest>(await CreateService(store, snapshots, usage, audits)
            .CaptureAsync(session, TurnId, Ct));

        Assert.Equal(!delegated, manifest.EvidenceComplete);
        Assert.Equal(delegated ? ["delegated_run_not_captured:" + TurnId] : [], manifest.Gaps);
    }

    [Fact]
    public async Task CaptureAsync_WhenMetaStepResumedOrRanUnauditedWork_ShouldReportEachGap()
    {
        using var store = new HarnessEvidenceArchiveStore(Path.Join(_root, "archive"));
        using var snapshots = new FileHarnessSnapshotStore(Path.Join(_root, "snapshots"));
        using var audits = new ToolAuditLog(null);
        var snapshot = new HarnessSnapshotBuilder(HarnessSnapshotRuntimes.Native).AddSetting("test", "one").Build();
        await snapshots.SaveAsync(snapshot, Ct);
        var session = new Session { Id = "session", ChannelId = "test", SenderId = "operator" };
        var context = new TurnContext { HarnessEvidenceEnabled = true };
        context.MarkUnauditedHarnessSkillExecution();
        context.BeginHarnessToolDispatch();
        session.RecordHarnessTurnAttribution(new HarnessTurnAttribution
        {
            TurnId = TurnId, Kind = "meta", Status = HarnessTurnAttributionStatuses.Stable,
            HarnessSnapshotId = snapshot.Id, CompletedAtUtc = DateTimeOffset.UtcNow,
            ResumedFromMetaCheckpoint = true,
            Evidence = context.GetHarnessEvidence(TimeSpan.FromMilliseconds(3), cancellationObserved: false)
        });

        var manifest = Assert.IsType<HarnessEvidenceManifest>(await CreateService(store, snapshots, new(), audits)
            .CaptureAsync(session, TurnId, Ct));

        Assert.False(manifest.EvidenceComplete);
        Assert.Contains("prior_checkpoint_exchange_required:" + TurnId, manifest.Gaps);
        Assert.Contains("skill_execution_not_audited:" + TurnId, manifest.Gaps);
        Assert.Contains("tool_dispatch_not_audited:" + TurnId, manifest.Gaps);
    }

    [Fact]
    public async Task CaptureAsync_WhenHistoryUsageAndChildrenAreIncomplete_ShouldExplainGaps()
    {
        using var store = new HarnessEvidenceArchiveStore(Path.Join(_root, "archive"));
        using var snapshots = new FileHarnessSnapshotStore(Path.Join(_root, "snapshots"));
        using var audits = new ToolAuditLog(null);
        var usage = new ProviderUsageTracker();
        var snapshot = new HarnessSnapshotBuilder(HarnessSnapshotRuntimes.Native).Build();
        var session = BuildSession(snapshot.Id, mixed: true, children: 1, cancellationObserved: true);
        session.History.RemoveAt(0);
        usage.RecordTurn(Usage(snapshot.Id, TurnId, 2)); // The exact first ordinal is missing.
        var service = CreateService(store, snapshots, usage, audits);

        var manifest = Assert.IsType<HarnessEvidenceManifest>(await service.CaptureAsync(session, TurnId, Ct));

        Assert.False(manifest.EvidenceComplete);
        Assert.Contains("snapshot_unavailable:" + TurnId, manifest.Gaps);
        Assert.Contains("turn_attribution_unstable:" + TurnId, manifest.Gaps);
        Assert.Contains("history_missing_or_compacted:" + TurnId, manifest.Gaps);
        Assert.Contains("usage_missing_or_partial:" + TurnId, manifest.Gaps);
        Assert.Contains("tool_audit_missing_or_partial:" + TurnId, manifest.Gaps);
        Assert.Contains("child_turn_missing_or_partial:" + TurnId, manifest.Gaps);
        var run = Assert.IsType<HarnessEvidenceRun>(await store.ReadAsync(manifest.Id, Ct));
        Assert.Equal(HarnessEvidenceOutcomeKinds.Cancellation, Assert.Single(run.Outcomes).Kind);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CaptureAsync_WhenInvocationDidNotReachExecution_ShouldOnlyRequireAuditsForExecutedCalls(bool withAudit)
    {
        using var store = new HarnessEvidenceArchiveStore(Path.Join(_root, "archive"));
        using var snapshots = new FileHarnessSnapshotStore(Path.Join(_root, "snapshots"));
        using var audits = new ToolAuditLog(null);
        var usage = new ProviderUsageTracker();
        var snapshot = new HarnessSnapshotBuilder(HarnessSnapshotRuntimes.Native).Build();
        await snapshots.SaveAsync(snapshot, Ct);
        var session = BuildSession(snapshot.Id);
        session.History[1].ToolCalls!.Add(new ToolInvocation
        {
            ToolName = "not_dispatched", Arguments = "{}", Duration = TimeSpan.Zero, ResultStatus = ToolResultStatuses.Blocked,
            HarnessTurnId = TurnId, HarnessSnapshotId = snapshot.Id, HarnessInvocationId = new string('c', 32)
        });
        usage.RecordTurn(Usage(snapshot.Id, TurnId, 1));
        usage.RecordTurn(Usage(snapshot.Id, TurnId, 2));
        if (withAudit)
            audits.Record(Audit(snapshot.Id, TurnId, InvocationId));

        var manifest = Assert.IsType<HarnessEvidenceManifest>(await CreateService(store, snapshots, usage, audits)
            .CaptureAsync(session, TurnId, Ct));

        Assert.Equal(withAudit, manifest.EvidenceComplete);
        if (!withAudit)
            Assert.Contains("tool_payload_or_audit_unavailable:" + TurnId, manifest.Gaps);
    }

    [Fact]
    public async Task CaptureAsync_WhenTailStartsAfterNewline_ShouldRetainFirstCompleteRecord()
    {
        using var store = new HarnessEvidenceArchiveStore(Path.Join(_root, "archive"));
        using var snapshots = new FileHarnessSnapshotStore(Path.Join(_root, "snapshots"));
        using var audits = new ToolAuditLog(null);
        var usage = new ProviderUsageTracker();
        var snapshot = new HarnessSnapshotBuilder(HarnessSnapshotRuntimes.Native).Build();
        var directory = Directory.CreateDirectory(Path.Join(_root, "audit")).FullName;
        var path = Path.Join(directory, "turn-token-usage.jsonl");
        var json = JsonSerializer.Serialize(Usage(snapshot.Id, TurnId, 1), TurnTokenUsageJsonContext.Default.TurnTokenUsageRecord);
        await File.WriteAllTextAsync(path, "{}\n" + json + "\n", Ct);
        // Place the tail exactly at the complete record. The following malformed line is ignored.
        using (var stream = File.OpenWrite(path))
            stream.SetLength(8 * 1024 * 1024 + 3);

        var manifest = Assert.IsType<HarnessEvidenceManifest>(await CreateService(store, snapshots, usage, audits)
            .CaptureAsync(BuildSession(snapshot.Id), TurnId, Ct));
        var run = Assert.IsType<HarnessEvidenceRun>(await store.ReadAsync(manifest.Id, Ct));

        Assert.Equal(1, Assert.Single(run.Trace.Usage).HarnessCallOrdinal);
    }

    [Fact]
    public async Task SaveAsync_WhenExpired_ShouldRemoveIndexTraceAndOutcomesTogether()
    {
        var archivePath = Path.Join(_root, "archive");
        var clock = new TestClock();
        using var store = new HarnessEvidenceArchiveStore(archivePath, clock, capacity: 1, retention: TimeSpan.FromDays(1));
        var first = Assert.IsType<HarnessEvidenceManifest>(await SaveAsync(store));
        Assert.Null(await SaveAsync(store));
        Assert.Equal(first.Id, Assert.Single(await store.ListAsync(Ct)).Id);

        clock.UtcNow += TimeSpan.FromDays(2);
        Assert.Null(await store.ReadAsync(first.Id, Ct));
        await store.PruneAsync(Ct);
        Assert.Empty(Directory.GetDirectories(archivePath));
        Assert.Empty(await store.ListAsync(Ct));
        Assert.NotNull(await SaveAsync(store));
    }

    [Fact]
    public async Task PruneAsync_WhenExpiredRunHasInterruptedFeedback_ShouldRemoveOwnedTemporaryFile()
    {
        var archivePath = Path.Join(_root, "archive");
        var clock = new TestClock();
        using var store = new HarnessEvidenceArchiveStore(archivePath, clock, capacity: 1, retention: TimeSpan.FromDays(1));
        var first = Assert.IsType<HarnessEvidenceManifest>(await SaveAsync(store));
        var temporary = Path.Join(archivePath, first.Id, Guid.NewGuid().ToString("N") + ".tmp");
        await File.WriteAllTextAsync(temporary, "interrupted feedback", Ct);
        if (!OperatingSystem.IsWindows())
            File.SetUnixFileMode(temporary, UnixFileMode.UserRead | UnixFileMode.UserWrite);

        clock.UtcNow += TimeSpan.FromDays(2);
        await store.PruneAsync(Ct);
        Assert.Empty(Directory.GetDirectories(archivePath));
        Assert.NotNull(await SaveAsync(store));
    }

    [Fact]
    public async Task PruneAsync_WhenOneDirectoryCannotBeDeleted_ShouldPruneOthersAndKeepItsCapacityReserved()
    {
        var archivePath = Path.Join(_root, "archive");
        var clock = new TestClock();
        using var store = new HarnessEvidenceArchiveStore(archivePath, clock, capacity: 2, retention: TimeSpan.FromDays(1));
        var first = Assert.IsType<HarnessEvidenceManifest>(await SaveAsync(store));
        var second = Assert.IsType<HarnessEvidenceManifest>(await SaveAsync(store));
        Directory.CreateDirectory(Path.Join(archivePath, first.Id, "unexpected"));

        clock.UtcNow += TimeSpan.FromDays(2);
        await store.PruneAsync(Ct);

        var retained = Path.Join(archivePath, ".expired-" + first.Id);
        Assert.True(Directory.Exists(Path.Join(retained, "unexpected")));
        Assert.False(Directory.Exists(Path.Join(archivePath, second.Id)));
        Assert.NotNull(await SaveAsync(store));
        Assert.Null(await SaveAsync(store));
    }

    [Fact]
    public async Task AppendAsync_WhenNotesRequireJsonEscaping_ShouldHonorOutcomeCountLimit()
    {
        using var store = new HarnessEvidenceArchiveStore(Path.Join(_root, "archive"));
        var manifest = Assert.IsType<HarnessEvidenceManifest>(await SaveAsync(store));
        var note = new HarnessEvidenceOutcome
        {
            Kind = HarnessEvidenceOutcomeKinds.OperatorFeedback, Source = "operator",
            Provenance = "test-operator", ObservedAtUtc = DateTimeOffset.UtcNow,
            Note = new string('\u8a18', 2000)
        };
        for (var i = 1; i < 64; i++)
            Assert.NotNull(await store.AppendAsync(manifest.Id, note, Ct));

        Assert.Equal(64, (await store.ReadAsync(manifest.Id, Ct))!.Outcomes.Count);
        await Assert.ThrowsAsync<HarnessEvidenceCapacityException>(() => store.AppendAsync(manifest.Id, note, Ct));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AddOpenClawCoreServices_WhenArchiveCaptureIsOff_ShouldOnlyKeepRetentionForAnExistingArchive(bool existing)
    {
        var config = new GatewayConfig { Memory = new MemoryConfig { StoragePath = _root } };
        if (existing)
            Directory.CreateDirectory(Path.Join(_root, "harness-archive"));
        var services = new ServiceCollection().AddOpenClawCoreServices(new GatewayStartupContext
        {
            Config = config,
            RuntimeState = new GatewayRuntimeState
            {
                RequestedMode = "jit", EffectiveMode = GatewayRuntimeMode.Jit, DynamicCodeSupported = true
            },
            IsNonLoopbackBind = false
        });

        Assert.Equal(existing, services.Any(entry => entry.ServiceType == typeof(IHostedService) &&
            entry.ImplementationType == typeof(HarnessEvidenceRetentionWorker)));
        Assert.DoesNotContain(services, entry => entry.ServiceType == typeof(HarnessEvidenceArchiveService));
    }

    [Fact]
    public async Task ReadAsync_WhenTraceIsChanged_ShouldFailIntegrityCheck()
    {
        var archivePath = Path.Join(_root, "archive");
        using var store = new HarnessEvidenceArchiveStore(archivePath);
        var manifest = Assert.IsType<HarnessEvidenceManifest>(await SaveAsync(store));
        var tracePath = Path.Join(archivePath, manifest.Id, "trace.json");
        await File.WriteAllTextAsync(tracePath, "{}", Ct);

        await Assert.ThrowsAsync<InvalidDataException>(() => store.ReadAsync(manifest.Id, Ct));
    }

    [Fact]
    public async Task SaveAsync_WhenRootIsServed_ShouldRefuseToWrite()
    {
        var served = Path.Join(_root, "wwwroot");
        var archivePath = Path.Join(served, "archive");
        using var store = new HarnessEvidenceArchiveStore(archivePath, servedRoots: [served]);

        await Assert.ThrowsAsync<IOException>(() => SaveAsync(store));
        Assert.False(Directory.Exists(archivePath));
    }

    private HarnessEvidenceArchiveService CreateService(HarnessEvidenceArchiveStore store, FileHarnessSnapshotStore snapshots,
        ProviderUsageTracker usage, ToolAuditLog audits)
        => new(store, snapshots, usage, audits, new GatewayConfig { Memory = new MemoryConfig { StoragePath = _root } },
            new RedactionPipeline([new BaselineSecretRedactor()]));

    private static Task<HarnessEvidenceManifest?> SaveAsync(HarnessEvidenceArchiveStore store)
        => store.SaveAsync("session", TurnId, null, ["snapshot_unavailable"], new HarnessEvidenceTrace(),
            new HarnessEvidenceOutcome { Kind = HarnessEvidenceOutcomeKinds.Unknown, Source = "runtime",
                Provenance = TurnId, ObservedAtUtc = DateTimeOffset.UtcNow }, Ct);

    private static Session BuildSession(string snapshotId, bool mixed = false, int children = 0, bool cancellationObserved = false,
        bool delegated = false)
    {
        var session = new Session { Id = "session", ChannelId = "test", SenderId = "operator" };
        session.RecordHarnessTurnAttribution(new HarnessTurnAttribution
        {
            TurnId = TurnId, Kind = "turn", Status = mixed ? HarnessTurnAttributionStatuses.Mixed : HarnessTurnAttributionStatuses.Stable,
            HarnessSnapshotId = snapshotId, CompletedAtUtc = DateTimeOffset.UtcNow,
            Evidence = new HarnessEvidenceCounts { History = 3, Usage = 2, ToolAudits = 1, Children = children, HasDelegatedRun = delegated,
                ModelTimeMs = 50, ElapsedMs = 100, CancellationObserved = cancellationObserved }
        });
        session.History.Add(new ChatTurn { Role = "user", Content = "Look up evidence", HarnessTurnId = TurnId, HarnessSnapshotId = snapshotId });
        session.History.Add(new ChatTurn
        {
            Role = "assistant", Content = "[tool_use]", HarnessTurnId = TurnId, HarnessSnapshotId = snapshotId,
            ToolCalls =
            [
                new ToolInvocation
                {
                    ToolName = "lookup", Arguments = """{"token":"example-secret"}""", Result = """{"password":"example-secret"}""",
                    Duration = TimeSpan.FromMilliseconds(25), HarnessTurnId = TurnId, HarnessSnapshotId = snapshotId,
                    HarnessInvocationId = InvocationId, HarnessAuditOrdinal = 1
                }
            ]
        });
        session.History.Add(new ChatTurn { Role = "assistant", Content = "Result available", HarnessTurnId = TurnId, HarnessSnapshotId = snapshotId });
        return session;
    }

    private static TurnTokenUsageRecord Usage(string snapshotId, string id, int ordinal) => new()
    {
        SessionId = "session", ChannelId = "test", ProviderId = "test", ModelId = "model",
        CorrelationId = "shared-request-id", HarnessSnapshotId = snapshotId, HarnessTurnId = id,
        HarnessCallOrdinal = ordinal, EstimatedInputTokensByComponent = new(), InputTokens = 4
    };

    private static ToolAuditEntry Audit(string snapshotId, string turnId, string invocationId) => new()
    {
        SessionId = "session", ChannelId = "test", SenderId = "operator", ToolName = "lookup",
        TimestampUtc = DateTimeOffset.UtcNow, CorrelationId = "shared-request-id", DurationMs = 25, Failed = false, TimedOut = false,
        HarnessSnapshotId = snapshotId, HarnessTurnId = turnId, HarnessInvocationId = invocationId, HarnessAuditOrdinal = 1
    };

    public void Dispose()
    {
        if (Directory.Exists(_root))
            Directory.Delete(_root, recursive: true);
    }

    private sealed class TestClock : TimeProvider
    {
        public DateTimeOffset UtcNow { get; set; } = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow() => UtcNow;
    }
}
