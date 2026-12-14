using System.Text.Json;
using OpenClaw.Core.Abstractions;
using OpenClaw.Core.Models;
using OpenClaw.Core.Observability;
using OpenClaw.Core.Skills;
using Xunit;

namespace OpenClaw.Tests;

public sealed class HarnessSnapshotFactoryTests
{
    [Fact]
    public void Create_WhenOnlySchemaPropertyOrderChanges_ShouldKeepId()
    {
        var first = Create(tools: [new TestTool("""{"type":"object","properties":{}}""")]);
        var second = Create(tools: [new TestTool("""{"properties":{},"type":"object"}""")]);

        Assert.Equal(first.Id, second.Id);
    }

    [Fact]
    public void Create_WhenCapturedInputsChange_ShouldChangeId()
    {
        var baseline = Create();
        Assert.NotEqual(baseline.Id, Create(prompt: "different").Id);
        Assert.NotEqual(baseline.Id, Create(skills: [Skill("different")]).Id);
        Assert.NotEqual(baseline.Id, Create(tools: [new TestTool(OutputSchema: """{"type":"number"}""")]).Id);
        Assert.NotEqual(baseline.Id, Create(hooks: ["SecondHook", "FirstHook"]).Id);
        Assert.NotEqual(baseline.Id, Create(recall: new MemoryRecallConfig { Enabled = true }).Id);
        Assert.NotEqual(baseline.Id, Create(runtime: HarnessSnapshotRuntimes.Maf).Id);
    }

    [Fact]
    public void BuildIndex_WhenUsedForHarnessIdentity_ShouldOmitSkillAndResourcePaths()
    {
        var skill = new SkillDefinition
        {
            Name = "example", Description = "test skill", Instructions = "instructions",
            Location = "/private/skill",
            Resources =
            [
                new SkillResource
                {
                    Name = "private.md",
                    RelativePath = "references/private.md",
                    AbsolutePath = "/private/skill/references/private.md",
                    Kind = SkillResourceKind.Reference
                }
            ]
        };
        var rendered = SkillPromptBuilder.BuildIndex([skill]);
        var identity = SkillPromptBuilder.BuildIndex([skill], template: null, includePaths: false);

        Assert.Contains("/private/skill", rendered);
        Assert.Contains("references/private.md", rendered);
        Assert.Contains("test skill", identity);
        Assert.DoesNotContain("private", identity);
        Assert.Contains("skill_locations", Create(skills: [skill]).MissingInputs);
    }

    [Fact]
    public void Create_WhenInputsAreDuplicatedOrMalformed_ShouldReportGapsAndKeepRawContentPrivate()
    {
        var snapshot = Create(skills: [Skill("private instructions"), Skill("different")],
            tools: [new TestTool(ParameterSchema: "private invalid schema"), new TestTool()]);
        var baseline = Create(skills: [Skill("private instructions")],
            tools: [new TestTool(ParameterSchema: "private invalid schema")]);

        Assert.Contains("duplicate_skill_names", snapshot.MissingInputs);
        Assert.Contains("duplicate_tool_names", snapshot.MissingInputs);
        Assert.Contains("invalid_tool_schema", snapshot.MissingInputs);
        Assert.Contains("turn_overrides", snapshot.MissingInputs);
        Assert.Contains("model_profiles", snapshot.MissingInputs);
        Assert.Equal(baseline.Inputs.Select(input => (input.Kind, input.Name, input.ContentSha256)),
            snapshot.Inputs.Select(input => (input.Kind, input.Name, input.ContentSha256)));
        var json = JsonSerializer.Serialize(snapshot, CoreJsonContext.Default.HarnessSnapshot);
        Assert.DoesNotContain("private", json);
    }

    private static HarnessSnapshot Create(string prompt = "base prompt", SkillDefinition[]? skills = null,
        ITool[]? tools = null, string[]? hooks = null, MemoryRecallConfig? recall = null, string runtime = HarnessSnapshotRuntimes.Native)
        => HarnessSnapshotFactory.Create(runtime, prompt, skills ?? [Skill("base instructions")],
            tools ?? [new TestTool()], hooks ?? ["FirstHook", "SecondHook"],
            new HarnessSnapshotSettings { Provider = "offline", Model = "test", RuntimeVersion = "1", Recall = recall ?? new MemoryRecallConfig() });

    private static SkillDefinition Skill(string body) => new()
    {
        Name = "example", Description = "description", Instructions = body, Location = "/private/skill"
    };

    private sealed record TestTool(
        string ParameterSchema = """{"type":"object","properties":{}}""",
        string? OutputSchema = """{"type":"string"}""") : ITool, IToolOutputSchema
    {
        public string Name => "lookup";
        public string Description => "private tool description";
        public ValueTask<string> ExecuteAsync(string argumentsJson, CancellationToken ct) => ValueTask.FromResult("{}");
    }
}
