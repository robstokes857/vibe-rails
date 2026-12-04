using Microsoft.Extensions.DependencyInjection;
using Moq;
using VibeRails.DB;
using VibeRails.DTOs;
using VibeRails.Jobs;
using VibeRails.Services.Board;
using VibeRails.Services.Integrations.VibeCodeRemote;
using Xunit;

namespace Tests.Jobs;

/// <summary>
/// VIBE-388 (owner decision 2026-12-04): terminal-tab, vb --env, Quick Launch and Board sessions keep uploading; Action steps and
/// Automation scripts never do; an LLM Automation run uploads only when it is linked to a card.
/// </summary>
public sealed partial class SessionDataDrainJobTests
{
    [Theory]
    [InlineData("terminal_cli", "Claude", "Upload")]
    [InlineData("terminal_cli", "Shell", "Upload")]
    [InlineData("command_line", "Codex", "Upload")]
    [InlineData("terminal_launch", "Antigravity", "Upload")]
    [InlineData("board", "Claude", "Upload")]
    [InlineData(null, "Shell", "Upload")]
    [InlineData("automation", "Shell", "Skip")]
    [InlineData("automation", "shell", "Skip")]
    [InlineData("automation", "Codex", "UploadIfCardLinked")]
    [InlineData("automation", "grok", "UploadIfCardLinked")]
    public void Policy_SkipsOnlyAutomationNoise(string? source, string cli, string expected) =>
        Assert.Equal(expected, SessionUploadPolicy.For(source, cli).ToString());

    [Fact]
    public async Task ExecuteJob_StampsAutomationNoiseAndUploadsTheNextSessionInTheSameTick()
    {
        var repository = new Mock<IRepository>(MockBehavior.Strict);
        SetupSharedQueueEmpty(repository);
        repository.SetupSequence(repo => repo.GetOldestUnexportedSessionAsync(
                Now.UtcDateTime - SessionDataDrainJob.SessionSettleDelay, Now.UtcDateTime, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new UnexportedSessionRef("action-step", 0, "automation", "Shell"))
            .ReturnsAsync(new UnexportedSessionRef("commit-preset", 0, "automation", "Codex"))
            .ReturnsAsync(new UnexportedSessionRef("terminal-tab", 0, "terminal_cli", "Claude"));
        repository.Setup(repo => repo.MarkSessionExportSkippedAsync("action-step", Now.UtcDateTime, It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);
        repository.Setup(repo => repo.MarkSessionExportSkippedAsync("commit-preset", Now.UtcDateTime, It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);
        var board = new Mock<IBoardStore>(MockBehavior.Strict);
        board.Setup(b => b.GetSessionCardLinksAsync("commit-preset", It.IsAny<CancellationToken>()))
            .ReturnsAsync([]);
        var exporter = ConfiguredExportService();
        exporter.Setup(e => e.ExportSessionAsync("terminal-tab", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new SessionDataExportResult(SessionDataExportStatus.Success, "terminal-tab"));
        using var services = BuildServices(repository.Object, board.Object);

        await InvokeExecuteJobAsync(CreateJob(services, exporter.Object), TestContext.Current.CancellationToken);

        repository.VerifyAll();
        // A Shell Action step is decided without asking the Board; a person's session is never checked.
        board.Verify(b => b.GetSessionCardLinksAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Once);
        exporter.Verify(e => e.ExportSessionAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Once);
        exporter.VerifyAll();
    }

    [Fact]
    public async Task ExecuteJob_UploadsAnAutomationRunLinkedToACard()
    {
        var repository = new Mock<IRepository>(MockBehavior.Strict);
        SetupSelection(repository, new UnexportedSessionRef("lane-review", 0, "automation", "Codex"));
        var board = new Mock<IBoardStore>(MockBehavior.Strict);
        board.Setup(b => b.GetSessionCardLinksAsync("lane-review", It.IsAny<CancellationToken>()))
            .ReturnsAsync([new BoardSessionCardLink("VB-ABCDE-1", "VIBE-1", "automation", "base:codex")]);
        var exporter = ConfiguredExportService();
        exporter.Setup(e => e.ExportSessionAsync("lane-review", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new SessionDataExportResult(SessionDataExportStatus.Success, "lane-review"));
        using var services = BuildServices(repository.Object, board.Object);

        await InvokeExecuteJobAsync(CreateJob(services, exporter.Object), TestContext.Current.CancellationToken);

        exporter.VerifyAll();
        repository.Verify(repo => repo.MarkSessionExportSkippedAsync(
            It.IsAny<string>(), It.IsAny<DateTime>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task ExecuteJob_UploadsWhenTheBoardCannotSayWhetherTheRunIsLinked()
    {
        var repository = new Mock<IRepository>(MockBehavior.Strict);
        SetupSelection(repository, new UnexportedSessionRef("unknown-links", 0, "automation", "Codex"));
        var board = new Mock<IBoardStore>(MockBehavior.Strict);
        board.Setup(b => b.GetSessionCardLinksAsync("unknown-links", It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("board.db is locked"));
        var exporter = ConfiguredExportService();
        exporter.Setup(e => e.ExportSessionAsync("unknown-links", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new SessionDataExportResult(SessionDataExportStatus.Success, "unknown-links"));
        using var services = BuildServices(repository.Object, board.Object);

        await InvokeExecuteJobAsync(CreateJob(services, exporter.Object), TestContext.Current.CancellationToken);

        exporter.VerifyAll();
        repository.Verify(repo => repo.MarkSessionExportSkippedAsync(
            It.IsAny<string>(), It.IsAny<DateTime>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task ExecuteJob_StopsWhenAnotherBackendDecidedTheSessionFirst()
    {
        var repository = new Mock<IRepository>(MockBehavior.Strict);
        SetupSelection(repository, new UnexportedSessionRef("raced", 0, "automation", "Shell"));
        repository.Setup(repo => repo.MarkSessionExportSkippedAsync("raced", Now.UtcDateTime, It.IsAny<CancellationToken>()))
            .ReturnsAsync(false);
        var exporter = ConfiguredExportService();
        using var services = BuildServices(repository.Object, Mock.Of<IBoardStore>(MockBehavior.Strict));

        await InvokeExecuteJobAsync(CreateJob(services, exporter.Object), TestContext.Current.CancellationToken);

        repository.Verify(repo => repo.GetOldestUnexportedSessionAsync(
            It.IsAny<DateTime>(), It.IsAny<DateTime>(), It.IsAny<CancellationToken>()), Times.Once);
        exporter.Verify(e => e.ExportSessionAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task ExecuteJob_StampsAtMostTheCapInOneTick()
    {
        var repository = new Mock<IRepository>(MockBehavior.Strict);
        SetupSharedQueueEmpty(repository);
        var next = 0;
        repository.Setup(repo => repo.GetOldestUnexportedSessionAsync(
                It.IsAny<DateTime>(), It.IsAny<DateTime>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => new UnexportedSessionRef($"action-{next++}", 0, "automation", "Shell"));
        repository.Setup(repo => repo.MarkSessionExportSkippedAsync(
                It.IsAny<string>(), It.IsAny<DateTime>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);
        var exporter = ConfiguredExportService();
        using var services = BuildServices(repository.Object, Mock.Of<IBoardStore>(MockBehavior.Strict));

        await InvokeExecuteJobAsync(CreateJob(services, exporter.Object), TestContext.Current.CancellationToken);

        repository.Verify(repo => repo.MarkSessionExportSkippedAsync(
            It.IsAny<string>(), It.IsAny<DateTime>(), It.IsAny<CancellationToken>()), Times.Exactly(SessionDataDrainJob.MaxSkipsPerTick));
        exporter.Verify(e => e.ExportSessionAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    private static void SetupSharedQueueEmpty(Mock<IRepository> repository) =>
        repository.Setup(repo => repo.GetNextSharedSessionAsync(It.IsAny<IReadOnlyList<string>>(), Now.UtcDateTime,
            It.IsAny<CancellationToken>())).ReturnsAsync((UnexportedSessionRef?)null);

    private static ServiceProvider BuildServices(IRepository repository, IBoardStore board) =>
        new ServiceCollection()
            .AddSingleton(repository)
            .AddSingleton(board)
            .BuildServiceProvider();
}
