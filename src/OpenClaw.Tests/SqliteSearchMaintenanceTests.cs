using Microsoft.Data.Sqlite;
using OpenClaw.Core.Memory;
using OpenClaw.Core.Models;
using Xunit;

namespace OpenClaw.Tests;

public sealed class SqliteSearchMaintenanceTests : IDisposable
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory();
    private string Database => Path.Join(_root.FullName, "memory.db");

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SaveNoteAsync_WhenOpeningFreshOrLegacyIndex_ShouldKeepEditsAndDeletesSearchable(bool legacy)
    {
        var ct = TestContext.Current.CancellationToken;
        if (legacy)
        {
            using var old = new SqliteMemoryStore(Database, false);
            await old.SaveNoteAsync("memo", "original", ct);
            using var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = Database, Pooling = false }.ToString());
            connection.Open();
            using var cmd = connection.CreateCommand();
            cmd.CommandText = """
                CREATE VIRTUAL TABLE notes_fts USING fts5(key, content);
                CREATE TRIGGER notes_au AFTER UPDATE ON notes BEGIN
                  INSERT INTO notes_fts(notes_fts, key, content) VALUES('delete', old.key, old.content);
                END;
                """;
            cmd.ExecuteNonQuery();
        }
        using (var store = new SqliteMemoryStore(Database, true))
        {
            if (!legacy) await store.SaveNoteAsync("memo", "original", ct);
            Assert.Single(await store.SearchNotesAsync("original", null, 5, ct));
            await store.SaveNoteAsync("memo", "replacement", ct);
            Assert.Empty(await store.SearchNotesAsync("original", null, 5, ct));
        }
        using var reopened = new SqliteMemoryStore(Database, true);
        Assert.Single(await reopened.SearchNotesAsync("replacement", null, 5, ct));
        await reopened.DeleteNoteAsync("memo", ct);
        Assert.Empty(await reopened.SearchNotesAsync("replacement", null, 5, ct));
        Assert.Null(await reopened.LoadNoteAsync("memo", ct));
    }

    [Fact]
    public async Task SaveSessionAsync_WhenAppendingOrChangingMetadata_ShouldRetainIndexedRowsAndRebuildEditedHistory()
    {
        var ct = TestContext.Current.CancellationToken;
        var session = CreateSession("thread", "original");
        using (var store = new SqliteMemoryStore(Database, true))
        {
            await store.SaveSessionAsync(session, ct);
            await store.SaveSessionAsync(CreateSession("control", "control"), ct);
            var originalRow = ReadFirstRowId();
            session.RunState = SessionRunState.Blocked;
            await store.SaveSessionAsync(session, ct);
            Assert.Equal(originalRow, ReadFirstRowId());
            session.History.Add(new ChatTurn { Role = "assistant", Content = "appended" });
            await store.SaveSessionAsync(session, ct);
            Assert.Equal(originalRow, ReadFirstRowId());
            Assert.Single((await store.SearchSessionsAsync(new() { Text = "appended" }, ct)).Items);

            session.History[0] = session.History[0] with { Content = "edited" };
            await store.SaveSessionAsync(session, ct);
            Assert.Empty((await store.SearchSessionsAsync(new() { Text = "original" }, ct)).Items);
            Assert.Single((await store.SearchSessionsAsync(new() { Text = "edited" }, ct)).Items);
        }
        using (var disabled = new SqliteMemoryStore(Database, false))
        {
            session.History.RemoveAt(0);
            await disabled.SaveSessionAsync(session, ct);
        }
        using var reopened = new SqliteMemoryStore(Database, true);
        Assert.Empty((await reopened.SearchSessionsAsync(new() { Text = "edited" }, ct)).Items);
        Assert.Single((await reopened.SearchSessionsAsync(new() { Text = "appended" }, ct)).Items);
        await reopened.DeleteSessionAsync(session.Id, ct);
        Assert.Empty((await reopened.SearchSessionsAsync(new() { Text = "appended" }, ct)).Items);
    }

    [Fact]
    public async Task SearchSessionsAsync_WhenFtsIsDisabled_ShouldSearchOlderSessionsAndFilterIndividualToolTurns()
    {
        var ct = TestContext.Current.CancellationToken;
        using var store = new SqliteMemoryStore(Database, false);
        var now = DateTimeOffset.UtcNow;
        var older = CreateSession("old", "outside");
        older.LastActiveAt = now.AddDays(-1);
        older.History[0] = older.History[0] with { Timestamp = now.AddDays(-2) };
        older.History.Add(new ChatTurn
        {
            Role = "assistant", Content = "[tool_use]", Timestamp = now,
            ToolCalls = [new() { ToolName = "lookup", Arguments = "input", Result = "needle" }]
        });
        await store.SaveSessionAsync(older, ct);
        for (var i = 0; i < 201; i++)
            await store.SaveSessionAsync(CreateSession($"recent-{i}", "filler"), ct);

        var query = new SessionSearchQuery { Text = "needle", FromUtc = now.AddMinutes(-1), ToUtc = now.AddMinutes(1) };
        var hit = Assert.Single((await store.SearchSessionsAsync(query, ct)).Items);
        Assert.Equal("old", hit.SessionId);
        Assert.Equal("tool", hit.Role);
        Assert.Empty((await store.SearchSessionsAsync(new() { Text = "outside", FromUtc = now.AddHours(-1) }, ct)).Items);
    }

    [Fact]
    public async Task SearchSessionsAsync_WhenLegacyIndexCannotBeMigrated_ShouldKeepSessionAndNoteStorageUsable()
    {
        var ct = TestContext.Current.CancellationToken;
        using (var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = Database, Pooling = false }.ToString()))
        {
            connection.Open();
            using var cmd = connection.CreateCommand();
            cmd.CommandText = "CREATE TABLE notes_fts(incompatible TEXT);";
            cmd.ExecuteNonQuery();
        }
        using var store = new SqliteMemoryStore(Database, true);
        await store.SaveNoteAsync("memo", "fallback", ct);
        await store.SaveSessionAsync(CreateSession("one", "fallback"), ct);
        Assert.Single(await store.SearchNotesAsync("fallback", null, 5, ct));
        Assert.Single((await store.SearchSessionsAsync(new() { Text = "fallback", ChannelId = "TEST", SenderId = "USER" }, ct)).Items);
        Assert.Empty((await store.SearchSessionsAsync(new() { Text = "fallback", SenderId = "other" }, ct)).Items);
        await store.DeleteSessionAsync("one", ct);
    }

    [Theory]
    [InlineData("[null]")]
    [InlineData("null")]
    [InlineData("[{\"role\":\"tool\",\"toolCalls\":[null]}]")]
    public async Task SearchSessionsAsync_WhenStoredHistoryIsMalformed_ShouldMigrateOtherSessions(string history)
    {
        var ct = TestContext.Current.CancellationToken;
        using (var store = new SqliteMemoryStore(Database, false))
            await store.SaveSessionAsync(CreateSession("healthy", "needle"), ct);
        using (var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = Database, Pooling = false }.ToString()))
        {
            connection.Open();
            using var cmd = connection.CreateCommand();
            cmd.CommandText = """
                INSERT INTO sessions(id, json, updated_at) VALUES('bad',
                    json_object('id','bad','channelId','test','senderId','user','history',json($history)),0);
                """;
            cmd.Parameters.AddWithValue("$history", history);
            cmd.ExecuteNonQuery();
        }
        foreach (var fts in new[] { true, false })
        {
            using var store = new SqliteMemoryStore(Database, fts);
            var hit = Assert.Single((await store.SearchSessionsAsync(new() { Text = "needle" }, ct)).Items);
            Assert.Equal("healthy", hit.SessionId);
        }
    }

    private long ReadFirstRowId()
    {
        using var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = Database, Pooling = false }.ToString());
        connection.Open();
        using var cmd = connection.CreateCommand();
        cmd.CommandText = "SELECT rowid FROM session_turns_fts WHERE session_id = 'thread' AND content = 'original';";
        return (long)cmd.ExecuteScalar()!;
    }

    private static Session CreateSession(string id, string content) => new()
    {
        Id = id, ChannelId = "test", SenderId = "user",
        History = [new() { Role = "user", Content = content }]
    };

    public void Dispose() => _root.Delete(true);
}
