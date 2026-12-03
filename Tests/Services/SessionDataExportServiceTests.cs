using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.IO.Compression;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using VibeRails.DB;
using VibeRails.DTOs;
using VibeRails.Services.Integrations.VibeCodeRemote;
using VibeRails.Utils;
using Xunit;

namespace Tests.Services;

[Collection("ProcessEnvIsolation")]
public sealed class SessionDataExportServiceTests : IDisposable
{
    private const string ApiKey = "session-export-api-key";
    private const string ComputerName = "test computer/α";
    private readonly UploadFeatureLogRecorder _featureLog = new();

    private readonly string _originalApiKey = ParserConfigs.GetApiKey();
    private readonly string _originalStatePath = ParserConfigs.GetStatePath();
    private readonly string _testRoot = Path.Combine(
        Path.GetTempPath(),
        $"viberails-session-export-service-tests-{Guid.NewGuid():N}");

    public SessionDataExportServiceTests()
    {
        Directory.CreateDirectory(_testRoot);
        ParserConfigs.SetApiKey(ApiKey);
        ParserConfigs.SetStatePath(Path.Combine(_testRoot, "state.db"));
    }

    [Theory]
    [InlineData(HttpStatusCode.OK, "already_exists")]
    [InlineData(HttpStatusCode.Created, "stored")]
    public async Task ExportSessionAsync_ExactAcknowledgement_MarksAndDeletesSpool(
        HttpStatusCode responseStatus,
        string acknowledgementStatus)
    {
        var sourceId = Guid.NewGuid();
        var sessionId = sourceId.ToString("D");
        var envelope = Encoding.UTF8.GetBytes(
            "{\"kind\":\"session\",\"value\":\"small\"}");
        var repository = new Mock<ISessionArchiveReader>(MockBehavior.Strict);
        SetupEnvelopeWrite(
            repository,
            sessionId,
            sourceId,
            () => envelope);
        repository
            .Setup(repo => repo.AcknowledgeSessionExportAsync(CurrentKeys(),
                sessionId,
                It.Is<DateTime>(value => value.Kind == DateTimeKind.Utc),
                It.IsAny<string?>(),
                It.IsAny<long?>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);
        using var services = BuildServices(repository.Object);
        var handler = new SingleUploadHandler(
            responseStatus,
            sourceId,
            acknowledgementStatus);
        using var client = new HttpClient(handler);
        var service = CreateService(client, services);

        var result = await service.ExportSessionAsync(
            sessionId,
            TestContext.Current.CancellationToken);

        Assert.Equal(SessionDataExportStatus.Success, result.Status);
        _featureLog.AssertAttempt(sessionId, "succeeded");
        var request = Assert.IsType<RequestSnapshot>(handler.Request);
        Assert.Equal(HttpMethod.Post, request.Method);
        Assert.Equal($"/api/v1/data-exports/sessions/{sessionId}", request.Uri.AbsolutePath);
        Assert.Equal(ApiKey, request.ApiKey);
        Assert.Equal(Uri.EscapeDataString(ComputerName), request.ComputerName);
        Assert.Equal("3", request.SchemaVersion);
        Assert.Equal("application/octet-stream", request.ContentType);
        Assert.Equal(request.Body.LongLength, request.ContentLength);
        var expectedSha = Convert.ToHexStringLower(SHA256.HashData(request.Body));
        Assert.Equal(expectedSha, request.ContentSha256);
        Assert.Equal(expectedSha, result.Sha256);
        Assert.Equal(envelope, await DecompressAsync(request.Body));
        Assert.False(File.Exists(SpoolPath(sourceId)));
        repository.Verify(repo => repo.WriteSessionExportAsync(
            sessionId, It.IsAny<Stream>(), It.IsAny<CancellationToken>()), Times.Once);
        repository.Verify(repo => repo.AcknowledgeSessionExportAsync(CurrentKeys(),
            sessionId, It.IsAny<DateTime>(), It.IsAny<string?>(), It.IsAny<long?>(), It.IsAny<CancellationToken>()), Times.Once);
        repository.Verify(repo => repo.CanExportSessionToKeyAsync(It.IsAny<string>(),
            CurrentKeys(), It.IsAny<CancellationToken>()), Times.AtMostOnce);
        repository.Verify(repo => repo.SessionAwaitsExportAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.AtMostOnce);
        repository.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task ExportSessionAsync_ChangedAccountCannotSendPendingSharedSession()
    {
        var id = Guid.NewGuid().ToString("D");
        var repo = new Mock<ISessionArchiveReader>(MockBehavior.Strict);
        using var services = BuildServices(repo.Object);
        repo.Setup(r => r.CanExportSessionToKeyAsync(id, CurrentKeys(),
            It.IsAny<CancellationToken>())).ReturnsAsync(false);
        using var client = new HttpClient(new UnreachableHandler());
        Assert.Equal(SessionDataExportStatus.NotFound,
            (await CreateService(client, services).ExportSessionAsync(id, TestContext.Current.CancellationToken)).Status);
        repo.Verify(r => r.WriteSessionExportAsync(It.IsAny<string>(), It.IsAny<Stream>(),
            It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task ExportSessionAsync_AccountChangesDuringUpload_AcknowledgesCapturedKeyAndRetainsOtherPendingSpool()
    {
        var id = Guid.NewGuid();
        var sessionId = id.ToString("D");
        var repo = new Mock<ISessionArchiveReader>(MockBehavior.Strict);
        SetupEnvelopeWrite(repo, sessionId, id, () => Encoding.UTF8.GetBytes("shared replay"),
            () => ParserConfigs.SetApiKey("replacement-fixture-key"));
        repo.Setup(r => r.AcknowledgeSessionExportAsync(CurrentKeys(),
            sessionId, It.IsAny<DateTime>(), It.IsAny<string?>(), It.IsAny<long?>(), It.IsAny<CancellationToken>())).ReturnsAsync(true);
        repo.Setup(r => r.SessionAwaitsExportAsync(sessionId, It.IsAny<CancellationToken>())).ReturnsAsync(true);
        using var services = BuildServices(repo.Object);
        var handler = new SingleUploadHandler(HttpStatusCode.Created, id, "stored");
        using var client = new HttpClient(handler);
        var service = CreateService(client, services);
        Assert.Equal(SessionDataExportStatus.Success,
            (await service.ExportSessionAsync(sessionId, TestContext.Current.CancellationToken)).Status);
        Assert.Equal(ApiKey, handler.Request!.ApiKey);
        Assert.True(File.Exists(SpoolPath(id)));
        Assert.Equal(0, await service.SweepOrphanedSpoolAsync(TestContext.Current.CancellationToken));
        repo.Verify(r => r.AcknowledgeSessionExportAsync(CurrentKeys(),
            sessionId, It.IsAny<DateTime>(), It.IsAny<string?>(), It.IsAny<long?>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task ExportSessionAsync_ExactAcknowledgement_RecordsTheEnvelopesProxyProof()
    {
        var sourceId = Guid.NewGuid();
        var sessionId = sourceId.ToString("D");
        var envelope = Encoding.UTF8.GetBytes(
            "{\"kind\":\"session\",\"value\":\"small\"}");
        var repository = new Mock<ISessionArchiveReader>(MockBehavior.Strict);
        SetupEnvelopeWrite(
            repository,
            sessionId,
            sourceId,
            () => envelope,
            proxyCoverage: "included",
            proxyMaxRowId: 7);
        repository
            .Setup(repo => repo.AcknowledgeSessionExportAsync(CurrentKeys(),
                sessionId, It.IsAny<DateTime>(), "included", 7L, It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);
        using var services = BuildServices(repository.Object);
        var handler = new SingleUploadHandler(HttpStatusCode.Created, sourceId, "stored");
        using var client = new HttpClient(handler);
        var service = CreateService(client, services);

        var result = await service.ExportSessionAsync(
            sessionId,
            TestContext.Current.CancellationToken);

        Assert.Equal(SessionDataExportStatus.Success, result.Status);
        repository.Verify(repo => repo.WriteSessionExportAsync(
            sessionId, It.IsAny<Stream>(), It.IsAny<CancellationToken>()), Times.Once);
        // Retention may prune exactly what this envelope carried: its coverage and the snapshot's
        // largest rowid, as reported by the repository that streamed it.
        repository.Verify(repo => repo.AcknowledgeSessionExportAsync(CurrentKeys(),
            sessionId, It.IsAny<DateTime>(), "included", 7L, It.IsAny<CancellationToken>()), Times.Once);
        repository.Verify(repo => repo.CanExportSessionToKeyAsync(It.IsAny<string>(),
            CurrentKeys(), It.IsAny<CancellationToken>()), Times.AtMostOnce);
        repository.Verify(repo => repo.SessionAwaitsExportAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.AtMostOnce);
        repository.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task ExportSessionAsync_AckButLocalMarkFails_DeletesSpool()
    {
        var sourceId = Guid.NewGuid();
        var sessionId = sourceId.ToString("D");
        var repository = new Mock<ISessionArchiveReader>(MockBehavior.Strict);
        SetupEnvelopeWrite(
            repository,
            sessionId,
            sourceId,
            () => Encoding.UTF8.GetBytes("{\"kind\":\"session\",\"value\":\"row-gone\"}"));
        repository
            .Setup(repo => repo.AcknowledgeSessionExportAsync(CurrentKeys(),
                sessionId,
                It.Is<DateTime>(value => value.Kind == DateTimeKind.Utc),
                It.IsAny<string?>(),
                It.IsAny<long?>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(false);
        using var services = BuildServices(repository.Object);
        var handler = new SingleUploadHandler(
            HttpStatusCode.Created,
            sourceId,
            "stored");
        using var client = new HttpClient(handler);
        var service = CreateService(client, services);

        var result = await service.ExportSessionAsync(
            sessionId,
            TestContext.Current.CancellationToken);

        Assert.Equal(SessionDataExportStatus.Failed, result.Status);
        var log = _featureLog.AssertAttempt(sessionId, "uploaded");
        Assert.Equal("local-acknowledgement-failed", log.Event);
        Assert.Equal(LogLevel.Warning, log.Level);
        Assert.Contains("local acknowledgement", result.Detail, StringComparison.OrdinalIgnoreCase);
        Assert.False(File.Exists(SpoolPath(sourceId)));
        repository.Verify(repo => repo.WriteSessionExportAsync(
            sessionId, It.IsAny<Stream>(), It.IsAny<CancellationToken>()), Times.Once);
        repository.Verify(repo => repo.AcknowledgeSessionExportAsync(CurrentKeys(),
            sessionId, It.IsAny<DateTime>(), It.IsAny<string?>(), It.IsAny<long?>(), It.IsAny<CancellationToken>()), Times.Once);
        repository.Verify(repo => repo.CanExportSessionToKeyAsync(It.IsAny<string>(),
            CurrentKeys(), It.IsAny<CancellationToken>()), Times.AtMostOnce);
        repository.Verify(repo => repo.SessionAwaitsExportAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.AtMostOnce);
        repository.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task ExportSessionAsync_MismatchedAcknowledgement_NeverMarksAndRetainsSpool()
    {
        var sourceId = Guid.NewGuid();
        var sessionId = sourceId.ToString("D");
        var repository = new Mock<ISessionArchiveReader>(MockBehavior.Strict);
        SetupEnvelopeWrite(
            repository,
            sessionId,
            sourceId,
            () => Encoding.UTF8.GetBytes("{\"kind\":\"session\",\"value\":\"mismatch\"}"));
        using var services = BuildServices(repository.Object);
        var handler = new SingleUploadHandler(
            HttpStatusCode.OK,
            sourceId,
            "already_exists",
            mismatchAcknowledgement: true);
        using var client = new HttpClient(handler);
        var service = CreateService(client, services);

        var result = await service.ExportSessionAsync(
            sessionId,
            TestContext.Current.CancellationToken);

        Assert.Equal(SessionDataExportStatus.UploadFailed, result.Status);
        Assert.Contains("did not match", result.Detail, StringComparison.OrdinalIgnoreCase);
        _featureLog.AssertAttempt(sessionId, "failed");
        Assert.True(File.Exists(SpoolPath(sourceId)));
        repository.Verify(repo => repo.WriteSessionExportAsync(
            sessionId, It.IsAny<Stream>(), It.IsAny<CancellationToken>()), Times.Once);
        repository.Verify(repo => repo.AcknowledgeSessionExportAsync(CurrentKeys(),
            It.IsAny<string>(), It.IsAny<DateTime>(), It.IsAny<string?>(), It.IsAny<long?>(), It.IsAny<CancellationToken>()), Times.Never);
        repository.Verify(repo => repo.CanExportSessionToKeyAsync(It.IsAny<string>(),
            CurrentKeys(), It.IsAny<CancellationToken>()), Times.AtMostOnce);
        repository.Verify(repo => repo.SessionAwaitsExportAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.AtMostOnce);
        repository.VerifyNoOtherCalls();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ExportSessionAsync_LocalAcknowledgementThrows_HistoryStillShowsUploaded(bool cancelled)
    {
        var sourceId = Guid.NewGuid();
        var sessionId = sourceId.ToString("D").ToUpperInvariant();
        var repository = new Mock<ISessionArchiveReader>(MockBehavior.Strict);
        SetupEnvelopeWrite(repository, sessionId, sourceId,
            () => Encoding.UTF8.GetBytes("private transcript content"));
        using var cancellationSource = CancellationTokenSource.CreateLinkedTokenSource(
            TestContext.Current.CancellationToken);
        repository
            .Setup(repo => repo.AcknowledgeSessionExportAsync(CurrentKeys(),
                sessionId, It.IsAny<DateTime>(), It.IsAny<string?>(), It.IsAny<long?>(), It.IsAny<CancellationToken>()))
            .Returns((IReadOnlyList<string> _, string _, DateTime _, string? _, long? _, CancellationToken token) =>
            {
                if (cancelled)
                {
                    cancellationSource.Cancel();
                    return Task.FromCanceled<bool>(token);
                }
                return Task.FromException<bool>(new InvalidOperationException(
                    $"Sensitive local failure: {ApiKey}; private transcript content"));
            });
        using var services = BuildServices(repository.Object);
        using var client = new HttpClient(new SingleUploadHandler(HttpStatusCode.Created, sourceId, "stored"));
        var service = CreateService(client, services);

        if (cancelled)
        {
            await Assert.ThrowsAnyAsync<OperationCanceledException>(
                () => service.ExportSessionAsync(sessionId, cancellationSource.Token));
        }
        else
        {
            var result = await service.ExportSessionAsync(sessionId, cancellationSource.Token);
            Assert.Equal(SessionDataExportStatus.Failed, result.Status);
        }

        var log = _featureLog.AssertAttempt(sourceId.ToString("D"), "uploaded");
        Assert.Equal("local-acknowledgement-failed", log.Event);
        Assert.Equal(LogLevel.Warning, log.Level);
        Assert.All(_featureLog.Entries, entry =>
        {
            Assert.DoesNotContain(ApiKey, entry.Message);
            Assert.DoesNotContain("private transcript", entry.Message);
            Assert.DoesNotContain("Sensitive local failure", entry.Message);
        });
    }

    [Theory]
    [InlineData("missing-key", SessionDataExportStatus.NoApiKey)]
    [InlineData("busy", SessionDataExportStatus.Busy)]
    [InlineData("not-found", SessionDataExportStatus.NotFound)]
    [InlineData("invalid-id", SessionDataExportStatus.NotFound)]
    public async Task ExportSessionAsync_EarlyExit_RecordsSkippedWithoutNetworkWork(
        string reason,
        SessionDataExportStatus expectedStatus)
    {
        var sessionId = reason == "invalid-id" ? ApiKey + " invalid id" : Guid.NewGuid().ToString("D");
        var repository = new Mock<ISessionArchiveReader>(MockBehavior.Strict);
        if (reason == "not-found")
        {
            repository.Setup(repo => repo.WriteSessionExportAsync(
                    sessionId, It.IsAny<Stream>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync((SessionDataExportDescriptor?)null);
        }
        if (reason == "missing-key")
            ParserConfigs.SetApiKey(string.Empty);
        using var heldLock = reason == "busy"
            ? CrossProcessFileLock.TryAcquire(CrossProcessFileLock.BesideStateDatabase(
                ParserConfigs.GetStatePath(), SessionDataExportService.LockFileName))
            : null;
        if (reason == "busy")
            Assert.NotNull(heldLock);
        using var services = BuildServices(repository.Object);
        using var client = new HttpClient(new UnreachableHandler());
        var service = CreateService(client, services);

        var result = await service.ExportSessionAsync(sessionId, TestContext.Current.CancellationToken);

        Assert.Equal(expectedStatus, result.Status);
        _featureLog.AssertAttempt(reason == "invalid-id" ? "Unknown session" : sessionId, "skipped");
        Assert.All(_featureLog.Entries, entry => Assert.DoesNotContain(ApiKey, entry.ToString()));
    }

    [Fact]
    public async Task ExportSessionAsync_AlreadyCancelled_RecordsCancellationAndPropagates()
    {
        var sessionId = Guid.NewGuid().ToString("D");
        using var services = BuildServices(new Mock<ISessionArchiveReader>(MockBehavior.Strict).Object);
        using var client = new HttpClient(new UnreachableHandler());
        var service = CreateService(client, services);
        using var cancellationSource = new CancellationTokenSource();
        cancellationSource.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => service.ExportSessionAsync(sessionId, cancellationSource.Token));

        _featureLog.AssertAttempt(sessionId, "cancelled");
    }

    [Fact]
    public async Task ExportSessionAsync_Http409_NeverMarksAndRetainsSpool()
    {
        var sourceId = Guid.NewGuid();
        var sessionId = sourceId.ToString("D");
        var repository = new Mock<ISessionArchiveReader>(MockBehavior.Strict);
        SetupEnvelopeWrite(
            repository,
            sessionId,
            sourceId,
            () => Encoding.UTF8.GetBytes("{\"kind\":\"session\",\"value\":\"conflict\"}"));
        using var services = BuildServices(repository.Object);
        var handler = new SingleUploadHandler(
            HttpStatusCode.Conflict,
            sourceId,
            acknowledgementStatus: null);
        using var client = new HttpClient(handler);
        var service = CreateService(client, services);

        var result = await service.ExportSessionAsync(
            sessionId,
            TestContext.Current.CancellationToken);

        Assert.Equal(SessionDataExportStatus.UploadFailed, result.Status);
        Assert.Contains("409", result.Detail, StringComparison.Ordinal);
        _featureLog.AssertAttempt(sessionId, "failed");
        Assert.True(File.Exists(SpoolPath(sourceId)));
        repository.Verify(repo => repo.WriteSessionExportAsync(
            sessionId, It.IsAny<Stream>(), It.IsAny<CancellationToken>()), Times.Once);
        repository.Verify(repo => repo.AcknowledgeSessionExportAsync(CurrentKeys(),
            It.IsAny<string>(), It.IsAny<DateTime>(), It.IsAny<string?>(), It.IsAny<long?>(), It.IsAny<CancellationToken>()), Times.Never);
        repository.Verify(repo => repo.CanExportSessionToKeyAsync(It.IsAny<string>(),
            CurrentKeys(), It.IsAny<CancellationToken>()), Times.AtMostOnce);
        repository.Verify(repo => repo.SessionAwaitsExportAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.AtMostOnce);
        repository.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task ExportSessionAsync_RetryAfterLostAcknowledgement_ReusesFrozenSpool()
    {
        var sourceId = Guid.NewGuid();
        var sessionId = sourceId.ToString("D");
        var currentEnvelope = Encoding.UTF8.GetBytes(
            "{\"kind\":\"session\",\"transcript\":\"before mutation\"}");
        var writeCount = 0;
        var repository = new Mock<ISessionArchiveReader>(MockBehavior.Strict);
        SetupEnvelopeWrite(
            repository,
            sessionId,
            sourceId,
            () => currentEnvelope,
            () => writeCount++);
        repository
            .Setup(repo => repo.AcknowledgeSessionExportAsync(CurrentKeys(),
                sessionId,
                It.IsAny<DateTime>(),
                It.IsAny<string?>(),
                It.IsAny<long?>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);
        using var services = BuildServices(repository.Object);

        var lostAckHandler = new SingleUploadHandler(
            HttpStatusCode.Created,
            sourceId,
            "stored",
            throwAfterReadingRequest: true);
        using (var firstClient = new HttpClient(lostAckHandler))
        {
            var firstService = CreateService(firstClient, services);
            var firstResult = await firstService.ExportSessionAsync(
                sessionId,
                TestContext.Current.CancellationToken);

            Assert.Equal(SessionDataExportStatus.UploadFailed, firstResult.Status);
            Assert.True(File.Exists(SpoolPath(sourceId)));
            Assert.Equal(1, writeCount);
        }

        currentEnvelope = Encoding.UTF8.GetBytes(
            "{\"kind\":\"session\",\"transcript\":\"after database mutation\"}");
        var retryHandler = new SingleUploadHandler(
            HttpStatusCode.OK,
            sourceId,
            "already_exists");
        using var retryClient = new HttpClient(retryHandler);
        var retryService = CreateService(retryClient, services);

        var retryResult = await retryService.ExportSessionAsync(
            sessionId,
            TestContext.Current.CancellationToken);

        Assert.Equal(SessionDataExportStatus.Success, retryResult.Status);
        var operationIds = _featureLog.Entries.Select(entry => entry.OperationId).Distinct().ToArray();
        Assert.Equal(2, operationIds.Length);
        _featureLog.AssertAttempt(sessionId, "failed", operationIds[0]);
        _featureLog.AssertAttempt(sessionId, "succeeded", operationIds[1]);
        Assert.Equal(1, writeCount);
        Assert.Equal(
            Assert.IsType<RequestSnapshot>(lostAckHandler.Request).Body,
            Assert.IsType<RequestSnapshot>(retryHandler.Request).Body);
        Assert.Equal(lostAckHandler.Request.ContentSha256, retryHandler.Request.ContentSha256);
        Assert.False(File.Exists(SpoolPath(sourceId)));
        repository.Verify(repo => repo.WriteSessionExportAsync(
            sessionId, It.IsAny<Stream>(), It.IsAny<CancellationToken>()), Times.Once);
        repository.Verify(repo => repo.AcknowledgeSessionExportAsync(CurrentKeys(),
            sessionId, It.IsAny<DateTime>(), It.IsAny<string?>(), It.IsAny<long?>(), It.IsAny<CancellationToken>()), Times.Once);
        repository.Verify(repo => repo.CanExportSessionToKeyAsync(It.IsAny<string>(),
            CurrentKeys(), It.IsAny<CancellationToken>()), Times.Exactly(2));
        repository.Verify(repo => repo.SessionAwaitsExportAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.AtMostOnce);
        repository.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task ExportSessionAsync_LargeEnvelope_UsesChunkRoutesHeadersAndFinalAck()
    {
        var sourceId = Guid.NewGuid();
        var sessionId = sourceId.ToString("D");
        var envelope = new byte[5 * 1024 * 1024];
        new Random(0x51A7).NextBytes(envelope);
        var repository = new Mock<ISessionArchiveReader>(MockBehavior.Strict);
        SetupEnvelopeWrite(repository, sessionId, sourceId, () => envelope);
        repository
            .Setup(repo => repo.AcknowledgeSessionExportAsync(CurrentKeys(),
                sessionId,
                It.IsAny<DateTime>(),
                It.IsAny<string?>(),
                It.IsAny<long?>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);
        using var services = BuildServices(repository.Object);
        var handler = new ChunkUploadHandler(sourceId);
        using var client = new HttpClient(handler);
        var service = CreateService(client, services);

        var result = await service.ExportSessionAsync(
            sessionId,
            TestContext.Current.CancellationToken);

        Assert.Equal(SessionDataExportStatus.Success, result.Status);
        Assert.True(handler.CompressedLength > SessionDataExportService.ChunkedUploadThresholdBytes);
        Assert.Equal(handler.Sha256, result.Sha256);
        var sessionPath = $"/api/v1/data-exports/sessions/{sessionId}";
        var probe = Assert.IsType<RequestSnapshot>(handler.Probe);
        Assert.Equal(HttpMethod.Get, probe.Method);
        Assert.Equal(
            $"{sessionPath}/chunks/{handler.Sha256}?length={handler.CompressedLength}",
            probe.Uri.PathAndQuery);
        AssertCommonHeaders(probe);

        var expectedBlockCount = (int)(
            (handler.CompressedLength + ChunkUploadHandler.BlockSizeBytes - 1)
            / ChunkUploadHandler.BlockSizeBytes);
        Assert.Equal(expectedBlockCount, handler.Blocks.Count);
        Assert.Equal(
            Enumerable.Range(0, expectedBlockCount),
            handler.Blocks.Select(block => block.Index));
        foreach (var block in handler.Blocks)
        {
            Assert.Equal(HttpMethod.Put, block.Request.Method);
            Assert.Equal(
                $"{sessionPath}/chunks/{handler.Sha256}/{block.Index}",
                block.Request.Uri.AbsolutePath);
            Assert.Equal("application/octet-stream", block.Request.ContentType);
            AssertCommonHeaders(block.Request);
        }

        var reconstructed = handler.Blocks
            .OrderBy(block => block.Index)
            .SelectMany(block => block.Request.Body)
            .ToArray();
        Assert.Equal(handler.CompressedLength, reconstructed.LongLength);
        Assert.Equal(
            handler.Sha256,
            Convert.ToHexStringLower(SHA256.HashData(reconstructed)));

        var commit = Assert.IsType<RequestSnapshot>(handler.Commit);
        Assert.Equal(HttpMethod.Post, commit.Method);
        Assert.Equal(
            $"{sessionPath}/chunks/{handler.Sha256}/commit",
            commit.Uri.AbsolutePath);
        Assert.Equal("application/json", commit.ContentType);
        AssertCommonHeaders(commit);
        using (var commitDocument = JsonDocument.Parse(commit.Body))
        {
            Assert.Equal(
                handler.CompressedLength,
                commitDocument.RootElement.GetProperty("length").GetInt64());
            Assert.Equal(
                expectedBlockCount,
                commitDocument.RootElement.GetProperty("blockCount").GetInt32());
        }

        Assert.DoesNotContain(
            handler.Requests,
            request => request.Method == HttpMethod.Post
                && request.Uri.AbsolutePath == sessionPath);
        Assert.False(File.Exists(SpoolPath(sourceId)));
        repository.Verify(repo => repo.WriteSessionExportAsync(
            sessionId, It.IsAny<Stream>(), It.IsAny<CancellationToken>()), Times.Once);
        repository.Verify(repo => repo.AcknowledgeSessionExportAsync(CurrentKeys(),
            sessionId, It.IsAny<DateTime>(), It.IsAny<string?>(), It.IsAny<long?>(), It.IsAny<CancellationToken>()), Times.Once);
        repository.Verify(repo => repo.CanExportSessionToKeyAsync(It.IsAny<string>(),
            CurrentKeys(), It.IsAny<CancellationToken>()), Times.AtMostOnce);
        repository.Verify(repo => repo.SessionAwaitsExportAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.AtMostOnce);
        repository.VerifyNoOtherCalls();
    }

    public void Dispose()
    {
        ParserConfigs.SetApiKey(_originalApiKey);
        ParserConfigs.SetStatePath(_originalStatePath);
        if (Directory.Exists(_testRoot))
            Directory.Delete(_testRoot, recursive: true);
    }

    [Fact]
    public async Task SweepOrphanedSpoolAsync_RemovesSpoolsWhoseSessionNoLongerAwaitsExport()
    {
        var retained = Guid.NewGuid();
        var exported = Guid.NewGuid();
        var deleted = Guid.NewGuid();

        var repository = new Mock<ISessionArchiveReader>(MockBehavior.Strict);
        repository
            .Setup(repo => repo.SessionAwaitsExportAsync(
                retained.ToString("D"), It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);
        foreach (var gone in new[] { exported, deleted })
        {
            repository
                .Setup(repo => repo.SessionAwaitsExportAsync(
                    gone.ToString("D"), It.IsAny<CancellationToken>()))
                .ReturnsAsync(false);
        }

        var retainedPath = WriteSpool(retained, ".json.br");
        var exportedPath = WriteSpool(exported, ".json.br");
        var deletedPath = WriteSpool(deleted, ".json.br");
        var deletedTempPath = WriteSpool(deleted, ".json.br.tmp");
        // Not written by this service; a sweep must not treat the directory as a free-for-all.
        var foreignPath = Path.Combine(Path.GetDirectoryName(retainedPath)!, "notes.txt");
        File.WriteAllText(foreignPath, "unrelated");

        using var services = BuildServices(repository.Object);
        using var client = new HttpClient(new UnreachableHandler());
        var service = CreateService(client, services);

        var removed = await service.SweepOrphanedSpoolAsync(TestContext.Current.CancellationToken);

        Assert.Equal(3, removed);
        Assert.True(File.Exists(retainedPath), "a session still awaiting export keeps its spool");
        Assert.False(File.Exists(exportedPath));
        Assert.False(File.Exists(deletedPath));
        Assert.False(File.Exists(deletedTempPath));
        Assert.True(File.Exists(foreignPath), "unrecognised files are left alone");
    }

    [Fact]
    public void DeleteSpool_RemovesBothTheEnvelopeAndItsInProgressTemp()
    {
        var sourceId = Guid.NewGuid();
        var path = WriteSpool(sourceId, ".json.br");
        var tempPath = WriteSpool(sourceId, ".json.br.tmp");

        var repository = new Mock<ISessionArchiveReader>(MockBehavior.Strict);
        using var services = BuildServices(repository.Object);
        using var client = new HttpClient(new UnreachableHandler());
        var service = CreateService(client, services);

        service.DeleteSpool(sourceId.ToString("D"));

        Assert.False(File.Exists(path));
        Assert.False(File.Exists(tempPath));
        // A deletion for a session that never spooled anything must be silent, not an exception.
        service.DeleteSpool(Guid.NewGuid().ToString("D"));
        service.DeleteSpool("not-a-guid");
    }

    [Theory]
    [InlineData(1, false)]
    [InlineData(1, true)]
    [InlineData(2, false)]
    [InlineData(2, true)]
    [InlineData(3, false)]
    [InlineData(3, true)]
    public async Task ExportSessionAsync_FrozenSpool_UsesItsVersionAndBytes(int schemaVersion, bool chunked)
    {
        var sourceId = Guid.NewGuid();
        var sessionId = sourceId.ToString("D");
        var frozen = await WriteFrozenSpoolAsync(sourceId, schemaVersion, chunked);
        var repository = new Mock<ISessionArchiveReader>(MockBehavior.Strict);
        repository.Setup(repo => repo.AcknowledgeSessionExportAsync(CurrentKeys(), sessionId, It.IsAny<DateTime>(), It.IsAny<string?>(), It.IsAny<long?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);
        using var services = BuildServices(repository.Object);
        using var handler = new ChunkUploadHandler(sourceId);
        using var client = new HttpClient(handler);
        var logger = new Mock<ILogger<SessionDataExportService>>();
        var result = await CreateService(client, services, logger.Object).ExportSessionAsync(sessionId, TestContext.Current.CancellationToken);

        Assert.True(result.Status == SessionDataExportStatus.Success,
            $"{result}\n{string.Join("\n", logger.Invocations.Select(call => call.ToString()))}");
        Assert.All(handler.Requests, request => Assert.Equal(schemaVersion.ToString(), request.SchemaVersion));
        Assert.Equal(Convert.ToHexStringLower(SHA256.HashData(frozen)), result.Sha256);
        if (!chunked) Assert.Equal(frozen, Assert.Single(handler.Requests).Body);
        Assert.False(File.Exists(SpoolPath(sourceId, schemaVersion)));
        repository.Verify(repo => repo.WriteSessionExportAsync(It.IsAny<string>(), It.IsAny<Stream>(), It.IsAny<CancellationToken>()), Times.Never);
        repository.Verify(repo => repo.AcknowledgeSessionExportAsync(CurrentKeys(), sessionId, It.IsAny<DateTime>(), It.IsAny<string?>(), It.IsAny<long?>(), It.IsAny<CancellationToken>()), Times.Once);
        repository.Verify(repo => repo.CanExportSessionToKeyAsync(It.IsAny<string>(),
            CurrentKeys(), It.IsAny<CancellationToken>()), Times.AtMostOnce);
        repository.Verify(repo => repo.SessionAwaitsExportAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.AtMostOnce);
        repository.VerifyNoOtherCalls();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ExportSessionAsync_TwoFrozenSpools_PrefersV1AndPreservesUnused(bool immutableConflict)
    {
        var sourceId = Guid.NewGuid();
        var sessionId = sourceId.ToString("D");
        var v1 = await WriteFrozenSpoolAsync(sourceId, 1, false);
        var v2 = await WriteFrozenSpoolAsync(sourceId, 2, false);
        var requests = new List<RequestSnapshot>();
        using var handler = new CallbackHandler(request =>
        {
            requests.Add(request);
            if (immutableConflict && request.SchemaVersion == "1")
                return new HttpResponseMessage(HttpStatusCode.Conflict)
                {
                    Content = new StringContent("{\"code\":\"immutable_content_conflict\"}")
                };
            return Ack(HttpStatusCode.OK, sourceId, request.ContentSha256!, request.Body.LongLength,
                "already_exists", int.Parse(request.SchemaVersion!));
        });
        var repository = new Mock<ISessionArchiveReader>(MockBehavior.Strict);
        repository.Setup(repo => repo.AcknowledgeSessionExportAsync(CurrentKeys(), sessionId, It.IsAny<DateTime>(), It.IsAny<string?>(), It.IsAny<long?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);
        using var services = BuildServices(repository.Object);
        using var client = new HttpClient(handler);
        var service = CreateService(client, services);

        var result = await service.ExportSessionAsync(sessionId, TestContext.Current.CancellationToken);

        Assert.Equal(SessionDataExportStatus.Success, result.Status);
        Assert.Equal("1", requests[0].SchemaVersion);
        Assert.Equal(v1, requests[0].Body);
        Assert.Equal(immutableConflict ? 2 : 1, requests.Count);
        if (immutableConflict) Assert.Equal(v2, requests[1].Body);
        var reconciliation = Assert.Single(Directory.EnumerateFiles(_testRoot,
            "*" + SessionDataExportService.ReconciliationSuffix, SearchOption.AllDirectories));
        Assert.Equal(immutableConflict ? v1 : v2,
            await File.ReadAllBytesAsync(reconciliation, TestContext.Current.CancellationToken));
        Assert.Equal(0, await service.SweepOrphanedSpoolAsync(TestContext.Current.CancellationToken));
        Assert.True(File.Exists(reconciliation));
        repository.Verify(repo => repo.AcknowledgeSessionExportAsync(CurrentKeys(), sessionId, It.IsAny<DateTime>(), It.IsAny<string?>(), It.IsAny<long?>(), It.IsAny<CancellationToken>()), Times.Once);
        repository.Verify(repo => repo.CanExportSessionToKeyAsync(It.IsAny<string>(),
            CurrentKeys(), It.IsAny<CancellationToken>()), Times.AtMostOnce);
        repository.Verify(repo => repo.SessionAwaitsExportAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.AtMostOnce);
        repository.VerifyNoOtherCalls();
    }

    [Theory]
    [InlineData("probe")]
    [InlineData("stage")]
    [InlineData("commit")]
    public async Task ExportSessionAsync_ChunkImmutableConflict_TriesOtherFrozenCandidate(string conflictAt)
    {
        var sourceId = Guid.NewGuid();
        var sessionId = sourceId.ToString("D");
        await WriteFrozenSpoolAsync(sourceId, 1, true);
        var v2 = await WriteFrozenSpoolAsync(sourceId, 2, false);
        var repository = new Mock<ISessionArchiveReader>(MockBehavior.Strict);
        repository.Setup(repo => repo.AcknowledgeSessionExportAsync(CurrentKeys(), sessionId, It.IsAny<DateTime>(), It.IsAny<string?>(), It.IsAny<long?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);
        using var services = BuildServices(repository.Object);
        using var handler = new ChunkUploadHandler(sourceId, conflictAt);
        using var client = new HttpClient(handler);

        var result = await CreateService(client, services).ExportSessionAsync(sessionId, TestContext.Current.CancellationToken);

        Assert.Equal(SessionDataExportStatus.Success, result.Status);
        Assert.Equal("1", handler.Requests[0].SchemaVersion);
        Assert.Equal("2", handler.Requests[^1].SchemaVersion);
        Assert.Equal(v2, handler.Requests[^1].Body);
        Assert.False(File.Exists(SpoolPath(sourceId, 2)));
        Assert.Single(Directory.EnumerateFiles(_testRoot, "*.reconcile", SearchOption.AllDirectories));
        repository.Verify(repo => repo.AcknowledgeSessionExportAsync(CurrentKeys(), sessionId, It.IsAny<DateTime>(), It.IsAny<string?>(), It.IsAny<long?>(), It.IsAny<CancellationToken>()), Times.Once);
        repository.Verify(repo => repo.CanExportSessionToKeyAsync(It.IsAny<string>(),
            CurrentKeys(), It.IsAny<CancellationToken>()), Times.AtMostOnce);
        repository.Verify(repo => repo.SessionAwaitsExportAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.AtMostOnce);
        repository.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task ExportSessionAsync_FrozenV1_RejectsV2Acknowledgement()
    {
        var sourceId = Guid.NewGuid();
        await WriteFrozenSpoolAsync(sourceId, 1, false);
        var repository = new Mock<ISessionArchiveReader>(MockBehavior.Strict);
        using var services = BuildServices(repository.Object);
        using var handler = new CallbackHandler(request => Ack(HttpStatusCode.OK, sourceId,
            request.ContentSha256!, request.Body.LongLength, "already_exists", 2));
        using var client = new HttpClient(handler);
        var result = await CreateService(client, services).ExportSessionAsync(sourceId.ToString("D"), TestContext.Current.CancellationToken);

        Assert.Equal(SessionDataExportStatus.UploadFailed, result.Status);
        Assert.True(File.Exists(SpoolPath(sourceId, 1)));
        repository.Verify(repo => repo.CanExportSessionToKeyAsync(It.IsAny<string>(),
            CurrentKeys(), It.IsAny<CancellationToken>()), Times.AtMostOnce);
        repository.Verify(repo => repo.SessionAwaitsExportAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.AtMostOnce);
        repository.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task SweepOrphanedSpoolAsync_AmbiguousCompletedVersions_AreRetained()
    {
        var sourceId = Guid.NewGuid();
        await WriteFrozenSpoolAsync(sourceId, 1, false);
        await WriteFrozenSpoolAsync(sourceId, 2, false);
        var repository = new Mock<ISessionArchiveReader>(MockBehavior.Strict);
        using var services = BuildServices(repository.Object);
        using var client = new HttpClient(new UnreachableHandler());
        var service = CreateService(client, services);

        Assert.Equal(0, await service.SweepOrphanedSpoolAsync(TestContext.Current.CancellationToken));
        Assert.True(File.Exists(SpoolPath(sourceId, 1)));
        Assert.True(File.Exists(SpoolPath(sourceId, 2)));
        repository.Verify(repo => repo.CanExportSessionToKeyAsync(It.IsAny<string>(),
            CurrentKeys(), It.IsAny<CancellationToken>()), Times.AtMostOnce);
        repository.Verify(repo => repo.SessionAwaitsExportAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.AtMostOnce);
        repository.VerifyNoOtherCalls();
    }

    private async Task<byte[]> WriteFrozenSpoolAsync(Guid sourceId, int version, bool chunked)
    {
        var payload = chunked ? RandomNumberGenerator.GetBytes(5 * 1024 * 1024) : Encoding.UTF8.GetBytes($"frozen version {version}");
        using var output = new MemoryStream();
        await using (var brotli = new BrotliStream(output, CompressionLevel.Fastest, leaveOpen: true))
            await brotli.WriteAsync(payload, TestContext.Current.CancellationToken);
        var compressed = output.ToArray();
        var path = SpoolPath(sourceId, version);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        await File.WriteAllBytesAsync(path, compressed, TestContext.Current.CancellationToken);
        return compressed;
    }

    private sealed class CallbackHandler(Func<RequestSnapshot, HttpResponseMessage> callback) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            callback(await RequestSnapshot.CaptureAsync(request, cancellationToken));
    }

    private string WriteSpool(Guid sourceId, string suffix)
    {
        var directory = Path.Combine(
            _testRoot,
            SessionDataExportService.SpoolDirectoryName,
            $"v{SessionDataExportService.EnvelopeSchemaVersion}");
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, $"{sourceId:D}{suffix}");
        File.WriteAllBytes(path, [1, 2, 3]);
        return path;
    }

    private sealed class UnreachableHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken) =>
            throw new InvalidOperationException("The sweep must not perform any network I/O.");
    }

    private SessionDataExportService CreateService(
        HttpClient client,
        ServiceProvider services,
        ILogger<SessionDataExportService>? logger = null,
        HostedAccountKeys? accounts = null)
    {
        return new SessionDataExportService(
            client,
            services.GetRequiredService<IServiceScopeFactory>(),
            logger ?? NullLogger<SessionDataExportService>.Instance,
            () => ComputerName,
            _featureLog,
            accounts);
    }

    /// <summary>
    /// VIBE-377: a share requested under an earlier key of this account (linked again since) is this
    /// account's work. The upload checks eligibility and completes the request with every recorded key of
    /// the account, the key in use first; another account's key is never included.
    /// </summary>
    [Fact]
    public async Task ExportSessionAsync_AfterTheSameAccountIsLinkedAgain_CompletesTheEarlierKeysShareRequest()
    {
        var accounts = new HostedAccountKeys(Path.Combine(_testRoot, "account-keys"));
        accounts.RecordKey(ApiKey, new HostedAccount("https://viberails.ai", 7));
        accounts.RecordKey("earlier-key-of-this-account", new HostedAccount("https://viberails.ai", 7));
        accounts.RecordKey("another-accounts-key", new HostedAccount("https://viberails.ai", 8));
        IReadOnlyList<string> expected = [SessionSharingService.KeyFingerprint(ApiKey), SessionSharingService.KeyFingerprint("earlier-key-of-this-account")];
        var sourceId = Guid.NewGuid();
        var sessionId = sourceId.ToString("D");
        var repository = new Mock<ISessionArchiveReader>(MockBehavior.Strict);
        SetupEnvelopeWrite(repository, sessionId, sourceId, () => Encoding.UTF8.GetBytes("{\"kind\":\"session\"}"));
        repository.Setup(repo => repo.AcknowledgeSessionExportAsync(It.Is<IReadOnlyList<string>>(keys => keys.SequenceEqual(expected)),
                sessionId, It.IsAny<DateTime>(), It.IsAny<string?>(), It.IsAny<long?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);
        using var services = BuildServices(repository.Object);
        using var client = new HttpClient(new SingleUploadHandler(HttpStatusCode.Created, sourceId, "stored"));

        var result = await CreateService(client, services, accounts: accounts).ExportSessionAsync(sessionId, TestContext.Current.CancellationToken);

        Assert.Equal(SessionDataExportStatus.Success, result.Status);
        repository.Verify(repo => repo.CanExportSessionToKeyAsync(sessionId,
            It.Is<IReadOnlyList<string>>(keys => keys.SequenceEqual(expected)), It.IsAny<CancellationToken>()), Times.Once);
        repository.Verify(repo => repo.AcknowledgeSessionExportAsync(It.Is<IReadOnlyList<string>>(keys => keys.SequenceEqual(expected)),
            sessionId, It.IsAny<DateTime>(), It.IsAny<string?>(), It.IsAny<long?>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    /// <summary>
    /// Matches the destination key set of an upload: the configured key first. Earlier keys of the same
    /// account may follow it (VIBE-377); none are recorded in these tests.
    /// </summary>
    private static IReadOnlyList<string> CurrentKeys() => Match.Create<IReadOnlyList<string>>(keys =>
        keys.Count > 0 && keys[0] == SessionSharingService.KeyFingerprint(ApiKey));

    private static ServiceProvider BuildServices(ISessionArchiveReader repository)
    {
        Mock.Get(repository).Setup(r => r.CanExportSessionToKeyAsync(It.IsAny<string>(),
            It.IsAny<IReadOnlyList<string>>(), It.IsAny<CancellationToken>())).ReturnsAsync(true);
        // ACK cleanup keeps spools only while another explicit destination still needs them.
        // Sweeper tests override this default for their individual sessions below.
        if (!Mock.Get(repository).Setups.Any(setup => setup.Expression.Body is System.Linq.Expressions.MethodCallExpression call
            && call.Method.Name == nameof(ISessionArchiveReader.SessionAwaitsExportAsync)))
            Mock.Get(repository).Setup(r => r.SessionAwaitsExportAsync(It.IsAny<string>(),
                It.IsAny<CancellationToken>())).ReturnsAsync(false);
        return new ServiceCollection().AddSingleton(repository).BuildServiceProvider();
    }

    private static void SetupEnvelopeWrite(
        Mock<ISessionArchiveReader> repository,
        string sessionId,
        Guid sourceId,
        Func<byte[]> envelopeFactory,
        Action? onWrite = null,
        string? proxyCoverage = null,
        long? proxyMaxRowId = null)
    {
        repository
            .Setup(repo => repo.WriteSessionExportAsync(
                sessionId,
                It.IsAny<Stream>(),
                It.IsAny<CancellationToken>()))
            .Returns((string _, Stream destination, CancellationToken cancellationToken) =>
                WriteEnvelopeAsync(
                    destination,
                    envelopeFactory(),
                    sourceId,
                    onWrite,
                    cancellationToken,
                    proxyCoverage,
                    proxyMaxRowId));
    }

    private static async Task<SessionDataExportDescriptor?> WriteEnvelopeAsync(
        Stream destination,
        byte[] envelope,
        Guid sourceId,
        Action? onWrite,
        CancellationToken cancellationToken,
        string? proxyCoverage = null,
        long? proxyMaxRowId = null)
    {
        onWrite?.Invoke();
        await destination.WriteAsync(envelope, cancellationToken);
        return new SessionDataExportDescriptor(SessionDataExportService.EnvelopeSchemaVersion, "session", sourceId, proxyCoverage, proxyMaxRowId);
    }

    private static async Task<byte[]> DecompressAsync(byte[] compressed)
    {
        await using var input = new MemoryStream(compressed);
        await using var brotli = new BrotliStream(input, CompressionMode.Decompress);
        await using var output = new MemoryStream();
        await brotli.CopyToAsync(output, TestContext.Current.CancellationToken);
        return output.ToArray();
    }

    private string SpoolPath(Guid sourceId, int schemaVersion = SessionDataExportService.EnvelopeSchemaVersion) => Path.Combine(
        _testRoot,
        SessionDataExportService.SpoolDirectoryName,
        $"v{schemaVersion}",
        $"{sourceId:D}.json.br");

    private static void AssertCommonHeaders(RequestSnapshot request)
    {
        Assert.Equal(ApiKey, request.ApiKey);
        Assert.Equal(Uri.EscapeDataString(ComputerName), request.ComputerName);
        Assert.Equal("3", request.SchemaVersion);
    }

    private static HttpResponseMessage Ack(
        HttpStatusCode statusCode,
        Guid sourceId,
        string sha256,
        long compressedLength,
        string serverStatus,
        int schemaVersion = SessionDataExportService.EnvelopeSchemaVersion)
    {
        var json = JsonSerializer.Serialize(new
        {
            status = serverStatus,
            kind = "session",
            sourceId = sourceId.ToString("D"),
            schemaVersion,
            sha256,
            compressedBytes = compressedLength
        });
        return new HttpResponseMessage(statusCode)
        {
            Content = new StringContent(json, Encoding.UTF8, "application/json")
        };
    }

    private sealed record RequestSnapshot(
        HttpMethod Method,
        Uri Uri,
        string? ApiKey,
        string? ComputerName,
        string? SchemaVersion,
        string? ContentSha256,
        string? ContentType,
        long? ContentLength,
        byte[] Body)
    {
        public static async Task<RequestSnapshot> CaptureAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            var body = request.Content is null
                ? []
                : await request.Content.ReadAsByteArrayAsync(cancellationToken);
            return new RequestSnapshot(
                request.Method,
                request.RequestUri ?? throw new InvalidOperationException("Request URI was absent."),
                Header(request, "X-Api-Key"),
                Header(request, "X-Computer-Name"),
                Header(request, "X-Envelope-Schema-Version"),
                Header(request, "X-Content-SHA256"),
                request.Content?.Headers.ContentType?.MediaType,
                request.Content?.Headers.ContentLength,
                body);
        }

        private static string? Header(HttpRequestMessage request, string name) =>
            request.Headers.TryGetValues(name, out var values)
                ? values.SingleOrDefault()
                : null;
    }

    private sealed class SingleUploadHandler(
        HttpStatusCode responseStatus,
        Guid sourceId,
        string? acknowledgementStatus,
        bool mismatchAcknowledgement = false,
        bool throwAfterReadingRequest = false) : HttpMessageHandler
    {
        public RequestSnapshot? Request { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            Request = await RequestSnapshot.CaptureAsync(request, cancellationToken);
            if (throwAfterReadingRequest)
                throw new HttpRequestException("The response was lost after the request was sent.");
            if (responseStatus == HttpStatusCode.Conflict)
                return new HttpResponseMessage(responseStatus);

            var sha = Request.ContentSha256
                ?? throw new InvalidOperationException("Single upload did not send a SHA-256 header.");
            return Ack(
                responseStatus,
                mismatchAcknowledgement ? Guid.NewGuid() : sourceId,
                sha,
                Request.Body.LongLength,
                acknowledgementStatus
                    ?? throw new InvalidOperationException("Acknowledgement status was absent."),
                int.Parse(Request.SchemaVersion!));
        }
    }

    private sealed class ChunkUploadHandler(Guid sourceId, string? immutableConflictAt = null) : HttpMessageHandler
    {
        public const int BlockSizeBytes = 1024 * 1024;

        public List<RequestSnapshot> Requests { get; } = [];
        public List<(int Index, RequestSnapshot Request)> Blocks { get; } = [];
        public RequestSnapshot? Probe { get; private set; }
        public RequestSnapshot? Commit { get; private set; }
        public string Sha256 { get; private set; } = string.Empty;
        public long CompressedLength { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            var snapshot = await RequestSnapshot.CaptureAsync(request, cancellationToken);
            Requests.Add(snapshot);

            if (snapshot.SchemaVersion == "1" &&
                ((immutableConflictAt == "probe" && request.Method == HttpMethod.Get) ||
                 (immutableConflictAt == "stage" && request.Method == HttpMethod.Put) ||
                 (immutableConflictAt == "commit" && snapshot.Uri.AbsolutePath.EndsWith("/commit", StringComparison.Ordinal))))
                return JsonResponse(HttpStatusCode.Conflict, new { code = "immutable_content_conflict" });

            if (request.Method == HttpMethod.Get)
            {
                Probe = snapshot;
                var chunksMarker = "/chunks/";
                var markerIndex = snapshot.Uri.AbsolutePath.LastIndexOf(
                    chunksMarker,
                    StringComparison.Ordinal);
                Sha256 = snapshot.Uri.AbsolutePath[(markerIndex + chunksMarker.Length)..];
                CompressedLength = long.Parse(
                    snapshot.Uri.Query["?length=".Length..],
                    System.Globalization.CultureInfo.InvariantCulture);
                return JsonResponse(HttpStatusCode.OK, new
                {
                    blockSizeBytes = BlockSizeBytes,
                    uploadedIndices = Array.Empty<int>(),
                    alreadyStored = false
                });
            }

            if (request.Method == HttpMethod.Put)
            {
                var index = int.Parse(
                    snapshot.Uri.Segments[^1].Trim('/'),
                    System.Globalization.CultureInfo.InvariantCulture);
                Blocks.Add((index, snapshot));
                return new HttpResponseMessage(HttpStatusCode.OK);
            }

            if (request.Method == HttpMethod.Post
                && snapshot.Uri.AbsolutePath.EndsWith("/commit", StringComparison.Ordinal))
            {
                Commit = snapshot;
                return Ack(
                    HttpStatusCode.Created,
                    sourceId,
                    Sha256,
                    CompressedLength,
                    "stored",
                    int.Parse(snapshot.SchemaVersion!));
            }

            if (request.Method == HttpMethod.Post)
                return Ack(HttpStatusCode.Created, sourceId, snapshot.ContentSha256!, snapshot.Body.LongLength,
                    "stored", int.Parse(snapshot.SchemaVersion!));

            return new HttpResponseMessage(HttpStatusCode.NotFound);
        }

        private static HttpResponseMessage JsonResponse(
            HttpStatusCode statusCode,
            object value) =>
            new(statusCode)
            {
                Content = new StringContent(
                    JsonSerializer.Serialize(value),
                    Encoding.UTF8,
                    "application/json")
            };
    }
}
