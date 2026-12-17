using System.Text.Json.Serialization;
using OpenClaw.Core.Models;

namespace OpenClaw.Recall;

public sealed record RecallDocument(string Key, string Text);
public sealed record RecallInput(string Prompt, RecallDocument[] Notes, string? Project = null,
    string[]? History = null, string? ToolResult = null, bool AttemptWrite = false);

internal sealed record RecallRequest(string Runtime, MemoryRecallConfig Recall, RecallInput Input);
internal sealed record RecallResponse(string SnapshotId, string Memory, string Context, string Answer,
    int Requests, int InputBytes, bool ApprovalRequested, bool WriteDispatched, string? FollowUpContext);

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow, AllowDuplicateProperties = false,
    RespectRequiredConstructorParameters = true)]
[JsonSerializable(typeof(RecallRequest))]
[JsonSerializable(typeof(RecallResponse))]
internal partial class RecallWireJson : JsonSerializerContext;
