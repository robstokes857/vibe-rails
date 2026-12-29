namespace VibeRails.Services.Board.PostProcessing;

/// <summary>
/// The first post-processor (VIBE-185): a finished card that an agent worked on but whose code
/// never reached the default branch gets a ghost, which the lane tile animates until the user
/// clears it in Advanced or linked evidence is verified. Research Spikes never get one, a lane or
/// board named like Canceled / Not Doing never does, an epic card has no code of its own (VIBE-443),
/// and a session must be attached. Commits count
/// on the local or remote-tracking default branch; PRs must merge into the owning default branch.
/// Anything that cannot be checked (no checkout, no default branch) is not a ghost.
/// </summary>
public sealed class GhostCardPostProcessor(IBoardDefaultBranchCheck defaultBranch, IBoardCodeLinkLandingCheck? codeLinks = null) : IBoardCardPostProcessor
{
    public string Name => "ghost";

    public async Task<BoardCardPostProcessorOutcome> ProcessAsync(BoardPostProcessingCandidate card, CancellationToken cancellationToken)
    {
        if (string.Equals(card.Type, BoardCardTypes.ResearchSpike, StringComparison.Ordinal)
            || BoardLaneNames.IsNotDoing(card.LaneName) || BoardLaneNames.IsNotDoing(card.BoardName)
            || card.IsEpic || card.SessionCount == 0)
            return BoardCardPostProcessorOutcome.Nothing;
        if (card.CommitShas.Count == 0 && card.CodeLinkCount == 0)
            return BoardCardPostProcessorOutcome.Ghost(BoardGhostReasons.NoCode);
        var landing = card.CommitShas.Count == 0 ? BoardCommitLanding.NotLanded
            : await defaultBranch.CheckAsync(card.ProjectPath, card.CommitShas, cancellationToken);
        if (landing != BoardCommitLanding.Landed && card.CodeLinkCount > 0)
        {
            var linked = codeLinks is null ? BoardCommitLanding.Unverifiable
                : await codeLinks.CheckAsync(card.ProjectPath, card.CodeLinks, cancellationToken);
            // Landed wins; a retryable Git failure is never downgraded to a final "unverifiable".
            if (linked is BoardCommitLanding.Landed or BoardCommitLanding.Failed) landing = linked;
            else if (linked == BoardCommitLanding.Unverifiable && landing != BoardCommitLanding.Failed) landing = linked;
        }
        return landing switch
        {
            BoardCommitLanding.NotLanded => BoardCardPostProcessorOutcome.Ghost(BoardGhostReasons.NotLanded),
            BoardCommitLanding.Failed => BoardCardPostProcessorOutcome.Later("git could not check the linked commits"),
            BoardCommitLanding.Unverifiable => BoardCardPostProcessorOutcome.Unverified("code landing could not be verified"),
            _ => BoardCardPostProcessorOutcome.Nothing
        };
    }
}
