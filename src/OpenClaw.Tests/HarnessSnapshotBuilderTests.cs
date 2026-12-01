using System.Globalization;
using OpenClaw.Core.Models;
using OpenClaw.Core.Observability;
using Xunit;

namespace OpenClaw.Tests;

public sealed class HarnessSnapshotBuilderTests
{
    private const string GoldenId = "hs_2ef75ea8673f72a2b5fb9d0c8a17f7d4";
    private const string Prompt = "You are OpenClaw.";
    private const string Skill = "Run the deploy checklist.";

    [Fact]
    public void Build_WhenGivenKnownInputs_ShouldProduceGoldenId()
    {
        var snapshot = Sample().Build();

        Assert.Equal(GoldenId, snapshot.Id);
        Assert.Equal(HarnessSnapshotCoverage.Complete, snapshot.Coverage);
        Assert.Equal("f39a6fba91a95d29290aa2ebae34fc85c75aee89c12ab5209b7c6ef4f7717e05", snapshot.Inputs[0].ContentSha256);
        Assert.Equal("5aaf2809fc22a78d3c09c6d6f78ddb6e760e7aa064bf15829de3a25664b789e3", snapshot.Inputs[1].ContentSha256);
        Assert.True(HarnessSnapshotBuilder.VerifyId(snapshot));
    }

    [Fact]
    public void Build_WhenInputOrderOrTimestampDiffers_ShouldKeepSameId()
    {
        var reversed = new HarnessSnapshotBuilder(HarnessSnapshotRuntimes.Native)
            .AddContent(HarnessSnapshotInputKinds.Skill, "deploy", Skill)
            .AddContent(HarnessSnapshotInputKinds.SystemPrompt, "base", Prompt)
            .Build(DateTimeOffset.UnixEpoch);

        Assert.Equal(Sample().Build(DateTimeOffset.UnixEpoch.AddDays(1)).Id, reversed.Id);
    }

    [Fact]
    public void Build_WhenAnInputIsMissing_ShouldMarkIncompleteAndChangeId()
    {
        var snapshot = Sample().MarkMissing("routing_policy").MarkMissing("routing_policy").Build();

        Assert.Equal("hs_e42ca430f961adcd379587d8163f8d89", snapshot.Id);
        Assert.Equal(HarnessSnapshotCoverage.Incomplete, snapshot.Coverage);
        Assert.Equal(["routing_policy"], snapshot.MissingInputs);
    }

    [Theory]
    [InlineData(HarnessSnapshotRuntimes.Maf, Prompt)]
    [InlineData(HarnessSnapshotRuntimes.Native, "You are OpenClaw!")]
    public void Build_WhenRuntimeOrContentDiffers_ShouldChangeId(string runtime, string prompt)
        => Assert.NotEqual(GoldenId, Sample(runtime, prompt).Build().Id);

    [Fact]
    public void Build_WhenBuilderChangesAfterBuild_ShouldKeepPriorSnapshot()
    {
        var builder = Sample();
        var snapshot = builder.Build();
        builder.AddSetting("budget", 25).MarkMissing("routing_policy");

        Assert.Equal(2, snapshot.Inputs.Count);
        Assert.Empty(snapshot.MissingInputs);
        Assert.True(HarnessSnapshotBuilder.VerifyId(snapshot));
    }

    [Fact]
    public void AddContent_WhenNamesDifferOnlyByCase_ShouldKeepBothInputs()
    {
        var snapshot = Sample()
            .AddContent(HarnessSnapshotInputKinds.Skill, "Deploy", "alternate")
            .Build();

        Assert.Equal(["Deploy", "deploy", "base"], snapshot.Inputs.Select(input => input.Name));
    }

    [Fact]
    public void AddContent_WhenInputKeyRepeats_ShouldThrow()
        => Assert.Throws<ArgumentException>(() => Sample().AddContent(HarnessSnapshotInputKinds.Skill, "deploy", "replacement"));

    [Theory]
    [InlineData("skill", "de\nploy")]
    [InlineData("ski\rll", "deploy")]
    [InlineData("", "deploy")]
    public void AddContent_WhenLabelIsInvalid_ShouldThrow(string kind, string name)
        => Assert.Throws<ArgumentException>(() => Sample().AddContent(kind, name, "x"));

    [Fact]
    public void AddSetting_WhenGivenBoolAndLong_ShouldHashInvariantText()
    {
        var previousCulture = CultureInfo.CurrentCulture;
        try
        {
            var culture = (CultureInfo)CultureInfo.InvariantCulture.Clone();
            culture.NumberFormat.NegativeSign = "~";
            CultureInfo.CurrentCulture = culture;

            var typed = Sample().AddSetting("a", true).AddSetting("b", -1234567L).Build();
            var text = Sample().AddSetting("a", "true").AddSetting("b", "-1234567").Build();

            Assert.Equal(text.Id, typed.Id);
        }
        finally
        {
            CultureInfo.CurrentCulture = previousCulture;
        }
    }

    [Theory]
    [InlineData(GoldenId, true)]
    [InlineData("hs_D007254037066428FFF98F8CA37798C9", false)]
    [InlineData("hs_d007", false)]
    [InlineData("../../etc/passwd", false)]
    [InlineData(null, false)]
    public void IsWellFormedId_WhenGivenCandidate_ShouldAcceptOnlyCanonicalForm(string? id, bool expected)
        => Assert.Equal(expected, HarnessSnapshotBuilder.IsWellFormedId(id));

    [Fact]
    public void ComputeId_WhenInputsAreUnsorted_ShouldMatchBuilder()
    {
        var snapshot = Sample().MarkMissing("z").MarkMissing("a").Build();

        Assert.Equal(snapshot.Id, HarnessSnapshotBuilder.ComputeId(snapshot.Runtime,
            snapshot.Inputs.Reverse().ToArray(), ["z", "a", "a"]));
    }

    [Theory]
    [InlineData("duplicate_input")]
    [InlineData("invalid_digest")]
    [InlineData("different_digest")]
    [InlineData("invalid_length")]
    [InlineData("inconsistent_coverage")]
    [InlineData("duplicate_missing")]
    [InlineData("unsupported_runtime")]
    [InlineData("unsupported_schema")]
    [InlineData("oversized_label")]
    [InlineData("oversized_manifest")]
    public void VerifyId_WhenManifestIsInvalid_ShouldReturnFalse(string defect)
    {
        var valid = Sample().MarkMissing("routing_policy").Build();
        var first = valid.Inputs[0];
        var snapshot = new HarnessSnapshot
        {
            Id = valid.Id,
            Runtime = defect == "unsupported_runtime" ? "unknown" : valid.Runtime,
            SchemaVersion = defect == "unsupported_schema" ? 2 : valid.SchemaVersion,
            Coverage = defect == "inconsistent_coverage" ? HarnessSnapshotCoverage.Complete : valid.Coverage,
            MissingInputs = defect == "duplicate_missing" ? ["routing_policy", "routing_policy"] : valid.MissingInputs,
            Inputs = defect switch
            {
                "duplicate_input" => [first, first, valid.Inputs[1]],
                "invalid_digest" or "different_digest" or "invalid_length" or "oversized_label" =>
                [
                    new HarnessSnapshotInput
                    {
                        Kind = first.Kind,
                        Name = defect == "oversized_label" ? new string('a', 257) : first.Name,
                        ContentSha256 = defect switch
                        {
                            "invalid_digest" => new string('A', 64),
                            "different_digest" => new string('0', 64),
                            _ => first.ContentSha256
                        },
                        ContentLength = defect == "invalid_length" ? -1 : first.ContentLength
                    },
                    valid.Inputs[1]
                ],
                "oversized_manifest" => Enumerable.Repeat(first, 4097).ToArray(),
                _ => valid.Inputs
            }
        };

        Assert.False(HarnessSnapshotBuilder.VerifyId(snapshot));
    }

    private static HarnessSnapshotBuilder Sample(string runtime = HarnessSnapshotRuntimes.Native, string prompt = Prompt)
        => new HarnessSnapshotBuilder(runtime)
            .AddContent(HarnessSnapshotInputKinds.SystemPrompt, "base", prompt)
            .AddContent(HarnessSnapshotInputKinds.Skill, "deploy", Skill);
}
