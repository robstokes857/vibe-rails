using VibeRails.Services.VCA.Hooks;
using Microsoft.Extensions.DependencyInjection;
using VibeRails.Services.Board;
using VibeRails.Services.GitPreflight;
using Xunit;

namespace Tests.Services.VCA;

public class VcaHookProcessHostTests
{
    [Fact]
    public async Task HookResolvesQualityExemptionsWithoutOpeningBoardUntilTheScan()
    {
        var registrations = new ServiceCollection();
        using var output = new StringWriter();
        using var error = new StringWriter();
        using var input = new StringReader("");
        VcaHookProcessHost.ConfigureServices(registrations, output, error, input, false);
        var opened = false;
        registrations.AddSingleton<IBoardStore>(_ => { opened = true; throw new InvalidOperationException("Unavailable Board"); });
        using var services = registrations.BuildServiceProvider();
        Assert.NotNull(services.GetRequiredService<IGitPreflightPipeline>());
        var exemptions = services.GetRequiredService<CodeQualityExemptionService>();
        Assert.False(opened);
        await Assert.ThrowsAsync<InvalidOperationException>(() => exemptions.GetRulesAsync(Path.GetTempPath(), TestContext.Current.CancellationToken));
        Assert.True(opened);
    }

    [Fact]
    public async Task RedirectedOutputIsUtf8WithoutAByteOrderMark_AndAConsoleKeepsItsWriter()
    {
        // VIBE-375: Git reads hook output as UTF-8; the console's OEM code page garbled · and ─.
        using var stream = new MemoryStream();
        var writer = VcaHookProcessHost.RedirectedUtf8Writer(true, () => stream)!;
        await writer.WriteAsync("VibeRails · Git Guard ─ ✓ é");
        Assert.Equal(System.Text.Encoding.UTF8.GetBytes("VibeRails · Git Guard ─ ✓ é"), stream.ToArray());
        Assert.Null(VcaHookProcessHost.RedirectedUtf8Writer(false, () => throw new InvalidOperationException("A console is never reopened.")));
    }

    [Fact]
    public async Task RunAsync_PreviewMode_RendersHookProgressOutput()
    {
        using var output = new StringWriter();
        using var error = new StringWriter();

        var exitCode = await VcaHookProcessHost.RunAsync(
            ["--vca-hook", "preview", "--demo-duration-ms", "1"],
            output,
            error,
            cancellationToken: TestContext.Current.CancellationToken);

        var text = output.ToString();
        var firstLine = text.Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries).First();

        Assert.Equal(0, exitCode);
        Assert.Equal("VibeRails · Git Guard — Preview", firstLine);
        Assert.Contains("[1/3]", text);
        Assert.Contains("PASS: VCA hook preview completed.", text);
        Assert.Contains("MintLint code health", text);
        // The third step still reports itself so the hook's [n/3] progress stays accurate.
        Assert.Contains("Automated workflows", text);
        Assert.DoesNotContain("Queued", text, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("[pass] Commit allowed", text);
    }

    [Fact]
    public async Task RunAsync_AttachedPopup_ClosesWithoutEnter_WhenCommitIsAllowed()
    {
        using var output = new StringWriter();
        using var error = new StringWriter();
        using var input = new NeverCompletingTextReader();

        var runTask = VcaHookProcessHost.RunAsync(
            [
                "--vca-hook",
                "preview",
                "--demo-duration-ms",
                "1",
                "--console-window-attached"
            ],
            output,
            error,
            input,
            TestContext.Current.CancellationToken);
        var completed = await Task.WhenAny(
            runTask,
            // The attached-console presenter animates all three preview stages. Ten seconds
            // leaves room for that while still failing far before the 30-second Enter pause.
            Task.Delay(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken));

        Assert.Same(runTask, completed);
        Assert.Equal(0, await runTask);
        Assert.DoesNotContain("Press Enter", output.ToString(), StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task PauseForEnterAsync_ReturnsWhenTimeoutElapses()
    {
        using var output = new StringWriter();
        using var input = new NeverCompletingTextReader();

        var pauseTask = VcaHookProcessHost.PauseForEnterAsync(
            output,
            input,
            exitCode: 0,
            timeout: TimeSpan.FromMilliseconds(10),
            TestContext.Current.CancellationToken);
        var completed = await Task.WhenAny(
            pauseTask,
            Task.Delay(TimeSpan.FromSeconds(2), TestContext.Current.CancellationToken));

        Assert.Same(pauseTask, completed);
        await pauseTask;
        // The prompt has to describe the timeout it was actually given. This previously read
        // "auto-closes in 5 seconds" no matter what was passed, so the window's promise and its
        // behaviour could drift apart silently — which is exactly what happened.
        Assert.Contains("auto-closes in 1 second", output.ToString());
    }

    [Fact]
    public void ConsolePauseTimeout_IsLongEnoughToReadStopViolations()
    {
        // The popup's whole purpose is letting the user read why a commit was blocked. Pinned
        // because it was once cut to 5 seconds, which is not enough time to read a violation list.
        Assert.True(
            VcaHookProcessHost.ConsolePauseTimeout >= TimeSpan.FromSeconds(15),
            $"Pause timeout is {VcaHookProcessHost.ConsolePauseTimeout.TotalSeconds:0}s.");

        Assert.Equal(
            "auto-closes in 30 seconds",
            VcaHookProcessHost.DescribeAutoClose(VcaHookProcessHost.ConsolePauseTimeout));
    }

    [Fact]
    public async Task PauseForEnterAsync_AnsiStyle_ShowsCountdownAndClosesOnEnter()
    {
        using var output = new StringWriter();
        using var input = new StringReader(Environment.NewLine);

        await VcaHookProcessHost.PauseForEnterAsync(
            output,
            input,
            exitCode: 0,
            timeout: TimeSpan.FromMinutes(2),
            TestContext.Current.CancellationToken,
            VcaConsoleStyle.Ansi);

        var text = AnsiText.Strip(output.ToString());
        Assert.Contains("VCA check complete.", text);
        Assert.Contains("auto-closes in 2:00", text);
        Assert.Contains("\x1b[", output.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task PauseForEnterAsync_AnsiStyle_ReturnsWhenTimeoutElapses()
    {
        using var output = new StringWriter();
        using var input = new NeverCompletingTextReader();

        var pauseTask = VcaHookProcessHost.PauseForEnterAsync(
            output,
            input,
            exitCode: 1,
            timeout: TimeSpan.FromMilliseconds(10),
            TestContext.Current.CancellationToken,
            VcaConsoleStyle.Ansi);
        var completed = await Task.WhenAny(
            pauseTask,
            Task.Delay(TimeSpan.FromSeconds(2), TestContext.Current.CancellationToken));

        Assert.Same(pauseTask, completed);
        await pauseTask;
        Assert.Contains("VCA check blocked the commit (exit code 1).", output.ToString());
    }

    /// <summary>
    /// VIBE-200: Console.In is a SyncTextReader, whose ReadLineAsync blocks until Enter. The pause
    /// used to await it directly, so the "auto-closes" popup never closed by itself; a stale
    /// "no signing key" window stayed up after a later signature succeeded.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PauseForEnterAsync_TimesOutOnAConsoleStyleSynchronousReader(bool ansi)
    {
        using var output = new StringWriter();
        using var blocking = new BlockingTextReader();
        var input = TextReader.Synchronized(blocking);

        // Task.Run so a regression fails the deadline below instead of hanging the test thread.
        var pauseTask = Task.Run(() => VcaHookProcessHost.PauseForEnterAsync(
            output,
            input,
            exitCode: 1,
            timeout: TimeSpan.FromMilliseconds(50),
            TestContext.Current.CancellationToken,
            ansi ? VcaConsoleStyle.Ansi : VcaConsoleStyle.Plain), TestContext.Current.CancellationToken);
        var completed = await Task.WhenAny(
            pauseTask,
            Task.Delay(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken));

        Assert.Same(pauseTask, completed);
        await pauseTask;
    }

    [Fact]
    public async Task PresenterReadLine_DoesNotBlockTheCallerOnASynchronousReader()
    {
        using var output = new StringWriter();
        using var blocking = new BlockingTextReader();
        var presenter = new VcaConsoleHookPresenter(new VcaHookConsoleOptions(
            output, output, TextReader.Synchronized(blocking), EnableSpinner: false));

        // The call itself has to return a pending read; before the fix it blocked inside the call.
        Task<string?>? readTask = null;
        await Task.Run(() => { readTask = presenter.ReadLineAsync("Press Enter"); }, TestContext.Current.CancellationToken)
            .WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);

        Assert.False(readTask!.IsCompleted);
        blocking.Answer("done");
        Assert.Equal("done", await readTask.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken));
    }

    /// <summary>A reader whose synchronous ReadLine blocks until answered or disposed, like a console.</summary>
    private sealed class BlockingTextReader : TextReader
    {
        private readonly ManualResetEventSlim _ready = new();
        private string? _line;

        public void Answer(string line)
        {
            _line = line;
            _ready.Set();
        }

        public override string? ReadLine()
        {
            _ready.Wait();
            return _line;
        }

        protected override void Dispose(bool disposing)
        {
            _ready.Set();
            base.Dispose(disposing);
        }
    }

    private sealed class NeverCompletingTextReader : TextReader
    {
        private readonly TaskCompletionSource<string?> _completion = new(
            TaskCreationOptions.RunContinuationsAsynchronously);

        public override Task<string?> ReadLineAsync() => _completion.Task;
    }
}
