using System.Text.Json;
using Microsoft.Data.Sqlite;
using TokenSaver;
using VibeRails.Data.Sqlite;
using VibeRails.DB;
using VibeRails.Services.Decoys;

namespace Tests.Services.Decoys;

/// <summary>Shared fixtures for the decoy credential tests (VIBE-399).</summary>
internal static class DecoyTestSupport
{
    internal static string RepositoryRoot()
    {
        for (var directory = new DirectoryInfo(AppContext.BaseDirectory); directory is not null; directory = directory.Parent)
        {
            if (File.Exists(Path.Combine(directory.FullName, "VibeRails.slnx")))
                return directory.FullName;
        }
        throw new InvalidOperationException("VibeRails.slnx was not found above the test output directory.");
    }

    internal static string ConnectionString(string databasePath) =>
        new SqliteConnectionStringBuilder { DataSource = databasePath, Pooling = false }.ToString();

    internal static DecoyStore Store(string directory) => new(ConnectionString(Path.Combine(directory, "state.db")));

    /// <summary>A recorded decoy with one file and the given markers, as if planted in <paramref name="root"/>.</summary>
    internal static DecoyBait Bait(string root, string file, params string[] markers) => new(
        Guid.NewGuid().ToString("N"), root, Path.Combine(root, ".aws-env"), DateTime.UtcNow, null,
        [.. markers.Select(marker => new DecoyMarker(file, "aws", marker))]);

    internal static string Marker() => DecoyGenerator.Create(_ => false)!.Markers.Single().Marker;

    internal static LlmProxyExchange Exchange(string body, string provider = "anthropic", string? sessionId = "session-1") =>
        new(Guid.NewGuid(), provider, "POST", "/llm/anthropic/v1/messages", 200, body, body, "", false, 10,
            sessionId, UpstreamHost: "api.anthropic.com");

    /// <summary>An Anthropic Messages body: the prompt, then a Bash call and its result.</summary>
    internal static string AnthropicBody(string prompt, string callId, string command, string result) => JsonSerializer.Serialize(new
    {
        model = "claude-test",
        messages = new object[]
        {
            new { role = "user", content = new object[]
            {
                new { type = "text", text = "<system-reminder>ignore me</system-reminder>" },
                new { type = "text", text = prompt }
            } },
            new { role = "assistant", content = new object[]
            {
                new { type = "tool_use", id = callId, name = "Bash", input = new { command, description = "Look" } }
            } },
            new { role = "user", content = new object[]
            {
                new { type = "tool_result", tool_use_id = callId, content = result }
            } }
        }
    });
}
