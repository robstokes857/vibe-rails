using System.Text.Json;
using Microsoft.Data.Sqlite;
using VibeRails.DB;
using VibeRails.DTOs;
using Xunit;

namespace Tests.DB;

/// <summary>
/// Where each session started (VIBE-51): written once with the session row, and carried in the
/// backup from envelope schema 3 as a top-level "start" straight after "session".
/// </summary>
public sealed partial class SessionDataExportRepositoryTests
{
    public static TheoryData<string?, string?> Starts() => new()
    {
        { "board", "work" }, { "board", "chat" }, { "board", "code_review" }, { "board", "manager" }, { "board", "worker" },
        { "terminal_launch", null }, { "terminal_cli", null }, { "automation", null }, { "command_line", null }, { null, null }
    };

    [Theory]
    [MemberData(nameof(Starts))]
    public async Task TheStartIsStoredWithTheRowAndWrittenAsATopLevelSectionAfterTheSession(string? source, string? intent)
    {
        var repository = new Repository(_connectionString);
        var sessionId = Guid.NewGuid().ToString("D");
        var start = source is null ? null : SessionStart.Parse(source, intent);
        Assert.Equal(source is null, start is null);
        await repository.CreateSessionAsync(sessionId, "codex", null, _root, Environment.ProcessId, start: start);
        Assert.Equal((source, intent), await StoredStartAsync(sessionId));
        await repository.CompleteSessionAsync(sessionId, 0);

        await using var output = new MemoryStream();
        var descriptor = await repository.WriteSessionExportAsync(sessionId, output, TestContext.Current.CancellationToken);

        Assert.Equal(SessionEnvelopeSchema.Current, descriptor!.SchemaVersion);
        Assert.Equal(3, SessionEnvelopeSchema.Current);
        using var document = JsonDocument.Parse(output.ToArray());
        var root = document.RootElement;
        Assert.Equal(3, root.GetProperty("schemaVersion").GetInt32());
        var names = root.EnumerateObject().Select(property => property.Name).ToList();
        Assert.Equal(names.IndexOf("session") + 1, names.IndexOf("start"));
        var written = root.GetProperty("start");
        Assert.Equal(["source", "intent"], written.EnumerateObject().Select(property => property.Name));
        Assert.Equal(source, written.GetProperty("source").GetString());
        Assert.Equal(intent, written.GetProperty("intent").GetString());
        // Not inside "session": viberails.ai's shared replay copies that section whole.
        Assert.False(root.GetProperty("session").TryGetProperty("start", out _));
    }

    [Fact]
    public async Task AStoredValueThatIsNotAFixedValueIsWrittenAsNotRecorded()
    {
        var repository = new Repository(_connectionString);
        var sessionId = Guid.NewGuid().ToString("D");
        await repository.CreateSessionAsync(sessionId, "codex", null, _root, Environment.ProcessId, start: SessionStart.Automation);
        await using (var connection = new SqliteConnection(_connectionString))
        {
            await connection.OpenAsync(TestContext.Current.CancellationToken);
            await using var command = connection.CreateCommand();
            command.CommandText = "UPDATE Sessions SET StartSource='Board', StartIntent='work' WHERE Id=$id";
            command.Parameters.AddWithValue("$id", sessionId);
            await command.ExecuteNonQueryAsync(TestContext.Current.CancellationToken);
        }
        await repository.CompleteSessionAsync(sessionId, 0);

        await using var output = new MemoryStream();
        await repository.WriteSessionExportAsync(sessionId, output, TestContext.Current.CancellationToken);
        using var document = JsonDocument.Parse(output.ToArray());
        var written = document.RootElement.GetProperty("start");
        Assert.Equal(JsonValueKind.Null, written.GetProperty("source").ValueKind);
        Assert.Equal(JsonValueKind.Null, written.GetProperty("intent").ValueKind);
    }

    private async Task<(string? Source, string? Intent)> StoredStartAsync(string sessionId)
    {
        await using var connection = new SqliteConnection(_connectionString);
        await connection.OpenAsync(TestContext.Current.CancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT StartSource, StartIntent FROM Sessions WHERE Id=$id";
        command.Parameters.AddWithValue("$id", sessionId);
        await using var reader = await command.ExecuteReaderAsync(TestContext.Current.CancellationToken);
        Assert.True(await reader.ReadAsync(TestContext.Current.CancellationToken));
        return (reader.IsDBNull(0) ? null : reader.GetString(0), reader.IsDBNull(1) ? null : reader.GetString(1));
    }
}
