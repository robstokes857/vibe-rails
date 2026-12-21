using System.Text;
using Tests.TokenSaver;
using TokenSaver;
using TokenSaver.Pipeline;
using VibeRails.Services.Board;
using VibeRails.Services.Board.Research;
using Xunit;

namespace Tests.Services.Board;

public sealed partial class BoardResearchTests
{
    [Fact]
    public async Task ResearchCanInspectALargeOneLineLighthouseAttachmentAndReadSmallFilesInline()
    {
        var card = await CardAsync(description: "Investigate the attached Lighthouse report");
        await store.SaveProjectContextSettingsAsync(root, "Public site", 0, Ct);
        await store.SaveEveryContextSettingsAsync(root, card.BoardId, "Review accessibility", 0, Ct);
        const string start = "{\"unused\":\"";
        const string end = "\",\"audits\":{\"largest-contentful-paint\":{\"score\":0.25}}}";
        var report = start + new string('x', 927965 - start.Length - end.Length) + end;
        await store.AddAttachmentContentAsync(root, card.Id, "report.json", "application/octet-stream", Encoding.UTF8.GetBytes(report), Ct);
        await store.AddAttachmentContentAsync(root, card.Id, "view.cshtml", "application/octet-stream", "<main>Site</main>"u8.ToArray(), Ct);
        await store.AddAttachmentContentAsync(root, card.Id, ".env", "text/plain", "do not send"u8.ToArray(), Ct);
        await store.AddAttachmentContentAsync(root, card.Id, "binary.dat", "application/octet-stream", [0, 1, 2], Ct);
        await SettleAsync(card.Id);
        ResearchSources? first = null;
        var client = new ScriptedClient((request, _) =>
        {
            var sources = Assert.IsType<ResearchSources>(request.Sources);
            Assert.True(sources.LocalFiles);
            Assert.Equal(Path.GetFileName(root), sources.Project);
            Assert.Contains("Public site", sources.Context);
            Assert.Contains("Review accessibility", sources.Context);
            Assert.Equal(4, sources.Attachments.Count);
            var large = Assert.Single(sources.Attachments, a => a.Name == "report.json");
            Assert.Null(large.Text);
            Assert.Equal(927965, large.Size);
            Assert.Equal(1, large.Lines);
            Assert.Equal("<main>Site</main>", Assert.Single(sources.Attachments, a => a.Text != null).Text);
            if (request.Turns.Count == 0)
            {
                first = sources;
                return Task.FromResult(new ResearchResponse([new("read", "grep",
                    """{"attachment":"report.json","pattern":"largest-contentful-paint","context":1}""")], null, 12, 4));
            }
            Assert.Same(first, sources);
            Assert.Contains("0.25", Assert.Single(Assert.Single(request.Turns).Results).Output);
            return Task.FromResult(new ResearchResponse([], "Audit found", 100, 10));
        }) { Enhanced = true };
        await new BoardResearchService(store, client, null!).RunOnceAsync(root, Ct);
        Assert.Equal(2, client.Count);
        var status = await store.GetResearchStatusAsync(root, card.Id, Ct);
        Assert.Equal("complete", status?.State);
        Assert.Contains("view.cshtml", status.Brief);
        Assert.Contains("report.json", status.Brief);
    }

    [Fact]
    public async Task ChangesInvalidateInFlightEvidenceAndPreserveSavedResearchAndWorkRules()
    {
        var card = await CardAsync();
        var original = (await store.ClaimResearchAsync(root, card.Id, Ct))!;
        Assert.True(await store.FinishResearchAsync(original, "complete", "Original", [], 1, 1, null, Ct));
        var file = (await store.AddAttachmentContentAsync(root, card.Id, "a.txt", "text/plain", [65], Ct))!;
        var status = (await store.GetResearchStatusAsync(root, card.Id, Ct))!;
        Assert.Equal("attachments_changed", status.Reason);
        Assert.NotNull(status.Progress?.DueUtc);
        Assert.Null(await store.ClaimResearchAsync(root, card.Id, Ct));
        await store.SendResearchNowAsync(root, card.Id, status.Progress!.DueUtc!.Value, Ct);
        var reading = (await store.ClaimResearchAsync(root, card.Id, Ct))!;
        Assert.True(await store.DeleteAttachmentAsync(root, card.Id, file.Id, Ct));
        Assert.False(await store.IsResearchCurrentAsync(reading, Ct));
        Assert.False(await store.FinishResearchAsync(reading, "complete", "Obsolete", [], 2, 2, null, Ct));
        await SettleAsync(card.Id);
        var fresh = (await store.ClaimResearchAsync(root, card.Id, Ct))!;
        Assert.True(await store.FinishResearchAsync(fresh, "complete", "Fresh", [], 1, 2, null, Ct));
        Assert.Equal(2, (await store.GetResearchHistoryAsync(root, card.Id, 10, Ct))!.Total);
        await store.LinkSessionAsync(root, card.Id, Guid.NewGuid().ToString(), null, "base:codex", "codex", "Codex", "chat", Ct);
        await store.AddAttachmentContentAsync(root, card.Id, "a.txt", "text/plain", [66], Ct);
        await SettleAsync(card.Id);
        Assert.Empty(await store.GetResearchCandidatesAsync(root, Ct));
        Assert.Null(await store.ClaimResearchAsync(root, card.Id, Ct));
    }

    [Fact]
    public async Task InlineTextIsBoundedIndividuallyAndAcrossTheWholeRequest()
    {
        var card = await CardAsync();
        for (var i = 0; i < 4; i++)
            await store.AddAttachmentContentAsync(root, card.Id, $"note{i}.txt", "text/plain",
                Encoding.UTF8.GetBytes(new string('a', 16 * 1024 + (i == 0 ? 1 : 0))), Ct);
        await SettleAsync(card.Id);
        var claim = (await store.ClaimResearchAsync(root, card.Id, Ct))!;
        var sources = await BoardResearchSources.PrepareAsync(store, card, new(store, null!, claim), null, null, null, (_, _) => { }, Ct);
        Assert.Equal(4, sources.Attachments.Count);
        Assert.Equal(32 * 1024, sources.Attachments.Sum(file => file.Text?.Length ?? 0));
        Assert.Null(sources.Attachments.Single(a => a.Name == "note0.txt").Text);
    }

    private sealed class ImageSettings(bool enabled) : ILlmProxySettingsService
    {
        public LlmProxySettings GetSettings() => new(false, "subscription", false, CodexTokenSaverEnabled: enabled,
            TokenSaverPlan: CompressionCatalog.Resolve(null));
    }

    [Theory]
    [InlineData(true, true, "Screenshot overview", true)]
    [InlineData(true, true, "Compare exact pixel layout in screenshot", false)]
    [InlineData(true, false, "Screenshot overview", false)]
    [InlineData(false, true, "Screenshot overview", false)]
    public async Task ResearchSharesTokenSaverGuardsWithoutChangingTheOriginal(bool enabled, bool flag, string cue, bool resized)
    {
        var card = await CardAsync(description: cue + " for this page");
        var bytes = OutboundImagesTests.Fixture(true);
        var attachment = (await store.AddAttachmentContentAsync(root, card.Id, "page.png", "image/png", bytes, Ct))!;
        using var server = new FlagServer(false, flag);
        await SettleAsync(card.Id);
        var claim = (await store.ClaimResearchAsync(root, card.Id, Ct))!;
        var sources = await BoardResearchSources.PrepareAsync(store, card, new(store, null!, claim), new ImageSettings(enabled),
            server.Client(), null, (_, _) => { }, Ct);
        var data = Assert.Single(sources.Attachments).Image!;
        Assert.StartsWith("data:image/png;base64,", data);
        var forwarded = Convert.FromBase64String(data.Split(',')[1]);
        if (resized) Assert.True(forwarded.Length < bytes.Length);
        else Assert.Equal(bytes, forwarded);
        Assert.Equal(enabled ? 1 : 0, server.ImageCalls);
        Assert.Equal(0, server.SizeCalls);
        Assert.Equal(bytes, (await store.GetAttachmentContentAsync(root, card.Id, attachment.Id, Ct))!.Content);
    }
}
