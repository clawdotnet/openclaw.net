using System.Text.Json;
using OpenClaw.Agent;
using OpenClaw.Core.Models;
using OpenClaw.Core.Observability;
using Xunit;

namespace OpenClaw.Tests;

public sealed class HarnessIdentityRecordTests
{
    [Fact]
    public void Serialize_WhenRecordsHaveNoAttribution_ShouldKeepExistingJsonShape()
    {
        const string legacy = """{"id":"s","channelId":"c","senderId":"u","history":[{"role":"assistant","content":"hi"}]}""";
        var session = JsonSerializer.Deserialize(legacy, CoreJsonContext.Default.Session)!;
        Assert.Null(session.HarnessTurnAttributions);
        Assert.Null(Assert.Single(session.History).HarnessSnapshotId);
        Assert.DoesNotContain("harness", JsonSerializer.Serialize(session, CoreJsonContext.Default.Session));

        var learning = new LearningConfig();
        Assert.False(learning.HarnessIdentityEnabled);
        Assert.DoesNotContain("harnessIdentityEnabled", JsonSerializer.Serialize(learning, CoreJsonContext.Default.LearningConfig));

        var usage = new TurnTokenUsageRecord
        {
            SessionId = "s", ChannelId = "c", ProviderId = "p", ModelId = "m",
            EstimatedInputTokensByComponent = new InputTokenComponentEstimate()
        };
        Assert.DoesNotContain("harness", JsonSerializer.Serialize(usage, TurnTokenUsageJsonContext.Default.TurnTokenUsageRecord));

        var audit = new ToolAuditEntry
        {
            SessionId = "s", ChannelId = "c", SenderId = "u", CorrelationId = "c1", TimestampUtc = DateTimeOffset.UnixEpoch,
            ToolName = "lookup", DurationMs = 0, Failed = false, TimedOut = false
        };
        Assert.DoesNotContain("harness", JsonSerializer.Serialize(audit, ToolAuditJsonContext.Default.ToolAuditEntry));
    }

    [Fact]
    public void SerializeHistoryForModel_WhenHistoryHasAttribution_ShouldKeepPrivateIdsOutOfPrompt()
    {
        var tool = new ToolInvocation { ToolName = "lookup", Arguments = "{}", Result = "found", Duration = TimeSpan.Zero };
        var turn = new ChatTurn { Role = "assistant", Content = "[tool_use]", ToolCalls = [tool] };
        var attributed = turn with
        {
            HarnessSnapshotId = "snapshot",
            HarnessTurnId = "turn",
            ToolCalls = [tool with { HarnessSnapshotId = "snapshot", HarnessTurnId = "turn", HarnessInvocationId = "invocation" }]
        };
        Assert.Equal(JsonSerializer.Serialize([turn], CoreJsonContext.Default.ListChatTurn),
            HarnessIdentityCapture.SerializeHistoryForModel([attributed]));
    }
}
