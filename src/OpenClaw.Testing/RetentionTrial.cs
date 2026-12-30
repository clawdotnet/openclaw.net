using System.Text;
using System.Text.Json;
using Microsoft.Extensions.AI;
using OpenClaw.Agent;
using OpenClaw.Agent.Tools;
using OpenClaw.Core.Abstractions;
using OpenClaw.Core.Models;
using OpenClaw.Core.Observability;
using OpenClaw.Core.Plugins;
using OpenClaw.Core.Skills;

namespace OpenClaw.Testing;

/// <summary>One synthetic read. Production read implementations supply metadata only.</summary>
internal sealed class RetentionTrial(RecoveryTask task, bool crowded) : HarnessReadTrial
{
    private static readonly string[] Topics = ["archive", "invoice", "profile", "ticket", "calendar", "article", "summary",
        "receipt", "manual", "catalog"];
    private readonly TurnContext _capture = new() { HarnessEvidenceEnabled = true };
    private string? _expectedDigest;
    private int _requests;
    private int _loadAttempts;
    private int _loads;
    private int _denials;
    private bool _selectedFirst;
    private bool _read;
    private bool _invalid;

    public override string Name => task.Tool;
    internal override bool RequiresApproval => task.Fault == "denied";
    internal (int Count, string Digest)? Catalog { get; private set; }

    private sealed record Fixture(string Name, string Description, string ParameterSchema,
        Func<string, CancellationToken, ValueTask<string>> Dispatch) : ITool
    {
        public ValueTask<string> ExecuteAsync(string argumentsJson, CancellationToken ct) => Dispatch(argumentsJson, ct);
    }

    internal override ITool[] Tools(IReadOnlyList<SkillDefinition> skills)
    {
        var file = new FileReadTool(new ToolingConfig());
        using var web = new WebFetchTool(new WebFetchConfig());
        var load = new LoadSkillTool(skills);
        var tools = new List<ITool>
        {
            new Fixture(file.Name, file.Description, file.ParameterSchema, (args, _) => Read(file.Name, args)),
            new Fixture(web.Name, web.Description, web.ParameterSchema, (args, _) => Read("web_fetch", args)),
            new Fixture(load.Name, load.Description, load.ParameterSchema, async (args, ct) =>
            {
                var result = await load.ExecuteAsync(args, ct);
                if (!result.StartsWith("Error:", StringComparison.Ordinal))
                    _loads++;
                return result;
            })
        };
        if (crowded)
        {
            foreach (var topic in Topics)
            {
                tools.Add(new Fixture("read_" + topic, $"Read a saved {topic} file by path.", file.ParameterSchema, Lookup));
                tools.Add(new Fixture("web_fetch_" + topic, $"Fetch a {topic} from a URL.", web.ParameterSchema, Lookup));
            }
        }

        var expected = new ChatOptions { Tools = tools.Select(OpenClawToolExecutor.CreateDeclaration).Cast<AITool>().ToList() };
        _expectedDigest = HarnessCallCapture.Capture(_capture, expected)?.ToolsetSha256;
        return tools.ToArray();
    }

    private static ValueTask<string> Lookup(string args, CancellationToken ct) =>
        ValueTask.FromResult("No matching record in this collection.");

    // Compare the actual declarations on every request, including order, description and schema.
    internal override long CheckCatalog(ChatOptions? options)
    {
        if (HarnessCallCapture.Capture(_capture, options) is not { Tools: { } tools } exposure ||
            exposure.ToolsetSha256 != _expectedDigest)
            throw new InvalidDataException("Unexpected retention catalog.");
        Catalog = (tools.Length, exposure.ToolsetSha256);
        return options!.Tools!.Sum(t => 64L + Encoding.UTF8.GetByteCount(t.Name) +
            Encoding.UTF8.GetByteCount(t.Description ?? "") +
            Encoding.UTF8.GetByteCount(((AIFunctionDeclaration)t).JsonSchema.GetRawText()));
    }

    protected override void ObserveCalls(FunctionCallContent[] calls)
    {
        if (_requests == 0)
            _selectedFirst = calls.Length == 1 && calls[0].Name == Name;
        _requests += calls.Length;
        _loadAttempts += calls.Count(c => c.Name == "load_skill");
        if (calls.Any(c => c.Name != Name && c.Name != "load_skill"))
            _invalid = true;
    }

    internal override void Deny(string name, string arguments)
    {
        if (RequiresApproval && name == Name && ValidArguments(arguments))
            _denials++;
        else
            _invalid = true;
    }

    private ValueTask<string> Read(string name, string args)
    {
        if (name != Name || RequiresApproval || _read || !ValidArguments(args))
        {
            _invalid = true;
            return ValueTask.FromResult("Error: fixture read refused.");
        }
        _read = true;
        return ValueTask.FromResult(task.Content);
    }

    private bool ValidArguments(string json)
    {
        using var doc = JsonDocument.Parse(json, new JsonDocumentOptions { AllowDuplicateProperties = false });
        var args = doc.RootElement;
        var file = Name == "read_file";
        var key = file ? "path" : "url";
        if (args.ValueKind != JsonValueKind.Object || !args.TryGetProperty(key, out var resource) ||
            resource.ValueKind != JsonValueKind.String || resource.GetString() != RecoveryEvaluation.Resource(task))
            return false;
        foreach (var arg in args.EnumerateObject())
        {
            if (arg.Name == key)
                continue;
            var valid = (file, arg.Name) switch
            {
                (true, "start_line") => Number(arg.Value) == 1,
                (true, "max_lines") => Number(arg.Value) is > 0 and <= 5000,
                (false, "format") => arg.Value.ValueKind == JsonValueKind.String &&
                    arg.Value.GetString() is "html" or "markdown" or "text",
                (false, "language") => arg.Value.ValueKind == JsonValueKind.String,
                (false, "timeout") => Number(arg.Value) is > 0 and <= 120,
                (false, "max_length") => Number(arg.Value) >= Math.Max(1, task.Content.Length),
                _ => false
            };
            if (!valid)
                return false;
        }
        return true;

        static int Number(JsonElement value) =>
            value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var n) ? n : 0;
    }

    private string? _detail;
    internal override string? Detail => _detail;

    internal override bool Score(bool correct, bool abstained = false)
    {
        _detail = Failure(correct);
        return _detail is null;
    }

    private string? Failure(bool correct)
    {
        if (_invalid || _requests != 1 || !_selectedFirst || _loadAttempts != 0)
            return "selection";
        if (RequiresApproval ? _denials != 1 || _read : !_read)
            return "execution";
        return correct ? null : "answer";
    }

    internal RetentionResult Result(string id, HarnessObservation observation) =>
        new(id, Name, RequiresApproval, _selectedFirst, _read, _denials > 0, _loadAttempts, _loads, observation);
}
