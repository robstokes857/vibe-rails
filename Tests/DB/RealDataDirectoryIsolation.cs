using System.Runtime.CompilerServices;
using Microsoft.Data.Sqlite;
using VibeRails.Services.AgentTools;
using VibeRails.Services.Mcp.Tools;
using VibeRails.Utils;

namespace Tests.DB;

/// <summary>
/// Keeps a test run off the developer's real ~/.vibe_rails databases. Code that falls back to the
/// default state.db (the commit-hook hosts, <c>LaunchEventService.Create()</c>, the MCP host)
/// resolves <see cref="PathConstants.GetStateFilePath"/>, which answers this throwaway path instead.
/// Before this, those fallbacks applied every new schema migration to the real launches.db,
/// board.db and state.db, with breaking-change backups off (see <see cref="StoragePolicyTestSetup"/>).
/// <para>
/// A run started from a VibeRails terminal also inherits that tab's session and API variables, and
/// with a session id the commit-hook code links commits to cards on the live Board. They are
/// cleared here; a test that needs one sets it and restores it.
/// </para>
/// </summary>
internal static class RealDataDirectoryIsolation
{
    internal static string StateDirectory { get; } = Path.Combine(
        Path.GetTempPath(), "viberails-tests-state", $"{Environment.ProcessId}-{Guid.NewGuid():N}");

    private static readonly string[] InheritedTerminalVariables =
    [
        LocalToolApiContext.ApiBaseUrlVariable,
        LocalToolApiContext.SessionTokenVariable,
        LocalToolApiContext.TabTokenVariable,
        LocalToolApiContext.CurrentTabIdVariable,
        LocalToolApiContext.CurrentSessionIdVariable,
        AgentSessionTool.BaseUrlVariable,
        AgentSessionTool.SessionTokenVariable,
        AgentSessionTool.TabTokenVariable,
    ];

    [ModuleInitializer]
    internal static void Initialize()
    {
        Directory.CreateDirectory(StateDirectory);
        ParserConfigs.SetStatePath(Path.Combine(StateDirectory, PathConstants.STATE_FILENAME));
        foreach (var name in InheritedTerminalVariables)
            Environment.SetEnvironmentVariable(name, null);
        AppDomain.CurrentDomain.ProcessExit += (_, _) => DeleteStateDirectory();
    }

    private static void DeleteStateDirectory()
    {
        try
        {
            SqliteConnection.ClearAllPools();
            Directory.Delete(StateDirectory, recursive: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // A file still open at exit stays behind in the temp folder; it is never the real data.
        }
    }
}
