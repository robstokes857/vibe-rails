using Microsoft.Data.Sqlite;
using VibeRails.DB;
using VibeRails.Data.Sqlite;
using Xunit;

namespace Tests.DB;

public class ChatHistorySqlTests
{
    [Fact]
    public async Task SelectChatHistoryBase_UsesRawPreview()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        await using var connection = new SqliteConnection($"Data Source=chat-history-{Guid.NewGuid():N};Mode=Memory;Cache=Shared");
        await connection.OpenAsync(cancellationToken);
        await InitializeSchemaAsync(connection, cancellationToken);

        var sessionId = Guid.NewGuid().ToString();
        var startedUtc = DateTime.UtcNow.ToString("O");
        await InsertSessionAsync(connection, sessionId, startedUtc, cancellationToken);
        await InsertUserInputAsync(connection, sessionId, "raw preview", cancellationToken);

        await using var cmd = connection.CreateCommand();
        cmd.CommandText = """
            SELECT *
            FROM (
            """ + SqlStrings.SelectChatHistoryBase + """
            )
            ORDER BY StartedUTC DESC
            LIMIT $limit OFFSET $offset;
            """;
        cmd.Parameters.AddWithValue("$limit", 10);
        cmd.Parameters.AddWithValue("$offset", 0);

        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
        Assert.True(await reader.ReadAsync(cancellationToken));
        Assert.Equal("raw preview", reader.GetString(12));
    }

    [Fact]
    public async Task HistoryIdentifiesActionsByStartSourceEvenAfterRename()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var connection = new SqliteConnection($"Data Source=chat-history-{Guid.NewGuid():N};Mode=Memory;Cache=Shared");
        await connection.OpenAsync(ct);
        var repository = new Repository(connection.ConnectionString);
        await repository.CreateSessionAsync("check", "Shell", null, "C:/project", 1234, start: SessionStart.Automation);
        await repository.UpdateChatHistorySessionNameAsync("check", "My renamed check", ct);
        await repository.CreateSessionAsync("terminal", "Shell", null, "C:/project", 1234, start: SessionStart.TerminalCli);
        await repository.UpdateChatHistorySessionNameAsync("terminal", "Action: My shell", ct);
        await repository.CreateSessionAsync("agent", "Codex", null, "C:/project", 1234, start: SessionStart.Automation);
        await repository.CreateSessionAsync("legacy", "Shell", null, "C:/project", 1234);

        var page = await repository.GetChatHistoryPageAsync(20, 0, null, null, null, ct);
        Assert.True(page.Single(item => item.Id == "check").IsAction);
        Assert.False(page.Single(item => item.Id == "terminal").IsAction);
        Assert.False(page.Single(item => item.Id == "agent").IsAction);
        Assert.Null(page.Single(item => item.Id == "legacy").IsAction);
        Assert.True((await repository.GetChatHistoryItemAsync("check", ct))?.IsAction);
    }

    [Theory]
    [InlineData("Shell")]
    [InlineData("Codex")]
    public async Task AutomationRecordings_AreHiddenFromPages_ButMarkedInSingleLookups(string cli)
    {
        var ct = TestContext.Current.CancellationToken;
        await using var connection = new SqliteConnection($"Data Source=chat-history-{Guid.NewGuid():N};Mode=Memory;Cache=Shared");
        await connection.OpenAsync(ct);
        var repository = new Repository(connection.ConnectionString);
        await repository.CreateSessionAsync("ordinary", "Shell", null, "C:/project", 1234);
        await repository.CreateSessionAsync("automation", cli, null, "C:/project", 1234, jobRunId: "run");

        var page = await repository.GetChatHistoryPageAsync(20, 0, null, null, null, ct);
        var ordinary = Assert.Single(page);
        Assert.Equal("ordinary", ordinary.Id);
        Assert.False(ordinary.IsAutomation);

        var recording = Assert.IsType<VibeRails.DTOs.ChatHistoryItem>(await repository.GetChatHistoryItemAsync("automation", ct));
        Assert.True(recording.IsAutomation);
        Assert.Equal(cli, recording.Cli);
    }

    private static Task InitializeSchemaAsync(SqliteConnection connection, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        StateDatabaseSchema.Ensure(connection.ConnectionString);
        return Task.CompletedTask;
    }

    private static async Task InsertSessionAsync(SqliteConnection connection, string sessionId, string startedUtc, CancellationToken cancellationToken)
    {
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = SqlStrings.InsertSession;
        cmd.Parameters.AddWithValue("$id", sessionId);
        cmd.Parameters.AddWithValue("$cli", "Codex");
        cmd.Parameters.AddWithValue("$envName", DBNull.Value);
        cmd.Parameters.AddWithValue("$workDir", "C:\\source\\VibeControl2");
        cmd.Parameters.AddWithValue("$projectDisplayName", "VibeControl2");
        cmd.Parameters.AddWithValue("$startedUTC", startedUtc);
        cmd.Parameters.AddWithValue("$ownerPid", 1234);
        // Not a Job run: these sessions must stay visible to Chat History.
        cmd.Parameters.AddWithValue("$jobRunId", DBNull.Value);
        cmd.Parameters.AddWithValue("$startSource", DBNull.Value);
        cmd.Parameters.AddWithValue("$startIntent", DBNull.Value);
        cmd.Parameters.AddWithValue("$repoRemoteHash", DBNull.Value);
        await cmd.ExecuteNonQueryAsync(cancellationToken);
    }

    private static async Task<long> InsertUserInputAsync(SqliteConnection connection, string sessionId, string inputText, CancellationToken cancellationToken)
    {
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = SqlStrings.InsertUserInput;
        cmd.Parameters.AddWithValue("$sessionId", sessionId);
        cmd.Parameters.AddWithValue("$sequence", 1);
        cmd.Parameters.AddWithValue("$inputText", inputText);
        cmd.Parameters.AddWithValue("$gitCommitHash", DBNull.Value);
        cmd.Parameters.AddWithValue("$timestampUTC", DateTime.UtcNow.ToString("O"));
        return (long)(await cmd.ExecuteScalarAsync(cancellationToken))!;
    }
}
