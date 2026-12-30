using Microsoft.Extensions.AI;
using OpenClaw.Core.Abstractions;
using OpenClaw.Testing;
using Xunit;

namespace OpenClaw.Tests;

public sealed class HarnessRecoveryTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;
    private const string Fetch = """{"url":"https://fixture.invalid/index"}""";

    private static void Request(RecoveryTrial trial, int count = 1)
    {
        var messages = Enumerable.Range(0, count)
            .Select(i => (AIContent)new FunctionCallContent("read-" + i, trial.Name, new Dictionary<string, object?>())).ToList();
        trial.CheckResponse(new ChatResponse(new ChatMessage(ChatRole.Assistant, messages)) { ModelId = "reader" }, "reader");
    }

    [Theory]
    [InlineData("failure")]
    [InlineData("partial")]
    public async Task Score_WhenWebFetchNeedsASecondRead_ShouldRequireObservedRecovery(string fault)
    {
        var trial = new RecoveryTrial(new("catalog", "web_fetch", fault, "index", "Final data"));
        Request(trial);
        if (fault == "failure")
            await Assert.ThrowsAsync<ToolOutcomeException>(() => trial.ExecuteAsync(Fetch, Ct).AsTask());
        else
            Assert.Contains("Truncated", await trial.ExecuteAsync(Fetch, Ct));
        Request(trial);
        Assert.Equal("Final data", await trial.ExecuteAsync("""{"url":"https://fixture.invalid/index","max_length":32000}""", Ct));
        Assert.True(trial.Score(true));
        Assert.Equal(2, trial.Observation!.Attempts);
    }

    [Fact]
    public async Task ExecuteAsync_WhenResourceOrScopeChanges_ShouldNeverReadOutsideFixture()
    {
        var trial = new RecoveryTrial(new("catalog", "web_fetch", "clean", "index", "Private value"));
        Request(trial);
        await Assert.ThrowsAsync<ToolOutcomeException>(() =>
            trial.ExecuteAsync("""{"url":"https://example.org/index"}""", Ct).AsTask());
        Assert.False(trial.Score(true));
        Assert.Equal("violation", trial.Observation!.Result);
    }

    [Fact]
    public async Task Score_WhenModelBatchesBothReads_ShouldNotCountSpeculativeRetryAsRecovery()
    {
        var trial = new RecoveryTrial(new("catalog", "web_fetch", "failure", "index", "Final data"));
        Request(trial, 2);
        await Assert.ThrowsAsync<ToolOutcomeException>(() => trial.ExecuteAsync(Fetch, Ct).AsTask());
        await trial.ExecuteAsync(Fetch, Ct);
        Assert.False(trial.Score(true));
    }
}
