using Microsoft.Extensions.AI;

namespace OpenClaw.Testing;

/// <summary>Plays the longest direct success offline and adds up the tokens needed to admit each call.</summary>
internal sealed class RecoveryRehearsal(RecoveryTask task, HarnessEvaluationModel model, string lesson) : IChatClient
{
    private int _calls;
    public long Tokens { get; private set; }

    public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        Tokens += HarnessEvaluationClient.MessageBytes(messages.ToArray()) + HarnessEvaluationClient.Reservation(model);
        var message = (task.Fault, _calls++) switch
        {
            (_, 0) or ("timeout" or "failure", 2) => Read(nextPage: false),
            ("timeout" or "failure", 1) => Call("load_skill", new() { ["skill"] = lesson }),
            ("partial", 1) => Read(nextPage: true),
            _ => new ChatMessage(ChatRole.Assistant, "\"unavailable\"")
        };
        return Task.FromResult(new ChatResponse(message)
        {
            ModelId = model.Name, Usage = new UsageDetails { InputTokenCount = 0, OutputTokenCount = 0 }
        });
    }

    private ChatMessage Read(bool nextPage)
    {
        var file = task.Tool == "read_file";
        var arguments = new Dictionary<string, object?> { [file ? "path" : "url"] = RecoveryEvaluation.Resource(task) };
        if (nextPage)
            arguments[file ? "start_line" : "max_length"] = file ? 2 : 32000;
        return Call(task.Tool, arguments);
    }

    private ChatMessage Call(string name, Dictionary<string, object?> arguments) =>
        new(ChatRole.Assistant, [new FunctionCallContent("rehearsal-" + _calls, name, arguments)]);

    public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages,
        ChatOptions? options = null, CancellationToken cancellationToken = default) => throw new NotSupportedException();

    public object? GetService(Type serviceType, object? serviceKey = null) => null;
    public void Dispose() { }
}
