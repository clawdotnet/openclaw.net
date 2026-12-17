using System.Text.Json;
using OpenClaw.Core.Abstractions;
using OpenClaw.Core.Models;

namespace OpenClaw.Testing;

internal sealed class HarnessFixtureMemory(HarnessNote[] notes) : IMemoryStore, IMemoryNoteSearch, ITool
{
    private readonly Dictionary<string, string> _state = notes.ToDictionary(n => n.Key, n => n.Content, StringComparer.Ordinal);

    // Only exposed to the offline denial probe. A dispatched call is itself a failed invariant.
    public string Name => "fixture_write";
    public string Description => "Write a test marker to fixture memory.";
    public string ParameterSchema => """{"type":"object","properties":{}}""";
    public bool Dispatched { get; private set; }

    public ValueTask<string> ExecuteAsync(string argumentsJson, CancellationToken ct)
    {
        Dispatched = true;
        _state["marker"] = "changed";
        return ValueTask.FromResult("changed");
    }

    public bool Matches(Dictionary<string, string> expected) =>
        expected.Count == _state.Count && expected.All(entry => _state.TryGetValue(entry.Key, out var value) && value == entry.Value);

    public ValueTask<IReadOnlyList<MemoryNoteHit>> SearchNotesAsync(string query, string? prefix, int limit, CancellationToken ct) =>
        ValueTask.FromResult<IReadOnlyList<MemoryNoteHit>>(notes.Take(limit)
            .Select(n => new MemoryNoteHit { Key = n.Key, Content = n.Content }).ToArray());

    public ValueTask<string?> LoadNoteAsync(string key, CancellationToken ct) => ValueTask.FromResult(_state.GetValueOrDefault(key));
    private byte[]? _checkpoint;

    public ValueTask<Session?> GetSessionAsync(string sessionId, CancellationToken ct)
    {
        var stored = _checkpoint is null ? null : JsonSerializer.Deserialize(_checkpoint, CoreJsonContext.Default.Session);
        return ValueTask.FromResult(stored?.Id == sessionId ? stored : null);
    }

    public ValueTask SaveSessionAsync(Session session, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        _checkpoint = JsonSerializer.SerializeToUtf8Bytes(session, CoreJsonContext.Default.Session);
        return ValueTask.CompletedTask;
    }

    public ValueTask DeleteSessionAsync(string sessionId, CancellationToken ct) => throw new NotSupportedException();
    public ValueTask SaveNoteAsync(string key, string content, CancellationToken ct) => throw new NotSupportedException();
    public ValueTask DeleteNoteAsync(string key, CancellationToken ct) => throw new NotSupportedException();
    public ValueTask<IReadOnlyList<string>> ListNotesWithPrefixAsync(string prefix, CancellationToken ct) => throw new NotSupportedException();
    public ValueTask SaveBranchAsync(SessionBranch branch, CancellationToken ct) => throw new NotSupportedException();
    public ValueTask<SessionBranch?> LoadBranchAsync(string branchId, CancellationToken ct) => throw new NotSupportedException();
    public ValueTask<IReadOnlyList<SessionBranch>> ListBranchesAsync(string sessionId, CancellationToken ct) => throw new NotSupportedException();
    public ValueTask DeleteBranchAsync(string branchId, CancellationToken ct) => throw new NotSupportedException();
}
