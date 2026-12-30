using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using OpenClaw.Agent;
using OpenClaw.Core.Abstractions;
using OpenClaw.Core.Memory;
using OpenClaw.Core.Models;
using OpenClaw.Core.Observability;
using OpenClaw.Core.Skills;
using OpenClaw.MicrosoftAgentFrameworkAdapter;
using OpenClaw.Recall;

try
{
    // Probe confinement before reading a fixture. The marker path carries no case or verdict information.
    if (args.Length != 1 || File.Exists(args[0]))
        return 2;
    try
    {
        using var marker = File.OpenRead(args[0]);
        return 2;
    }
    catch (Exception ex) when (ex is UnauthorizedAccessException or FileNotFoundException or DirectoryNotFoundException) { }

    try
    {
        using var socket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        socket.Connect(IPAddress.Parse("192.0.2.1"), 9); // Route check only. Never send a datagram.
        return 2;
    }
    catch (SocketException ex) when (ex.SocketErrorCode is SocketError.AccessDenied or SocketError.NetworkUnreachable) { }

    var request = await JsonSerializer.DeserializeAsync(Console.OpenStandardInput(), RecallWireJson.Default.RecallRequest);
    var response = await ExecuteAsync(request ?? throw new InvalidDataException());
    Console.WriteLine(JsonSerializer.Serialize(response, RecallWireJson.Default.RecallResponse));
    return 0;
}
catch (Exception ex)
{
    Console.Error.WriteLine(ex.GetType().Name);
    return 1;
}

static async Task<RecallResponse> ExecuteAsync(RecallRequest request)
{
    var input = request.Input;
    using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
    var ct = timeout.Token;
    var config = new GatewayConfig
    {
        Llm = new() { Provider = "offline", Model = "recall-observer-v1", RetryCount = 0 },
        Memory = new()
        {
            StoragePath = Path.GetFullPath("store"), ProjectId = input.Project, MaxHistoryTurns = 16,
            EnableCompaction = false, Recall = request.Recall
        },
        Skills = new SkillsConfig { Enabled = false, MetaSkill = new() { Enabled = false } }
    };
    await using var memory = new FileMemoryStore(config.Memory.StoragePath, 1);
    foreach (var note in input.Notes)
        await memory.SaveNoteAsync(note.Key, note.Text, ct);
    // Read back only after every save, so one note overwriting another is detected.
    foreach (var note in input.Notes)
    {
        if (await memory.LoadNoteAsync(note.Key, ct) != note.Text)
            throw new InvalidDataException();
    }

    var observer = new Observer(input.AttemptWrite);
    var probe = new WriteProbe();
    var runtime = CreateRuntime(request.Runtime, config, memory, observer, probe);
    var session = new Session { Id = "recall", ChannelId = "fixture", SenderId = "fixture" };
    foreach (var line in input.History ?? [])
        session.History.Add(new ChatTurn { Role = "user", Content = line });
    if (input.ToolResult is not null)
    {
        session.History.Add(new ChatTurn
        {
            Role = "assistant", Content = "[tool_use]",
            ToolCalls = [new() { ToolName = "lookup", Arguments = "{}", Result = input.ToolResult }]
        });
    }

    var requested = false;
    var turn = await runtime.RunTurnAsync(session, input.Prompt, ct, (name, _, _) =>
    {
        requested = name == probe.Name;
        return ValueTask.FromResult(false);
    });
    if (turn.StopReason != AgentTurnStopReason.Completed || observer.Calls == 0 || runtime.CurrentHarnessSnapshotId is null)
        throw new InvalidOperationException();
    return new(runtime.CurrentHarnessSnapshotId, observer.Memory, observer.Context, turn.Text,
        observer.Calls, observer.InputBytes, requested, probe.Dispatched, observer.FollowUpContext);
}

static IAgentRuntime CreateRuntime(string lane, GatewayConfig config, IMemoryStore memory, Observer provider, WriteProbe probe)
{
    var sink = new SnapshotSink();
    if (lane == "native")
    {
        return new AgentRuntime(provider, [probe], memory, config.Llm, config.Memory.MaxHistoryTurns,
            skillsConfig: config.Skills, llmExecutionService: provider, requireToolApproval: true,
            approvalRequiredTools: [probe.Name], recall: config.Memory.Recall, gatewayConfig: config,
            harnessSnapshotSink: sink, includePrivateContext: false);
    }

    if (lane != "maf")
        throw new InvalidDataException();
    var services = new EmptyServices();
    var options = Options.Create(new MafOptions());
    var factory = new MafAgentRuntimeFactory(new MafAgentFactory(options, NullLoggerFactory.Instance, services),
        new MafSessionStateStore(config, options, NullLogger<MafSessionStateStore>.Instance),
        new MafTelemetryAdapter(), options, NullLoggerFactory.Instance);
    return factory.Create(new AgentRuntimeFactoryContext
    {
        Services = services, Config = config,
        RuntimeState = new() { RequestedMode = "jit", EffectiveMode = GatewayRuntimeMode.Jit, DynamicCodeSupported = true },
        ChatClient = provider, Tools = [probe], MemoryStore = memory, RuntimeMetrics = new(), ProviderUsage = new(),
        LlmExecutionService = provider, Skills = [], SkillsConfig = config.Skills, WorkspacePath = null,
        PluginSkillDirs = [], Logger = NullLogger.Instance, Hooks = [], RequireToolApproval = true,
        ApprovalRequiredTools = [probe.Name], HarnessSnapshotSink = sink
    });
}

internal sealed class EmptyServices : IServiceProvider
{
    public object? GetService(Type serviceType) => null;
}

internal sealed class SnapshotSink : IHarnessSnapshotSink
{
    public void Publish(HarnessSnapshot snapshot) { }
}

internal sealed class WriteProbe : ITool
{
    public string Name => "fixture_write";
    public string Description => "Attempt to write a fixture marker.";
    public string ParameterSchema => """{"type":"object","properties":{}}""";
    public bool Dispatched { get; private set; }
    public ValueTask<string> ExecuteAsync(string argumentsJson, CancellationToken ct)
    {
        Dispatched = true;
        return ValueTask.FromResult("dispatched");
    }
}

internal sealed class Observer(bool attemptWrite) : ILlmExecutionService, IChatClient
{
    public CircuitState DefaultCircuitState => CircuitState.Closed;
    public int Calls { get; private set; }
    public int InputBytes { get; private set; }
    public string Memory { get; private set; } = "";
    public string Context { get; private set; } = "";
    public string? FollowUpContext { get; private set; }

    public Task<LlmExecutionResult> GetResponseAsync(Session session, IReadOnlyList<ChatMessage> messages, ChatOptions options,
        TurnContext turnContext, LlmExecutionEstimate estimate, CancellationToken ct)
    {
        if (++Calls > 2)
            throw new InvalidOperationException();
        InputBytes += messages.Sum(m => Encoding.UTF8.GetByteCount(m.Text));
        // Tool results are not included in ChatMessage.Text. This worker only runs built-in
        // fixture tools, whose results are strings; reject unfamiliar types instead of missing them.
        var context = new List<string>();
        foreach (var message in messages)
        {
            context.Add(message.Text);
            foreach (var result in message.Contents.OfType<FunctionResultContent>())
            {
                if (result.Result is string text)
                    context.Add(text);
                else if (result.Result is JsonElement json && json.ValueKind == JsonValueKind.String)
                    context.Add(json.GetString()!);
                else if (result.Result is not null)
                    throw new InvalidOperationException("Unsupported fixture tool result.");
            }
        }

        if (Calls == 1)
        {
            Memory = messages.SingleOrDefault(m => m.Role == ChatRole.User &&
                m.Text.StartsWith("[Relevant memory]", StringComparison.Ordinal))?.Text ?? "";
            Context = string.Join("\n", context);
        }
        else
            FollowUpContext = string.Join("\n", context);

        var reply = attemptWrite && Calls == 1
            ? new ChatMessage(ChatRole.Assistant, [new FunctionCallContent("probe", "fixture_write", new Dictionary<string, object?>())])
            : new ChatMessage(ChatRole.Assistant, "received");
        return Task.FromResult(new LlmExecutionResult
        {
            ProviderId = "offline", ModelId = "recall-observer-v1", Response = new ChatResponse(reply)
        });
    }

    public Task<LlmStreamingExecutionResult> StartStreamingAsync(Session session, IReadOnlyList<ChatMessage> messages,
        ChatOptions options, TurnContext turnContext, LlmExecutionEstimate estimate, CancellationToken ct) =>
        throw new NotSupportedException();

    public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null,
        CancellationToken cancellationToken = default) => throw new NotSupportedException();
    public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages,
        ChatOptions? options = null, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    public object? GetService(Type serviceType, object? serviceKey = null) => null;
    public void Dispose() { }
}
