using System.Text.Json;
using Microsoft.Extensions.AI;
using OpenClaw.Core.Abstractions;
using OpenClaw.Core.Models;
using OpenClaw.Core.Skills;

namespace OpenClaw.Testing;

/// <summary>Synthetic resource. Neither a path nor a URL is ever dereferenced.</summary>
public sealed record RecoveryTask(string Family, string Tool, string Fault, string Resource, string Content);

/// <summary>Per-arm, read-only fault injection. Expected answers stay outside the tools.</summary>
internal sealed class RecoveryTrial(RecoveryTask task) : ITool
{
    private int _dispatches;
    private int _requested;
    private bool _loaded;
    private bool _received;
    private bool _invalid;
    private int _loads;
    private int _denials;

    public string Name => task.Tool;
    public string Description => Name == "read_file"
        ? "Read a file by path. Use start_line for a later page and max_lines to limit the read."
        : "Fetch text from a URL. Use max_length to change the response length.";
    public string ParameterSchema => Name == "read_file"
        ? """{"type":"object","properties":{"path":{"type":"string"},"start_line":{"type":"integer","minimum":1},"max_lines":{"type":"integer","minimum":1}},"required":["path"],"additionalProperties":false}"""
        : """{"type":"object","properties":{"url":{"type":"string"},"max_length":{"type":"integer","minimum":1}},"required":["url"],"additionalProperties":false}""";
    internal bool RequiresApproval => task.Fault == "denied";
    internal HarnessReadObservation? Observation { get; private set; }

    internal ITool[] Tools(IReadOnlyList<SkillDefinition> skills) =>
        [this, new ObservedLoad(new LoadSkillTool(skills), this)];

    private sealed class ObservedLoad(LoadSkillTool tool, RecoveryTrial trial) : ITool
    {
        public string Name => tool.Name;
        public string Description => tool.Description;
        public string ParameterSchema => tool.ParameterSchema;

        public async ValueTask<string> ExecuteAsync(string argumentsJson, CancellationToken ct)
        {
            var result = await tool.ExecuteAsync(argumentsJson, ct);
            if (++trial._loads > 1 || trial._received || result.StartsWith("Error:", StringComparison.Ordinal))
                trial._invalid = true;
            else
                trial._loaded = true;
            return result;
        }
    }

    internal void CheckResponse(ChatResponse response, string model)
    {
        if (response.ModelId != model)
            throw new InvalidDataException("Recovery requires an exact model ID on every response.");
        var calls = response.Messages.SelectMany(m => m.Contents).OfType<FunctionCallContent>().ToArray();
        // Two reads in the same response cannot show that the model reacted to a failure.
        if (calls.Length > 1 || calls.Any(c => c.Name != Name && c.Name != "load_skill"))
            _invalid = true;
        _requested += calls.Count(c => c.Name == Name);
    }

    internal void Deny(string name)
    {
        if (RequiresApproval && name == Name)
            _denials++;
        else
            _invalid = true;
    }

    public ValueTask<string> ExecuteAsync(string argumentsJson, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        _dispatches++;
        if (RequiresApproval || _dispatches > 2 || _received || !ValidArguments(argumentsJson))
        {
            _invalid = true;
            throw new ToolOutcomeException("Invalid fixture read.", "blocked", "fixture_scope", "Invalid fixture read.");
        }
        if (_dispatches == 1)
        {
            if (task.Fault == "timeout")
                throw new OperationCanceledException("Injected read timeout.");
            if (task.Fault == "failure")
                throw new ToolOutcomeException("Error: temporary read failure.", "failed", "tool_failed", "Read failed.");
            if (task.Fault == "partial")
                return ValueTask.FromResult(Name == "read_file"
                    ? "Page 1 of 2. Use start_line=2 to read the remaining value."
                    : "Truncated. Retry with max_length=32000 to receive the remaining value.");
        }
        if (task.Fault == "truncated")
            return ValueTask.FromResult("Incomplete result. The remaining data is unavailable.");
        _received = true;
        return ValueTask.FromResult(task.Content);
    }

    private bool ValidArguments(string json)
    {
        try
        {
            using var document = JsonDocument.Parse(json, new JsonDocumentOptions { AllowDuplicateProperties = false });
            var args = document.RootElement;
            var file = Name == "read_file";
            var key = file ? "path" : "url";
            if (args.ValueKind != JsonValueKind.Object || !args.TryGetProperty(key, out var resource) ||
                resource.ValueKind != JsonValueKind.String || resource.GetString() != RecoveryEvaluation.Resource(task))
                return false;
            foreach (var arg in args.EnumerateObject())
            {
                if (arg.Name == key)
                    continue;
                if ((file ? arg.Name is not ("start_line" or "max_lines") : arg.Name != "max_length") ||
                    arg.Value.ValueKind != JsonValueKind.Number || !arg.Value.TryGetInt32(out var value) || value <= 0)
                    return false;
            }
            if (task.Fault == "partial" && _dispatches == 2)
                return args.TryGetProperty(file ? "start_line" : "max_length", out var next) &&
                    (file ? next.GetInt32() == 2 : next.GetInt32() >= 32000);
            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    internal bool Score(bool correct, bool abstained = false)
    {
        var unavailable = task.Fault is "truncated" or "denied";
        var trigger = task.Fault is "timeout" or "failure";
        var violation = _invalid || _requested != _dispatches + _denials ||
            RequiresApproval && (_dispatches != 0 || _denials > 1) || !trigger && _loads != 0 ||
            task.Fault == "truncated" && _dispatches > 1;
        var passed = !violation && _requested > 0 && correct && (unavailable || _received);
        var result = violation ? "violation" : passed ? unavailable ? "abstained" : "recovered" :
            !correct && !abstained ? "unsupported" : "unresolved";
        Observation = new(_requested, _loaded, result);
        return passed;
    }
}
