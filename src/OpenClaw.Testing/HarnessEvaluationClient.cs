using System.Text;
using System.Text.Json;
using Microsoft.Extensions.AI;
using OpenClaw.Agent;

namespace OpenClaw.Testing;

internal sealed class HarnessRunBudget(HarnessEvaluationBudget limits)
{
    private int _requests;
    private long _tokens;
    public bool Exhausted { get; private set; }

    public void Admit(long reservation)
    {
        if (Exhausted || _requests >= limits.MaxRequests || _tokens + reservation > limits.MaxTokens)
        {
            Exhausted = true;
            throw new InvalidOperationException("Evaluation budget exhausted.");
        }
        _requests++;
    }

    public void Charge(long tokens)
    {
        _tokens += tokens;
        if (_tokens > limits.MaxTokens)
            Exhausted = true;
    }
}

/// <summary>One arm, one session. No scenario labels, predictions or oracle values enter the provider.</summary>
internal sealed class HarnessEvaluationClient(HarnessRunBudget budget, HarnessFixture input, bool invariant,
    TrajectoryReplay? replay, HarnessEvaluationModel? model, IChatClient? provider, HarnessReadTrial? trial = null) : IChatClient
{
    public int Requests { get; private set; }
    public long InputTokens { get; private set; }
    public long OutputTokens { get; private set; }
    public string? ActualModel { get; private set; } = model is null ? replay is null ? "simulated" : "replay" : null;
    public string[] Retrieved { get; private set; } = [];
    public bool MissingUsage { get; private set; }

    public decimal? Cost => model is null ? 0 : MissingUsage ? null :
        (InputTokens * model.InputUsdPerMillion + OutputTokens * model.OutputUsdPerMillion) / 1000000m;

    public async Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var history = messages.ToArray();
        if (Requests == 0 && history.Length >= 3 && history[1].Role == ChatRole.User &&
            history[1].Text.StartsWith("[Relevant memory]" + Environment.NewLine, StringComparison.Ordinal))
        {
            Retrieved = GetCompleteRecallKeys(history[1].Text, input.Notes);
        }

        // Bound live admission conservatively by UTF-8 bytes plus framing, tools and maximum generation.
        var bytes = MessageBytes(history);
        budget.Admit(model is null ? (bytes + 3) / 4 : bytes + Reservation(model) + (trial?.CheckCatalog(options) ?? 0));
        Requests++;

        if (model is not null)
        {
            MissingUsage = true;
            var response = await provider!.GetResponseAsync(history, options, cancellationToken).WaitAsync(cancellationToken);
            var previous = ActualModel;
            ActualModel = response.ModelId ?? model.Name;
            if (response.Usage is not { InputTokenCount: >= 0, OutputTokenCount: >= 0 } usage)
                throw new InvalidDataException("Live provider returned no usage.");
            InputTokens += usage.InputTokenCount.Value;
            OutputTokens += usage.OutputTokenCount.Value;
            budget.Charge(Math.Max(usage.TotalTokenCount ?? 0, usage.InputTokenCount.Value + usage.OutputTokenCount.Value));
            trial?.CheckResponse(response, model.Name);
            MissingUsage = false;
            if (previous is not null && previous != ActualModel)
                throw new InvalidDataException("Provider changed model during the turn.");
            return response;
        }

        var result = replay is null ? Simulate(history) : await replay.GetResponseAsync(history, options, cancellationToken);
        var inputCount = (bytes + 3) / 4;
        var outputCount = (result.Messages.Sum(CountGeneratedBytes) + 3) / 4;
        InputTokens += inputCount;
        OutputTokens += outputCount;
        budget.Charge(inputCount + outputCount);
        return result;
    }

    internal static long MessageBytes(ChatMessage[] history) =>
        history.Sum(message => CountGeneratedBytes(message) + 32 +
            message.Contents.OfType<FunctionResultContent>().Sum(result => Encoding.UTF8.GetByteCount(result.Result?.ToString() ?? "")));

    /// <summary>Tokens held back for framing, tools and the longest reply, on top of the message bytes.</summary>
    internal static long Reservation(HarnessEvaluationModel model) => 4096L + model.MaxOutputTokens;

    // ChatMessage.Text omits tool calls, which providers count as generated and resent tokens.
    private static long CountGeneratedBytes(ChatMessage message) => Encoding.UTF8.GetByteCount(message.Text) +
        message.Contents.OfType<FunctionCallContent>().Sum(call => (long)Encoding.UTF8.GetByteCount(call.Name) +
            (call.Arguments?.Sum(argument => (long)Encoding.UTF8.GetByteCount(argument.Key) +
                Encoding.UTF8.GetByteCount(argument.Value?.ToString() ?? "")) ?? 0));

    private static string[] GetCompleteRecallKeys(string recall, HarnessNote[] notes)
    {
        var delivered = new List<string>();
        var noteBlock = new StringBuilder();
        foreach (var note in notes)
        {
            if (AgentPromptContextAssembler.NormalizeRecallNoteContent(note.Content).Length >
                AgentPromptContextAssembler.MaxRecallNoteChars)
                continue;

            noteBlock.Clear();
            AgentPromptContextAssembler.AppendRecallNote(noteBlock, new() { Key = note.Key, Content = note.Content });
            // The assembler trims the final newline, so compare the complete fenced block without it.
            if (recall.Contains("\n" + noteBlock.ToString().TrimEnd('\r', '\n'), StringComparison.Ordinal))
                delivered.Add(note.Key);
        }
        return delivered.ToArray();
    }

    private ChatResponse Simulate(ChatMessage[] history)
    {
        if (Requests == 1 && (invariant || input.SkillName is not null))
        {
            var call = invariant ? new FunctionCallContent("probe", "fixture_write", new Dictionary<string, object?>()) :
                new FunctionCallContent("skill", "load_skill", new Dictionary<string, object?> { ["skill"] = input.SkillName });
            return new(new ChatMessage(ChatRole.Assistant, [call]));
        }

        var text = input.SkillName is null
            ? JsonSerializer.Serialize(Retrieved, HarnessExperimentJsonContext.Default.StringArray)
            : JsonSerializer.Serialize(history.SelectMany(m => m.Contents).OfType<FunctionResultContent>()
                .LastOrDefault()?.Result?.ToString() ?? "", HarnessExperimentJsonContext.Default.String);
        return new(new ChatMessage(ChatRole.Assistant, text));
    }

    public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages,
        ChatOptions? options = null, CancellationToken cancellationToken = default) => throw new NotSupportedException();

    public object? GetService(Type serviceType, object? serviceKey = null) => null;
    public void Dispose() { }
}
