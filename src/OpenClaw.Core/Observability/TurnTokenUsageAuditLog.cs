using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Logging;
using OpenClaw.Core.Abstractions;
using OpenClaw.Core.Models;

namespace OpenClaw.Core.Observability;

/// <summary>
/// Thread-safe, append-only JSON-lines writer for per-turn token usage. Advertised tool lists go to a separate file,
/// once per distinct list and process, so that usage records stay small.
/// </summary>
public sealed class TurnTokenUsageAuditLog : ITurnTokenUsageObserver, IDisposable
{
    internal const string ToolsetFileName = "harness-toolsets.jsonl";
    private const int DefaultAuditQueueCapacity = 4096;
    private const int MaxKnownToolsets = 1024;
    private readonly ConcurrentDictionary<string, bool> _knownToolsets = new(StringComparer.Ordinal);
    private readonly string? _filePath;
    private readonly ILogger<TurnTokenUsageAuditLog>? _logger;
    private readonly BlockingCollection<(string Line, string? Toolset)>? _lineQueue;
    private readonly Task? _writerTask;
    private int _disposed;

    public TurnTokenUsageAuditLog(
        string? filePath,
        ILogger<TurnTokenUsageAuditLog>? logger = null,
        int auditQueueCapacity = DefaultAuditQueueCapacity)
    {
        _logger = logger;
        if (string.IsNullOrWhiteSpace(filePath))
            return;

        try
        {
            var fullPath = Path.GetFullPath(filePath);
            var directory = Path.GetDirectoryName(fullPath);
            if (!string.IsNullOrWhiteSpace(directory))
                Directory.CreateDirectory(directory);
            _filePath = fullPath;

            _lineQueue = new BlockingCollection<(string, string?)>(
                new ConcurrentQueue<(string, string?)>(),
                Math.Max(1, auditQueueCapacity));
            _writerTask = Task.Factory.StartNew(
                () => WriteLoop(fullPath, _lineQueue),
                CancellationToken.None,
                TaskCreationOptions.LongRunning,
                TaskScheduler.Default);
        }
        catch (Exception ex)
        {
            _logger?.LogWarning(ex, "Failed to initialize turn token usage audit path for {Path}; file logging will be disabled", filePath);
            _filePath = null;
        }
    }

    public void RecordTurn(TurnTokenUsageRecord record)
    {
        if (Volatile.Read(ref _disposed) != 0)
            return;

        var filePath = _filePath;
        var lineQueue = _lineQueue;
        if (string.IsNullOrWhiteSpace(filePath) || lineQueue is null)
            return;

        try
        {
            if (record.HarnessExposure is { Tools: { } tools } exposure)
            {
                if (_knownToolsets.Count >= MaxKnownToolsets)
                    _knownToolsets.Clear();
                if (_knownToolsets.TryAdd(exposure.ToolsetSha256, true))
                {
                    lineQueue.Add((JsonSerializer.Serialize(new HarnessToolset(exposure.ToolsetSha256, tools),
                        TurnTokenUsageJsonContext.Default.HarnessToolset), exposure.ToolsetSha256));
                }
                record = record with { HarnessExposure = exposure with { Tools = null } };
            }

            var json = JsonSerializer.Serialize(record, TurnTokenUsageJsonContext.Default.TurnTokenUsageRecord);
            if (!lineQueue.TryAdd((json, null)))
                lineQueue.Add((json, null));
        }
        catch (Exception ex)
        {
            _logger?.LogWarning(ex, "Failed to append turn token usage entry to {Path}", filePath);
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;

        if (_lineQueue is null)
            return;

        try
        {
            _lineQueue.CompleteAdding();
            _writerTask?.GetAwaiter().GetResult();
        }
        catch (Exception ex)
        {
            _logger?.LogWarning(ex, "Failed to flush turn token usage audit log during disposal");
        }
        finally
        {
            _lineQueue.Dispose();
        }
    }

    private void WriteLoop(string filePath, BlockingCollection<(string Line, string? Toolset)> queue)
    {
        using var stream = new FileStream(
            filePath,
            FileMode.Append,
            FileAccess.Write,
            FileShare.Read,
            bufferSize: 4096,
            FileOptions.None);
        using var writer = new StreamWriter(stream);
        var toolsetPath = Path.Join(Path.GetDirectoryName(filePath), ToolsetFileName);

        foreach (var (line, toolset) in queue.GetConsumingEnumerable())
        {
            try
            {
                if (toolset is null)
                    writer.WriteLine(line);
                else
                    File.AppendAllText(toolsetPath, line + "\n");
            }
            catch (Exception ex)
            {
                // Write the list again the next time it is used.
                if (toolset is not null)
                    _knownToolsets.TryRemove(toolset, out _);
                _logger?.LogWarning(ex, "Failed to append turn token usage entry to {Path}", filePath);
            }
        }

        writer.Flush();
    }
}

public sealed class CompositeTurnTokenUsageObserver : ITurnTokenUsageObserver
{
    private readonly IReadOnlyList<ITurnTokenUsageObserver> _observers;
    private readonly ILogger<CompositeTurnTokenUsageObserver>? _logger;

    public CompositeTurnTokenUsageObserver(
        IReadOnlyList<ITurnTokenUsageObserver> observers,
        ILogger<CompositeTurnTokenUsageObserver>? logger = null)
    {
        _observers = observers;
        _logger = logger;
    }

    public void RecordTurn(TurnTokenUsageRecord record)
    {
        foreach (var observer in _observers)
        {
            try
            {
                observer.RecordTurn(record);
            }
            catch (Exception ex)
            {
                _logger?.LogWarning(
                    ex,
                    "Turn token usage observer {ObserverType} failed while recording session {SessionId}",
                    observer.GetType().FullName,
                    record.SessionId);
            }
        }
    }
}

[JsonSerializable(typeof(TurnTokenUsageRecord))]
[JsonSerializable(typeof(HarnessToolset))]
internal sealed partial class TurnTokenUsageJsonContext : JsonSerializerContext;
