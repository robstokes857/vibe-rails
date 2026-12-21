using Xunit;

namespace Tests.Services.Mcp;

public sealed partial class BoardToolTests
{
    [Fact]
    public async Task ProjectTransferPreviewAndMoveUseExplicitBoardEvenWhenLaneNamesRepeat()
    {
        var destination = _project + "-web";
        var card = await _service.CreateCardAsync(_project, new(Title: "Website performance"), Ct);
        await _store.EnsureDefaultColumnsAsync(destination, Ct);
        var lane = (await _store.GetColumnsAsync(destination, Ct))[0];
        var preview = await _tool.MoveBoardCard(card.Key, lane.Name, board: lane.BoardId, preview: true, cancellationToken: Ct);
        Assert.StartsWith("Preview:", preview);
        Assert.Contains(destination, preview);
        Assert.Contains("destination board members", preview);
        Assert.NotNull(await _store.FindCardAsync(_project, card.Id, Ct));
        var moved = await _tool.MoveBoardCard(card.Key, lane.Name, board: lane.BoardId, cancellationToken: Ct);
        Assert.StartsWith("Moved", moved);
        Assert.Contains(destination, moved);
        Assert.Contains("Display ID", moved);
        Assert.Equal(lane.Id, (await _store.FindCardAsync(destination, card.Id, Ct))!.ColumnId);
    }
}
