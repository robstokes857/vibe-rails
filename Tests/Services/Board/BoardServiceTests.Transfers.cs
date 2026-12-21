using VibeRails.DTOs;
using VibeRails.Services.Board;
using Xunit;

namespace Tests.Services.Board;

public sealed partial class BoardServiceTests
{
    [Fact]
    public async Task ProjectTransferPreservesIdentityAndEvidenceAndEntersTheDestinationLane()
    {
        var destination = Path.Combine(_root, "website");
        var other = await _service.CreateCardAsync(destination, new(Title: "Existing destination card"), Ct);
        var lane = (await _store.GetColumnsAsync(destination, Ct))[1];
        await _store.SaveLaunchLaneAsync(destination, lane.Id, new([new("preset_test", "preset")], 0), Ct);
        var card = await _service.CreateCardAsync(_project, new(Title: "Read report", Description: "Inspect the attached report"), Ct);
        var related = await _service.CreateCardAsync(_project, new(Title: "Related"), Ct);
        await _store.LinkCardAsync(_project, card.Id, related.Id, Ct);
        await _store.AddCommentAsync(_project, card.Id, BoardAuthor.User(), "Saved discussion", Ct);
        var attachment = await _store.AddAttachmentContentAsync(_project, card.Id, "report.json",
            "application/octet-stream", "{}"u8.ToArray(), Ct);
        await _store.LinkSessionAsync(_project, card.Id, "session-test", null, "base:codex", "codex", "Coder", "manual", Ct);
        await _store.AddCommitAsync(_project, card.Id, new string('a', 40), "Author", "Message", DateTime.UtcNow, new([], 0), Ct);

        await Assert.ThrowsAsync<BoardValidationException>(() =>
            _service.MoveCardAsync(_project, card.Id, lane.Id, null, Ct));
        await Assert.ThrowsAsync<BoardValidationException>(() =>
            _service.MoveCardAsync(_project, card.Id, new(lane.Id, BoardId: card.BoardId), Ct));
        var preview = await _service.PreviewMoveAsync(_project, card.Id, lane.Name, cancellationToken: Ct, boardId: lane.BoardId);
        Assert.Equal(destination, preview!.Destination!.ProjectPath);
        Assert.Equal("preset_test", Assert.Single(preview.Automations).DefinitionId);
        Assert.Equal(card.ColumnId, (await _store.FindCardAsync(_project, card.Id, Ct))!.ColumnId);

        var move = await _service.MoveCardAsync(_project, card.Id, new(lane.Id, BoardId: lane.BoardId), Ct);
        Assert.Equal(card.Key, move!.Card.Key);
        Assert.NotEqual(card.DisplayId, move.Card.DisplayId);
        Assert.NotEqual(other.DisplayId, move.Card.DisplayId);
        Assert.Null(await _store.FindCardAsync(_project, card.Id, Ct));
        Assert.Equal(destination, (await _store.FindLocalCardAsync(card.Key, Ct))!.ProjectPath);
        var detail = await _store.GetCardDetailAsync(destination, move.Card.DisplayId!, Ct);
        Assert.Equal(card.Id, detail!.Card.Id);
        Assert.Equal(2, detail.Card.Number);
        Assert.Equal(attachment!.Id, Assert.Single(detail.Attachments).Id);
        Assert.Equal("Saved discussion", Assert.Single(detail.Comments).Body);
        Assert.Equal("session-test", Assert.Single(detail.Sessions).SessionId);
        Assert.Equal(new string('a', 40), Assert.Single(detail.Commits).Sha);
        Assert.Equal(related.Id, Assert.Single(detail.LinkedCards).Id);
        Assert.Single(await _store.GetLaunchEventsAsync(destination, card.Id, Ct));
        Assert.Contains(await _store.GetUnsentLogEntriesAsync(card.BoardId, 100, Ct), e => e.Entry.Kind == "deleted");
        Assert.Contains(await _store.GetUnsentLogEntriesAsync(lane.BoardId, 100, Ct), e => e.Entry.Kind == "restored");

        var returned = await _service.MoveCardAsync(destination, card.Id, new(card.ColumnId, BoardId: card.BoardId), Ct);
        Assert.Equal(card.Key, returned!.Card.Key);
        Assert.Equal(3, (await _store.FindCardAsync(_project, card.Id, Ct))!.Number);
        Assert.Single(returned.Card.Comments);
    }

    [Fact]
    public async Task ProjectTransferRechecksBoardAndLaneInTheTransaction()
    {
        var card = await _service.CreateCardAsync(_project, new(Title: "Original"), Ct);
        var destination = await _service.CreateCardAsync(_project + "-other", new(Title: "First"), Ct);
        var lane = (await _store.GetMoveLanesAsync(destination.BoardId, Ct))[0];
        await Assert.ThrowsAsync<BoardValidationException>(() => _store.MoveCardAsync(_project, card.Id, lane.ColumnId,
            null, false, Ct, target: new(lane with { BoardId = card.BoardId }, false)));
        Assert.Equal(card.ColumnId, (await _store.FindCardAsync(_project, card.Id, Ct))!.ColumnId);
        Assert.DoesNotContain(await _store.GetUnsentLogEntriesAsync(card.BoardId, 100, Ct), e => e.Entry.Kind == "deleted");
    }
}
