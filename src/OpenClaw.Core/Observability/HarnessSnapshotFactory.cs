using System.Globalization;
using System.Text.Json;
using OpenClaw.Core.Abstractions;
using OpenClaw.Core.Models;
using OpenClaw.Core.Skills;

namespace OpenClaw.Core.Observability;

public sealed record HarnessSnapshotSettings
{
    public required string Provider { get; init; }
    public required string Model { get; init; }
    public IReadOnlyList<string> FallbackModels { get; init; } = [];
    public int MaxTokens { get; init; }
    public float Temperature { get; init; }
    public int MaxHistoryTurns { get; init; }
    public int MaxIterations { get; init; }
    public bool EnableCompaction { get; init; }
    public int CompactionThreshold { get; init; }
    public int CompactionKeepRecent { get; init; }
    public bool RequireToolApproval { get; init; }
    public bool? ParallelToolExecution { get; init; }
    public int ToolTimeoutSeconds { get; init; }
    public MemoryRecallConfig? Recall { get; init; }
    public string? RuntimeVersion { get; init; }
}

public static class HarnessSnapshotFactory
{
    public static HarnessSnapshot Create(
        string runtime,
        string assembledSystemPrompt,
        IReadOnlyList<SkillDefinition> skills,
        IReadOnlyList<ITool> tools,
        IReadOnlyList<string> hookTypeNames,
        HarnessSnapshotSettings settings)
    {
        var builder = new HarnessSnapshotBuilder(runtime)
            .AddContent(HarnessSnapshotInputKinds.SystemPrompt, "assembled", assembledSystemPrompt)
            .AddContent(HarnessSnapshotInputKinds.Hook, "order", Encode(hookTypeNames))
            // Provider lookup ignores case, so "OpenAI" and "openai" are the same harness.
            .AddSetting("llm.provider", settings.Provider.ToLowerInvariant())
            .AddSetting("llm.model", settings.Model)
            .AddSetting("llm.fallback_models", Encode(settings.FallbackModels))
            .AddSetting("llm.max_tokens", settings.MaxTokens)
            .AddSetting("llm.temperature", settings.Temperature.ToString("R", CultureInfo.InvariantCulture))
            .AddSetting("runtime.max_history_turns", settings.MaxHistoryTurns)
            .AddSetting("runtime.max_iterations", settings.MaxIterations)
            .AddSetting("runtime.enable_compaction", settings.EnableCompaction)
            .AddSetting("runtime.compaction_threshold", settings.CompactionThreshold)
            .AddSetting("runtime.compaction_keep_recent", settings.CompactionKeepRecent)
            .AddSetting("runtime.require_tool_approval", settings.RequireToolApproval)
            .AddSetting("runtime.tool_timeout_seconds", settings.ToolTimeoutSeconds)
            .AddSetting("memory.recall", settings.Recall is null ? "null" : HarnessCanonicalJson.Canonicalize(
                JsonSerializer.Serialize(settings.Recall, CoreJsonContext.Default.MemoryRecallConfig)))
            .MarkMissing("routing_policy")
            .MarkMissing("model_profiles")
            .MarkMissing("tool_presets")
            .MarkMissing("delegation_profiles")
            .MarkMissing("plugin_hooks")
            .MarkMissing("turn_overrides")
            .MarkMissing("skill_runtime_metadata")
            .MarkMissing("other_runtime_settings");

        if (settings.ParallelToolExecution is { } parallel)
            builder.AddSetting("runtime.parallel_tool_execution", parallel);
        else
            builder.MarkMissing("parallel_tool_execution");

        if (string.IsNullOrWhiteSpace(settings.RuntimeVersion))
            builder.MarkMissing("runtime_version");
        else
            builder.AddSetting("runtime.version", settings.RuntimeVersion);

        var names = new HashSet<string>(StringComparer.Ordinal);
        if (skills.Count > 0)
            builder.MarkMissing("skill_locations");
        foreach (var skill in skills)
        {
            if (skill.Resources.Count > 0)
                builder.MarkMissing("skill_resources");
            if (names.Add(skill.Name))
                builder.AddContent(HarnessSnapshotInputKinds.Skill, skill.Name, skill.Instructions);
            else
                builder.MarkMissing("duplicate_skill_names");
        }

        names.Clear();
        foreach (var tool in tools)
        {
            if (!names.Add(tool.Name))
            {
                builder.MarkMissing("duplicate_tool_names");
                continue;
            }

            var parameterSchema = NormalizeSchema(tool.ParameterSchema, builder);
            var outputSchema = NormalizeSchema((tool as IToolOutputSchema)?.OutputSchema, builder);
            builder.AddContent(HarnessSnapshotInputKinds.Tool, tool.Name, Encode([tool.Description, parameterSchema, outputSchema]));
        }

        return builder.Build();
    }

    private static string Encode(IEnumerable<string> values)
        => string.Concat(values.Select(static value => value.Length.ToString(CultureInfo.InvariantCulture) + ":" + value));

    private static string NormalizeSchema(string? schema, HarnessSnapshotBuilder builder)
    {
        if (string.IsNullOrWhiteSpace(schema))
            return string.Empty;

        try
        {
            return HarnessCanonicalJson.Canonicalize(schema);
        }
        catch (JsonException)
        {
            builder.MarkMissing("invalid_tool_schema");
            return schema;
        }
    }
}
