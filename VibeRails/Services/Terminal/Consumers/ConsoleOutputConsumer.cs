using Serilog;

namespace VibeRails.Services.Terminal.Consumers;

/// <summary>
/// Writes PTY output to the console. Used by the CLI terminal path.
///
/// <para>
/// This is the <b>only</b> consumer that writes to the real OS console, so it is the only place a
/// nested-terminal concern belongs. It runs the stream through
/// <see cref="NativeConsoleOutputFilter"/> first to keep the inner PTY's window-control requests
/// and server-answered queries out of the outer console. Every other
/// consumer — DB recording, web viewer, remote viewer — still receives the unmodified stream.
/// </para>
/// </summary>
public sealed class ConsoleOutputConsumer : ITerminalConsumer
{
    private readonly NativeConsoleOutputFilter _filter;
    private readonly TextWriter _output;
    private readonly Terminal? _nativeTerminal;
    private bool _clearOnFirstOutput;
    private bool _repaintPending;
    private int _loggedDrops;

    /// <summary>Mirrors a native session into the console that launched it.</summary>
    public ConsoleOutputConsumer(Terminal terminal) : this(terminal, Console.Out, Console.IsOutputRedirected) { }

    internal ConsoleOutputConsumer(Terminal terminal, TextWriter output, bool redirected)
    {
        var bundled = terminal.ConsoleHost == Pty.Net.PtyConsoleHost.Bundled;
        _filter = new(bundled);
        _output = output;
        if (!bundled || redirected) return;

        _nativeTerminal = terminal;
        _clearOnFirstOutput = true;
        terminal.Resized += OnResize;
    }

    public void OnOutput(ReadOnlyMemory<byte> data)
    {
        // The pass-through host starts at (1,1). The outer window may still show the
        // launcher's command or Web viewer banner. Erase the viewport, never history.
        if (_clearOnFirstOutput)
        {
            _output.Write("\u001b[2J\u001b[H");
            _clearOnFirstOutput = false;
        }

        var filtered = _filter.Filter(data.Span);
        if (filtered.Length > 0)
            _output.Write(NativeConsoleOutputFilter.Decode(filtered));

        // A resize can split a glyph, an escape sequence or a synchronized redraw.
        // Only insert a repaint once the live output has finished that unit.
        if (_repaintPending) _nativeTerminal!.RenderNativeScreen(Paint);

        // Log the first drop, then at most one line per 50 more — a misbehaving TUI could otherwise
        // flood the log, and this runs once per PTY read. Compare against the last logged count
        // rather than testing for exact values: a single PTY chunk can drop several frames at once,
        // which would step straight over `== 1` and over any `% 50 == 0` milestone.
        var drops = _filter.DroppedFrameCount;
        if (_loggedDrops == 0 ? drops > 0 : drops - _loggedDrops >= 50)
        {
            _loggedDrops = drops;
            Log.Debug(
                "[Terminal] Dropped {Count} XTWINOPS window-control request(s) on the native console relay",
                drops);
        }
    }

    private void OnResize(TerminalIoSource source)
    {
        if (source == TerminalIoSource.LocalCli)
            _nativeTerminal!.RenderNativeScreen(Paint);
    }

    private void Paint(string? screen)
    {
        _repaintPending = screen is null;
        if (screen is not null) _output.Write(screen);
    }

    /// <summary>
    /// Flushes any partial escape sequence the filter is still holding. Without this the tail of a
    /// session — up to <see cref="NativeConsoleOutputFilter.MaxCarryBytes"/> bytes — never reaches
    /// the console.
    /// </summary>
    public void OnClosed()
    {
        if (_nativeTerminal is not null) _nativeTerminal.Resized -= OnResize;
        var pending = _filter.Drain();
        if (pending.Length > 0)
            _output.Write(NativeConsoleOutputFilter.Decode(pending));
    }
}
