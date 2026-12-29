using System.Text;
using System.Text.Json;
using VibeRails.Services.Board.Research;
using VibeRails.Services.Integrations.VibeCodeRemote;
using VibeRails.Utils;
using Xunit;

namespace Tests.Services.Board;

/// <summary>
/// Opt-in live check of hosted card research with the developer's own linked account. Skipped
/// unless <c>VIBERAILS_LIVE_RESEARCH=1</c>. It reads the API key from <c>VIBERAILS_LIVE_API_KEY</c>
/// or, failing that, from the real <c>~/.vibe_rails/settings.json</c> (read only; nothing is
/// written). It makes the two calls the desktop makes, through the real <see cref="BoardResearchClient"/>
/// and the production handler settings: the availability check, then one research step for a
/// synthetic card. No project files, cards or Board data are sent. The step is charged to the
/// account like any research step. The client's own request/response log lines are printed.
/// <code>
/// $env:VIBERAILS_LIVE_RESEARCH = '1'
/// dotnet test Tests/Tests.csproj --filter "FullyQualifiedName~BoardResearchLiveTests" --logger "console;verbosity=detailed"
/// </code>
/// </summary>
public sealed class BoardResearchLiveTests(ITestOutputHelper output)
{
    private const string LiveVariable = "VIBERAILS_LIVE_RESEARCH";
    private const string KeyVariable = "VIBERAILS_LIVE_API_KEY";

    [Fact]
    public async Task HostedResearchAnswersTheLinkedAccount()
    {
        Assert.SkipUnless(Environment.GetEnvironmentVariable(LiveVariable) == "1",
            $"Set {LiveVariable}=1 to call viberails.ai with your linked account.");
        var settings = LinkedAccountSettings();
        var report = new StringBuilder();
        void Note(string line) { report.AppendLine(line); output.WriteLine(line); }
        Note($"Key: {settings.ApiKey.Length} characters, fingerprint {HostedAccountKeys.Fingerprint(settings.ApiKey)[..12]}...");

        var directory = Path.Combine(Path.GetTempPath(), "board-research-live-" + Guid.NewGuid().ToString("N"));
        // The same primary handler settings as MapRegisterServices.
        using var http = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false, MaxResponseHeadersLength = 16 })
        { Timeout = BoardResearchClient.StepTimeout };
        var client = new BoardResearchClient(http, () => settings, new HostedAccountKeys(directory), log: (level, line) => Note($"[{level}] {line}"));
        var fingerprint = client.AccountFingerprint()!;
        try
        {
            var enabled = await client.IsEnabledAsync(fingerprint, TestContext.Current.CancellationToken);

            // Called even when the check says no, to show whether the step endpoint agrees with the gate.
            ResearchResponse? response = null;
            try
            {
                response = await client.StepAsync(fingerprint, new(new ResearchCard("LIVE-1", "Live research smoke test",
                    "Synthetic card from BoardResearchLiveTests. It names no repository. Reply with a two-sentence brief "
                    + "saying that automatic card research reached the provider; no tools are needed.", "task"), []),
                    TestContext.Current.CancellationToken);
                Note($"Desktop accepted the step: {response.Calls.Count} tool call(s), brief {(response.Brief is null ? "none" : response.Brief.Length + " characters")}, "
                    + $"{response.InputTokens} input / {response.OutputTokens} output tokens.");
            }
            catch (Exception ex) { Note($"Step threw {ex.GetType().Name}: {ex.Message}"); }

            Assert.True(enabled && response is not null, "Hosted research did not complete a step for this account.\n" + report);
        }
        finally
        {
            if (Directory.Exists(directory)) Directory.Delete(directory, recursive: true);
        }
    }

    private static Settings LinkedAccountSettings()
    {
        var key = Environment.GetEnvironmentVariable(KeyVariable);
        if (string.IsNullOrWhiteSpace(key))
        {
            // The test assembly points PathConstants at a temp folder, so read the real file directly.
            var path = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
                PathConstants.DEFAULT_INSTALL_DIR_NAME, PathConstants.SETTINGS_FILENAME);
            Assert.True(File.Exists(path), $"No {KeyVariable} and no settings file at {path}.");
            using var json = JsonDocument.Parse(File.ReadAllBytes(path));
            Assert.True(json.RootElement.TryGetProperty("RemoteAccess", out var remote) && remote.ValueKind == JsonValueKind.True,
                "settings.json has RemoteAccess off; research would stop at account_required before any call.");
            key = json.RootElement.TryGetProperty("ApiKey", out var value) ? value.GetString() : null;
            Assert.False(string.IsNullOrWhiteSpace(key), $"settings.json has no ApiKey; link an account or set {KeyVariable}.");
        }
        return new Settings { RemoteAccess = true, ApiKey = key! };
    }
}
