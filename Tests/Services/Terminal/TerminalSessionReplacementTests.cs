using System.Collections;
using System.Reflection;
using Moq;
using Pty.Net;
using VibeRails.DTOs;
using VibeRails.Services;
using VibeRails.Services.Terminal;
using Xunit;
using TerminalPty = VibeRails.Services.Terminal.Terminal;

namespace Tests.Services.Terminal;

/// <summary>
/// VB-0JWK0-467, third code review. Besides its tabs, a root backend can run one terminal session
/// itself (<c>POST /api/v1/terminal/start</c>). Stopping the backend ends that session too, so it
/// takes part in admitting a replacement by another dashboard: none running, none starting or
/// stopping, and no start accepted afterwards until the replacement is cancelled. The session
/// state is process-wide, hence the collection and the cleanup.
/// </summary>
[Collection("ProcessEnvIsolation")]
public sealed class TerminalSessionReplacementTests : IDisposable
{
    // No runner: a start that got past the refusal would fail on it instead of returning false.
    private readonly TerminalSessionService _service =
        new(Mock.Of<ITerminalStateService>(), null!, Mock.Of<ILocalClientTracker>());

    public void Dispose() => _service.CancelReplacement();

    [Fact]
    public async Task OnceAdmittedTheBackendStartsNoSessionOfItsOwnUntilItIsCancelled()
    {
        Assert.True(_service.TryBeginReplacement());

        // A start that arrives while the new dashboard is still starting.
        Assert.False(await _service.StartSessionAsync(LLM.Codex, "/project"));
        Assert.False(_service.HasActiveSession);
        // One replacement at a time, and the refused one leaves the first in place.
        Assert.False(_service.TryBeginReplacement());
        Assert.False(await _service.StartSessionAsync(LLM.Codex, "/project"));

        _service.CancelReplacement();
        Assert.True(_service.TryBeginReplacement());
    }

    [Fact]
    public async Task ASessionTheBackendRunsItselfRefusesAndLeavesNothingBehind()
    {
        await using var terminal = new TerminalPty(Mock.Of<IPtyConnection>(), 40, 5);
        _service.RegisterExternalTerminal(terminal, "root-session", "/project");
        try
        {
            Assert.True(_service.HasActiveSession);
            Assert.False(_service.TryBeginReplacement());
        }
        finally { await _service.UnregisterTerminalAsync(); }

        // The refusal set nothing: once the session is gone a replacement is admitted.
        Assert.True(_service.TryBeginReplacement());
    }

    // Fourth code review: a session that ended can leave the environment's post-exit steps
    // running. No terminal is active then, and stopping the process would abort them.
    [Fact]
    public void PostExitWorkLeftOverFromASessionThatEndedRefusesUntilItIsDone()
    {
        var contexts = (IDictionary)typeof(TerminalRunner)
            .GetField("s_postStepContexts", BindingFlags.NonPublic | BindingFlags.Static)!.GetValue(null)!;
        var id = $"replacement-{Guid.NewGuid():N}";
        contexts[id] = Activator.CreateInstance(
            typeof(TerminalRunner).GetNestedType("PostStepContext", BindingFlags.NonPublic)!, 17, "env", "/project")!;
        try
        {
            Assert.False(_service.HasActiveSession);
            Assert.False(_service.TryBeginReplacement());
        }
        finally { contexts.Remove(id); }

        Assert.True(_service.TryBeginReplacement());
    }

    [Fact]
    public void ASessionThatIsStartingOrStoppingRefuses()
    {
        // A start holds the lifecycle gate before it publishes its terminal, so "no session" is
        // not yet an answer.
        var gate = (SemaphoreSlim)typeof(TerminalSessionService)
            .GetField("s_lifecycleGate", BindingFlags.NonPublic | BindingFlags.Static)!.GetValue(null)!;
        Assert.True(gate.Wait(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken));
        try
        {
            Assert.False(_service.TryBeginReplacement());
        }
        finally { gate.Release(); }

        Assert.True(_service.TryBeginReplacement());
    }
}
