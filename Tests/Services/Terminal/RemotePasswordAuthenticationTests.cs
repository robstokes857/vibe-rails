using System.Text;
using Moq;
using Pty.Net;
using VibeRails.Auth;
using VibeRails.DB;
using VibeRails.Interfaces;
using VibeRails.Services;
using VibeRails.Services.AgentTools;
using VibeRails.Services.Environments.Steps;
using VibeRails.Services.LlmProxy;
using VibeRails.Services.Terminal;
using VibeRails.Services.Terminal.Consumers;
using VibeRails.Utils;
using Xunit;
using TerminalPty = VibeRails.Services.Terminal.Terminal;

namespace Tests.Services.Terminal;

public sealed class RemotePasswordAuthenticationTests
{
    [Theory]
    [InlineData("1234")]
    [InlineData("123456")]
    [InlineData("Summer7")]
    [InlineData("  Summer7  ")]
    [InlineData("秘密の鍵7")]
    [InlineData("x")]
    public async Task LegacyAndPasswordLoginSurviveBothReconnectsWithoutTypingCredentials(string credential)
    {
        await using var fixture = new Fixture(credential);
        fixture.Input(credential);
        Assert.Equal(TerminalControlProtocol.Unlocked, fixture.Controls.Last());
        Assert.NotEmpty(fixture.Output);
        Assert.Equal(1, fixture.Takeovers);

        fixture.Output.Clear();
        fixture.Relay.BrowserDisconnected();
        fixture.Input("wrong");
        Assert.Equal(TerminalControlProtocol.Locked, fixture.Controls.Last());
        Assert.Empty(fixture.Output);
        fixture.Input(credential);
        Assert.Equal(TerminalControlProtocol.Unlocked, fixture.Controls.Last());

        fixture.Output.Clear();
        fixture.Relay.Reconnected();
        Assert.Equal(TerminalControlProtocol.Locked, fixture.Controls.Last());
        Assert.Empty(fixture.Output);
        fixture.Input(credential);
        Assert.Equal(TerminalControlProtocol.Unlocked, fixture.Controls.Last());
        Assert.NotEmpty(fixture.Output);

        // A late/repeated credential frame is consumed even after authorization.
        fixture.Input(credential);
        Assert.Equal(0, fixture.PtyInput.Length);
        Assert.Equal(TimeSpan.Zero, fixture.Lockout.RemainingLockout);
    }

    // VIBE-316: the third wrong guess used to stop the terminal host. Now remote unlocking is
    // locked out and the viewer is sent away; the terminal keeps running.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ThirdFailureLocksOutRemoteUnlockingAfterBrowserAndRelayReconnects(bool relayFirst)
    {
        await using var fixture = new Fixture("Correct7");
        fixture.Input("Wrong1");
        fixture.Reconnect(relayFirst);
        fixture.Input("Wrong2");
        fixture.Reconnect(!relayFirst);
        Assert.Equal(TimeSpan.Zero, fixture.Lockout.RemainingLockout);
        fixture.Input("Wrong3");

        Assert.StartsWith(TerminalControlProtocol.DisconnectBrowserCommand + ":", fixture.Controls.Last());
        Assert.Contains("Try again in 15 minutes", fixture.Controls.Last(), StringComparison.Ordinal);
        Assert.InRange(fixture.Lockout.RemainingLockout, RemotePinLockout.State.FirstLockout - TimeSpan.FromMinutes(1), RemotePinLockout.State.FirstLockout);
        Assert.Empty(fixture.Output);
        Assert.Equal(0, fixture.PtyInput.Length);

        // While locked out even the right password is not checked, and nothing is unlocked.
        var checks = fixture.Verifications;
        fixture.Reconnect(relayFirst);
        fixture.Input("Correct7");
        Assert.Equal(checks, fixture.Verifications);
        Assert.DoesNotContain(TerminalControlProtocol.Unlocked, fixture.Controls);
        Assert.StartsWith(TerminalControlProtocol.DisconnectBrowserCommand + ":", fixture.Controls.Last());
        Assert.Empty(fixture.Output);
        Assert.False(fixture.TerminalHasExited);
    }

    [Fact]
    public async Task OnlySuccessfulLoginResetsFailuresAndMissingCredentialDoesNotConsumeBudget()
    {
        await using var fixture = new Fixture("Correct7");
        fixture.Input("Wrong1");
        fixture.Input("Wrong2");
        fixture.Input("Correct7");
        fixture.Reconnect(true);
        fixture.Configured = false;
        for (var i = 0; i < 5; i++) fixture.Input("anything");
        fixture.Configured = true;
        fixture.Input("Wrong1");
        fixture.Reconnect(false);
        fixture.Input("Wrong2");
        Assert.Equal(TimeSpan.Zero, fixture.Lockout.RemainingLockout);
        fixture.Input("Wrong3");
        Assert.True(fixture.Lockout.RemainingLockout > TimeSpan.Zero);
    }

    [Fact]
    public async Task BoundsMalformedUtf8AndExactWhitespaceUseTheSameFailureBudget()
    {
        await using var fixture = new Fixture("  Correct7  ");
        fixture.Input("Correct7"); // No trimming during verification.
        fixture.Input(new string('a', 129));
        var invalidUtf8 = Encoding.ASCII.GetBytes(TerminalControlProtocol.PinResponse).Concat(new byte[] { 0xff }).ToArray();
        fixture.Relay.Receive(invalidUtf8);
        Assert.True(fixture.Lockout.RemainingLockout > TimeSpan.Zero);
        Assert.Equal(1, fixture.Verifications); // Oversized and invalid encodings never reach PBKDF2.
        Assert.Equal(0, fixture.PtyInput.Length);
    }

    [Fact]
    public async Task MaximumUtf8CredentialAuthenticates()
    {
        var credential = new string('界', 128);
        await using var fixture = new Fixture(credential);
        fixture.Input(credential);
        Assert.Equal(TerminalControlProtocol.Unlocked, fixture.Controls.Last());
    }

    // VIBE-316: every tab is its own process, and each new session used to bring a fresh budget.
    // Two lockouts over one file stand for two tab processes on the same computer.
    [Fact]
    public async Task EverySessionOnTheComputerSharesOneBudget()
    {
        var directory = Path.Combine(Path.GetTempPath(), "remote-pin-lockout-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            var path = Path.Combine(directory, RemotePinLockout.FileName);
            await using var first = new Fixture("Correct7", new RemotePinLockout(path));
            await using var second = new Fixture("Correct7", new RemotePinLockout(path));

            first.Input("Wrong1");
            first.Input("Wrong2");
            second.Input("Wrong3");
            Assert.StartsWith(TerminalControlProtocol.DisconnectBrowserCommand + ":", second.Controls.Last());

            // The other session, in another process, is locked out too.
            var checks = first.Verifications;
            first.Input("Correct7");
            Assert.Equal(checks, first.Verifications);
            Assert.DoesNotContain(TerminalControlProtocol.Unlocked, first.Controls);
            Assert.StartsWith(TerminalControlProtocol.DisconnectBrowserCommand + ":", first.Controls.Last());
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    // VIBE-316: Remote Access turned off (or the key removed) in another process. The next frame
    // locks an unlocked viewer, and a password is not checked or charged while it is off.
    [Fact]
    public async Task RemoteAccessTurnedOffElsewhereLocksTheViewerOnItsNextFrame()
    {
        await using var fixture = new Fixture("Correct7");
        fixture.Input("Correct7");
        Assert.Equal(TerminalControlProtocol.Unlocked, fixture.Controls.Last());

        fixture.Configured = false;
        fixture.TypeKeys("ls\r");
        Assert.Equal(TerminalControlProtocol.Locked, fixture.Controls.Last());
        Assert.Equal(0, fixture.PtyInput.Length);

        fixture.Output.Clear();
        fixture.TerminalOutput("secret output");
        Assert.Empty(fixture.Output);

        var checks = fixture.Verifications;
        fixture.Input("Correct7");
        Assert.Equal(checks, fixture.Verifications);
        Assert.Equal(TimeSpan.Zero, fixture.Lockout.RemainingLockout);
    }

    // VIBE-316: the viewer was locked only when its disconnect handler got the gate. While another
    // handler held it, output kept going to whoever the relay served next.
    [Theory]
    [InlineData("browser")]
    [InlineData("socket")]
    public async Task NoOutputLeavesOnceTheViewerIsGoneEvenWhileAHandlerHoldsTheGate(string how)
    {
        await using var fixture = new Fixture("Correct7");
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        fixture.OnTakeover = () => release.Task; // Holds the gate inside the unlock, after unlocking.
        fixture.Input("Correct7");
        Assert.Equal(TerminalControlProtocol.Unlocked, fixture.Controls.Last());

        fixture.TerminalOutput("while the viewer is here");
        Assert.NotEmpty(fixture.Output);
        fixture.Output.Clear();

        if (how == "browser") fixture.Relay.BrowserDisconnected();
        else fixture.Relay.Disconnected();
        fixture.TerminalOutput("after the viewer left");
        Assert.Empty(fixture.Output);

        release.SetResult();
        await fixture.WaitForGateAsync();
        fixture.TerminalOutput("after the handlers ran");
        Assert.Empty(fixture.Output);
    }

    // VIBE-316: a password frame from the previous viewer, still waiting for the gate when the
    // socket dropped, must not unlock whoever is served next.
    [Fact]
    public async Task APasswordFromAViewerThatHasGoneNeverUnlocksTheNextOne()
    {
        await using var fixture = new Fixture("Correct7");
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        fixture.BlockVerification = release.Task;
        var holding = Task.Run(() => fixture.Input("Wrong1")); // Holds the gate while it is checked.
        await fixture.WaitForVerificationsAsync(1);
        fixture.Input("Correct7"); // Waits for the gate.

        fixture.Relay.Disconnected();
        release.SetResult();
        await holding;
        await fixture.WaitForGateAsync();

        Assert.Equal(1, fixture.Verifications); // The waiting frame was never checked.
        Assert.DoesNotContain(TerminalControlProtocol.Unlocked, fixture.Controls);
        fixture.TerminalOutput("output");
        Assert.Empty(fixture.Output);
    }

    [Fact]
    public async Task DisablingRemoteAccessDuringVerificationKeepsTheViewerLocked()
    {
        await using var fixture = new Fixture("Correct7");
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        fixture.BlockVerification = release.Task;
        var checking = Task.Run(() => fixture.Input("Correct7"), TestContext.Current.CancellationToken);
        await fixture.WaitForVerificationsAsync(1);

        Volatile.Write(ref fixture.Configured, false);
        release.SetResult();
        await checking;
        fixture.TerminalOutput("private output");

        Assert.DoesNotContain(TerminalControlProtocol.Unlocked, fixture.Controls);
        Assert.Empty(fixture.Output);
        Assert.Equal(0, fixture.Takeovers);
    }

    [Fact]
    public async Task APasswordCheckedWhileItsViewerLeftDoesNotUnlock()
    {
        await using var fixture = new Fixture("Correct7");
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        fixture.BlockVerification = release.Task;
        var checking = Task.Run(() => fixture.Input("Correct7"));
        await fixture.WaitForVerificationsAsync(1);

        fixture.Relay.BrowserDisconnected();
        release.SetResult();
        await checking;
        await fixture.WaitForGateAsync();

        Assert.Equal(1, fixture.Verifications);
        Assert.DoesNotContain(TerminalControlProtocol.Unlocked, fixture.Controls);
        fixture.TerminalOutput("output");
        Assert.Empty(fixture.Output);
        // The password was right: the budget starts over all the same.
        Assert.Equal(TimeSpan.Zero, fixture.Lockout.RemainingLockout);
    }

    private sealed class Fixture : IAsyncDisposable
    {
        internal readonly FakeRelay Relay = new();
        internal readonly MemoryStream PtyInput = new();
        internal readonly RemotePinLockout Lockout;
        private readonly TerminalPty terminal;
        private int verifications;
        internal bool Configured = true;
        internal int Takeovers;
        internal Func<Task> OnTakeover = () => Task.CompletedTask;
        internal Task? BlockVerification;

        // A handler can finish sending its lock prompt while the test checks earlier frames.
        internal string[] Controls { get { lock (Relay.Controls) return Relay.Controls.ToArray(); } }
        internal List<byte[]> Output => Relay.Output;
        internal int Verifications => Volatile.Read(ref verifications);
        internal bool TerminalHasExited => terminal.HasExited;

        internal Fixture(string credential, RemotePinLockout? lockout = null)
        {
            Lockout = lockout ?? new RemotePinLockout();
            var (salt, hash) = Hasher.Hash(credential);
            var pty = new Mock<IPtyConnection>();
            pty.SetupGet(p => p.WriterStream).Returns(PtyInput);
            terminal = new TerminalPty(pty.Object, 80, 24);
            var runner = new TerminalRunner(Mock.Of<ITerminalStateService>(), Mock.Of<ICommandService>(),
                Mock.Of<ILocalToolApiContext>(), Mock.Of<ILlmProxySessionState>(), Mock.Of<IAutomationConsumer>(),
                Mock.Of<IRepository>(), Mock.Of<IEnvironmentStepRunner>(), Mock.Of<IAppEventBus>());
            runner.AttachRemoteViewer(terminal, Relay, "fixture-session", "Fixture", _ =>
                { Takeovers++; return OnTakeover(); }, () => Volatile.Read(ref Configured),
                value =>
                {
                    Interlocked.Increment(ref verifications);
                    BlockVerification?.Wait(TimeSpan.FromSeconds(10));
                    return Hasher.Verify(value, salt, hash);
                }, Lockout);
        }

        internal void Input(string credential) =>
            Relay.Receive(Encoding.UTF8.GetBytes(TerminalControlProtocol.PinResponse + credential));

        internal void TypeKeys(string keys) => Relay.Receive(Encoding.UTF8.GetBytes(keys));

        internal void TerminalOutput(string text) => terminal.PublishOutput(Encoding.UTF8.GetBytes(text));

        internal void Reconnect(bool relay)
        {
            if (relay) Relay.Reconnected();
            else Relay.BrowserDisconnected();
        }

        internal async Task WaitForVerificationsAsync(int count)
        {
            var deadline = DateTime.UtcNow.AddSeconds(10);
            while (Verifications < count && DateTime.UtcNow < deadline)
                await Task.Delay(10, TestContext.Current.CancellationToken);
            Assert.Equal(count, Verifications);
        }

        // A reconnect always ends in a forced lock prompt, sent under the gate after every handler
        // queued before it (SemaphoreSlim serves waiters in order). It locks the viewer, so call it
        // only to wait, after the state under test has been decided.
        internal async Task WaitForGateAsync()
        {
            int before;
            lock (Relay.Controls) before = Relay.Controls.Count;
            Relay.Reconnected();
            var deadline = DateTime.UtcNow.AddSeconds(10);
            while (DateTime.UtcNow < deadline)
            {
                lock (Relay.Controls)
                {
                    if (Relay.Controls.Count > before) return;
                }
                await Task.Delay(10, TestContext.Current.CancellationToken);
            }
            Assert.Fail("The remote viewer's handlers did not finish.");
        }

        public async ValueTask DisposeAsync()
        {
            BlockVerification = null;
            await terminal.DisposeAsync();
            PtyInput.Dispose();
        }
    }

    /// <summary>A relay connection whose events the test raises itself, from any thread.</summary>
    internal sealed class FakeRelay : IRemoteTerminalConnection
    {
        internal readonly List<string> Controls = [];
        internal readonly List<byte[]> Output = [];

        public event Action<byte[]>? OnInputReceived;
        public event Action? OnReplayRequested;
        public event Action? OnBrowserDisconnected;
        public event Action? OnReconnected;
        public event Action? OnDisconnected;
        public event Action<int, int>? OnResizeRequested;
        public event Action<string, string?>? OnCommandReceived;
        public bool IsConnected => true;

        internal void Receive(byte[] frame) => OnInputReceived?.Invoke(frame);
        internal void BrowserDisconnected() => OnBrowserDisconnected?.Invoke();
        internal void Reconnected() => OnReconnected?.Invoke();
        internal void Disconnected() => OnDisconnected?.Invoke();
        internal void ReplayRequested() => OnReplayRequested?.Invoke();
        internal void ResizeRequested(int cols, int rows) => OnResizeRequested?.Invoke(cols, rows);
        internal void CommandReceived(string command, string? payload) => OnCommandReceived?.Invoke(command, payload);

        public Task ConnectAsync(string sessionId, CancellationToken ct) => Task.CompletedTask;

        public Task SendOutputAsync(ReadOnlyMemory<byte> data)
        {
            lock (Output) Output.Add(data.ToArray());
            return Task.CompletedTask;
        }

        public Task SendControlAsync(string message)
        {
            lock (Controls) Controls.Add(message);
            return Task.CompletedTask;
        }

        public Task SendCommandAsync(string command, string? payload = null) =>
            SendControlAsync(TerminalControlProtocol.BuildCommand(command, payload));

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
