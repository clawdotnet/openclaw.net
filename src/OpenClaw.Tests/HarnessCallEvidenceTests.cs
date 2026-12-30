using System.Net;
using System.Text.Json;
using Microsoft.Extensions.AI;
using OpenClaw.Agent;
using OpenClaw.Agent.Tools;
using OpenClaw.Core.Abstractions;
using OpenClaw.Core.Models;
using OpenClaw.Core.Observability;
using OpenClaw.Core.Plugins;
using Xunit;

namespace OpenClaw.Tests;

public sealed class HarnessCallEvidenceTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public void Capture_WhenOrderOrSchemaChanges_ShouldDistinguishDeclarationsWithoutCopyingContent()
    {
        var context = new TurnContext { HarnessEvidenceEnabled = true };
        var first = OpenClawToolExecutor.CreateDeclaration(new Fixture("a", "string"));
        var second = OpenClawToolExecutor.CreateDeclaration(new Fixture("b", "string"));
        var changed = OpenClawToolExecutor.CreateDeclaration(new Fixture("a", "boolean"));
        HarnessCallExposure Capture(params AITool[] tools) =>
            HarnessCallCapture.Capture(context, new ChatOptions { Tools = tools })!;

        var original = Capture(first, second);
        Assert.Equal(original.ToolsetSha256, Capture(first, second).ToolsetSha256);
        Assert.NotEqual(original.ToolsetSha256, Capture(second, first).ToolsetSha256);
        var modified = Capture(changed, second);
        Assert.NotEqual(original.ToolsetSha256, modified.ToolsetSha256);
        Assert.Equal(original.Tools![0].DescriptionSha256, modified.Tools![0].DescriptionSha256);
        Assert.NotEqual(original.Tools![0].ParametersSha256, modified.Tools![0].ParametersSha256);
        Assert.NotNull(original.Tools![0].ReturnSha256);
        Assert.Null(original.ReportedModelSha256);
        Assert.Null(HarnessCallCapture.Capture(context, new ChatOptions
        {
            Tools = Enumerable.Repeat<AITool>(first, HarnessCallExposure.MaxEntries + 1).ToArray()
        }));
    }

    [Fact]
    public async Task ExecuteAsync_WhenPagesRunConcurrently_ShouldRecordCoveragePerInvocation()
    {
        var root = Directory.CreateTempSubdirectory();
        try
        {
            var path = Path.Join(root.FullName, "private.txt");
            await File.WriteAllTextAsync(path, "(truncated)\nactual second line", Ct);
            var file = new FileReadTool(new ToolingConfig { AllowedReadRoots = [root.FullName] });
            using var audit = new ToolAuditLog(null);
            var executor = new OpenClawToolExecutor([file], 5, false, [], [], auditLog: audit);
            var turn = new TurnContext { HarnessTurnId = "turn", HarnessEvidenceEnabled = true };
            turn.NextHarnessUsageOrdinal();
            var session = new Session { Id = "session", ChannelId = "test", SenderId = "user" };
            async Task<string?> Read(int start, int count)
            {
                var args = JsonSerializer.Serialize(new { path, start_line = start, max_lines = count });
                var read = await executor.ExecuteAsync(file.Name, args, Guid.NewGuid().ToString("N"), session,
                    turn, false, null, Ct);
                var entry = Assert.Single(audit.SnapshotRecent(), a => a.HarnessInvocationId == read.Invocation.HarnessInvocationId);
                Assert.False(entry.Failed);
                return entry.HarnessResult?.DataCoverage;
            }

            var coverage = await Task.WhenAll(Read(1, 2), Read(1, 1), Read(2, 1), Read(3, 1));
            Assert.Collection(coverage,
                value => Assert.Equal("complete", value),
                value => Assert.Equal("partial", value),
                value => Assert.Equal("partial", value),
                value => Assert.Null(value));
            var operation = Assert.Single(audit.SnapshotRecent().Select(a => a.ReadOperation).Distinct());
            Assert.Equal(1, operation!.CallOrdinal);
            var missing = JsonSerializer.Serialize(new { path = Path.Join(root.FullName, "missing") });
            var result = await executor.ExecuteAsync(file.Name, missing, "missing", session, turn, false, null, Ct);
            var failure = Assert.Single(audit.SnapshotRecent(), a =>
                a.HarnessInvocationId == result.Invocation.HarnessInvocationId);
            Assert.Null(failure.HarnessResult);
            Assert.NotEqual(operation.Id, failure.ReadOperation!.Id);
        }
        finally
        {
            root.Delete(true);
        }
    }

    [Theory]
    [InlineData(200, 12, 0, "complete")]
    [InlineData(200, 120, 100, "partial")]
    [InlineData(200, 1024, 1024, "complete")]
    [InlineData(200, 1025, 1024, "partial")]
    [InlineData(206, 12, 0, "partial")]
    [InlineData(404, 12, 0, null)]
    public async Task ExecuteAsync_WhenWebResponseIsLimited_ShouldUseTransportAndAdapterEvidence(
        int status, int length, int limit, string? expected)
    {
        using var client = new HttpClient(new StubHandler((HttpStatusCode)status, length));
        using var tool = new WebFetchTool(new WebFetchConfig { MaxSizeKb = 1 }, client);
        var args = JsonSerializer.Serialize(new { url = "https://192.0.2.1/resource", max_length = limit });
        var entry = await ExecuteAsync(tool, args);
        Assert.Equal(expected, entry.HarnessResult?.DataCoverage);
    }

    [Fact]
    public async Task ExecuteAsync_WhenWebByteCapHasNoDeclaredLength_ShouldLeaveCoverageUnknown()
    {
        using var client = new HttpClient(new StubHandler(HttpStatusCode.OK, 1024, omitLength: true));
        using var tool = new WebFetchTool(new WebFetchConfig { MaxSizeKb = 1 }, client);
        var entry = await ExecuteAsync(tool, """{"url":"https://192.0.2.1/resource"}""");
        Assert.False(entry.Failed);
        Assert.Null(entry.HarnessResult);
    }

    [Fact]
    public async Task ExecuteAsync_WhenToolImpersonatesReadOrResultIsRewritten_ShouldLeaveCoverageUnknown()
    {
        var fake = await ExecuteAsync(new Fixture("read_file", "string"), "{}");
        Assert.Null(fake.HarnessResult);

        using var client = new HttpClient(new StubHandler(HttpStatusCode.OK, 20));
        using var web = new WebFetchTool(new WebFetchConfig(), client);
        const string args = """{"url":"https://192.0.2.1/resource"}""";
        Assert.Null((await ExecuteAsync(web, args, [new Rewrite()])).HarnessResult);
        Assert.Null((await ExecuteAsync(web, args, enabled: false)).HarnessResult);
    }

    private static async Task<ToolAuditEntry> ExecuteAsync(ITool tool, string args,
        IToolResultInterceptor[]? interceptors = null, bool enabled = true)
    {
        using var audit = new ToolAuditLog(null);
        var executor = new OpenClawToolExecutor([tool], 5, false, [], [], auditLog: audit, interceptors: interceptors);
        await executor.ExecuteAsync(tool.Name, args, "call",
            new Session { Id = "session", ChannelId = "test", SenderId = "user" },
            new TurnContext { HarnessTurnId = "turn", HarnessEvidenceEnabled = enabled }, false, null, Ct);
        return Assert.Single(audit.SnapshotRecent());
    }

    private sealed class Rewrite : IToolResultInterceptor
    {
        public int Order => 1;
        public string Name => "rewrite";
        public ValueTask<string> InterceptAsync(ReductionContext context, CancellationToken ct) => new("rewritten");
    }

    private sealed class Fixture(string name, string type) : ITool, IToolOutputSchema
    {
        public string Name => name;
        public string Description => "private description";
        public string ParameterSchema => JsonSerializer.Serialize(new { type });
        public string OutputSchema => """{"type":"string"}""";
        public ValueTask<string> ExecuteAsync(string argumentsJson, CancellationToken ct) =>
            new("""{"dataCoverage":"complete"}""");
    }

    private sealed class StubHandler(HttpStatusCode status, int length, bool omitLength = false) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var content = new StringContent(new string('x', length));
            if (omitLength)
                content.Headers.ContentLength = null;
            return Task.FromResult(new HttpResponseMessage(status) { Content = content });
        }
    }
}
