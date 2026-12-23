using System.Text;
using Moq;
using Pty.Net;
using VibeRails.Services.Terminal;
using VibeRails.Services.Terminal.Consumers;
using Xunit;
using CellAttributes = TerminalEmulator.CellAttributes;
using Emulator = TerminalEmulator.Terminal;
using TerminalPty = VibeRails.Services.Terminal.Terminal;

namespace Tests.Services.Terminal;

/// <summary>VIBE-438. Compare the native window with the PTY's grid, including an outer
/// launch command that occupied the console before the PTY wrote its first byte.</summary>
public sealed class NativeConsoleRelayTests
{
    [Fact]
    public async Task StartupHomesTheFirstPromptAndKeepsWindowControlOutOfTheRelay()
    {
        await using var relay = new Relay();
        var window = new Emulator(30, 7);
        window.Write("old command\r\n[VibeRails] Web viewer\r\n");
        relay.Write("\u001b[1");
        relay.Write("tPS > ");
        window.Write(relay.Read());
        relay.Write("\u001b[1;6Hhello");
        window.Write(relay.Read());

        Assert.Equal("PS > hello", window.GetRowText(0));
        Assert.Equal(relay.Terminal.GetScreenText(), window.GetScreenText());
        Assert.Equal("\u001b[1tPS > \u001b[1;6Hhello", relay.Recorded);
        Assert.Empty(relay.Input.ToArray());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task NativeResizeCorrectsReflowWithoutResettingTheProgramOrTypingIntoIt(bool alternate)
    {
        await using var relay = new Relay();
        var window = new Emulator(30, 7);
        var history = string.Concat(Enumerable.Range(1, 12).Select(i => $"history-{i}\r\n"));
        var modes = (alternate ? "\u001b[?1049h" : "") + "\u001b[?1003;1006;2004h\u001b[?25l\u001b[4 q";
        var text = "\u001b[1;1Habcdefghijklmnopqrstuvwxyz\u001b[3;4H\u001b[1;38;5;214mA界B";
        relay.Write(history + modes + text);
        window.Write(relay.Read());
        var savedHistory = window.GetScrollback().Length;
        Assert.True(savedHistory > 0);

        foreach (var cols in new[] { 18, 34 })
        {
            window.Resize(cols, 7);
            // Simulate the outer console having rewrapped the row and moved the cursor.
            window.Write("\u001b[0m\u001b[2;1Hstale text");
            relay.Resize(cols, 7);
            var paint = relay.Read();
            Assert.DoesNotContain("\u001b[3J", paint);
            Assert.DoesNotContain("\u001b[?1049", paint);
            window.Write(paint);
            Assert.Equal(relay.Terminal.GetScreenText(), window.GetScreenText());
            Assert.Equal((2, 7), (window.CursorRow, window.CursorCol));
            Assert.False(window.CursorVisible);
            Assert.Equal(4, window.CursorShape);
            Assert.Equal(alternate, window.IsAlternateScreen);
            Assert.True(window.BracketedPasteActive);
            Assert.Equal(new[] { 1003, 1006 }, window.GetInputReportingModes());
            Assert.Equal(savedHistory, window.GetScrollback().Length);
            Assert.Equal(CellAttributes.Bold, window.CurrentAttributes);
            Assert.Equal(214, window.CurrentFg.PaletteIndex);
        }

        relay.Write("!");
        window.Write(relay.Read());
        Assert.Equal(relay.Terminal.GetScreenText(), window.GetScreenText());
        Assert.Equal(history + modes + text + "!", relay.Recorded);
        // The old native alternate-screen path scheduled Ctrl+L after 160 ms.
        if (alternate) await Task.Delay(300, TestContext.Current.CancellationToken);
        Assert.Empty(relay.Input.ToArray());
    }

    [Theory]
    [InlineData("A\u001b[38;5;", "214mB", 0)]
    [InlineData("A\u001b]0;title", "\u0007B", 0)]
    [InlineData("A", "🚀B", 2)]
    [InlineData("\u001b[?2026hA", "B\u001b[?2026l", 0)]
    public async Task RepaintWaitsForASafeOutputBoundary(string start, string end, int partialBytes)
    {
        await using var relay = new Relay();
        var bytes = Encoding.UTF8.GetBytes(start + end);
        var split = Encoding.UTF8.GetByteCount(start) + partialBytes;
        relay.Terminal.PublishOutput(bytes.AsMemory(0, split));
        var first = relay.Read();
        relay.Terminal.Resize(24, 7, TerminalIoSource.LocalCli);
        Assert.Empty(relay.Read());
        relay.Terminal.PublishOutput(bytes.AsMemory(split));
        var screen = first + relay.Read();
        Assert.StartsWith("\u001b[2J\u001b[H" + start + end + "\u001b[0m\u001b[1;1H", screen);
        var window = new Emulator(24, 7);
        window.Write(screen);
        Assert.Equal(relay.Terminal.GetScreenText(), window.GetScreenText());
    }

    [Theory]
    [InlineData(PtyConsoleHost.Bundled, true)]
    [InlineData(PtyConsoleHost.None, false)]
    public async Task NoExtraOutputForRedirectionOrOtherHosts(PtyConsoleHost host, bool redirected)
    {
        await using var relay = new Relay(host, redirected);
        relay.Write("prompt> ");
        relay.Resize(24, 6);
        Assert.Equal("prompt> ", relay.Read());
    }

    [Fact]
    public async Task AWebResizeDoesNotRepaintTheNativeWindow()
    {
        await using var relay = new Relay();
        relay.Write("prompt> ");
        relay.Read();
        relay.Terminal.Resize(24, 6, TerminalIoSource.LocalWebUi);
        Assert.Empty(relay.Read());
    }

    private sealed class Relay : IAsyncDisposable, ITerminalConsumer
    {
        private readonly StringWriter output = new();
        private readonly string sessionId = Guid.NewGuid().ToString("N");
        public readonly TerminalPty Terminal;
        private readonly MemoryStream recording = new();
        public string Recorded => Encoding.UTF8.GetString(recording.ToArray());
        public readonly MemoryStream Input = new();

        public Relay(PtyConsoleHost host = PtyConsoleHost.Bundled, bool redirected = false)
        {
            var pty = new Mock<IPtyConnection>();
            pty.SetupGet(p => p.WriterStream).Returns(Input);
            pty.SetupGet(p => p.ConsoleHost).Returns(host);
            Terminal = new TerminalPty(pty.Object, 30, 7);
            Terminal.AttachEmulator();
            Terminal.Subscribe(this);
            Terminal.Subscribe(new ConsoleOutputConsumer(Terminal, output, redirected));
        }

        public void OnOutput(ReadOnlyMemory<byte> data) => recording.Write(data.Span);
        public void Write(string text) => Terminal.PublishOutput(Encoding.UTF8.GetBytes(text));
        public void Resize(int cols, int rows) => TerminalResizeCoordinator.ApplyResize(
            Terminal, Mock.Of<ITerminalStateService>(), sessionId, cols, rows, TerminalIoSource.LocalCli);

        public string Read()
        {
            var text = output.ToString();
            output.GetStringBuilder().Clear();
            return text;
        }

        public async ValueTask DisposeAsync()
        {
            TerminalResizeCoordinator.ClearSession(sessionId);
            await Terminal.DisposeAsync();
            output.Dispose();
            Input.Dispose();
            recording.Dispose();
        }
    }
}
