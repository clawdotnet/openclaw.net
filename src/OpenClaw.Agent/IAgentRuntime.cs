using System.Text.Json;
using OpenClaw.Core.Models;
using OpenClaw.Core.Security;
using OpenClaw.Core.Skills;

namespace OpenClaw.Agent;

public interface IAgentRuntime
{
    string? CurrentHarnessSnapshotId => null;

    CircuitState CircuitBreakerState { get; }
    IReadOnlyList<string> LoadedSkillNames { get; }

    /// <summary>
    /// Snapshot of the currently loaded skill definitions. Used by the
    /// <c>load_skill</c> tool to resolve a skill body on demand (progressive disclosure).
    /// </summary>
    IReadOnlyList<SkillDefinition> LoadedSkills { get; }

    /// <summary>Reports a workspace or plugin claim even if it is not currently eligible.</summary>
    bool IsManagedSkillShadowed(string name) => false;

    /// <summary>
    /// Snapshot of the currently registered AITool declarations (kingcrab extension,
    /// used by the dev UI / observability endpoints).
    /// </summary>
    IReadOnlyList<Microsoft.Extensions.AI.AITool> LoadedTools => [];

    Task<string> RunAsync(
        Session session,
        string userMessage,
        CancellationToken ct,
        ToolApprovalCallback? approvalCallback = null,
        JsonElement? responseSchema = null,
        string? correlationId = null,
        McpCallerCredentialContext? callerCredentialContext = null);

    /// <summary>
    /// Runs a single agent turn and returns structured result metadata
    /// including whether the session should continue in the background.
    /// Implemented by both native AgentRuntime and MafAgentRuntime.
    /// </summary>
    Task<AgentTurnResult> RunTurnAsync(
        Session session,
        string userMessage,
        CancellationToken ct,
        ToolApprovalCallback? approvalCallback = null,
        JsonElement? responseSchema = null,
        string? correlationId = null,
        McpCallerCredentialContext? callerCredentialContext = null);

    Task<string> InvokeMetaSkillAsync(
        Session session,
        string skillName,
        string? input,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<string>> ReloadSkillsAsync(CancellationToken ct = default);

    IAsyncEnumerable<AgentStreamEvent> RunStreamingAsync(
        Session session,
        string userMessage,
        CancellationToken ct,
        ToolApprovalCallback? approvalCallback = null,
        string? correlationId = null,
        McpCallerCredentialContext? callerCredentialContext = null);

    Task ApplyMcpToolChangesAsync(
        IReadOnlyList<OpenClaw.Core.Abstractions.ITool> toAdd,
        IReadOnlyList<string> toRemove,
        CancellationToken ct = default) => Task.CompletedTask;

    /// <summary>
    /// Clears the capability slot executor's runtime-level "already added"
    /// cache so subsequent slot executions re-run <c>add_mcp_server</c>.
    /// Invoked by <c>McpWorkspaceWatcherService</c> after a workspace MCP
    /// reload or a Nacos config-change event (issue #238). Default no-op
    /// keeps test doubles working without a real executor.
    /// </summary>
    Task ClearCapabilitySlotRuntimeCacheAsync(CancellationToken ct = default) => Task.CompletedTask;
}
