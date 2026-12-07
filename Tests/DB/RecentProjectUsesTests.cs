using Microsoft.Data.Sqlite;
using VibeRails.DB;
using Xunit;

namespace Tests.DB;

/// <summary>
/// VB-0JWK0-467: "recent projects" is read from what state.db already records, the project
/// cache every launch refreshes and the newest sessions. Nothing is written and no schema changes.
/// </summary>
public sealed class RecentProjectUsesTests
{
    private const string Older = "2026-11-01T08:00:00.0000000Z";
    private const string Newer = "2026-12-01T08:00:00.0000000Z";
    private const string Newest = "2026-12-05T08:00:00.0000000Z";

    [Fact]
    public async Task ReturnsEachRootOnceAtItsNewestUseNewestFirst()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var connection = await OpenAsync(ct);
        var repository = new Repository(connection.ConnectionString);

        // Opened in the dashboard: its cache rows carry the time of the last launch.
        await CacheAsync(connection, "C:/work/alpha", "IsGitRepo", "True", Older, ct);
        await CacheAsync(connection, "C:/work/alpha", "GitRootPath", "C:/work/alpha", Newer, ct);
        // Launched from a subfolder: the repository root is what gets listed.
        await CacheAsync(connection, "C:/work/beta/src", "GitRootPath", "C:/work/beta", Older, ct);
        await SessionAsync(connection, "s1", "C:/work/beta/src", Newest, ct);
        // A folder without Git, known only from a session.
        await SessionAsync(connection, "s2", "C:/notes", Older, ct);
        await SessionAsync(connection, "s3", "", Newest, ct);

        var uses = await repository.GetRecentProjectUsesAsync(ct);

        Assert.Equal(new[] { "C:/work/beta", "C:/work/alpha", "C:/notes" }, uses.Select(use => use.Path).ToArray());
        Assert.Equal(DateTime.Parse(Newest, null, System.Globalization.DateTimeStyles.RoundtripKind), uses[0].LastUsedUtc);
        Assert.All(uses, use => Assert.Equal(DateTimeKind.Utc, use.LastUsedUtc.Kind));
    }

    [Fact]
    public async Task ATimestampItCannotReadSortsLastInsteadOfFailing()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var connection = await OpenAsync(ct);
        var repository = new Repository(connection.ConnectionString);
        await CacheAsync(connection, "C:/odd", "IsGitRepo", "False", "not a time", ct);
        await CacheAsync(connection, "C:/fine", "IsGitRepo", "False", Older, ct);

        var uses = await repository.GetRecentProjectUsesAsync(ct);

        Assert.Equal(new[] { "C:/fine", "C:/odd" }, uses.Select(use => use.Path).ToArray());
        Assert.Equal(DateTime.MinValue, uses[1].LastUsedUtc);
    }

    [Fact]
    public async Task AnEmptyHistoryIsAnEmptyList()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var connection = await OpenAsync(ct);

        Assert.Empty(await new Repository(connection.ConnectionString).GetRecentProjectUsesAsync(ct));
    }

    private static async Task<SqliteConnection> OpenAsync(CancellationToken ct)
    {
        // The open connection keeps the shared in-memory database alive for the repository.
        var connection = new SqliteConnection($"Data Source=recent-projects-{Guid.NewGuid():N};Mode=Memory;Cache=Shared");
        await connection.OpenAsync(ct);
        VibeRails.Data.Sqlite.StateDatabaseSchema.Ensure(connection.ConnectionString);
        return connection;
    }

    private static async Task CacheAsync(
        SqliteConnection connection, string projectPath, string key, string value, string updatedUtc, CancellationToken ct)
    {
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = "INSERT INTO ProjectCache (ProjectPath, Key, Value, UpdatedUTC) VALUES ($path, $key, $value, $updated);";
        cmd.Parameters.AddWithValue("$path", projectPath);
        cmd.Parameters.AddWithValue("$key", key);
        cmd.Parameters.AddWithValue("$value", value);
        cmd.Parameters.AddWithValue("$updated", updatedUtc);
        await cmd.ExecuteNonQueryAsync(ct);
    }

    private static async Task SessionAsync(
        SqliteConnection connection, string id, string workingDirectory, string startedUtc, CancellationToken ct)
    {
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = "INSERT INTO Sessions (Id, Cli, WorkingDirectory, StartedUTC) VALUES ($id, 'Shell', $directory, $started);";
        cmd.Parameters.AddWithValue("$id", id);
        cmd.Parameters.AddWithValue("$directory", workingDirectory);
        cmd.Parameters.AddWithValue("$started", startedUtc);
        await cmd.ExecuteNonQueryAsync(ct);
    }
}
