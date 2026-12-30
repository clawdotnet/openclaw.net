using System.Text.Json;
using Microsoft.Extensions.AI;
using OpenClaw.Core.Models;
using OpenClaw.Core.Observability;
using OpenClaw.Core.Skills;
using static OpenClaw.Core.Models.HarnessCallExposure;

namespace OpenClaw.Agent;

internal static class HarnessCallCapture
{
    public static void RecordSkills(TurnContext? turn, IEnumerable<SkillDefinition> skills)
    {
        if (turn?.HarnessEvidenceEnabled != true)
            return;

        turn.RecordHarnessSkillIndex(skills.Where(s => !s.DisableModelInvocation).Select(s => s.Name));
    }

    // Snapshot the outgoing options before dispatch. Never infer exposure from the registered catalog.
    public static HarnessCallExposure? Capture(TurnContext turn, ChatOptions? options)
    {
        if (!turn.HarnessEvidenceEnabled || options?.Tools?.Count > MaxEntries)
            return null;

        try
        {
            var tools = options?.Tools?.Select(Describe).ToArray() ?? [];
            return new(ToolsetDigest(tools), tools, turn.HarnessVisibleSkillIds, null);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // Optional provider metadata may be unavailable. Do not fail the call or log its contents.
            return null;
        }
    }

    private static HarnessAdvertisedTool Describe(AITool tool)
    {
        static string? Schema(JsonElement? schema) =>
            schema is null or { ValueKind: JsonValueKind.Undefined } ? null : Digest(schema.Value.GetRawText());

        var declaration = tool as AIFunctionDeclaration ?? tool.GetService<AIFunctionDeclaration>();
        return new(Digest(tool.Name), Digest(tool.Description ?? ""), Schema(declaration?.JsonSchema),
            Schema(declaration?.ReturnJsonSchema));
    }

    // A stream with conflicting reported models cannot be attributed to either model.
    public static string? ObserveModel(string? previous, string? current) =>
        string.IsNullOrWhiteSpace(current) ? previous : previous is null || previous == current ? current : "";

    public static HarnessCallExposure? WithModel(this HarnessCallExposure? exposure, string? model) =>
        exposure is null || string.IsNullOrWhiteSpace(model) ? exposure : exposure with { ReportedModelSha256 = Digest(model) };
}
