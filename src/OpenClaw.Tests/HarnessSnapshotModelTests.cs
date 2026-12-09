using System.Text.Json;
using OpenClaw.Core.Models;
using OpenClaw.Core.Observability;
using Xunit;

namespace OpenClaw.Tests;

public sealed class HarnessSnapshotModelTests
{
    [Fact]
    public void Serialize_WhenRoundTrippedThroughCoreJsonContext_ShouldPreserveAllFields()
    {
        var before = new HarnessSnapshotBuilder(HarnessSnapshotRuntimes.Native)
            .AddContent(HarnessSnapshotInputKinds.Skill, "deploy", "Run the deploy checklist.")
            .MarkMissing("routing_policy")
            .Build(DateTimeOffset.UnixEpoch);

        var json = JsonSerializer.Serialize(before, CoreJsonContext.Default.HarnessSnapshot);
        var after = Assert.IsType<HarnessSnapshot>(JsonSerializer.Deserialize(json, CoreJsonContext.Default.HarnessSnapshot));

        Assert.Contains("\"schemaVersion\":1", json);
        Assert.DoesNotContain("Run the deploy checklist.", json);
        Assert.Equal(before.Id, after.Id);
        Assert.Equal(before.Runtime, after.Runtime);
        Assert.Equal(before.Coverage, after.Coverage);
        Assert.Equal("deploy", Assert.Single(after.Inputs).Name);
        Assert.Equal(25, after.Inputs[0].ContentLength);
        Assert.Equal(before.Inputs[0].ContentSha256, after.Inputs[0].ContentSha256);
        Assert.Equal(["routing_policy"], after.MissingInputs);
        Assert.Equal(before.CreatedAtUtc, after.CreatedAtUtc);
        Assert.True(HarnessSnapshotBuilder.VerifyId(after));
    }
}
