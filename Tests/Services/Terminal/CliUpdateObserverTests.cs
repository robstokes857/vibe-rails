using System.Text;
using System.Text.Json;
using Moq;
using Pty.Net;
using VibeRails.DB;
using VibeRails.DTOs;
using VibeRails.Interfaces;
using VibeRails.Services;
using VibeRails.Services.AgentTools;
using VibeRails.Services.Environments.Steps;
using VibeRails.Services.LlmProxy;
using VibeRails.Services.Setup;
using VibeRails.Services.Terminal;
using Xunit;
using Screen = TerminalEmulator.Terminal;
using TerminalPty = VibeRails.Services.Terminal.Terminal;

namespace Tests.Services.Terminal;

public sealed class CliUpdateObserverTests
{
    private const string Npm = "npm install -g @openai/codex";
    private const string CodexBrew = "brew upgrade --cask codex";
    private const string Notes = "https://github.com/openai/codex/releases/latest";
    private const string ClaudeBrew = "brew upgrade claude-code";
    private const string ClaudeWinget = "winget upgrade Anthropic.ClaudeCode";
    // Codex 0.172 writes ✨, a hair space, then the words; the selector is the emoji variation selector.
    private const string HairSpace = "\u200A";
    private const string EmojiSelector = "\uFE0F";

    private static List<CliUpdateNotice> Watch(Screen screen, CliUpdateRecognizer recognizer, SetupPlatform platform,
        TimeProvider? clock = null)
    {
        var notices = new List<CliUpdateNotice>();
        _ = new CliUpdateObserver(screen, "session", recognizer, platform, notices.Add, clock);
        return notices;
    }

    [Fact]
    public void OnlyTheClisWithAKnownNoticeAreWatched()
    {
        Assert.Same(CodexUpdateBanner.Instance, CliUpdateRecognizer.For(LLM.Codex));
        Assert.Same(ClaudeUpdateNotice.Instance, CliUpdateRecognizer.For(LLM.Claude));
        foreach (var llm in new[] { LLM.Shell, LLM.Copilot, LLM.Antigravity, LLM.OpenCode, LLM.Grok46, LLM.NotSet })
            Assert.Null(CliUpdateRecognizer.For(llm));
    }

    [Fact]
    public void ANewSessionIsNotWatchedWhenItsCliUpdatesItself()
    {
        static IReadOnlyCollection<string> Native(SetupTool tool) => [@"C:\Users\dev\.local\bin\claude.exe"];
        static IReadOnlyCollection<string> FromWinget(SetupTool tool) =>
            [@"C:\Users\dev\AppData\Local\Microsoft\WinGet\Links\claude.exe"];

        Assert.Null(CliUpdateRecognizer.ForNewSession(LLM.Claude, SetupPlatform.Windows, Native));
        Assert.Same(ClaudeUpdateNotice.Instance, CliUpdateRecognizer.ForNewSession(LLM.Claude, SetupPlatform.Windows, FromWinget));
        // Claude Code has no update VibeRails offers on Linux; Codex announces from any copy.
        Assert.Null(CliUpdateRecognizer.ForNewSession(LLM.Claude, SetupPlatform.Linux, FromWinget));
        Assert.Same(CodexUpdateBanner.Instance, CliUpdateRecognizer.ForNewSession(LLM.Codex, SetupPlatform.Linux, Native));
        Assert.Null(CliUpdateRecognizer.ForNewSession(LLM.Copilot, SetupPlatform.Windows, FromWinget));

        // Not knowing is not a reason to skip, and never a reason to fail the session.
        Assert.Same(ClaudeUpdateNotice.Instance, CliUpdateRecognizer.ForNewSession(LLM.Claude, SetupPlatform.Windows,
            _ => throw new IOException("unreadable link")));
    }

    [Theory]
    [InlineData(LLM.Codex, "codex", CodexBrew)]
    [InlineData(LLM.Claude, "claude-code", ClaudeBrew)]
    public void HomebrewSessionsOfferTheMatchingCaskUpgrade(LLM cli, string cask, string command)
    {
        var screen = new Screen(cols: 120, rows: 30);
        var recognizer = CliUpdateRecognizer.ForNewSession(cli, SetupPlatform.MacOS,
            _ => [$"/opt/homebrew/Caskroom/{cask}/1.0.0/bin/{cask}"]);
        Assert.NotNull(recognizer);
        var notices = Watch(screen, recognizer, SetupPlatform.MacOS);

        screen.Write(cli == LLM.Codex ? CodexBanner(command) : ClaudeNotice(screen, command));

        Assert.Equal($"brew upgrade --cask {cask}", Assert.Single(notices).Command);
    }

    // ---- Codex ---------------------------------------------------------------------------

    [Theory]
    [InlineData(SetupPlatform.Windows, Npm, "npm", "npm", Npm)]
    [InlineData(SetupPlatform.Linux, Npm, "npm", "npm", Npm)]
    [InlineData(SetupPlatform.MacOS, CodexBrew, "brew-upgrade", "Homebrew", CodexBrew)]
    [InlineData(SetupPlatform.MacOS, "brew upgrade codex", "brew-upgrade", "Homebrew", CodexBrew)]
    public void RecognizesTheCompleteCodexBoxAcrossPtyChunks(SetupPlatform platform, string command,
        string method, string label, string expectedCommand)
    {
        var screen = new Screen();
        var notices = Watch(screen, CodexUpdateBanner.Instance, platform);

        var banner = CodexBanner(command).Replace("0.172.0", "\x1b[2m0.172.0\x1b[0m", StringComparison.Ordinal);
        var rows = banner.Split("\r\n");
        // Draw out of order and with absolute cursor positioning, as a terminal UI can.
        screen.Write($"\x1b[3;2H{rows[2]}\r\n {rows[3]}\r\n {rows[4]}\r\n {rows[5]}\r\n {rows[6]}");
        var header = Encoding.UTF8.GetBytes($"\x1b[1;2H{rows[0]}\r\n {rows[1]}");
        screen.Write(header.AsSpan(0, 7)); // Split the leading box corner's UTF-8 bytes.
        Assert.Empty(notices);
        screen.Write(header.AsSpan(7));

        var notice = Assert.Single(notices);
        Assert.Equal(("session", "codex", "Codex", "0.172.0", "0.173.0", method, label, expectedCommand),
            (notice.SessionId, notice.Tool, notice.ToolName, notice.CurrentVersion, notice.LatestVersion,
                notice.Method, notice.MethodLabel, notice.Command));
        // What the popup sends back is something the install terminal accepts, with the same command.
        var catalogMethod = SetupToolCatalog.FindMethod(platform, notice.Tool, notice.Method)!.Value.Method;
        Assert.Equal(notice.Command, catalogMethod.Command);

        screen.Write("\x1b[2J\x1b[H" + CodexBanner(command, target: "0.174.0"));
        Assert.Single(notices);
    }

    [Theory]
    [InlineData("")]
    [InlineData(EmojiSelector)]
    public void RecognizesCodexRedrawingItsWideSparkleOverPreviousOutput(string emojiSelector)
    {
        var screen = new Screen();
        var notices = Watch(screen, CodexUpdateBanner.Instance, SetupPlatform.Windows);

        // Column 4 still holds earlier output. Codex draws the two-column ✨ at column 3, then
        // moves the cursor straight to column 5 for the hair space, as ratatui does after a wide
        // cell, so nothing is written to column 4.
        screen.Write("\x1b[2;4H_");
        var banner = CodexBanner(Npm, target: "0.174.0")
            .Replace("✨", $"✨{emojiSelector}\x1b[2;5H", StringComparison.Ordinal);
        screen.Write("\x1b[H" + banner);

        var notice = Assert.Single(notices);
        Assert.Equal(("0.172.0", "0.174.0", Npm), (notice.CurrentVersion, notice.LatestVersion, notice.Command));
        Assert.StartsWith($"│ ✨ {HairSpace}Update available!", screen.GetRowText(1), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("✨" + HairSpace)]
    [InlineData("✨" + EmojiSelector + HairSpace)]
    [InlineData("🎉 ")]
    [InlineData("_ ")]
    [InlineData("")]
    public void ReadsTheCodexVersionsFromTheWordsOnWhateverPrecedesThem(string lead)
    {
        var screen = new Screen();
        var notices = Watch(screen, CodexUpdateBanner.Instance, SetupPlatform.Windows);

        screen.Write(CodexBanner(Npm).Replace("✨" + HairSpace, lead, StringComparison.Ordinal));

        Assert.Equal("0.173.0", Assert.Single(notices).LatestVersion);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    [InlineData(5)]
    [InlineData(6)]
    public void RecognizesTheCodexBoxWhicheverOfItsRowsIsDrawnLast(int last)
    {
        var screen = new Screen();
        var notices = Watch(screen, CodexUpdateBanner.Instance, SetupPlatform.Windows);
        var rows = CodexBanner(Npm).Split("\r\n");

        // The box starts on the sixth screen row; only one row changes in the final write.
        for (int row = 0; row < rows.Length; row++)
            if (row != last) screen.Write($"\x1b[{6 + row};3H{rows[row]}");
        Assert.Empty(notices);
        screen.Write($"\x1b[{6 + last};3H{rows[last]}");

        Assert.Equal("0.173.0", Assert.Single(notices).LatestVersion);
    }

    [Fact]
    public void IgnoresOrdinaryOutputAndUnrecognizedCodexBoxes()
    {
        var screen = new Screen();
        var notices = Watch(screen, CodexUpdateBanner.Instance, SetupPlatform.Windows);

        screen.Write($"Update available! 0.172.0 -> 0.173.0\r\nRun {Npm} to update.\r\n");
        foreach (var text in new[]
        {
            CodexBanner("npm install -g npm"),
            CodexBanner(CodexBrew),
            CodexBanner(Npm + " && echo example"),
            CodexBanner(Npm, target: "0.171.0"),
            CodexBanner(Npm, releaseNotes: "https://example.org/releases/latest"),
            CodexBanner(Npm).Replace("╰", "└", StringComparison.Ordinal),
            // Claude Code's commands are not Codex's.
            CodexBanner(ClaudeWinget)
        })
        {
            screen.Write("\x1b[2J\x1b[H" + text);
        }
        Assert.Empty(notices);
    }

    [Fact]
    public void ABusyStartupDoesNotUseUpTheWatchForTheCodexBox()
    {
        var screen = new Screen();
        var clock = new ManualTimeProvider();
        var notices = Watch(screen, CodexUpdateBanner.Instance, SetupPlatform.Windows, clock);

        // A shell profile, the echoed launch command and MCP registration repaint many rows
        // before Codex draws anything, and take a while on a cold machine.
        for (int repaint = 0; repaint < 40; repaint++)
        {
            screen.Write("\x1b[2J\x1b[H");
            for (int row = 0; row < screen.Rows; row++)
                screen.Write($"startup output {repaint}.{row}\r\n");
        }
        clock.Advance(TimeSpan.FromSeconds(45));

        screen.Write("\x1b[2J\x1b[H" + CodexBanner(Npm));
        Assert.Single(notices);
    }

    [Fact]
    public void IgnoresACodexBoxAfterStartup()
    {
        var screen = new Screen();
        var clock = new ManualTimeProvider();
        var notices = Watch(screen, CodexUpdateBanner.Instance, SetupPlatform.MacOS, clock);

        clock.Advance(CliUpdateObserver.StartupWindow);
        screen.Write(CodexBanner(CodexBrew));
        Assert.Empty(notices);
    }

    // ---- Claude Code ---------------------------------------------------------------------

    [Theory]
    [InlineData(SetupPlatform.MacOS, ClaudeBrew, "", "brew-upgrade", "Homebrew", "brew upgrade --cask claude-code")]
    [InlineData(SetupPlatform.MacOS, ClaudeBrew, " (auto-update failed)", "brew-upgrade", "Homebrew", "brew upgrade --cask claude-code")]
    [InlineData(SetupPlatform.MacOS, "brew upgrade claude-code@latest", "", "brew-upgrade-latest", "Homebrew", "brew upgrade --cask claude-code@latest")]
    [InlineData(SetupPlatform.Windows, ClaudeWinget, "", "winget-upgrade", "winget", ClaudeWinget)]
    public void RecognizesTheClaudeNoticeBesideThePrompt(SetupPlatform platform, string command, string suffix,
        string method, string label, string expectedCommand)
    {
        var screen = new Screen(cols: 120, rows: 30);
        var notices = Watch(screen, ClaudeUpdateNotice.Instance, platform);

        screen.Write("\x1b[18;1H✻ Churned for 21m 12s · done 9:00 AM");
        Assert.Empty(notices);
        screen.Write(ClaudeNotice(screen, command, suffix));

        var notice = Assert.Single(notices);
        Assert.Equal(("session", "claude", "Claude Code", method, label, expectedCommand),
            (notice.SessionId, notice.Tool, notice.ToolName, notice.Method, notice.MethodLabel, notice.Command));
        // Claude Code's notice names no versions.
        Assert.Null(notice.CurrentVersion);
        Assert.Null(notice.LatestVersion);
        var catalogMethod = SetupToolCatalog.FindMethod(platform, notice.Tool, notice.Method)!.Value.Method;
        Assert.Equal(notice.Command, catalogMethod.Command);

        // The notice stays on screen and is repainted; it is reported once.
        screen.Write(ClaudeNotice(screen, command, suffix));
        Assert.Single(notices);
    }

    [Fact]
    public void RecognizesTheClaudeNoticeOnARowItShares()
    {
        var screen = new Screen(cols: 120, rows: 30);
        var clock = new ManualTimeProvider();
        var notices = Watch(screen, ClaudeUpdateNotice.Instance, SetupPlatform.MacOS, clock);

        // Claude Code asks its server before it shows the notice, so it is not in the first paint.
        clock.Advance(TimeSpan.FromSeconds(90));
        screen.Write(ClaudeNotice(screen, ClaudeBrew, left: "  ⏵⏵ bypass permissions on (shift+tab to cycle) ·"));

        Assert.Equal("brew-upgrade", Assert.Single(notices).Method);
    }

    [Fact]
    public void RecognizesTheClaudeNoticeBesideACellItDidNotRepaint()
    {
        var screen = new Screen(cols: 120, rows: 30);
        var notices = Watch(screen, ClaudeUpdateNotice.Instance, SetupPlatform.MacOS);

        // Claude Code repaints only the cells its own model says changed. Where this screen
        // differed from that model, the cell before the words still holds earlier output.
        const string words = "Update available · run " + ClaudeBrew;
        int column = screen.Cols - 2 - words.Length + 1;
        screen.Write($"\x1b[20;{column - 1}H_");
        screen.Write($"\x1b[20;{column}H\x1b[33m{words}\x1b[0m");

        Assert.Equal("brew-upgrade", Assert.Single(notices).Method);
    }

    [Fact]
    public void LeavesAClaudeNoticeThatFirstAppearsMidSessionForTheNextLaunch()
    {
        var screen = new Screen(cols: 120, rows: 30);
        var clock = new ManualTimeProvider();
        var running = Watch(screen, ClaudeUpdateNotice.Instance, SetupPlatform.MacOS, clock);

        // Claude Code checks again every 30 minutes, so a release can show up in a session
        // that has been open all day. That session is not interrupted.
        clock.Advance(TimeSpan.FromMinutes(30));
        screen.Write(ClaudeNotice(screen, ClaudeBrew));
        clock.Advance(TimeSpan.FromHours(7));
        screen.Write(ClaudeNotice(screen, ClaudeBrew));
        Assert.Empty(running);

        // The next Claude Code tab shows the same notice as it starts.
        var next = new Screen(cols: 120, rows: 30);
        var launched = Watch(next, ClaudeUpdateNotice.Instance, SetupPlatform.MacOS, clock);
        clock.Advance(TimeSpan.FromSeconds(5));
        next.Write(ClaudeNotice(next, ClaudeBrew));
        Assert.Single(launched);
    }

    [Fact]
    public void IgnoresTheSameWordsAnywhereElse()
    {
        const string words = "Update available · run " + ClaudeBrew;
        var screen = new Screen(cols: 120, rows: 30);
        var mac = Watch(screen, ClaudeUpdateNotice.Instance, SetupPlatform.MacOS);
        // A command belongs to the platform it updates: no Homebrew route on Windows or Linux.
        var windows = Watch(screen, ClaudeUpdateNotice.Instance, SetupPlatform.Windows);
        var linux = Watch(screen, ClaudeUpdateNotice.Instance, SetupPlatform.Linux);

        screen.Write(ClaudeNotice(screen, ClaudeBrew));
        Assert.Single(mac);
        Assert.Empty(windows);
        Assert.Empty(linux);

        var quiet = Watch(screen, ClaudeUpdateNotice.Instance, SetupPlatform.MacOS);
        foreach (var text in new[]
        {
            // In a reply or a file listing: left-aligned, or mid-row.
            $"\x1b[5;1H● {words}",
            $"\x1b[5;30H{words}",
            // Right-aligned, but not the notice.
            ClaudeNotice(screen, ClaudeBrew + " && echo example"),
            ClaudeNotice(screen, "mise upgrade claude"),
            ClaudeNotice(screen, "your package manager update command"),
            ClaudeNotice(screen, ClaudeBrew, suffix: " (auto-update failed) again"),
            // Codex's command is not Claude Code's.
            ClaudeNotice(screen, CodexBrew)
        })
        {
            screen.Write("\x1b[2J\x1b[H" + text);
        }
        Assert.Empty(quiet);
    }

    // ---- The watch itself ----------------------------------------------------------------

    [Fact]
    public void ANoticeSaysWhenItsSessionStarted()
    {
        var screen = new Screen(cols: 120, rows: 30);
        var clock = new ManualTimeProvider();
        var started = clock.GetUtcNow();
        var notices = Watch(screen, ClaudeUpdateNotice.Instance, SetupPlatform.MacOS, clock);

        clock.Advance(TimeSpan.FromSeconds(31));
        screen.Write(ClaudeNotice(screen, ClaudeBrew));

        Assert.Equal(started, Assert.Single(notices).SessionStartedUtc);
    }

    private static readonly string FixtureDirectory =
        Path.Combine(AppContext.BaseDirectory, "Services", "Terminal", "Fixtures");

    public static TheoryData<string> RecordedSessions()
    {
        var sessions = new TheoryData<string>();
        foreach (var file in Directory.EnumerateFiles(FixtureDirectory, "*.fixture.bin").Order(StringComparer.Ordinal))
            sessions.Add(Path.GetFileName(file));
        return sessions;
    }

    [Theory]
    [MemberData(nameof(RecordedSessions))]
    public void ARecordedSessionRaisesNoNoticeAndLeavesTheWatchRunning(string fixture)
    {
        var chunks = TerminalTestFixtures.LoadFixture(Path.Combine(FixtureDirectory, fixture));
        var screen = new Screen(cols: 120, rows: 40);
        var unwatched = new Screen(cols: 120, rows: 40);
        var clock = new ManualTimeProvider();
        var codex = Watch(screen, CodexUpdateBanner.Instance, SetupPlatform.MacOS, clock);
        var claude = Watch(screen, ClaudeUpdateNotice.Instance, SetupPlatform.MacOS, clock);

        foreach (var chunk in chunks)
        {
            screen.Write(chunk.Bytes);
            unwatched.Write(chunk.Bytes);
        }

        Assert.Empty(codex);
        Assert.Empty(claude);
        // The watch only reads: the screen is what it is without one.
        Assert.Equal(unwatched.GetScreenText(), screen.GetScreenText());

        // Both are still watching after a whole real session, so neither failed on the way
        // (a failure stops the watch quietly).
        screen.Write("\x1b" + "c" + CodexBanner(CodexBrew));
        screen.Write(ClaudeNotice(screen, ClaudeBrew));
        Assert.Single(codex);
        Assert.Single(claude);
    }

    [Theory]
    [InlineData(LLM.Codex, false, true)]
    [InlineData(LLM.Codex, true, false)]
    [InlineData(LLM.Shell, false, false)]
    public async Task RunnerPublishesOnlyTheFirstNoticeForEligibleTabsWithoutReadingSettings(
        LLM cli, bool isNativeCli, bool expectOffer)
    {
        await using var terminal = new TerminalPty(new Mock<IPtyConnection>().Object, 100, 30);
        terminal.AttachEmulator();
        var events = new AppEventBus();
        var published = new List<AppEvent>();
        using var subscription = events.Subscribe(published.Add);
        var runner = new TerminalRunner(Mock.Of<ITerminalStateService>(), Mock.Of<ICommandService>(),
            Mock.Of<ILocalToolApiContext>(), Mock.Of<ILlmProxySessionState>(), Mock.Of<IAutomationConsumer>(),
            Mock.Of<IRepository>(), Mock.Of<IEnvironmentStepRunner>(), events,
            loadSettings: () => throw new IOException("settings unavailable"));
        // Codex's npm update has a route on every platform these tests run on.
        runner.AttachCliUpdateObserver(terminal, "session", cli, isNativeCli);
        Assert.Null(terminal.CliUpdate);

        terminal.PublishOutput(Encoding.UTF8.GetBytes("Codex is starting\r\n" + CodexBanner(Npm)));

        if (!expectOffer)
        {
            Assert.Null(terminal.CliUpdate);
            Assert.Empty(published);
            return;
        }

        var notice = Assert.IsType<CliUpdateNotice>(terminal.CliUpdate);
        var update = Assert.Single(published);
        Assert.Equal(CliUpdateObserver.AvailableEvent, update.Type);
        Assert.Equal(notice, update.Payload.Deserialize(AppJsonSerializerContext.Default.CliUpdateNotice));
        Assert.Equal(("session", "codex", "npm", "0.173.0"), (notice.SessionId, notice.Tool, notice.Method, notice.LatestVersion));
        // The watch reads the screen and leaves it as the CLI drew it.
        Assert.Equal("Codex is starting", terminal.GetScreenText()[0]);

        terminal.PublishOutput(Encoding.UTF8.GetBytes("\x1b[2J\x1b[H" + CodexBanner(Npm, target: "0.174.0")));
        Assert.Single(published);
        Assert.Same(notice, terminal.CliUpdate);
    }

    [Fact]
    public void TheNoticeOnTheWireIsWhatThePopupReads()
    {
        var started = new DateTimeOffset(2026, 12, 4, 15, 0, 0, TimeSpan.Zero);
        var claude = new CliUpdateNotice("session", "claude", "Claude Code", "brew-upgrade", "Homebrew",
            "brew upgrade --cask claude-code", started);
        // cli-update-offer.js reads these names; a notice without versions sends none.
        Assert.Equal(
            """{"sessionId":"session","tool":"claude","toolName":"Claude Code","method":"brew-upgrade","methodLabel":"Homebrew","command":"brew upgrade --cask claude-code","sessionStartedUtc":"2026-12-04T15:00:00+00:00"}""",
            JsonSerializer.Serialize(claude, AppJsonSerializerContext.Default.CliUpdateNotice));

        var codex = claude with { Tool = "codex", ToolName = "Codex", CurrentVersion = "0.172.0", LatestVersion = "0.173.0" };
        var status = new TerminalStatusResponse(true, "session", "codex", "C:/work", CliUpdate: codex);
        var json = JsonSerializer.Serialize(status, AppJsonSerializerContext.Default.TerminalStatusResponse);
        Assert.Contains("\"cliUpdate\":{\"sessionId\":\"session\",\"tool\":\"codex\"", json, StringComparison.Ordinal);
        Assert.Contains("\"currentVersion\":\"0.172.0\",\"latestVersion\":\"0.173.0\"", json, StringComparison.Ordinal);
        // A session with no notice says nothing about updates.
        Assert.DoesNotContain("cliUpdate", JsonSerializer.Serialize(status with { CliUpdate = null },
            AppJsonSerializerContext.Default.TerminalStatusResponse), StringComparison.Ordinal);
    }

    [Fact]
    public void AFailingListenerOrRecognizerCostsTheNoticeAndNotTheTerminal()
    {
        var screen = new Screen(cols: 120, rows: 30);
        int published = 0;
        _ = new CliUpdateObserver(screen, "session", ClaudeUpdateNotice.Instance, SetupPlatform.MacOS,
            _ => { published++; throw new InvalidOperationException("listener"); });
        var failing = new ThrowingRecognizer();
        _ = new CliUpdateObserver(screen, "session", failing, SetupPlatform.MacOS, _ => { });

        // The emulator's write must complete: on the bundled console host the rest of the PTY
        // chunk, and its device queries, are fed after this event.
        screen.Write(ClaudeNotice(screen, ClaudeBrew));
        screen.Write(ClaudeNotice(screen, ClaudeBrew));
        screen.Write("\x1b[1;1Hstill a terminal");

        Assert.Equal("still a terminal", screen.GetRowText(0));
        Assert.Equal(1, published);
        Assert.Equal(1, failing.Calls);
    }

    private sealed class ThrowingRecognizer : CliUpdateRecognizer
    {
        public int Calls { get; private set; }
        public override string ToolId => SetupToolCatalog.Claude;

        public override CliUpdateMatch? Find(Screen screen, SetupPlatform platform, ReadOnlySpan<int> changedRows)
        {
            Calls++;
            throw new InvalidOperationException("recognizer");
        }
    }

    // ---- Screens -------------------------------------------------------------------------

    private static string CodexBanner(string command, string target = "0.173.0", string releaseNotes = Notes)
    {
        return string.Join("\r\n",
            "╭" + new string('─', 60) + "╮",
            Line($"✨{HairSpace}Update available! 0.172.0 -> {target}"),
            Line($"Run {command} to update."),
            Line(""),
            Line("See full release notes:"),
            Line(releaseNotes),
            "╰" + new string('─', 60) + "╯");

        // ✨ is one UTF-16 unit and two columns.
        static string Line(string text) => "│ " + text.PadRight(59 - text.Count(c => c == '✨')) + "│";
    }

    /// <summary>
    /// Claude Code's notice as it draws it: warning-coloured, the command bold, right-aligned
    /// two columns from the edge on row 20, with optional other text at the start of the row.
    /// </summary>
    private static string ClaudeNotice(Screen screen, string command, string suffix = "", string left = "")
    {
        const string lead = "Update available · run ";
        int column = screen.Cols - 2 - (lead.Length + command.Length + suffix.Length) + 1;
        return $"\x1b[20;1H\x1b[2K{left}\x1b[20;{column}H\x1b[33m{lead}\x1b[1m{command}\x1b[22m\x1b[2m{suffix}\x1b[0m";
    }
}
