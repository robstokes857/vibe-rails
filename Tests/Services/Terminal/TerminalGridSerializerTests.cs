using System.Text;
using System.Text.RegularExpressions;
using TerminalEmulator;
using VibeRails.Services.Terminal;
using Xunit;

namespace Tests.Services.Terminal;

public sealed class TerminalGridSerializerTests
{
    [Theory]
    [InlineData(1, 0)]
    [InlineData(1, 3)]
    [InlineData(5, 0)]
    [InlineData(5, 1)]
    [InlineData(5, 4)]
    [InlineData(5, 25)]
    [InlineData(24, 1)]
    [InlineData(24, 30)]
    public void SnapshotReplay_PreservesEveryHistoryAndScreenRow(int rows, int historyRows)
    {
        var server = new TerminalEmulator.Terminal(cols: 40, rows: rows, scrollbackSize: 100);
        var expected = Enumerable.Range(0, rows + historyRows)
            .Select(i => $"review line {i}".PadRight(40, '.')).ToArray();
        server.Write(string.Join("\r\n", expected));
        server.Write("\x1b[2;3H");

        var client = new TerminalEmulator.Terminal(cols: 40, rows: rows, scrollbackSize: 100);
        client.Write("stale history\r\nold screen");
        client.Write(Serialize(server).AsSpan());

        var history = client.GetScrollback().Select(row =>
        {
            var text = new StringBuilder();
            foreach (var cell in row) cell.AppendText(text);
            return text.ToString();
        });
        Assert.Equal(expected, history.Concat(client.GetScreenText()));
        Assert.Equal(server.CursorRow, client.CursorRow);
        Assert.Equal(server.CursorCol, client.CursorCol);
    }

    [Fact]
    public void SnapshotReplay_ExitsStaleViewerAlternateScreen_WhenServerIsMainScreen()
    {
        var server = new TerminalEmulator.Terminal(cols: 20, rows: 5, scrollbackSize: 100);
        server.Write("main screen");

        var snapshot = Serialize(server);

        var client = new TerminalEmulator.Terminal(cols: 20, rows: 5, scrollbackSize: 100);
        client.Write("\x1b[?1049hstale alt");
        Assert.True(client.IsAlternateScreen);

        client.Write(snapshot.AsSpan());

        Assert.False(client.IsAlternateScreen);
        Assert.Contains("main screen", client.GetScreenText()[0]);
    }

    [Fact]
    public void SnapshotReplay_EntersAlternateScreen_WhenServerIsAlternateScreen()
    {
        var server = new TerminalEmulator.Terminal(cols: 20, rows: 5, scrollbackSize: 100);
        server.Write("\x1b[?1049hactive alt");

        var snapshot = Serialize(server);

        var client = new TerminalEmulator.Terminal(cols: 20, rows: 5, scrollbackSize: 100);
        client.Write(snapshot.AsSpan());

        Assert.True(client.IsAlternateScreen);
        Assert.Contains("active alt", client.GetScreenText()[0]);
    }

    [Fact]
    public void SnapshotReplay_PrologueResetsKnownTransientModes()
    {
        var server = new TerminalEmulator.Terminal(cols: 20, rows: 5, scrollbackSize: 100);
        server.Write("ready");

        var replay = Encoding.UTF8.GetString(Serialize(server));

        Assert.Contains("\x1b[?1049;1047;47l", replay);
        Assert.Contains("2004;2026l", replay);
        Assert.Contains("\x1b[r", replay);
        Assert.Contains("\x1b>", replay);
    }

    [Theory]
    [InlineData("", 4, false)]
    [InlineData("\u001bc", 0, true)]
    [InlineData("\u001b[!p", 0, false)]
    [InlineData("\u001b[!p\u001b[6 q\u001b[?25h", 6, true)]
    public void SnapshotReplay_RestoresCurrentCursorShapeAndVisibility(string afterUnderline, int shape, bool visible)
    {
        // RIS and DECSTR release the program's underline in xterm.js. Sending shape 0
        // on reconnect lets the viewer use its saved shape even after a previous override.
        var server = new TerminalEmulator.Terminal(cols: 20, rows: 5);
        server.Write("\u001b[4 q\u001b[?25l" + afterUnderline);

        var client = new TerminalEmulator.Terminal(cols: 20, rows: 5);
        client.Write("\u001b[2 q");
        client.Write(Serialize(server).AsSpan());

        Assert.Equal(shape, client.CursorShape);
        Assert.Equal(visible, client.CursorVisible);
    }

    [Fact]
    public void SnapshotReplay_RestoresBracketedPasteMode_WhenServerHasItActive()
    {
        // A CLI (e.g. Claude Code) enables bracketed paste once at startup and never
        // re-sends it. A reconnecting viewer resets its modes and relies on the
        // snapshot to restore them — so the snapshot must re-enable ?2004h, or the
        // webview's Shift+Enter→newline gate (which reads xterm's bracketed-paste
        // mode) silently breaks for that tab.
        var server = new TerminalEmulator.Terminal(cols: 20, rows: 5, scrollbackSize: 100);
        server.Write("\x1b[?2004hprompt");
        Assert.True(server.BracketedPasteActive);

        var snapshot = Serialize(server);

        var client = new TerminalEmulator.Terminal(cols: 20, rows: 5, scrollbackSize: 100);
        client.Write(snapshot.AsSpan());

        Assert.True(client.BracketedPasteActive);
    }

    [Fact]
    public void SnapshotReplay_LeavesBracketedPasteOff_WhenServerInactive()
    {
        var server = new TerminalEmulator.Terminal(cols: 20, rows: 5, scrollbackSize: 100);
        server.Write("plain shell");
        Assert.False(server.BracketedPasteActive);

        var replay = Encoding.UTF8.GetString(Serialize(server));

        // Prologue still disables it; nothing re-enables it.
        Assert.Contains("2004;2026l", replay);
        Assert.DoesNotContain("\x1b[?2004h", replay);
    }

    [Fact]
    public void Emulator_TracksBracketedPasteMode_OnSetAndReset()
    {
        var t = new TerminalEmulator.Terminal(cols: 20, rows: 5, scrollbackSize: 100);
        Assert.False(t.BracketedPasteActive);

        t.Write("\x1b[?2004h");
        Assert.True(t.BracketedPasteActive);

        t.Write("\x1b[?2004l");
        Assert.False(t.BracketedPasteActive);
    }

    // opentui's exact terminal setup, as captured at the start of every OpenCode /
    // GLM 5.2 session (session 71dee36a chunk 26179241). Emitted once and
    // never re-asserted — not even on SIGWINCH.
    private const string OpenTuiStartupModes = "\x1b[?1000h\x1b[?1002h\x1b[?1003h\x1b[?1006h";

    [Fact]
    public void SnapshotReplay_RestoresMouseTrackingModes_WhenServerHasThemActive()
    {
        // Same failure shape as bracketed paste above. If the snapshot resets mouse
        // tracking without restoring it, xterm.js has no active mouse protocol and
        // falls back to alt-scroll: wheel events become cursor-up/down, which
        // OpenCode's composer reads as input-history navigation. Sticky for the rest
        // of the session, because opentui never re-asserts.
        var server = new TerminalEmulator.Terminal(cols: 20, rows: 5, scrollbackSize: 100);
        server.Write("\x1b[?1049h" + OpenTuiStartupModes);
        // ?1000/?1002/?1003 are last-wins, so the effective protocol is 1003 (any-event).
        Assert.Equal([1003, 1006], server.GetInputReportingModes());

        var snapshot = Serialize(server);

        var client = new TerminalEmulator.Terminal(cols: 20, rows: 5, scrollbackSize: 100);
        client.Write(snapshot.AsSpan());

        Assert.Equal([1003, 1006], client.GetInputReportingModes());
    }

    [Fact]
    public void SnapshotReplay_RestoresMouseModesInOneDecset_AfterThePrologueResetsThem()
    {
        var server = new TerminalEmulator.Terminal(cols: 20, rows: 5, scrollbackSize: 100);
        server.Write(OpenTuiStartupModes + "\x1b[?1004h");

        var replay = Encoding.UTF8.GetString(Serialize(server));

        // Protocol, then encoding, then focus.
        Assert.Contains("\x1b[?1003;1006;1004h", replay);
        // ...and it must land after the blanket reset, or it's undone immediately.
        Assert.True(
            replay.IndexOf("1000;1002;1003;1004;1005;1006;1007;1015;2004;2026l", StringComparison.Ordinal)
                < replay.IndexOf("\x1b[?1003;1006;1004h", StringComparison.Ordinal),
            "mouse-mode restore must come after the reset prologue");
    }

    [Fact]
    public void SnapshotReplay_RestoresTheProtocolTheAppLastAskedFor_NotAnUpgradedOne()
    {
        // The bug this pins: modelling 1000/1002/1003 as an accumulating set and
        // replaying them sorted would emit "…1002;1003h", leaving xterm.js on
        // any-event tracking when the app actually asked for drag. xterm.js's
        // activeProtocol is a single last-wins value, so the replay must be too.
        var server = new TerminalEmulator.Terminal(cols: 20, rows: 5, scrollbackSize: 100);
        server.Write("\x1b[?1003h\x1b[?1002h\x1b[?1006h");
        Assert.Equal([1002, 1006], server.GetInputReportingModes());

        var replay = Encoding.UTF8.GetString(Serialize(server));

        Assert.Contains("\x1b[?1002;1006h", replay);
        Assert.DoesNotContain("1003;1006h", replay);
    }

    // The exact reset prologue the serializer emits. Asserted verbatim (not by fragment)
    // so a serializer change breaks a test instead of silently invalidating the
    // "nothing after the prologue" assertions below.
    private const string PrologueReset = "\x1b[?1;6;9;1000;1002;1003;1004;1005;1006;1007;1015;2004;2026l";

    [Fact]
    public void SnapshotReplay_LeavesMouseModesOff_WhenServerNeverEnabledThem()
    {
        var server = new TerminalEmulator.Terminal(cols: 20, rows: 5, scrollbackSize: 100);
        server.Write("plain shell");
        Assert.Empty(server.GetInputReportingModes());

        var replay = Encoding.UTF8.GetString(Serialize(server));

        var resetIndex = replay.IndexOf(PrologueReset, StringComparison.Ordinal);
        Assert.True(resetIndex >= 0, "snapshot must contain the reset prologue");
        // Nothing after the prologue may re-enable any input reporting mode.
        var afterPrologue = replay[(resetIndex + PrologueReset.Length)..];
        Assert.DoesNotContain("\x1b[?9", afterPrologue);
        Assert.DoesNotContain("\x1b[?100", afterPrologue);
    }

    [Fact]
    public void Emulator_TracksMouseModes_OnSetAndReset()
    {
        var t = new TerminalEmulator.Terminal(cols: 20, rows: 5, scrollbackSize: 100);
        Assert.Empty(t.GetInputReportingModes());

        t.Write(OpenTuiStartupModes);
        Assert.Equal([1003, 1006], t.GetInputReportingModes());

        // A viewer's snapshot prologue disables them; the emulator must follow.
        t.Write(PrologueReset);
        Assert.Empty(t.GetInputReportingModes());
    }

    [Fact]
    public void Emulator_DisablesTrackingEntirely_WhenAnySingleProtocolModeIsReset()
    {
        // xterm.js maps DECRST of 9/1000/1002/1003 to activeProtocol = NONE, so a
        // partial reset must not leave an earlier mode standing.
        var t = new TerminalEmulator.Terminal(cols: 20, rows: 5, scrollbackSize: 100);
        t.Write(OpenTuiStartupModes);
        Assert.Equal([1003, 1006], t.GetInputReportingModes());

        t.Write("\x1b[?1000l");

        Assert.Equal([1006], t.GetInputReportingModes());
    }

    [Fact]
    public void Emulator_ClearsSnapshotRestoredModes_OnRis()
    {
        var t = new TerminalEmulator.Terminal(cols: 20, rows: 5, scrollbackSize: 100);
        t.Write(OpenTuiStartupModes + "\x1b[?1004h\x1b[?2004h");
        Assert.NotEmpty(t.GetInputReportingModes());
        Assert.True(t.BracketedPasteActive);

        // RIS = ESC + 'c'. Written with a \u001b escape because C#'s \x
        // escape is greedy: it would eat the 'c' as a fourth hex digit (U+01BC).
        t.Write("\u001bc");

        // Otherwise a post-reset snapshot re-enables reporting the app no longer
        // has on — wheel ticks then type SGR reports into a plain shell's stdin.
        Assert.Empty(t.GetInputReportingModes());
        Assert.False(t.BracketedPasteActive);
    }

    [Fact]
    public void Emulator_ClearsSnapshotRestoredModes_OnPublicReset()
    {
        var t = new TerminalEmulator.Terminal(cols: 20, rows: 5, scrollbackSize: 100);
        t.Write(OpenTuiStartupModes + "\x1b[?2004h");

        t.Reset();

        Assert.Empty(t.GetInputReportingModes());
        Assert.False(t.BracketedPasteActive);
    }

    [Fact]
    public void EncodeUtf8_SurrogatePairStraddlingChunkBoundary_EncodesLosslessly()
    {
        // Regression for the 2026-08-19 encode rewrite: a per-chunk Encoder
        // implementation undercounts a surrogate pair whose high half ends one
        // StringBuilder chunk and whose low half opens the next —
        // Encoder.GetByteCount carries no pair state across calls — so the byte
        // buffer comes up short and GetBytes throws mid-snapshot, failing the
        // reconnect. Build with a tiny initial capacity so the pair is guaranteed
        // to straddle the first chunk boundary.
        var sb = new StringBuilder(4);
        sb.Append("abc");                       // fills 3 of the 4-slot first chunk
        sb.Append("\U0001F600");                // high surrogate takes slot 4, low opens chunk 2
        sb.Append("tail\x1b[38;5;196m\U0001F601\U0001F602");

        var bytes = TerminalGridSerializer.EncodeUtf8(sb);

        Assert.Equal(Encoding.UTF8.GetBytes(sb.ToString()), bytes);
    }

    [Fact]
    public void SnapshotReplay_EmojiAndColorHeavyScrollback_SurvivesByteExact()
    {
        // Rows of per-glyph color changes serialize far past the StringBuilder's
        // 4-chars-per-cell capacity estimate, so the builder spans multiple chunks
        // with supplementary-plane glyphs throughout — the shape that would hit any
        // chunk-boundary encoding bug in real Claude/Codex output.
        var server = new TerminalEmulator.Terminal(cols: 20, rows: 5, scrollbackSize: 400);
        for (int line = 0; line < 120; line++)
        {
            var row = new StringBuilder();
            for (int glyph = 0; glyph < 10; glyph++)
            {
                row.Append($"\x1b[38;5;{(line + glyph) % 230 + 1}m\U0001F600");
            }
            row.Append("\x1b[0m\r\n");
            server.Write(row.ToString());
        }

        var snapshot = Serialize(server);

        var text = Encoding.UTF8.GetString(snapshot);
        Assert.False(text.Contains('�'), "snapshot must not contain replacement characters (split surrogate pair)");
        Assert.Equal(Encoding.UTF8.GetBytes(text), snapshot); // lossless byte round-trip
        Assert.Contains("\U0001F600", text);

        var client = new TerminalEmulator.Terminal(cols: 20, rows: 5, scrollbackSize: 400);
        client.Write(snapshot.AsSpan());
        Assert.Contains(client.GetScreenText(), rowText => rowText.Contains("\U0001F600"));
    }

    // VIBE-177: the relay closes a desktop socket once one message passes 256 KiB, and a remote
    // snapshot is one message, so it carries only the newest history that fits.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void SnapshotReplay_WithAByteLimit_KeepsTheNewestHistoryThatFits(bool colorAndEmoji)
    {
        const int limit = 256 * 1024;
        var lines = Enumerable.Range(1, 5000).Select(i => $"line {i}").ToArray();
        var server = new TerminalEmulator.Terminal(cols: 120, rows: 24, scrollbackSize: 20000);
        server.Write(string.Join("\r\n", colorAndEmoji
            ? lines.Select((line, i) => $"\x1b[38;5;{i % 230 + 1}m{line} \U0001F600\x1b[0m")
            : lines));

        var snapshot = Serialize(server, maxBytes: limit);

        Assert.True(snapshot.Length <= limit, $"{snapshot.Length} bytes is over the {limit}-byte limit");
        var client = new TerminalEmulator.Terminal(cols: 120, rows: 24, scrollbackSize: 20000);
        client.Write(snapshot.AsSpan());
        var history = client.GetScrollback().Select(Label).ToArray();
        var kept = history.Length;
        Assert.InRange(kept, 1, server.GetScrollback().Length - 1);
        // The newest history, in order, with no gap before the screen.
        Assert.Equal(lines[^(kept + server.Rows)..^server.Rows], history);
        Assert.Equal(server.GetScreenText(), client.GetScreenText());
        Assert.Equal(server.CursorRow, client.CursorRow);
        Assert.Equal(server.CursorCol, client.CursorCol);
        // As many rows as fit: one more would pass the limit.
        Assert.True(Serialize(server, scrollback: server.GetScrollback()[^(kept + 1)..]).Length > limit);
    }

    [Fact]
    public void LiveSnapshot_ResumesASplitRedrawWithinTheHistoryByteLimit()
    {
        var server = new TerminalEmulator.Terminal(cols: 40, rows: 5, scrollbackSize: 100);
        server.Write(string.Join("\r\n", Enumerable.Range(1, 60).Select(i => $"line {i}")));
        server.Write("\u001b[?2026h\u001b[2;1Hworking");

        // With the opening DECSET counted, the third history row just misses the cutoff.
        var history = server.GetScrollback();
        var limit = Serialize(server, scrollback: history[^3..]).Length - 1;
        var snapshot = Serialize(server, maxBytes: limit);
        Assert.Equal(Serialize(server, scrollback: history[^2..]), snapshot);
        var replay = Encoding.UTF8.GetString(snapshot);
        Assert.InRange(replay.IndexOf("\u001b[?2026h", StringComparison.Ordinal),
            0, replay.IndexOf("line 54", StringComparison.Ordinal) - 1);

        var client = new TerminalEmulator.Terminal(cols: 40, rows: 5, scrollbackSize: 100);
        client.Write(snapshot.AsSpan());
        Assert.True(client.SyncOutputActive);
        Assert.Equal(new[] { "line 54", "line 55" }, client.GetScrollback().Select(Label));
        Assert.Equal(server.GetScreenText(), client.GetScreenText());
        const string finish = "\u001b[5;3H\u001b[?2026l";
        client.Write(finish);
        server.Write(finish);
        Assert.False(client.SyncOutputActive);
        Assert.Equal((4, 2), (client.CursorRow, client.CursorCol));
        Assert.DoesNotContain("\u001b[?2026h", Encoding.UTF8.GetString(Serialize(server)));
    }

    [Fact]
    public void SnapshotReplay_UnderTheByteLimit_IsUnchanged()
    {
        var server = new TerminalEmulator.Terminal(cols: 40, rows: 5, scrollbackSize: 100);
        server.Write(string.Join("\r\n", Enumerable.Range(1, 60).Select(i => $"line {i}")));

        Assert.Equal(Serialize(server), Serialize(server, maxBytes: 256 * 1024));
    }

    [Fact]
    public void SnapshotReplay_WithALimitBelowTheScreen_SendsTheWholeScreenAndNoHistory()
    {
        var server = new TerminalEmulator.Terminal(cols: 40, rows: 5, scrollbackSize: 100);
        server.Write(string.Join("\r\n", Enumerable.Range(1, 60).Select(i => $"line {i}")));

        Assert.Equal(Serialize(server, scrollback: []), Serialize(server, maxBytes: 10));
    }

    [Fact]
    public void SnapshotReplay_CutsAHistoryRowAtTheWidthItIsSentAt_AndTheServerKeepsTheRowWhole()
    {
        // VIBE-372. A history row keeps the width it was written at. A snapshot cuts it at the
        // width of the viewer it is made for, and nothing repaints history afterwards, so a
        // viewer that attaches narrower than it settles shows long lines cut off until its next
        // attach. The Terminals view did that on every visit, by measuring before its history
        // rail had collapsed. The cure is on the viewer's side (attach at the settled width):
        // the next snapshot at the full width has the whole row again.
        const string line = "the end of this line is past column twenty";
        var server = new TerminalEmulator.Terminal(cols: 60, rows: 3, scrollbackSize: 100);
        server.Write(line + "\r\ntwo\r\nthree\r\nfour");

        server.Resize(20, 3);
        Assert.Equal(["the end of this line"], HistoryAfterReplay(server));

        server.Resize(60, 3);
        Assert.Equal([line], HistoryAfterReplay(server));
    }

    [Theory]
    [InlineData("\x1b[1;5H✅\x1b[1;3HRan\x1b[1;7Hgit", "  Ran git")]     // over the first cell: the row was sent a column short
    [InlineData("\x1b[1;3H✅\x1b[1;4Hn\x1b[1;7Hgit", "   n  git")]      // over the second cell: the row was sent a column long
    public void SnapshotReplay_KeepsTheColumnsOfARowRedrawnOverHalfAWideCharacter(string drawn, string expected)
    {
        // VIBE-391. A program draws over one cell of a two-column character and leaves the other
        // to the terminal, which blanks it. A snapshot writes a wide character once and skips
        // its second cell, so a half left behind moved the rest of the row.
        var server = new TerminalEmulator.Terminal(cols: 12, rows: 2, scrollbackSize: 10);
        server.Write(drawn);

        var client = new TerminalEmulator.Terminal(cols: 12, rows: 2, scrollbackSize: 10);
        client.Write(Serialize(server).AsSpan());

        Assert.Equal(expected, client.GetScreenText()[0]);
        Assert.Equal("", client.GetScreenText()[1]);
    }

    [Theory]
    [InlineData("\x1b[7mSEL\x1b[0m plain")]                              // inverse ran to the end of the row
    [InlineData("\x1b[7mSEL\x1b[27m plain")]
    [InlineData("\x1b[2m│\x1b[0m Run npm install -g \x1b[2m│\x1b[0m")]    // Codex's update box: the text inside was drawn dim
    [InlineData("\x1b[1mbold\x1b[0m plain \x1b[4mlink\x1b[0m end")]
    [InlineData("\x1b[1;7mAB\x1b[27mcd\x1b[0mef")]                       // one of two attributes ends, the other stays
    [InlineData("\x1b[1;2mAB\x1b[22mcd")]                                // bold and dim end together
    [InlineData("\x1b[3;31;44mred italic\x1b[23m red\x1b[0m plain")]     // the colours outlive the attribute
    [InlineData("\x1b[9mstruck\x1b[0m kept \x1b[8mhidden\x1b[0m shown")]
    public void SnapshotReplay_DrawsEveryCellAsTheProgramDrewIt(string drawn)
    {
        // The snapshot switched attributes on and never off, so one that ended in the middle of a
        // row ran on to the row's last cell. On recorded Codex and Claude Code sessions a fifth of
        // the screen rows came back bold or dim where the program had drawn plain text.
        var server = new TerminalEmulator.Terminal(cols: 40, rows: 3, scrollbackSize: 10);
        server.Write(drawn + "\r\n" + drawn + "\r\n\r\n"); // once in the history, once on the screen

        var client = new TerminalEmulator.Terminal(cols: 40, rows: 3, scrollbackSize: 10);
        client.Write(Serialize(server).AsSpan());

        Assert.Single(server.GetScrollback());
        AssertDrawnAlike(server.GetScrollback()[0], client.GetScrollback()[0], "history");
        var expected = server.GetSnapshot();
        var actual = client.GetSnapshot();
        for (int r = 0; r < server.Rows; r++)
        {
            var expectedRow = Enumerable.Range(0, server.Cols).Select(c => expected[r, c]).ToArray();
            var actualRow = Enumerable.Range(0, server.Cols).Select(c => actual[r, c]).ToArray();
            AssertDrawnAlike(expectedRow, actualRow, $"screen row {r}");
        }
    }

    [Fact]
    public void Snapshot_EndsAnAttributeWithAResetAndTheCellsOwnColours()
    {
        // No SGR code ends exactly one attribute (22 ends bold and dim together), so the cell
        // after it starts from a reset. A viewer needs nothing new to read it.
        var server = new TerminalEmulator.Terminal(cols: 12, rows: 1, scrollbackSize: 10);
        server.Write("\x1b[7;32mSEL\x1b[27m plain");

        var text = Encoding.UTF8.GetString(Serialize(server));

        Assert.Contains("\x1b[1;1H\x1b[0;7;32;49mSEL\x1b[0;32;49m plain\x1b[39m   \x1b[0m", text);
    }

    private static void AssertDrawnAlike(TerminalCell[] expected, TerminalCell[] actual, string row)
    {
        Assert.Equal(expected.Length, actual.Length);
        for (int c = 0; c < expected.Length; c++)
        {
            Assert.True(
                expected[c].Codepoint == actual[c].Codepoint
                && expected[c].Attributes == actual[c].Attributes
                && expected[c].Fg == actual[c].Fg
                && expected[c].Bg == actual[c].Bg,
                $"{row}, column {c}: sent '{(char)expected[c].Codepoint}' {expected[c].Attributes}, "
                + $"replayed '{(char)actual[c].Codepoint}' {actual[c].Attributes}"
                + (expected[c].Fg == actual[c].Fg && expected[c].Bg == actual[c].Bg ? "" : ", colours differ"));
        }
    }

    private static string[] HistoryAfterReplay(TerminalEmulator.Terminal server)
    {
        var client = new TerminalEmulator.Terminal(server.Cols, server.Rows, scrollbackSize: 100);
        client.Write(Serialize(server).AsSpan());
        return [.. client.GetScrollback().Select(row =>
        {
            var text = new StringBuilder();
            foreach (var cell in row) cell.AppendText(text);
            return text.ToString().TrimEnd();
        })];
    }

    private static string Label(TerminalCell[] row)
    {
        var text = new StringBuilder();
        foreach (var cell in row) cell.AppendText(text);
        return Regex.Match(text.ToString(), @"^line \d+").Value;
    }

    private static byte[] Serialize(TerminalEmulator.Terminal terminal, int maxBytes = int.MaxValue, TerminalCell[][]? scrollback = null)
        => TerminalGridSerializer.Serialize(
            scrollback ?? terminal.GetScrollback(),
            terminal.GetSnapshot(),
            terminal.Rows,
            terminal.Cols,
            terminal.CursorRow,
            terminal.CursorCol,
            terminal.CursorVisible,
            terminal.CursorShape,
            terminal.IsAlternateScreen,
            terminal.BracketedPasteActive,
            terminal.GetInputReportingModes(),
            maxBytes, terminal.SyncOutputActive);
}
