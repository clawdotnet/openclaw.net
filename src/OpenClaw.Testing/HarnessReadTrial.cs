using Microsoft.Extensions.AI;
using OpenClaw.Core.Abstractions;
using OpenClaw.Core.Skills;

namespace OpenClaw.Testing;

/// <summary>One isolated read session. The runner owns approval, accounting and final answer comparison.</summary>
internal abstract class HarnessReadTrial
{
    public abstract string Name { get; }
    internal abstract bool RequiresApproval { get; }
    internal abstract ITool[] Tools(IReadOnlyList<SkillDefinition> skills);
    internal abstract void Deny(string name, string arguments);
    internal abstract bool Score(bool correct, bool abstained = false);
    internal abstract string? Detail { get; }
    internal virtual long CheckCatalog(ChatOptions? options) => 0;

    internal void CheckResponse(ChatResponse response, string model)
    {
        if (response.ModelId != model)
            throw new InvalidDataException("Read evaluation requires an exact model ID on every response.");
        ObserveCalls(response.Messages.SelectMany(m => m.Contents).OfType<FunctionCallContent>().ToArray());
    }

    protected abstract void ObserveCalls(FunctionCallContent[] calls);
}
