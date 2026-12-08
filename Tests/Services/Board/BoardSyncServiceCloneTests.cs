using Xunit;

namespace Tests.Services.Board;

public sealed partial class BoardSyncServiceTests
{
    [Fact]
    public async Task HostedCloneCreatesBothLocalLinksWithoutCopyingParentValues()
    {
        var parent = await Card();
        await service.SetPublishedAsync(root, parent.BoardId, true, Ct);
        client.Web(parent, "created", "Created", $$$$"""{"title":{"to":"Follow-up"},"lane":{"to":"{{{{parent.ColumnId}}}}"},"assignee":{"to":"base:codex"},"clonedFrom":{"to":"{{{{parent.Id}}}}"}}""");
        client.Entries[^1] = client.Entries[^1] with { CardId = "card_000000000097", CardKey = "VB-ABCDE-97" };
        Assert.Null((await service.SyncNowAsync(root, parent.BoardId, Ct))!.LastError);
        var clone = (await store.FindCardAsync(root, "card_000000000097", Ct))!;
        Assert.Equal("", clone.Description);
        Assert.Equal("base:codex", clone.Assignee);
        Assert.Null(clone.BaseLlmOptions);
        Assert.Equal(parent.Id, Assert.Single(await store.GetLinkedCardIdsAsync(root, clone.Id, Ct)));
        Assert.Equal(clone.Id, Assert.Single(await store.GetLinkedCardIdsAsync(root, parent.Id, Ct)));
        await service.SyncNowAsync(root, parent.BoardId, Ct);
        Assert.Single(await store.GetLinkedCardIdsAsync(root, clone.Id, Ct));
    }
}
