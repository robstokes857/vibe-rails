using VibeRails.Launches;
using VibeRails.Services.Launches;
using System.Text.Json;
using System.Text.Json.Serialization;
using VibeRails.Services;
using VibeRails.Services.Board;

namespace VibeRails.DTOs
{
    // Response records for API
    public record OK(params string[] data);
    public record HealthResponse(string Status);
    public record FileResponse(string FileName, string Content);
    public record ErrorResponse(string Error);
    // A hosted feature the Pro plan refused: HTTP 403 with code "pro_required", the feature
    // ("remote_boards") and who pays ("account", or "board_owner" when the caller must not be
    // asked to upgrade). Error is the desktop's own wording, never remote text.
    public record ProRequiredResponse(string Error, string Code, string Feature, string Payer);

    // CLI Launch DTOs
    public record LaunchVsCodeRequest(string? Path = null);

    public record LaunchCliRequest(
        string? WorkingDirectory = null,
        string? EnvironmentName = null,
        string[]? Args = null,
        int? EnvironmentId = null
    );

    public record LaunchCliResponse(
        bool Success,
        int ExitCode,
        string Message,
        string StandardOutput,
        string StandardError
    );

    //
    public record ContextResponse(
        bool IsInGit,
        string? LaunchDirectory = null,
        string? RootPath = null,
        string? GitBranch = null,
        string? GitRemoteUrl = null,
        bool IsSandbox = false,
        bool IsActiveRootBackend = true,
        // False for a folder that must never become a repository: a system folder, a user
        // profile or one of its personal folders. The dashboard offers to open a project there
        // and never offers to initialize Git (VB-0JWK0-467).
        bool CanBeProject = true,
        string? NewProjectParent = null
    );

    /// <summary>
    /// <paramref name="ReplaceThisWindow"/>: the asking page is a browser tab, whose sign-in the
    /// new dashboard's tab takes over, so this backend should stop once the project is open.
    /// The VS Code panel signs in differently and leaves it false.
    /// </summary>
    public record GitOpenDirectoryRequest(string Directory, bool ReplaceThisWindow = false, bool ValidateOnly = false);

    /// <summary>Creates one new child folder, optionally from an HTTPS GitHub repository.</summary>
    public record CreateProjectRequest(string Parent, string Name, string? GitHubUrl = null);

    public record ProjectDirectoryResponse(string Directory);
    public record ProjectCommit(string Sha, string Author, string Subject, DateTime DateUtc);
    public record ProjectHistoryResponse(IReadOnlyList<ProjectCommit> Commits);

    /// <summary>
    /// A dashboard was started in <paramref name="Directory"/> and asked for its own browser tab.
    /// <paramref name="CloseThisWindow"/>: this backend is stopping, as the request asked. The
    /// page shows that and sends nothing more.
    /// </summary>
    public record GitOpenDirectoryResponse(string Directory, bool CloseThisWindow);

    /// <summary>One folder the Open a project dialog lists; <paramref name="LastUsedUtc"/> is null when unknown.</summary>
    public record RecentProjectResponse(string Name, string Path, DateTime? LastUsedUtc);

    public record RecentProjectsResponse(IReadOnlyList<RecentProjectResponse> Projects);

    // Rule file DTOs
    public record RuleWithEnforcementResponse(
        string Text,
        string Enforcement
    );

    public record AgentFileResponse(
        string Path,
        string Name,
        string? CustomName,
        int RuleCount,
        List<RuleWithEnforcementResponse> Rules
    );

    public record AgentFileListResponse(
        List<AgentFileResponse> Agents
    );

    public record AgentFileContentResponse(
        string Content
    );

    public record AgentDocumentedFilesResponse(
        List<string> Files,
        int TotalCount
    );

    public record AgentRulesRequest(
        string Path,
        string[] Rules
    );

    public record AddRuleWithEnforcementRequest(
        string Path,
        string RuleText,
        string Enforcement
    );

    public record UpdateEnforcementRequest(
        string Path,
        string RuleText,
        string Enforcement
    );

    public record CreateAgentRequest(
        string Path,
        string[]? Rules = null
    );

    public record AvailableRulesResponse(
        List<string> Rules
    );

    public record RuleWithDescription(
        string Name,
        string Description
    );

    public record AvailableRulesWithDescriptionsResponse(
        List<RuleWithDescription> Rules
    );

    // Custom Name DTOs
    public record UpdateAgentNameRequest(
        string Path,
        string CustomName
    );

    public record UpdateAgentNameResponse(
        string Path,
        string CustomName
    );

    // Sandbox DTOs
    public record CreateSandboxRequest(
        string Name
    );

    // EnvironmentId/EnvironmentName are null for a standalone sandbox — the pre-fold kind,
    // created from the Sandboxes card and launchable with any CLI. When set, this sandbox is
    // an environment's workspace and the environment drives it instead.
    public record SandboxResponse(
        int Id,
        string Name,
        string Path,
        string Branch,
        string? SourceBranch,
        string? CommitHash,
        string? RemoteUrl,
        DateTime CreatedUTC,
        int? EnvironmentId = null,
        string? EnvironmentName = null
    );

    // ---------------------------------------------------------------- Kanban board (Services/Board)
    // Wire names are what wwwroot/js/modules/board-api.js already consumes. Points is
    // JsonElement so a PUT can say "leave alone" (omitted), "clear" (null / ""), or "set" (number).
    // A project has one or more boards (sprints, sub-projects); every lane belongs to one. Card
    // keys stay per project. Lane and card list calls take an optional board id and default to
    // the project's first board, so a single-board client keeps working unchanged.
    // RemoteProvider is the tracker whose dedicated board this is ("jira" or "ado"), or null for a
    // local board. IsJiraBoard stays for older clients and is RemoteProvider == "jira".
    // Shared marks a copy imported from another account's shared board (VB-52). It no longer syncs
    // (VIBE-235); SharedUrl opens the current board on viberails.ai when the site is configured.
    public record BoardSummaryResponse(string Id, string Name, int Position, DateTime CreatedAt, int CardCount, List<BoardColumnResponse> Columns, string? DisplayPrefix = null, bool IsJiraBoard = false, string? RemoteProvider = null, bool Shared = false, string? SharedUrl = null);
    public record BoardListResponse(List<BoardSummaryResponse> Boards);
    public record CreateBoardRequest(string? Name = null, string? DisplayPrefix = null);

    // Jira Cloud pull (VB-40). The API token is write-only: a response never carries it.
    // Last write wins from Jira on the mapped fields; the response says so with lastWriteWins.
    // VIBE-102: a pasted board link replaces site + JQL. Columns, Lanes and SuggestedEmail are
    // filled only for GET …/jira?settings=true (the board settings form).
    public record JiraConnectionResponse(
        string BoardId,
        string? SiteUrl,
        string? Email,
        bool HasToken,
        string AuthStatus,
        string? StoryPointsFieldId,
        string? Jql,
        bool Enabled,
        string? DisabledReason,
        DateTime? LastTestedUtc,
        DateTime? LastPullUtc,
        string? LastReport,
        bool LastWriteWins,
        string? BoardLink = null,
        string? JiraBoardId = null,
        string? JiraBoardName = null,
        string? NarrowJql = null,
        bool? SkipOldDone = null,
        List<JiraColumnLaneResponse>? Columns = null,
        List<JiraLaneOptionResponse>? Lanes = null,
        string? SuggestedEmail = null);

    public record JiraColumnLaneResponse(string Name, string? LaneId, string? LaneName, bool Automatic);

    public record JiraLaneOptionResponse(string Id, string Name);

    // BoardLink, when present, supplies the site and the issues, and SiteUrl/Jql are ignored. A null
    // NarrowJql, SkipOldDone or ColumnMap keeps the saved value; ColumnMap maps a Jira column name to
    // a lane id, or "" for automatic. NewBoard (the New board dialog) always makes a new Jira board
    // from this board's lanes instead of letting an unused board become it.
    public record SaveJiraConnectionRequest(
        string? SiteUrl = null,
        string? Email = null,
        string? ApiToken = null,
        string? StoryPointsFieldId = null,
        string? Jql = null,
        bool Enabled = false,
        string? BoardLink = null,
        string? NarrowJql = null,
        bool? SkipOldDone = null,
        Dictionary<string, string>? ColumnMap = null,
        bool NewBoard = false);

    public record JiraTestResponse(bool Ok, string? Account, string? Error, JiraBoardSummaryResponse? Board = null);

    public record JiraBoardSummaryResponse(
        string Id,
        string? Name,
        string? Type,
        string? ProjectKey,
        int? IssueCount,
        string? StoryPointsFieldId,
        string? StoryPointsFieldName,
        string? Jql,
        List<JiraColumnLaneResponse> Columns,
        List<string> Warnings);

    public record JiraPullResponse(
        bool DryRun, string Outcome, int Created, int AlreadyImported, int Skipped, int Failed, string? Message, string? BoardId = null);

    // Azure DevOps Services pull (VIBE-165), mirroring Jira. The personal access token is write-only:
    // a response never carries it, only HasToken. A pull only adds new work items and never changes
    // a card after import. Columns and Lanes are filled only for GET …/ado?settings=true; a column
    // lane has the Jira column lane's shape.
    public record AdoConnectionResponse(
        string BoardId,
        string? Organization,
        string? Project,
        string? Team,
        string? BacklogLevel,
        string? QueryId,
        string? BoardLink,
        string? AdoBoardName,
        bool HasToken,
        string AuthStatus,
        string? PointsField,
        string? NarrowWiql,
        bool? SkipOldDone,
        bool Enabled,
        string? DisabledReason,
        bool DedicatedBoard,
        DateTime? LastTestedUtc,
        DateTime? LastPullUtc,
        string? LastReport,
        bool LastWriteWins,
        List<JiraColumnLaneResponse>? Columns = null,
        List<JiraLaneOptionResponse>? Lanes = null);

    // A blank BoardLink keeps the saved board or query, so changing only the token or options never
    // needs the link again. A blank PersonalAccessToken keeps the saved one. A null NarrowWiql,
    // SkipOldDone or ColumnMap keeps the saved value; a blank PointsField detects it from the
    // process. ColumnMap maps an Azure DevOps column name to a lane id, or "" for automatic.
    // NewBoard as for Jira.
    public record SaveAdoConnectionRequest(
        string? BoardLink = null,
        string? PersonalAccessToken = null,
        bool Enabled = false,
        string? PointsField = null,
        string? NarrowWiql = null,
        bool? SkipOldDone = null,
        Dictionary<string, string>? ColumnMap = null,
        bool NewBoard = false);

    // BoardId is the connection's (dedicated) board, for the settings form to follow.
    public record AdoTestResponse(bool Ok, string? Project, string? Error, AdoBoardSummaryResponse? Board = null, string? BoardId = null);

    public record AdoBoardSummaryResponse(
        string? Name,
        string? Team,
        string? BacklogLevel,
        string? QueryId,
        string? QueryType,
        int? WorkItemCount,
        bool CountCapped,
        string? PointsField,
        List<JiraColumnLaneResponse> Columns,
        List<string> Warnings);

    public record AdoPullResponse(
        bool DryRun, string Outcome, int Created, int AlreadyImported, int Skipped, int Failed, string? Message, string? BoardId = null);

    // Board sync with viberails.ai (VB-51). Published = a link exists; Enabled = it syncs every
    // 60 s. Configured = an HTTPS endpoint and an API key are both present. The API key itself
    // never appears here.
    public record BoardSyncStatusResponse(
        string BoardId,
        bool Published,
        bool Enabled,
        string? RemoteBoardId,
        string? RemoteUrl,
        long Cursor,
        int Unsent,
        DateTime? LastSyncUtc,
        string? LastError,
        bool Configured,
        int Rejected = 0,
        IReadOnlyList<BoardSyncRejectedEntry>? RejectedEntries = null,
        int Skipped = 0,
        IReadOnlyList<BoardSyncSkippedEntry>? SkippedEntries = null,
        bool ActivityEnabled = false,
        bool IsJiraBoard = false,
        string? RemoteProvider = null,
        // "pro_required" while LastError is the Pro plan pause; PausedPayer is "account" or "board_owner".
        string? PausedCode = null,
        string? PausedPayer = null);

    public record SetBoardSyncRequest(bool Enabled = false, bool IncludeActivity = false);
    public record UpdateBoardRequest(string? Name = null, string? DisplayPrefix = null);
    public record ReorderBoardsRequest(List<string>? OrderedIds = null);
    public record UpdateBoardContextRequest(BoardContextSettings? Context = null, int? ExpectedRevision = null);
    public record BoardAutomationOption(long Id, string Name, bool Enabled, string? Setup = null);
    public record BoardLaneRunningAgent(string RunId, string Name, string CardId, string CardLabel, string? SessionId, string? TerminalSessionId);
    public record BoardLaneRunningAgentsResponse(IReadOnlyList<BoardLaneRunningAgent> RunningAgents, IReadOnlyList<BoardLaneWorkflow>? Workflows = null);
    public record BoardLaneAutomationResponse(long? JobId, int Revision, List<BoardAutomationOption> Jobs, IReadOnlyList<long> JobIds, bool StarterSetupPending = false,
        IReadOnlyList<BoardLaneRunningAgent>? RunningAgents = null, IReadOnlyList<BoardLaneWorkflow>? Workflows = null);
    public record UpdateBoardLaneAutomationRequest(long? JobId = null, int? ExpectedRevision = null, IReadOnlyList<long>? JobIds = null);
    public record DeleteBoardResponse(bool Ok, int DeletedColumns, int DeletedCards);

    public record BoardColumnResponse(string Id, string Name, int Position, string Color, string BoardId = "", bool IsDefaultForNewCards = false);
    public record BoardColumnListResponse(List<BoardColumnResponse> Columns);
    public record CreateBoardColumnRequest(string? Name = null, string? Color = null, string? BoardId = null, bool IsDefaultForNewCards = false);
    public record UpdateBoardColumnRequest(string? Name = null, string? Color = null, bool? IsDefaultForNewCards = null);
    public record ReorderBoardColumnsRequest(List<string>? OrderedIds = null, string? BoardId = null);
    public record DeleteBoardColumnResponse(bool Ok, string MovedToColumnId, int MovedCards);

    public record BoardCommentDto(string Id, BoardAuthorDto Author, string Body, DateTime CreatedAt, bool IsAttention = false, string? Purpose = null, bool SyncToJira = true);
    /// <summary>One research version for the card dialog (VIBE-410). Text is null when that change removed the research.</summary>
    public record BoardResearchVersionDto(string Id, BoardAuthorDto Author, DateTime CreatedAt, string? Text, string? Summary = null);
    /// <summary>A card's research as it stands: the newest version and the number of versions.</summary>
    public record BoardResearchDto(BoardResearchVersionDto Latest, int Versions);
    /// <summary>The versions the History list shows, oldest first. Total counts every version; when it is larger, the first one listed is only the base of the next.</summary>
    public record BoardResearchHistoryResponse(IReadOnlyList<BoardResearchVersionDto> Versions, int Total);
    public sealed record AutomationScriptCatalogEntry(string Path, JobScriptRuntime Runtime, bool Approved, string? UnavailableReason);
    public sealed record AutomationScriptCatalogResponse(List<AutomationScriptCatalogEntry> Scripts, bool HasMore);
    public sealed record AgentSessionEndResponse(DateTimeOffset ClosesAtUtc);
    public record BoardHistoryResponse(List<BoardHistoryRecord> Entries, bool HasMore, int NextOffset);
    public record BoardSessionDto(
        string Id,
        string? TabId,
        string DisplayName,
        string Cli,
        string Selection,
        string Origin,
        DateTime CreatedAt,
        bool Active,
        bool IsAutomation = false, bool IsReview = false, bool IsNonCoding = false);

    // LinkedAt is when the commit was put on the card; CommittedAt is the commit's own date. "Since"
    // views filter on LinkedAt: linking an old commit during a session is that session's activity.
    public record BoardCommitDto(string Sha, string ShortSha, string Author, string Message, DateTime CommittedAt, DateTime LinkedAt);
    public record BoardCardSummaryResponse(
        string Id,
        string Key,
        string ColumnId,
        int Position,
        string Title,
        string Description,
        string? Assignee,
        string Priority,
        int? Points,
        List<string> Tags,
        bool Blocked,
        int CommentCount,
        string? ActiveSessionId,
        string? ActiveTabId,
        DateTime CreatedAt,
        DateTime UpdatedAt,
        BaseLlmOptions? BaseLlmOptions = null,
        string Type = BoardCardTypes.Default,
        string BoardId = "",
        bool Flagged = false,
        bool HasActiveAutomation = false, string? DisplayId = null,
        bool AgentMade = false, bool HasWaitingAutomation = false,
        string? AgentMadeBy = null, string? AgentMadeSessionId = null, string? JiraIssueKey = null,
        string WorkflowMode = "manual", string? ManagerSelection = null, BaseLlmOptions? ManagerBaseLlmOptions = null)
    {
        /// <summary>A desktop MCP client has a current activity lease; this does not identify a terminal tab.</summary>
        public bool HasActiveDesktopAgent { get; init; }

        /// <summary>The desktop app recorded on the card, including after its activity ends.</summary>
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? DesktopAppName { get; init; }
        /// <summary>The card was first received through hosted sync.</summary>
        public bool RemoteCreated { get; init; }
        /// <summary>The tracker this card is linked to ("jira" or "ado"), or null. JiraIssueKey stays for older clients.</summary>
        public string? RemoteProvider { get; init; }
        /// <summary>The linked issue's key: <c>APP-7</c> for Jira, <c>#123</c> for an Azure DevOps work item.</summary>
        public string? RemoteIssueKey { get; init; }
        /// <summary>The linked issue's page, built from the saved connection; null when it can't be.
        /// Filled for list and page responses, so a lane tile's badge links (VIBE-171).</summary>
        public string? RemoteIssueUrl { get; init; }
        /// <summary>Why post-processing marked this finished card a ghost (<c>no-code</c>, <c>not-landed</c>), or null (VIBE-185).</summary>
        public string? GhostReason { get; init; }
        /// <summary>Keep the card's slot during automatic activity promotion.</summary>
        public bool Pinned { get; init; }
        /// <summary>The newest lane-step skip an agent made that a person has not dismissed (VIBE-338).</summary>
        public BoardAgentSkipDto? AgentSkip { get; init; }
    }
    public record BoardCardListResponse(List<BoardCardSummaryResponse> Cards)
    {
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public IReadOnlyList<BoardCardLanePage>? Lanes { get; init; }
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public IReadOnlyList<string>? Assignees { get; init; }
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public IReadOnlyList<string>? Tags { get; init; }
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public int? TotalCount { get; init; }
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public int? FilteredCount { get; init; }
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public int? BlockedCount { get; init; }
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public long? RemainingPoints { get; init; }
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public int? FlaggedCount { get; init; }
        /// <summary>Every epic card on the board (VIBE-443), with the first page only and whatever the filters are.</summary>
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public IReadOnlyList<BoardEpicDto>? Epics { get; init; }
    }
    /// <summary>A card as an epic shows it. Live means an agent in this project is on it now, and InDesktopApp that it has no terminal here to go to. DesktopAppName is the desktop app that worked on it.</summary>
    public record BoardEpicCardDto(string Id, string Key, string DisplayId, string Title, string BoardId, string BoardName,
        string ColumnId, string LaneName, string LaneColor, bool Blocked, bool Flagged, bool IsCurrentProject, bool Live,
        bool InDesktopApp = false, string? Assignee = null, string? DesktopAppName = null);
    /// <summary>One line of an epic's list. Card is null when no live card has that key.</summary>
    public record BoardEpicItemDto(string Key, bool Ordered, string Label, BoardEpicCardDto? Card);
    public record BoardEpicDto(BoardEpicCardDto Card, IReadOnlyList<BoardEpicItemDto> Items);
    /// <summary>A card's place in an epic: its number out of the ordered cards (null for any time), the card it waits for and the one waiting for it.</summary>
    public record BoardEpicMembershipDto(BoardEpicCardDto Epic, int? Number, int OrderedCount, BoardEpicCardDto? WaitsFor, BoardEpicCardDto? Next);
    /// <summary>CardId is the card a person picked for a new row. The store refuses the row when its key leads to another card.</summary>
    public record BoardEpicItemRequest(string? Key = null, bool Ordered = false, string? CardId = null);
    /// <summary>Add puts cards at the end of an epic's list. Items replaces the list, and only while it still reads as Expected.</summary>
    public record UpdateBoardEpicRequest(List<BoardEpicItemRequest>? Add = null, List<BoardEpicItemRequest>? Items = null, List<BoardEpicItemRequest>? Expected = null);
    public record BoardLinkedCardDto(string Id, string Key, string Title, string BoardId, string BoardName, string ColumnId, string ColumnName, string? DisplayId = null, string? ProjectPath = null, bool IsCurrentProject = true);
    public record BoardCardLinkCandidatesResponse(List<BoardLinkedCardDto> Cards);
    /// <summary>Repo-relative paths (forward slashes) for the composer's `@path` typeahead; <c>Truncated</c> when more matched than the cap.</summary>
    public record BoardFileSearchResponse(List<string> Files, bool Truncated);
    public record BoardSearchTileResponse(BoardCardSummaryResponse Card, string BoardName, string ColumnName, bool IsCurrentProject, bool Shared);
    public record BoardSearchResponse(IReadOnlyList<BoardSearchHit> Cards, IReadOnlyList<BoardSearchTileResponse> Tiles);
    // RemoteProvider is the owning board's dedicated tracker, as on BoardSummaryResponse.
    public record LocalBoardCardResponse(BoardCardResponse Card, string ProjectPath, string BoardName,
        List<BoardColumnResponse> Columns, bool IsCurrentProject, bool IsJiraBoard = false, string? RemoteProvider = null,
        bool Shared = false);
    public record LinkBoardCardRequest(string? Card = null);
    public record BoardCardResponse(
        string Id,
        string Key,
        string ColumnId,
        int Position,
        string Title,
        string Description,
        string? Assignee,
        string Priority,
        int? Points,
        List<string> Tags,
        bool Blocked,
        int CommentCount,
        string? ActiveSessionId,
        string? ActiveTabId,
        DateTime CreatedAt,
        DateTime UpdatedAt,
        List<BoardCommentDto> Comments,
        List<BoardCommitDto> Commits,
        List<BoardSessionDto> Sessions,
        List<BoardAttachmentDto> Attachments,
        BaseLlmOptions? BaseLlmOptions = null,
        List<BoardCommentDto>? Notes = null,
        string Type = BoardCardTypes.Default,
        string BoardId = "",
        bool Flagged = false,
        bool HasActiveAutomation = false, string? DisplayId = null,
        bool AgentMade = false, bool HasWaitingAutomation = false,
        string? AgentMadeBy = null, string? AgentMadeSessionId = null, string? JiraIssueKey = null,
        string WorkflowMode = "manual", string? ManagerSelection = null, BaseLlmOptions? ManagerBaseLlmOptions = null)
    {
        /// <summary>A desktop MCP client has a current activity lease, independently of terminal activity.</summary>
        public bool HasActiveDesktopAgent { get; init; }

        /// <summary>The desktop app recorded on the card, including after its activity ends.</summary>
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? DesktopAppName { get; init; }
        /// <summary>The card was first received through hosted sync.</summary>
        public bool RemoteCreated { get; init; }
        public string? JiraIssueUrl { get; init; }
        public IReadOnlyList<BoardJiraDeliveryDto> JiraDeliveries { get; init; } = [];
        /// <summary>The tracker this card is linked to ("jira" or "ado"), or null. The Jira fields stay for older clients.</summary>
        public string? RemoteProvider { get; init; }
        /// <summary>The linked issue's key: <c>APP-7</c> for Jira, <c>#123</c> for an Azure DevOps work item.</summary>
        public string? RemoteIssueKey { get; init; }
        /// <summary>The linked issue's page, built from the saved connection; null when it can't be.</summary>
        public string? RemoteIssueUrl { get; init; }
        /// <summary>Outbound activity to <see cref="RemoteProvider"/>, newest first (the Jira delivery shape).</summary>
        public IReadOnlyList<BoardJiraDeliveryDto> RemoteDeliveries { get; init; } = [];
        public IReadOnlyList<BoardCodeLink> CodeLinks { get; init; } = [];
        public List<BoardLinkedCardDto> LinkedCards { get; init; } = [];
        public BoardHandoff? PreviousWork { get; init; }
        public IReadOnlyList<BoardFileReference> FileCandidates { get; init; } = [];
        /// <summary>The card's research (VIBE-410), or null when it has none. Research comments are left out of Comments.</summary>
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public BoardResearchDto? Research { get; init; }
        /// <summary>Why post-processing marked this finished card a ghost, or null (VIBE-185).</summary>
        public string? GhostReason { get; init; }
        /// <summary>Keep the card's slot during automatic activity promotion.</summary>
        public bool Pinned { get; init; }
        /// <summary>The newest lane-step skip an agent made that a person has not dismissed (VIBE-338).</summary>
        public BoardAgentSkipDto? AgentSkip { get; init; }
        /// <summary>The cards an epic card lists (VIBE-443), or null for an ordinary card.</summary>
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public BoardEpicDto? Epic { get; init; }
        /// <summary>The epics that list this card, and its place in each.</summary>
        public IReadOnlyList<BoardEpicMembershipDto> InEpics { get; init; } = [];
    }
    public record BoardJiraDeliveryDto(string SourceId, string Kind, string Status, string? Message);
    /// <summary>An agent's open lane-step skip: the step, its reason, who and when, and how many are open.</summary>
    public record BoardAgentSkipDto(string StepName, string Reason, string AuthorLabel, DateTime CreatedAt, int OpenCount);
    public record CreateBoardCardRequest(
        string? Title = null,
        string? ColumnId = null,
        string? Description = null,
        string? Assignee = null,
        string? Priority = null,
        JsonElement Points = default,
        List<string>? Tags = null,
        bool? Blocked = null,
        BaseLlmOptions? BaseLlmOptions = null,
        string? Type = null,
        // Which board's left-most lane takes the card when ColumnId is omitted; null = the first board.
        string? BoardId = null,
        bool? Flagged = null, string? DisplayId = null, List<string>? LinkedCardIds = null,
        bool? AgentMade = null, string? AgentMadeBy = null, string? AgentMadeSessionId = null,
        string? WorkflowMode = null, string? ManagerSelection = null, BaseLlmOptions? ManagerBaseLlmOptions = null,
        // The cards picked for a new epic (VIBE-443). The store checks them and writes the list into the description.
        List<BoardEpicItemRequest>? EpicCards = null);
    public record UpdateBoardCardRequest(
        string? Title = null,
        string? ColumnId = null,
        string? Description = null,
        string? Assignee = null,
        string? Priority = null,
        JsonElement Points = default,
        List<string>? Tags = null,
        bool? Blocked = null,
        BaseLlmOptions? BaseLlmOptions = null,
        bool ClearBaseLlmOptions = false,
        // Appended to the current description in the same transaction as every other
        // field of this request. Mutually exclusive with Description.
        string? DescriptionAppend = null,
        string? Type = null,
        bool? Flagged = null, string? DisplayId = null, string? FlagReason = null,
        string? WorkflowMode = null, string? ManagerSelection = null, BaseLlmOptions? ManagerBaseLlmOptions = null,
        bool ClearManagerBaseLlmOptions = false,
        // Removes the post-processing ghost (VIBE-185). Nothing sets one through this request.
        bool ClearGhost = false,
        // The text around an epic card's list (VIBE-443). The list stays as it is on the server, so
        // this never undoes a change to it. Not together with Description or DescriptionAppend.
        string? EpicText = null);

    // SkipAutomations (VB-34): move without recording a lane entry for the destination lane's
    // Automations. Per request, never sticky; the skip is recorded as a comment by the user.
    public record MoveBoardCardRequest(string? ColumnId = null, int? Position = null, bool SkipAutomations = false,
        string? BoardId = null, bool RefreshResearch = false);
    public record SetBoardCardPinRequest(bool Pinned);
    public record MergeBoardCardsRequest(string? TargetCard = null);
    // SyncToRemote is the provider-neutral name: false keeps the comment off a linked Jira issue or
    // Azure DevOps work item. SyncToJira stays as an alias; SyncToRemote wins when both are sent.
    public record AddBoardCommentRequest(string? Body = null, bool SyncToJira = true, bool? SyncToRemote = null)
    {
        [JsonIgnore] public bool Sync => SyncToRemote ?? SyncToJira;
    }
    public record AddBoardNoteRequest(string? Body = null, bool SyncToJira = true, bool? SyncToRemote = null)
    {
        [JsonIgnore] public bool Sync => SyncToRemote ?? SyncToJira;
    }
    public record BoardNoteListResponse(List<BoardCommentDto> Notes);
    public record AddBoardAttachmentRequest(string? Name = null, string? DataUrl = null, long? Bytes = null, string? MimeType = null);
    public record LinkBoardCodeRequest(string? Url = null);
    public record LinkBoardCommitRequest(string? Sha = null);
    public record AddBoardSessionRequest(string? Id = null, string? DisplayName = null);
    public record UpdateBoardSessionRequest(string? DisplayName = null);
    public record LaunchBoardCardRequest(string? Selection = null, string? Intent = null, ReviewLaunchRequest? Review = null, string? Question = null, string? Task = null);
    public record ReviewLaunchRequest(ReviewerRouting? Routing = null, ReviewerTarget? Override = null);
    public record LaunchBoardCardResponse(
        string TabId,
        string? SessionId,
        string? Cli,
        string? WorkingDirectory,
        string CardId,
        string CardKey,
        string Selection);

    // Board manager (VIBE-52 follow-up, VIBE-204): one manager per board for its Agent-workflow cards,
    // behind the machine-wide AI board manager switch (off by default).
    /// <summary>Reused is true when the board's manager was already running and this is its tab.</summary>
    public record LaunchBoardManagerResponse(string TabId, string? SessionId, string? Cli, string BoardId, string Selection, bool Reused);
    /// <summary>The board manager session whose tab is live in this root.</summary>
    public record BoardManagerActiveSession(string SessionId, string TabId, string Cli, string Selection, DateTime StartedAt);
    /// <summary>
    /// Saved manager settings, their revision, the live session (if any) and the board it covers:
    /// managed and own-manager Agent cards, flagged managed cards and live implementation workers.
    /// While <see cref="Enabled"/> is false (the AI board manager switch is off) every other field is empty.
    /// </summary>
    public record BoardManagerResponse(string? Selection, BaseLlmOptions? BaseLlmOptions, int Revision, BoardManagerActiveSession? Active, int ManagedCards, int OwnManagerCards,
        bool Enabled = true, string? Instructions = null, int MaxWorkers = 1, int RunningWorkers = 0, int FlaggedCards = 0,
        BoardManagerElsewhereSession? Elsewhere = null, IReadOnlyList<BoardManagerFlaggedCard>? Flagged = null);
    /// <summary>
    /// The board manager another VibeRails window on this project is running (VIBE-262), when this
    /// root has none: it has no tab here, so it can be neither focused nor stopped from this window.
    /// </summary>
    public record BoardManagerElsewhereSession(string SessionId, string Cli, string Selection, DateTime StartedAt);
    /// <summary>A flagged card the board manager runs, newest activity first, for the chip's "needs you" list (VIBE-262).</summary>
    public record BoardManagerFlaggedCard(string Id, string Key, string? DisplayId, string Title, string LaneName);
    /// <summary>
    /// An empty or null selection clears the board manager. Base options apply to base CLIs only.
    /// A null <see cref="Instructions"/> or <see cref="MaxWorkers"/> keeps the saved value; "" clears the instructions.
    /// </summary>
    public record UpdateBoardManagerRequest(string? Selection = null, BaseLlmOptions? BaseLlmOptions = null, int? ExpectedRevision = null,
        string? Instructions = null, int? MaxWorkers = null);
    /// <summary>Stopped is false when no board manager was running in this root.</summary>
    public record StopBoardManagerResponse(bool Stopped, string? SessionId);
    /// <summary>The machine-wide AI board manager switch.</summary>
    public record BoardManagerFeatureResponse(bool Enabled);
    /// <summary>Enabled is required; a missing value is refused rather than read as off.</summary>
    public record UpdateBoardManagerFeatureRequest(bool? Enabled = null);

    public record MergeBackResponse(
        bool Success,
        string Message
    );

    public record SandboxListResponse(
        List<SandboxResponse> Sandboxes
    );

    // Environment DTOs
    // AutomationWorker is create-only classification (see LLM_Environment.AutomationWorker);
    // UpdateEnvironmentRequest deliberately has no counterpart.
    // WorkspaceMode is an int on the wire (not the enum) so a value from a newer or corrupted
    // client fails as a 400 from explicit validation rather than a 500 out of the deserializer.
    // See EnvironmentWorkspaceMode: 0 = project directory, 1 = persistent clone, 2 = clone per run.
    public record CreateEnvironmentRequest(
        string Name,
        string Cli,
        string? CustomArgs = null,
        string? CustomPrompt = null,
        bool Hidden = false,
        bool AutomationWorker = false,
        int WorkspaceMode = 0,
        List<EnvironmentStepRequest>? Steps = null,
        string? Purpose = null,
        ReviewerRouting? ReviewerRouting = null
    );

    // Hidden is nullable so a stale client that omits it leaves the stored value untouched
    // (same guard as CustomArgs/CustomPrompt) instead of resetting a hidden env to visible.
    // WorkspaceMode carries the same guard: switching an environment into or out of a clone
    // is a deliberate act, never a side effect of a cached client saving something else.
    public record UpdateEnvironmentRequest(
        string Name,
        string? CustomArgs = null,
        string? CustomPrompt = null,
        bool? Hidden = null,
        int? WorkspaceMode = null,
        // Same nullable guard, and it matters more here than anywhere else: the steps editor is a
        // separate modal, so an env form saved without ever opening it must leave them alone
        // rather than replace them with an empty list.
        List<EnvironmentStepRequest>? Steps = null,
        string? Purpose = null,
        ReviewerRouting? ReviewerRouting = null
    );

    // Environment Step DTOs. Steps ride on the environment endpoints as a child collection, the
    // same way JobTriggers ride on Jobs, rather than getting their own CRUD surface.
    // Position is implied by array order and is never sent by the client.
    public record EnvironmentStepDto(
        string Id,
        int Phase,
        int Position,
        string Name,
        string Command,
        bool StartMinimized,
        int TimeoutSeconds,
        bool Enabled
    );

    // Id is the client-generated GUID; round-tripping it is what keeps {{step:<id>}} prompt
    // references stable across the delete-all + reinsert save. Null/invalid → server generates.
    public record EnvironmentStepRequest(
        int Phase,
        string Name,
        string Command,
        bool StartMinimized = false,
        int TimeoutSeconds = 600,
        bool Enabled = true,
        string? Id = null
    );

    /// <summary>Runs one command exactly as a real step would, but hidden and captured so the
    /// output can render in the editor. Takes the command inline so an unsaved step is testable
    /// before you commit to it.</summary>
    public record TestEnvironmentStepRequest(
        string Command,
        string? WorkingDirectory = null,
        int TimeoutSeconds = 600
    );

    /// <summary>One SSE frame from the step test stream. Type is "line" | "done" | "error".</summary>
    public record EnvironmentStepTestEvent(
        string Type,
        string? Line = null,
        bool IsError = false,
        int? ExitCode = null,
        long? DurationMs = null,
        string? Message = null
    );

    // WorkspacePath/WorkspaceBranch are null until the clone actually exists — a clone-mode
    // environment reports its mode from the moment it is created, but the directory is only
    // provisioned on first launch, so the UI must treat "mode set, path null" as valid.
    public record EnvironmentResponse(
        int Id,
        string Name,
        string Cli,
        string Path,
        string CustomArgs,
        string CustomPrompt,
        string DefaultPrompt,
        DateTime LastUsedUTC,
        bool Hidden,
        bool AutomationWorker,
        int WorkspaceMode = 0,
        int? WorkspaceSandboxId = null,
        string? WorkspacePath = null,
        string? WorkspaceBranch = null,
        List<EnvironmentStepDto>? Steps = null,
        string Purpose = "work",
        ReviewerRouting? ReviewerRouting = null,
        // The project the setup was saved in; null for setups saved before project scoping
        // (2026-08-08), which the list route shows in every project. Lets the Agents page keep
        // those apart from this project's own setups. Display only; never written back.
        string? ProjectPath = null
    );

    public record EnvironmentListResponse(
        List<EnvironmentResponse> Environments
    );

    // Shared launch-picker preferences. Keys intentionally match the browser's
    // existing selection values (base:{cli} / env:{id}:{cli}) so saved ordering
    // does not need a second identity scheme.
    public record LlmPickerPreferenceItem(
        string Key,
        string Kind,
        string Group,
        string Label,
        string Cli,
        int? EnvironmentId,
        bool Enabled,
        int Order,
        bool InProject = true
    );

    public record LlmPickerPreferencesResponse(
        List<LlmPickerPreferenceItem> Items
    );

    public record UpdateLlmPickerPreferencesRequest(
        List<LlmPickerPreferenceItem>? Items
    );

    // Versioned document persisted in GlobalCache. Custom Environment visibility
    // deliberately stays out of this document because Environments.Hidden remains
    // the compatibility boundary for older clients.
    public record LlmPickerPreferenceDocument(
        int Version,
        List<string> BaseOrder,
        List<string> EnvironmentOrder,
        List<string> DisabledBaseKeys
    );

    // Nav Automation launcher preferences. Keys are job:{id} / script:{name} so saved
    // ordering survives renames; labels are resolved from the live catalogs. Kind is
    // "automation" (a Job) or "script" (any Python script in the scripts folder, signed
    // or not; JobId is 0). Status carries the script's signing status (approved |
    // modified | unapproved) so the launcher only offers signed ones; null for automations.
    public record AutomationNavPreferenceItem(
        string Key,
        string Kind,
        string Label,
        long JobId,
        bool Enabled,
        int Order,
        string? Status = null,
        string? ScriptFileName = null
    );

    public record AutomationNavPreferencesResponse(
        List<AutomationNavPreferenceItem> Items
    );

    public record UpdateAutomationNavPreferencesRequest(
        List<AutomationNavPreferenceItem>? Items
    );

    // Versioned document persisted in GlobalCache. Order and hidden state both live
    // here (unlike the LLM picker, no per-row compatibility flag exists on the Job),
    // and entries for automations outside the current project scope are preserved
    // across saves so switching projects never rewrites another project's choices.
    public record AutomationNavPreferenceDocument(
        int Version,
        List<string> Order,
        List<string> HiddenKeys
    );

    // Python script signing (hash pinning). A script is runnable only while its
    // canonical content hash matches the approval the user blessed with their PIN.
    public record PythonScriptInfo(
        string Name,
        string Status,
        string? ApprovedUtc,
        string? ModifiedUtc,
        long SizeBytes,
        string Path,
        bool RequirePinEachRun = false,
        string? Id = null,
        string? DisplayName = null,
        string Scope = "global",
        string? ProjectPath = null,
        bool RequiresWritePin = false
    );

    public record PythonScriptListResponse(
        bool PinConfigured,
        string ScriptsDirectory,
        List<PythonScriptInfo> Scripts,
        bool RequirePinEachRun = false
    );

    public record SetPythonScriptPinRequest(
        string? CurrentPin,
        string? NewPin,
        string? PresenceProof = null
    );

    /// <summary>
    /// <paramref name="ExpectedVersion"/> is the content version the editor showed. When given,
    /// signing refuses a file that changed since, so the PIN never approves unseen text (VIBE-319).
    /// </summary>
    public record PythonScriptApprovalRequest(
        string? Name,
        string? Pin,
        string? ExpectedVersion = null
    );

    public record PythonScriptRunPinRequirementRequest(string? Name, bool Enabled, string? Pin);

    // Arguments are the resolved argv tokens the run window previews on its command
    // line: what the user sees there is exactly what is sent. They never reach a shell
    // (CliWrap passes argv straight to the interpreter), and the script itself is still
    // gated by the signed-hash check. StandardInput is piped to the process's stdin.
    public record PythonScriptTerminalRequest(string? Name, string? Pin = null, int Cols = 80, int Rows = 24);

    // Setup page. The install request carries catalog IDs only; the command text is resolved
    // server-side from SetupToolCatalog and is never read from the request.
    public record SetupInstallTerminalRequest(string? Tool, string? Method, int Cols = 80, int Rows = 24);

    public record SetupInstallMethodResponse(
        string Id, string Label, string Command, string? Requires, string? Note, bool Recommended);

    public record SetupToolResponse(
        string Id,
        string Name,
        string Group,
        string Why,
        string DocsUrl,
        string? Brand,
        string State,
        string? Path,
        string? Version,
        List<SetupInstallMethodResponse> Methods);

    public record SetupStatusResponse(string Platform, DateTimeOffset CheckedUtc, List<SetupToolResponse> Tools);

    /// <summary>
    /// The probe result kept in GlobalCache (<c>setup.tool-status.v1</c>). Ready and Restart needed
    /// are relative to the PATH of the process that probed, so <see cref="LaunchPathHash"/> records it.
    /// </summary>
    public record SetupStatusDocument(
        int Version,
        string Platform,
        DateTimeOffset CheckedUtc,
        List<SetupToolStatusEntry> Tools,
        string? LaunchPathHash = null)
    {
        public const int CurrentVersion = 1;
    }

    public record SetupToolStatusEntry(string Id, string State, string? Path, string? Version);

    public record PythonScriptRunRequest(
        string? Name,
        List<string>? Arguments = null,
        string? StandardInput = null,
        string? Pin = null
    );


    // Script authoring never creates approvals. External writes require the signing PIN.
    // Saves use the raw-byte Version as an optimistic concurrency
    // token; the signing status still comes from the separately approved canonical hash.
    public record PythonScriptContentResponse(
        string Name,
        string Content,
        string Status,
        string? ModifiedUtc,
        long SizeBytes,
        string Version
    );

    public record PythonScriptSaveRequest(
        string? Name,
        string? Content,
        string? ExpectedVersion = null,
        string? Directory = null,
        string? DisplayName = null,
        string Scope = "global",
        bool RequirePinEachRun = false,
        string? Pin = null
    );

    public record PythonScriptSaveResponse(
        PythonScriptListResponse State,
        string Version
    );

    public record PythonScriptImportRequest(
        string? SourcePath,
        string? Name = null,
        string? DisplayName = null,
        string Scope = "global",
        bool RequirePinEachRun = false
    );

    public record UserScriptRegistration(string Id, string Path, string DisplayName,
        string? ProjectPath, bool RequirePinEachRun = false);
    public record UserScriptLibrary(List<UserScriptRegistration> Scripts);
    public record PythonScriptSettingsRequest(string Name, string DisplayName, string Scope,
        bool RequirePinEachRun, string? Pin = null);

    public record PythonScriptRenameRequest(
        string? Name,
        string? NewName,
        string? Pin = null
    );

    // ReturnJson is the script's return value: the JSON object or array it printed as
    // the whole of stdout, or on stdout's last line. Null when the script printed no
    // such value — a bare number or a line of prose is output, not a return value.
    public record PythonScriptRunResponse(
        string Name,
        int ExitCode,
        bool TimedOut,
        string StandardOutput,
        string StandardError,
        double DurationMs,
        string StartedUtc,
        string? ReturnJson = null
    );

    public record PythonScriptInteractiveRunResponse(
        string Name,
        string TabId,
        string Message
    );

    public record PythonScriptRunRecord(
        string Name,
        string StartedUtc,
        int ExitCode,
        bool TimedOut,
        double DurationMs
    );

    public record PythonScriptRunHistoryResponse(
        List<PythonScriptRunRecord> Runs
    );

    // Versioned signing state persisted at ~/.vibe_rails/script_signing.json:
    // the PBKDF2 PIN verifier plus every approval (script name → canonical hash).
    public record PythonScriptSigningDocument(
        int Version,
        PythonScriptPinRecord? Pin,
        List<PythonScriptApprovalRecord> Approvals,
        bool RequirePinEachRun = false,
        List<string>? RequirePinEachRunNames = null
    );

    public record PythonScriptPinRecord(
        string Salt,
        int Iterations,
        string Hash
    );

    public record PythonScriptApprovalRecord(
        string Name,
        string Hash,
        string ApprovedUtc
    );

    // Hook Management DTOs
    public record HookFileStatusResponse(
        string Name,
        string State,
        bool Installed,
        bool Current,
        string Message
    );

    public record HookStatusResponse(
        bool InGitRepo,
        bool IsInstalled,
        bool NeedsRepair,
        string State,
        string? Message,
        string? RepositoryPath,
        string? HooksPath,
        bool AutoInstallEnabled,
        HookFileStatusResponse? PreCommit,
        HookFileStatusResponse? CommitMessage,
        HookFileStatusResponse? PostCommit,
        // The hook Git still runs when it is told to skip hooks. Null from a response without a repository.
        HookFileStatusResponse? PrepareCommitMessage = null
    );

    /// <param name="RequiresConfirmation">
    /// True when <c>core.hooksPath</c> points outside the git directory: nothing was written,
    /// and the client may retry with <paramref name="HooksPath"/> as the confirmed directory.
    /// </param>
    public record HookActionResponse(
        bool Success,
        string Message,
        bool RequiresConfirmation = false,
        string? HooksPath = null
    );

    // ApprovedBy (VB-50 slice E): for a deferred signature finding, the reviewer whose verified
    // approval over the staged tree the commit hook will apply, read from the review-request ledger.
    public record VcaRuleFindingResponse(
        string Status,
        string Enforcement,
        string Rule,
        string Reason,
        string SourcePath,
        string Guidance,
        string? Acknowledgment,
        string? ApprovedBy = null
    );

    public record VcaValidationOverviewResponse(
        string Outcome,
        int StagedFileCount,
        int ApplicableRuleCount,
        int FindingCount,
        int StopCount,
        int CommitCount,
        int WarningCount,
        int DeferredCount,
        List<VcaRuleFindingResponse> Findings
    );

    public record HookPreviewResponse(
        bool Success,
        int ExitCode,
        string Status,
        string Title,
        string Output,
        DateTime StartedUtc,
        long DurationMs,
        double? HealthScore = null,
        string? Rating = null,
        int? AnalyzedFileCount = null,
        int? SkippedFileCount = null,
        VcaValidationOverviewResponse? Validation = null,
        MintLintReportResponse? Report = null,
        int? IgnoredFileCount = null
    );

    // MintLint code-analyzer report: every metric measured per file and how each score
    // was assembled (metric → category worst-signal → weighted overall roll-up).
    // Direction describes the RAW measured value: "LB" = lower is better, "HB" = higher is
    // better, "NA" = unknown/mixed. Concern scores are always higher-is-worse.
    public record MintLintMetricResponse(
        string Name,
        double Value,
        double Score,
        double Warn,
        double Critical,
        bool HigherIsBetter,
        string? Source = null,
        int? Line = null,
        string? Snippet = null,
        string Direction = "NA"
    );

    public record MintLintCategoryResponse(
        string Name,
        double Score,
        double Weight,
        double WeightedScore,
        List<MintLintMetricResponse> Metrics,
        string Direction = "NA"
    );

    // ReferencedByCount = distinct other repo files referencing this file's declared
    // classes/functions; Priority = concern attributable to this change scaled up by that
    // reach, used to rank which bad code matters most. BaselineScore is the committed
    // (pre-change) version's concern; IntroducedScore = Score - BaselineScore. Concern the
    // file already had counts half toward priority.
    // Grade is the letter for health (100 - Score). Findings lists every function, type and
    // file-level measurement past its warning limit, worst first; Categories carry only the
    // worst value of each metric. Both are absent from reports saved before VIBE-274.
    public record MintLintFileReportResponse(
        string File,
        double Score,
        string Rating,
        List<MintLintCategoryResponse> Categories,
        int ReferencedByCount = 0,
        double Priority = 0,
        double? BaselineScore = null,
        double? IntroducedScore = null,
        string? Grade = null,
        List<MintLintFindingResponse>? Findings = null
    );

    // One measurement past its warning or critical limit, for one declaration. Level is
    // "warning" or "critical"; Scope is "function", "class" or "file". Source is null for a
    // file-level measurement and for code outside any function. Previous is the value the
    // same-named function had before the change, when it existed.
    public record MintLintFindingResponse(
        string Name,
        string Level,
        double Value,
        double Warn,
        double Critical,
        bool HigherIsBetter,
        string Scope,
        string? Source = null,
        int? Line = null,
        int? EndLine = null,
        double? Previous = null
    );

    // The single worst measurement of one metric across the whole scan, with the code
    // that caused it.
    public record MintLintWorstMetricResponse(
        string Name,
        string File,
        double Value,
        double Score,
        double Warn,
        double Critical,
        bool HigherIsBetter,
        string? Source = null,
        int? Line = null,
        string? Snippet = null,
        string Direction = "NA"
    );

    // One card of the Overview strip, aggregated across the whole scan so the frontend
    // renders what the backend decided instead of re-deriving it. Concern is the AVERAGE
    // category risk across the files that have the category (the changeset picture);
    // WorstConcern keeps the single worst file's number, and the worst measurement
    // behind it stays attributed.
    public record MintLintOverviewCardResponse(
        string Category,
        double Concern,
        string Direction,
        double? WorstConcern = null,
        string? WorstMetricName = null,
        double? WorstMetricValue = null,
        string? WorstMetricDirection = null,
        string? WorstMetricFile = null
    );

    // One fixed row of the score card's always-present metric roster, describing the
    // WHOLE changeset: the average value/risk across every file where the metric was
    // measured, with the single worst measurement kept alongside for context. Combined
    // rows (Coupling, Testability) carry the member metric with the higher average risk;
    // MetricName says which member that was. Measured=false rows render as
    // "not measured", never disappear.
    public record MintLintScorecardEntryResponse(
        string Label,
        bool Measured,
        int FileCount = 0,
        double? AverageValue = null,
        double? AverageConcern = null,
        double? WorstValue = null,
        double? WorstConcern = null,
        string Direction = "NA",
        string? MetricName = null,
        string? File = null,
        string? Source = null,
        int? Line = null
    );

    public record MintLintReportResponse(
        double Score,
        string Rating,
        int AnalyzedFileCount,
        int SkippedFileCount,
        List<MintLintFileReportResponse> Files,
        List<MintLintWorstMetricResponse>? WorstMetrics = null,
        List<MintLintOverviewCardResponse>? Overview = null,
        List<MintLintScorecardEntryResponse>? Scorecard = null,
        string? Grade = null
    );

    // Full working-tree file content for the Code quality source pane. Content is null
    // when the file is missing, unreadable, binary, or over the size cap.
    public record CodeAnalyzerSourceResponse(
        string Path,
        string? Content,
        bool Exists = true,
        bool IsBinary = false,
        bool Truncated = false
    );

    // Code quality ignore list: files the user removed from scan results, with an
    // optional reason ("test" / "config" / "other" plus free text). MatchKind is
    // "file" (default, exact path) or "directory" (the path itself plus everything
    // underneath it — used to drop a whole Tests/ or node_modules/ folder at once).
    public record CodeAnalyzerIgnoreEntryResponse(
        string Path,
        string MatchKind,
        string? ReasonKind,
        string? ReasonText,
        DateTime CreatedUtc,
        string? Author = null
    );

    public record CodeAnalyzerIgnoreListResponse(
        List<CodeAnalyzerIgnoreEntryResponse> Files
    );

    public record CodeAnalyzerIgnoreRequest(
        string Path,
        string? MatchKind = null,
        string? ReasonKind = null,
        string? ReasonText = null
    );

    /// <summary>
    /// Body for POST /api/v1/code-analyzer/ignores/bulk. Applies one MatchKind + reason
    /// to many paths in a single request so the UI can multi-select files without
    /// firing N round-trips. Returns the count actually applied.
    /// </summary>
    public record CodeAnalyzerIgnoreBulkRequest(
        List<string> Paths,
        string? MatchKind = null,
        string? ReasonKind = null,
        string? ReasonText = null
    );

    public record CodeAnalyzerIgnoreBulkResponse(
        int Applied,
        int Skipped,
        string Message
    );

    public record GitPreflightEventResponse(
        string RunId,
        long Sequence,
        DateTimeOffset TimestampUtc,
        string Type,
        string? StepId,
        string Status,
        string Message,
        string? Output,
        Dictionary<string, string>? Details,
        long? DurationMs,
        bool Blocking,
        bool? CommitAllowed,
        int? StepNumber,
        int? StepCount
    );

    // Validation DTOs
    public record ValidationResultResponse(
        string RuleName,
        string Enforcement,
        bool Passed,
        string? Message,
        List<string>? AffectedFiles
    );

    public record ValidationResponse(
        bool Passed,
        string Message,
        List<ValidationResultResponse> Results
    );

    // Terminal Session DTOs
    public record TerminalStatusResponse(
        bool HasActiveSession,
        string? SessionId = null,
        string? Cli = null,
        string? WorkingDirectory = null,
        bool CanReclaim = false,
        // "bundled" while the session's PTY runs under the bundled Windows console host
        // (VIBE-354); absent otherwise. Such a session's server answers device-attribute and
        // device-status queries, so its viewer must not, and its host does not repaint on resize.
        string? ConsoleHost = null,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] CliUpdateNotice? CliUpdate = null
    );

    public record TerminalTabStatusResponse(
        string TabId,
        DateTime CreatedUTC,
        bool HasActiveSession,
        string? SessionId = null,
        string? Cli = null,
        string? WorkingDirectory = null,
        string? JobRunId = null,
        string? AutomationName = null,
        bool StatusAvailable = true,
        TerminalTabBoardCard? BoardCard = null,
        bool? NeedsAttention = null,
        bool AutomationCompleted = false,
        // The view that owns this tab (VIBE-159: "script-agent:{id}" for the script workbench's
        // agent pane). Owned tabs never appear in the Terminals page's strip.
        string? Owner = null,
        // See TerminalStatusResponse. Only meaningful while StatusAvailable is true.
        string? ConsoleHost = null,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] CliUpdateNotice? CliUpdate = null
    );

    /// <summary>The Board card a tab's session is linked to (VIBE-36); only the tab list fills it.</summary>
    public record TerminalTabBoardCard(string Id, string Key, string Title, string? DisplayId = null);

    public record TerminalTabListResponse(
        List<TerminalTabStatusResponse> Tabs,
        int MaxTabs
    );

    public record StartTerminalRequest(
        string? WorkingDirectory = null,
        string? Cli = null,
        string? EnvironmentName = null,
        string? Title = null,
        // False keeps the session off the viberails.ai relay (an Automation tab, VIBE-316). Null or
        // true shares it when Remote Access is fully set up; nothing makes a session remote otherwise.
        bool? MakeRemote = null,
        string? InitialPrompt = null,
        string? ResumeSessionId = null,
        string? ResumeSummary = null,
        BaseLlmOptions? BaseLlmOptions = null,
        [property: JsonIgnore] bool AuthorizeBoardTools = false,
        int? EnvironmentId = null,
        string? ContextBoardId = null,
        // A card prompt already carries the user's context block (VIBE-229), so the child must not
        // add App and Board context again. It can only leave context out, never add any.
        bool ContextIncluded = false
    )
    {
        /// <summary>Server-only review scope decision. Browser input cannot bypass workspace resolution.</summary>
        [JsonIgnore]
        public bool PreserveWorkingDirectory { get; init; }

        /// <summary>Only the authenticated parent sends this claim in private child headers.</summary>
        [JsonIgnore]
        public VibeRails.Launches.LaunchClaim? LaunchClaim { get; init; }

        /// <summary>
        /// Server-only: where this session started (VIBE-51). The root process sets it and sends it to
        /// the tab's process in private headers; it is never read from the JSON body, so a browser
        /// cannot choose it. Null records no start.
        /// </summary>
        [JsonIgnore]
        public VibeRails.DB.SessionStart? Start { get; init; }

        /// <summary>
        /// Server-only: nobody watches this session (a reviewer an agent started, VIBE-386), so its
        /// PTY closes after two minutes without output, as a lane Agent's does. Sent to the tab's
        /// process in a private header and never read from the JSON body.
        /// </summary>
        [JsonIgnore]
        public bool CloseWhenIdle { get; init; }
    }

    public record TerminalInputRequest(
        string Text,
        bool Submit = false,
        string? ExpectedSessionId = null,
        int EscapeCount = 0,
        bool Paste = false
    );

    public record TerminalInputResponse(
        bool Success,
        string Message,
        string? TabId = null,
        string? SessionId = null
    );

    public record TerminalSnapshotResponse(
        string? TabId,
        string SessionId,
        DateTimeOffset CapturedUtc,
        int Cols,
        int Rows,
        string[] ScreenText,
        [property: JsonPropertyName("xterm_ui_bytes")] TerminalXtermUiBytes? XtermUiBytes = null,
        [property: JsonPropertyName("xterm_png_string")] string? XtermPngString = null
    );

    public record TerminalXtermUiBytes(
        [property: JsonPropertyName("content_type")] string ContentType,
        string Encoding,
        string Format,
        string Base64,
        [property: JsonPropertyName("byte_length")] int ByteLength,
        int Cols,
        int Rows,
        [property: JsonPropertyName("includes_scrollback")] bool IncludesScrollback,
        [property: JsonPropertyName("renderer_hint")] string RendererHint
    );

    public record AgentToolOpenTerminalRequest(
        string? WorkingDirectory = null,
        string? Cli = "Shell",
        string? EnvironmentName = null,
        string? Title = null,
        string? InitialPrompt = null,
        int? EnvironmentId = null
    );

    public record AgentToolSendInputRequest(
        string? TabId,
        string Text,
        bool Submit = false
    );

    public record AgentToolSnapshotRequest(
        string? TabId = null
    );

    public record AgentToolTerminalListResponse(
        List<TerminalTabStatusResponse> Terminals,
        int MaxTerminals
    );

    public record AgentToolControlRequest(
        string? Id,
        string Action,
        JsonElement? Payload = null
    );

    public record AgentToolControlResponse(
        string? Id,
        bool Success,
        string? Error = null,
        JsonElement? Data = null
    );

    // Version/Update DTOs
    public record VersionResponse(
        string Version
    );

    public record ApiVersionResponse(
        string ApiVersion,
        string AppVersion
    );

    public record MessageResponse(
        string Message
    );

    // Push Notification DTOs (per-tab opt-in push, proxied to VibeRails-Front).
    // The client sends the raw pieces — tab label, the user's (possibly blank)
    // computer name, and the status key — and the server composes the title/body
    // and fills the blank computer name with Environment.MachineName before
    // forwarding. Keeping that fallback server-side makes it authoritative even
    // for clients (remote viewers, freshly-loaded tabs) that never learned the
    // machine name.
    public record PushSendRequest(
        string? Label = null,
        string? ComputerName = null,
        string? StatusKey = null,
        string? Tag = null,
        string? ImageBase64 = null
    );

    public record AppSettingsDto(
        bool RemoteAccess,
        string ApiKey,
        bool UseVsCodeTheme,
        // Managed MCP registration is unconditional. Older clients receive true and writes are ignored.
        bool McpEnabled,
        string? ComputerName,
        // Retired enable fields are ignored on writes and always report true. Modes remain editable.
        bool? CodexLlmProxyEnabled,
        string? CodexLlmProxyMode,
        bool? ClaudeLlmProxyEnabled,
        // Retired OpenCode enable field, retained for older clients.
        bool? OpenCodeLlmProxyEnabled,
        // Per-LLM token saver on/off — the whole saver surface since 2026-07-18 (the stage
        // selection is fixed to the catalog's curated set; the old TokenSaverStages field is
        // gone). Nullable for the same stale-client guard as the proxy fields.
        bool? ClaudeTokenSaverEnabled,
        bool? CodexTokenSaverEnabled,
        bool? OpenCodeTokenSaverEnabled,
        // Read-only: the live machine name, used by the client as the placeholder
        // and as the push-notification fallback when ComputerName is blank. Never
        // persisted (see AppSettingsRoutes), so renaming the machine reflects live.
        string? MachineName = null,
        // Request-only: the explicit "remove the stored key" signal. A blank ApiKey means
        // "unchanged" (the masked field was not edited), so without a separate flag a saved key
        // could never be cleared from the UI. Nullable for the same stale-client guard as the
        // proxy fields — a client that omits it must never wipe the key by accident.
        bool? ClearApiKey = null,
        // The one-shot export button is gone. Retained for older clients; responses always
        // report true.
        bool DataExportConfigured = false,
        // Trailer removal is always on. Retained for older clients; requests are ignored and
        // responses always report true. The legacy stored value is preserved.
        bool? RemoveCoAuthorTrailers = null,
        // HTTP-over-WSS proof toggle. Nullable on requests so a cached client that predates the
        // field leaves the persisted choice untouched. Responses always contain an explicit value.
        bool? RouteThroughVibeRailsAi = null,
        // Vibe AI navigation is always shown. Retained for older clients; requests are ignored
        // and responses always report true. The legacy stored value is preserved.
        bool? ShowVibeAiUi = null,
        // Native Grok proxy. Same stale-client nullable guard as the other proxy fields.
        bool? GrokLlmProxyEnabled = null,
        string? GrokLlmProxyMode = null,
        bool? GrokTokenSaverEnabled = null,
        // Session sharing is always on. Kept on the wire so older clients still deserialize;
        // the settings route ignores a request value and always reports true.
        bool? DataExportOptIn = null,
        // Response-only: approved display email, bound to the currently saved API key.
        string? RemoteAccountEmail = null,
        // Nullable requests preserve the saved choice when an older client omits the field.
        // Responses always contain an explicit value; the default/base LLM nudge defaults on.
        bool? CreateVibeStoryTracking = null,
        // Retired legacy-environment nudge. Requests ignore it and responses report false.
        bool? CreateVibeStoryTrackingCustomEnvs = null,
        string? PresenceProof = null,
        // Omitted values preserve saved routes; an empty value clears the enterprise override.
        string? CodexEnterpriseNetworkProxy = null,
        string? ClaudeEnterpriseNetworkProxy = null,
        string? OpenCodeEnterpriseNetworkProxy = null,
        string? GrokEnterpriseNetworkProxy = null,
        // Write-only credentials. Responses return presence flags, never credential bytes.
        string? CodexGatewayBearerToken = null,
        string? ClaudeGatewayBearerToken = null,
        bool? ClearCodexGatewayBearerToken = null,
        bool? ClearClaudeGatewayBearerToken = null,
        bool HasCodexGatewayBearerToken = false,
        bool HasClaudeGatewayBearerToken = false,
        string? CodexInheritedApiBaseUrl = null,
        string? ClaudeInheritedApiBaseUrl = null,
        string? CodexGatewayAuthMode = null,
        string? CodexGatewayApiKeyHeader = null,
        string? ClaudeGatewayAuthMode = null,
        string? ClaudeGatewayApiKeyHeader = null,
        // Keep Claude Code tool search on behind a Claude gateway. Omitted requests preserve it.
        bool? ClaudeGatewaySupportsToolSearch = null,
        // Non-secret inherited fallback status; an explicitly entered gateway masks it.
        bool CodexInheritedBaseBypassesRelay = false,
        bool ClaudeInheritedBaseBypassesRelay = false,
        // Retained for older clients. Requests are ignored and responses always report true.
        bool? VsCodeSpellCheck = null,
        // Retained for older clients. Requests are ignored and the built-in host is always off.
        bool? BuiltInConsoleHost = null,
        // Write-only Antigravity (agy) Gemini API key. Responses return presence only, never key bytes.
        string? AntigravityApiKey = null,
        bool? ClearAntigravityApiKey = null,
        bool HasAntigravityApiKey = false,
        // Plant decoy credentials for new LLM terminals (Settings.DecoyCredentials, VIBE-399), default
        // off. Omitted requests preserve the saved choice; responses always contain an explicit value.
        bool? DecoyCredentials = null
    );
    // Append new fields at the END of this record, with a default. Inserting one in the middle
    // shifts every positional argument after it: call sites only fail to compile when the types
    // stop lining up, so a same-typed neighbour is rebound silently.

    // Narrow update for just the notification computer name. Lets the terminal
    // settings panel change ComputerName without resending (and risking clobbering)
    // the full settings object from a possibly-stale client cache.
    public record UpdateComputerNameDto(string? ComputerName);

    /// <summary>Settings → LLMs "Test" for one provider's Enterprise Network Proxy field (saved or not).</summary>
    public record EnterpriseNetworkProxyTestRequest(string? Provider, string? Url);

    /// <summary>
    /// The outcome of one credential-free request to the gateway. <c>Ok</c> means the gateway was
    /// reached and answered at the API path; <c>SuggestedUrl</c> is a corrected base that answered
    /// when the entered one did not.
    /// </summary>
    public record EnterpriseNetworkProxyTestResponse(
        bool Ok, string Status, string Message, string? TestedUrl, int? StatusCode, string? SuggestedUrl);

    // Display-only ping for the proxy/token-saver meter (see terminal-token-compression.js).
    // Only the authenticated Claude/Codex proxy routes publish this event; ordinary terminal or
    // app activity must not light it. Never include secrets, request bodies, or query strings.
    //   Source: stable proxy name the UI groups by, e.g. "Claude proxy".
    //   Label:  short verb/context, e.g. an HTTP method.
    //   Target: where it went, e.g. an upstream URL (no query string).
    //   Status: outcome, e.g. an HTTP status code.
    //   BytesSaved: this request's minification win, when it was rewritten.
    //   TokensSavedTotal: all-time running tally (~4 bytes/token estimate) for the light's popover.
    //   TokensSavedSession / TokensSavedMonth: the same estimate scoped to this app run (the
    //   light's headline number) and to the current UTC month.
    // A tab child tallies only its own proxy traffic, so the root backend rewrites these three
    // fields with its app-wide view before relaying the ping to the browser (see
    // TerminalTabHostService.RelayChildAppEventsAsync).
    public record ProxyActivityPingPayload(
        string Source,
        string? Label,
        string? Target,
        string? Status,
        long? BytesSaved = null,
        long? TokensSavedTotal = null,
        long? TokensSavedSession = null,
        long? TokensSavedMonth = null,
        long ImageBytesSaved = 0
    );

    // Served by GET /api/v1/token-savings for the UI's initial tally (live updates ride the
    // proxy_activity pings). Bytes are the measured truth; the token fields are the ~4 bytes/token
    // display estimate — all-time, this app run, and the current UTC month — derived server-side
    // so the heuristic lives in one place.
    public record TokenSavingsDto(
        long BytesBefore,
        long BytesAfter,
        long BytesSaved,
        long TokensSaved,
        long TokensSavedSession,
        long TokensSavedMonth
    );

    // Payload for the token_saver_pause app event, and the body of the /llm/control/token-saver
    // responses. PausedUntilUtc is an absolute ISO-8601 instant, not a remaining duration: the
    // browser renders its own countdown and clears the badge when the clock passes it, so the
    // display self-heals without polling and without the server pushing an "it ended" event.
    // Null means not paused (a resume, or an expiry that was observed server-side).
    // TabId is stamped onto the event by TerminalTabHostService.EnrichPayload on the way out of the
    // tab child — the pause is per-tab, and the meter is app-wide.
    public record TokenSaverPausePayload(
        string? PausedUntilUtc,
        bool SaverEnabled = true
    );

    // Payload for the decoy_alert app event (VIBE-399): what the proxy saw in one request. TabId is
    // stamped by TerminalTabHostService.EnrichPayload on the way out of the tab child. Evidence is one
    // of DecoyRequestInspector's constants. The prompt and tool input are bounded excerpts.
    public record DecoyAlertPayload(
        string AlertId,
        string Evidence,
        string BaitDirectory,
        string RelativePath,
        string Provider,
        string? UpstreamHost,
        int StatusCode,
        string? ToolName,
        string? ToolInput,
        string? LastUserPrompt,
        string? SessionId,
        string CreatedUtc
    );

    // GET /api/v1/decoys: what is planted now and the latest alerts (Settings > LLMs > Decoy credentials).
    public record DecoyPlantedResponse(string Id, string Directory, string CreatedUtc, IReadOnlyList<string> Files);
    public record DecoyStatusResponse(
        bool Enabled,
        IReadOnlyList<DecoyPlantedResponse> Planted,
        IReadOnlyList<DecoyAlertPayload> Alerts
    );

    // Legacy v1 payload (POST /api/v1/token-savings).
    // The total is an absolute cumulative value, not a delta — reposting upserts the record
    // keyed by API key + computer name.
    public record TokenSavingsPostDto(
        string ComputerName,
        long TotalTokensSaved
    );

    /// <summary>One idempotent incremental report sent to the hosted v2 endpoint.</summary>
    public record TokenSavingsIncrementDto(
        string ReportId, string ComputerId, string ComputerName, long TokensSaved);

    /// <summary>Receipt confirming the whole incremental report was persisted.</summary>
    public record TokenSavingsReceiptDto(string ReportId, long TokensSaved, DateTimeOffset ReceivedUtc);

    // Compression DTOs — served by /api/v1/compression/*.
    //
    // Outcome and Kind cross the wire as strings, not enum ordinals: the preview renders these
    // directly, and an ordinal would silently change meaning if a value is ever inserted into
    // StageOutcome/StageKind. Same wire-format discipline CompressionCatalog applies to stage ids.
    public record CompressionStageTraceResponse(
        string StageId,
        string Outcome,
        int CharsRemoved
    );

    public record CompressionStageResponse(
        string Id,
        string Name,
        string Summary,
        string Kind,
        bool OnByDefault,
        int Order
    );

    public record CompressionScopeResponse(
        string Id,
        string Name,
        string Summary,
        bool OnByDefault,
        string? Warning
    );

    // Projected live from CompressionCatalog on every request. The catalog is the single source of
    // truth for what the token saver can do; a hand-copied list here would be a fourth place to
    // forget when a stage is added, which is the exact failure the catalog exists to prevent.
    public record CompressionCatalogResponse(
        List<CompressionStageResponse> Stages,
        List<CompressionScopeResponse> Scopes,
        List<string> DefaultSelection
    );

    // {text, toolName, provider[, command]} runs the real pipeline over caller-supplied text
    // (plan_1A A3) -- the bridge that lets exchange-mined candidate strings hit the real pipeline
    // without first being reproduced as live traffic. Provider is the wire key ("anthropic" |
    // "openai" | "zai" | "xai"), matched exactly the way the proxy matches tool names. The former
    // {captureId} replay form went with the capture table (2026-09-17).
    //
    // EnabledIds is nullable because null and empty are different answers: null means "not
    // specified" and resolves to the catalog defaults, empty means "every stage off". See
    // CompressionCatalog.Resolve, which draws that line.
    public record CompressionPreviewRequest(
        string? Text,
        string? ToolName,
        string? Command,
        string? Provider,
        string[]? EnabledIds);

    public record CompressionPreviewResponse(
        string Output,
        List<CompressionStageTraceResponse> Trace,
        int CharsBefore,
        int CharsAfter,
        bool ScopeAllowed
    );

    // Remote PIN DTOs
    public record SetPinRequest(string Pin, string? PresenceProof = null);
    public record SecurityChallengeResponse(bool PinRequired, string? Code);
    public record PinStatusResponse(bool IsSet);

    // BERT Explorer DTOs
    public record BertStatusResponse(
        bool DatabaseExists,
        bool StateDatabaseExists,
        bool ModelAvailable,
        bool SemanticSearchAvailable,
        string DataDirectory,
        string DatabasePath,
        string StateDatabasePath,
        string ModelDirectory,
        string ModelPath,
        string VocabPath,
        int DocumentCount,
        int SessionCount,
        DateTime? LatestCaptureUTC,
        string ModelName,
        int EmbeddingDimension,
        int MaxSequenceLength,
        int VectorCount,
        long VectorDatabaseSizeBytes,
        long StateDatabaseSizeBytes,
        long ModelFileSizeBytes,
        long VocabFileSizeBytes,
        int SessionDocumentCount,
        int SessionVectorCount
    )
    {
        public VibeRails.Services.BertV2.SearchIndexProgress? Indexing { get; init; }
    }

    public record BertCaptureSummaryResponse(
        string DocumentId,
        string SessionId,
        long? UserInputId,
        int? Sequence,
        DateTime? TimestampUTC,
        string? Cli,
        string? EnvironmentName,
        string? WorkingDirectory,
        string? GitCommitHash,
        string UserTextPreview,
        int FileChangeCount,
        string Kind = "input",
        int? ChunkIndex = null
    );

    public record BertCaptureDetailResponse(
        string DocumentId,
        string SessionId,
        long? UserInputId,
        int? Sequence,
        DateTime? TimestampUTC,
        string? Cli,
        string? EnvironmentName,
        string? WorkingDirectory,
        string? GitCommitHash,
        string UserText,
        List<BertFileChangeResponse> FileChanges,
        string RawText,
        string Kind = "input",
        int? ChunkIndex = null
    );

    public record BertCaptureListResponse(
        List<BertCaptureSummaryResponse> Captures,
        int TotalCount,
        int Skip,
        int Take
    );

    public record BertSearchRequest(
        string Query,
        string Mode = "semantic",
        int TopK = 10,
        string Scope = "inputs"
    );

    public record BertSearchHitResponse(
        string DocumentId,
        string SessionId,
        long? UserInputId,
        int? Sequence,
        DateTime? TimestampUTC,
        string? Cli,
        string? EnvironmentName,
        string? WorkingDirectory,
        string? GitCommitHash,
        string UserTextPreview,
        int FileChangeCount,
        double? Score,
        string Kind = "input",
        int? ChunkIndex = null
    );

    public record BertSearchResponse(
        string Query,
        string Mode,
        string Scope,
        int TopK,
        int DocumentCount,
        long SearchTimeMs,
        List<BertSearchHitResponse> Results
    );

    public record UnifiedSearchRequest(
        string Query,
        int TopK = 10
    );

    public record UnifiedSearchHitGroup(
        string Key,
        string Label,
        string Description,
        long SearchTimeMs,
        int CorpusSize,
        List<BertSearchHitResponse> Hits
    );

    public record UnifiedSearchResponse(
        string Query,
        int TopK,
        long TotalSearchTimeMs,
        List<UnifiedSearchHitGroup> Groups
    );

    public record UpdateChatHistorySessionRequest(
        string? SessionDisplayName
    );

    // Chat History DTOs
    public record ChatSummaryResponse(
        string Summary,
        string Transcript,
        IReadOnlyList<ChatHistoryCard>? BoardCards = null
    );

    public record ChatHistoryTranscriptResponse(
        string SessionId,
        string Text
    );

    public record ChatHistoryReplayResponse(
        string SessionId,
        string Content
    );

    public record ChatHistoryRawSessionArchiveResponse(
        string SessionId,
        List<SessionLogResponse> SessionLogs,
        List<UserInputRecord> UserInputs
    );

    public record TerminalReplayChunk(
        int Sequence,
        bool IsAlternateScreen,
        string Data,
        int Cols,
        int Rows
    );

    public record TerminalReplayFrame(
        string Data,
        long DelayMs
    );

    public record TerminalReplayResponse(
        string SessionId,
        int InitialCols,
        int InitialRows,
        List<TerminalReplayChunk> Chunks,
        List<TerminalReplayFrame> Frames,
        // Absolute UTC instant of frame 0, so a caller holding a wall-clock timestamp (a board
        // comment's createdAt) can seek the replay to that moment: offset = t - StartedUtc.
        DateTime? StartedUtc = null
    );

    public record ChatHistoryResponse(
        List<ChatHistoryItem> Items,
        int Page,
        int PageSize
    );

    // Summary DTOs (remote summary service)
    public class SummaryPostDto
    {
        public string SessionText { get; set; } = string.Empty;
    }

    public class SummaryResponseDto
    {
        public string Summary { get; set; } = string.Empty;
    }

    // Send to handoff (VIBE-363): browser -> local route -> viberails.ai.
    public record SessionHandoffRequest(string? Text);

    public record SessionHandoffResponse(
        string Summary,
        int MaxChars,
        IReadOnlyList<ChatHistoryCard>? BoardCards = null
    );

    public class HandoffPostDto
    {
        /// <summary>
        /// Where the handoff's session came from, named as Board publication names it: the desktop's
        /// session id, the repository's folder name and this computer's name (never a path), and the
        /// session's cards on this project's Board. viberails.ai does not read these yet; its request
        /// binding ignores fields it does not know.
        /// </summary>
        public string SessionId { get; set; } = string.Empty;
        public string SourceRepository { get; set; } = string.Empty;
        public string SourceComputer { get; set; } = string.Empty;
        public List<HandoffCardDto> Cards { get; set; } = [];
        public string SessionText { get; set; } = string.Empty;
        public int MaxChars { get; set; }
    }

    /// <summary>A card as Board publication identifies it: its row id and permanent key, never its title.</summary>
    public class HandoffCardDto
    {
        public string CardId { get; set; } = string.Empty;
        public string CardKey { get; set; } = string.Empty;
    }

    /// <summary>The fields VibeRails reads from a viberails.ai refusal before the stream starts.</summary>
    public class HandoffRefusalDto
    {
        public string? Code { get; set; }
        public long EstimatedTokens { get; set; }
        public long MaxTokens { get; set; }
    }

    /// <summary>The final data line of viberails.ai's handoff event stream.</summary>
    public class HandoffStreamEventDto
    {
        public string? Type { get; set; }
        public string? Summary { get; set; }
        public int? Status { get; set; }
        public string? Code { get; set; }
    }

    public record AppToastNotification(
        string Title,
        string Message,
        string Type = "info",
        bool RequireDismiss = false,
        string? Icon = null,
        string? IconBackground = null,
        string? IconColor = null
    );

    // Generic typed event pushed to browser over /api/v1/events/ws
    public record AppEvent(string Type, JsonElement Payload);

    // Session state event payloads
    public record SessionStartedPayload(string SessionId, string Cli);
    public record AutomationTerminalStartedPayload(string TabId, string SessionId, string JobName, string WorkingDirectory);
    public record AutomationTerminalClosedPayload(string TabId);
    public record SessionIdlePayload(string SessionId, string Cli, double IdleForSeconds);
    public record SessionBusyPayload(string SessionId, string Cli);
    public record SessionInputPayload(string SessionId, string Kind, string Source);
    public record SessionWaitingForUserPayload(string SessionId);
    public record SessionCompletedPayload(string SessionId, string Cli, int? ExitCode);

    /// <summary>
    /// An update a CLI announced on its own screen, and the fixed Setup operation that applies it:
    /// <c>Tool</c> and <c>Method</c> are Setup catalog IDs, and <c>Command</c> is the catalog's
    /// text for them, never text read from the terminal. Versions are present only when the notice
    /// shows them (Codex does, Claude Code does not). A session that started before the last
    /// update still announces the old version, which is what <c>SessionStartedUtc</c> is for.
    /// </summary>
    public record CliUpdateNotice(string SessionId, string Tool, string ToolName,
        string Method, string MethodLabel, string Command, DateTimeOffset SessionStartedUtc,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? CurrentVersion = null,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? LatestVersion = null);

    /// <summary>
    /// A pre-launch Environment Step failed and took the launch with it. The step's own window is
    /// on screen with the error, but nothing on that screen explains why the tab never started —
    /// this is what the browser raises a toast from.
    /// </summary>
    public record EnvironmentStepFailedPayload(
        string SessionId,
        string? EnvironmentName,
        int Phase,
        string StepName,
        int ExitCode,
        bool TimedOut,
        string Message);

    [JsonSerializable(typeof(AppToastNotification))]
    [JsonSerializable(typeof(AppEvent))]
    [JsonSerializable(typeof(SessionStartedPayload))]
    [JsonSerializable(typeof(SessionIdlePayload))]
    [JsonSerializable(typeof(SessionBusyPayload))]
    [JsonSerializable(typeof(SessionInputPayload))]
    [JsonSerializable(typeof(SessionWaitingForUserPayload))]
    [JsonSerializable(typeof(SessionCompletedPayload))]
    [JsonSerializable(typeof(CliUpdateNotice))]
    [JsonSerializable(typeof(EnvironmentStepFailedPayload))]
    [JsonSerializable(typeof(HealthResponse))]
    [JsonSerializable(typeof(FileResponse))]
    [JsonSerializable(typeof(ErrorResponse))]
    [JsonSerializable(typeof(OK))]
    [JsonSerializable(typeof(StateFileObject))]
    [JsonSerializable(typeof(LLM_Environment))]
    [JsonSerializable(typeof(List<LLM_Environment>))]
    [JsonSerializable(typeof(Dictionary<string, string>))]
    [JsonSerializable(typeof(LaunchCliRequest))]
    [JsonSerializable(typeof(LaunchVsCodeRequest))]
    [JsonSerializable(typeof(LaunchCliResponse))]
    [JsonSerializable(typeof(SessionResponse))]
    [JsonSerializable(typeof(SessionLogResponse))]
    [JsonSerializable(typeof(SessionWithLogsResponse))]
    [JsonSerializable(typeof(List<SessionResponse>))]
    [JsonSerializable(typeof(List<SessionLogResponse>))]
    [JsonSerializable(typeof(SessionOutputDetailResponse))]
    // Chat History DTOs
    [JsonSerializable(typeof(ChatSummaryResponse))]
    [JsonSerializable(typeof(ChatHistoryTranscriptResponse))]
    [JsonSerializable(typeof(ChatHistoryReplayResponse))]
    [JsonSerializable(typeof(ChatHistoryRawSessionArchiveResponse))]
    [JsonSerializable(typeof(TerminalReplayChunk))]
    [JsonSerializable(typeof(TerminalReplayFrame))]
    [JsonSerializable(typeof(TerminalReplayResponse))]
    [JsonSerializable(typeof(List<TerminalReplayChunk>))]
    [JsonSerializable(typeof(List<TerminalReplayFrame>))]
    [JsonSerializable(typeof(ChatHistoryItem))]
    [JsonSerializable(typeof(List<ChatHistoryItem>))]
    [JsonSerializable(typeof(ChatHistoryResponse))]
    [JsonSerializable(typeof(UpdateChatHistorySessionRequest))]

    [JsonSerializable(typeof(UserInputRecord))]
    [JsonSerializable(typeof(List<UserInputRecord>))]
    [JsonSerializable(typeof(FileChangeInfo))]
    [JsonSerializable(typeof(List<FileChangeInfo>))]
    [JsonSerializable(typeof(Dictionary<string, object?>))]
    [JsonSerializable(typeof(ContextResponse))]
    [JsonSerializable(typeof(GitOpenDirectoryRequest))]
    [JsonSerializable(typeof(CreateProjectRequest))]
    [JsonSerializable(typeof(ProjectDirectoryResponse))]
    [JsonSerializable(typeof(ProjectHistoryResponse))]
    [JsonSerializable(typeof(GitOpenDirectoryResponse))]
    [JsonSerializable(typeof(RecentProjectsResponse))]
    [JsonSerializable(typeof(FileSystemLocationResponse))]
    [JsonSerializable(typeof(List<FileSystemLocationResponse>))]
    [JsonSerializable(typeof(FileSystemEntryResponse))]
    [JsonSerializable(typeof(List<FileSystemEntryResponse>))]
    [JsonSerializable(typeof(FileSystemPlaceResponse))]
    [JsonSerializable(typeof(List<FileSystemPlaceResponse>))]
    [JsonSerializable(typeof(FileSystemBrowseResponse))]
    // Rule file DTOs
    [JsonSerializable(typeof(RuleWithEnforcementResponse))]
    [JsonSerializable(typeof(List<RuleWithEnforcementResponse>))]
    [JsonSerializable(typeof(AgentFileResponse))]
    [JsonSerializable(typeof(AgentFileListResponse))]
    [JsonSerializable(typeof(AgentFileContentResponse))]
    [JsonSerializable(typeof(AgentDocumentedFilesResponse))]
    [JsonSerializable(typeof(List<AgentFileResponse>))]
    [JsonSerializable(typeof(AgentRulesRequest))]
    [JsonSerializable(typeof(AddRuleWithEnforcementRequest))]
    [JsonSerializable(typeof(UpdateEnforcementRequest))]
    [JsonSerializable(typeof(CreateAgentRequest))]
    [JsonSerializable(typeof(AvailableRulesResponse))]
    [JsonSerializable(typeof(RuleWithDescription))]
    [JsonSerializable(typeof(List<RuleWithDescription>))]
    [JsonSerializable(typeof(AvailableRulesWithDescriptionsResponse))]
    [JsonSerializable(typeof(UpdateAgentNameRequest))]
    [JsonSerializable(typeof(UpdateAgentNameResponse))]
    // Hook Management DTOs
    [JsonSerializable(typeof(HookFileStatusResponse))]
    [JsonSerializable(typeof(HookStatusResponse))]
    [JsonSerializable(typeof(HookActionResponse))]
    [JsonSerializable(typeof(VcaRuleFindingResponse))]
    [JsonSerializable(typeof(List<VcaRuleFindingResponse>))]
    [JsonSerializable(typeof(VcaValidationOverviewResponse))]
    [JsonSerializable(typeof(HookPreviewResponse))]
    [JsonSerializable(typeof(MintLintMetricResponse))]
    [JsonSerializable(typeof(List<MintLintMetricResponse>))]
    [JsonSerializable(typeof(MintLintCategoryResponse))]
    [JsonSerializable(typeof(List<MintLintCategoryResponse>))]
    [JsonSerializable(typeof(MintLintFindingResponse))]
    [JsonSerializable(typeof(List<MintLintFindingResponse>))]
    [JsonSerializable(typeof(MintLintFileReportResponse))]
    [JsonSerializable(typeof(List<MintLintFileReportResponse>))]
    [JsonSerializable(typeof(MintLintWorstMetricResponse))]
    [JsonSerializable(typeof(List<MintLintWorstMetricResponse>))]
    [JsonSerializable(typeof(MintLintOverviewCardResponse))]
    [JsonSerializable(typeof(List<MintLintOverviewCardResponse>))]
    [JsonSerializable(typeof(MintLintScorecardEntryResponse))]
    [JsonSerializable(typeof(List<MintLintScorecardEntryResponse>))]
    [JsonSerializable(typeof(MintLintReportResponse))]
    [JsonSerializable(typeof(CodeAnalyzerSourceResponse))]
    [JsonSerializable(typeof(CodeGraphRequest))]
    [JsonSerializable(typeof(CodeGraphResponse))]
    [JsonSerializable(typeof(WorkingTreeChangesResponse))]
    [JsonSerializable(typeof(WorkingTreeDiffResponse))]
    [JsonSerializable(typeof(CodeAnalyzerIgnoreEntryResponse))]
    [JsonSerializable(typeof(List<CodeAnalyzerIgnoreEntryResponse>))]
    [JsonSerializable(typeof(CodeAnalyzerIgnoreListResponse))]
    [JsonSerializable(typeof(CodeAnalyzerIgnoreRequest))]
    [JsonSerializable(typeof(CodeAnalyzerIgnoreBulkRequest))]
    [JsonSerializable(typeof(CodeAnalyzerIgnoreBulkResponse))]
    [JsonSerializable(typeof(GitPreflightEventResponse))]
    [JsonSerializable(typeof(ValidationResultResponse))]
    [JsonSerializable(typeof(List<ValidationResultResponse>))]
    [JsonSerializable(typeof(ValidationResponse))]
    // Sandbox DTOs
    [JsonSerializable(typeof(CreateSandboxRequest))]
    [JsonSerializable(typeof(SandboxResponse))]
    [JsonSerializable(typeof(SandboxListResponse))]
    [JsonSerializable(typeof(List<SandboxResponse>))]
    [JsonSerializable(typeof(SandboxDiffFileResponse))]
    [JsonSerializable(typeof(SandboxDiffResponse))]
    [JsonSerializable(typeof(List<SandboxDiffFileResponse>))]
    [JsonSerializable(typeof(MergeBackResponse))]
    // Environment DTOs
    [JsonSerializable(typeof(VibeRails.Services.Board.BoardReviewRecord))]
    [JsonSerializable(typeof(VibeRails.Services.Board.BoardReviewsResponse))]
    [JsonSerializable(typeof(CreateEnvironmentRequest))]
    [JsonSerializable(typeof(UpdateEnvironmentRequest))]
    [JsonSerializable(typeof(EnvironmentResponse))]
    [JsonSerializable(typeof(EnvironmentListResponse))]
    [JsonSerializable(typeof(List<EnvironmentResponse>))]
    [JsonSerializable(typeof(EnvironmentStepDto))]
    [JsonSerializable(typeof(List<EnvironmentStepDto>))]
    [JsonSerializable(typeof(EnvironmentStepRequest))]
    [JsonSerializable(typeof(List<EnvironmentStepRequest>))]
    [JsonSerializable(typeof(TestEnvironmentStepRequest))]
    [JsonSerializable(typeof(EnvironmentStepTestEvent))]
    // Shared LLM picker preferences
    [JsonSerializable(typeof(LlmPickerPreferenceItem))]
    [JsonSerializable(typeof(List<LlmPickerPreferenceItem>))]
    [JsonSerializable(typeof(LlmPickerPreferencesResponse))]
    [JsonSerializable(typeof(UpdateLlmPickerPreferencesRequest))]
    [JsonSerializable(typeof(LlmPickerPreferenceDocument))]
    // Nav Automation launcher preferences
    [JsonSerializable(typeof(AutomationNavPreferenceItem))]
    [JsonSerializable(typeof(List<AutomationNavPreferenceItem>))]
    [JsonSerializable(typeof(AutomationNavPreferencesResponse))]
    [JsonSerializable(typeof(UpdateAutomationNavPreferencesRequest))]
    [JsonSerializable(typeof(AutomationNavPreferenceDocument))]
    // Python script signing
    [JsonSerializable(typeof(PythonScriptInfo))]
    [JsonSerializable(typeof(List<PythonScriptInfo>))]
    [JsonSerializable(typeof(PythonScriptListResponse))]
    [JsonSerializable(typeof(SetPythonScriptPinRequest))]
    [JsonSerializable(typeof(PythonScriptRunPinRequirementRequest))]
    [JsonSerializable(typeof(PythonScriptApprovalRequest))]
    [JsonSerializable(typeof(PythonScriptRunRequest))]
    [JsonSerializable(typeof(PythonScriptTerminalRequest))]
    [JsonSerializable(typeof(SetupInstallTerminalRequest))]
    [JsonSerializable(typeof(SetupStatusResponse))]
    [JsonSerializable(typeof(SetupStatusDocument))]
    [JsonSerializable(typeof(PythonScriptContentResponse))]
    [JsonSerializable(typeof(PythonScriptSaveRequest))]
    [JsonSerializable(typeof(PythonScriptSaveResponse))]
    [JsonSerializable(typeof(PythonScriptImportRequest))]
    [JsonSerializable(typeof(PythonScriptRenameRequest))]
    [JsonSerializable(typeof(PythonScriptRunResponse))]
    [JsonSerializable(typeof(PythonScriptInteractiveRunResponse))]
    [JsonSerializable(typeof(PythonScriptRunRecord))]
    [JsonSerializable(typeof(List<PythonScriptRunRecord>))]
    [JsonSerializable(typeof(PythonScriptRunHistoryResponse))]
    [JsonSerializable(typeof(PythonScriptSigningDocument))]
    [JsonSerializable(typeof(PythonScriptPinRecord))]
    [JsonSerializable(typeof(PythonScriptApprovalRecord))]
    [JsonSerializable(typeof(List<PythonScriptApprovalRecord>))]
    // Jobs DTOs
    [JsonSerializable(typeof(JobTriggerDto))]
    [JsonSerializable(typeof(List<JobTriggerDto>))]
    [JsonSerializable(typeof(JobResponse))]
    [JsonSerializable(typeof(List<JobResponse>))]
    [JsonSerializable(typeof(JobListResponse))]
    [JsonSerializable(typeof(JobTriggerRequest))]
    [JsonSerializable(typeof(List<JobTriggerRequest>))]
    [JsonSerializable(typeof(JobActionRequest))]
    [JsonSerializable(typeof(List<JobActionRequest>))]
    [JsonSerializable(typeof(JobActionDto))]
    [JsonSerializable(typeof(List<JobActionDto>))]
    [JsonSerializable(typeof(List<string>))]
    [JsonSerializable(typeof(CreateJobRequest))]
    [JsonSerializable(typeof(UpdateJobRequest))]
    [JsonSerializable(typeof(JobRunResponse))]
    [JsonSerializable(typeof(List<JobRunResponse>))]
    [JsonSerializable(typeof(JobRunActionDto))]
    [JsonSerializable(typeof(List<JobRunActionDto>))]
    [JsonSerializable(typeof(JobRunListResponse))]
    [JsonSerializable(typeof(JobRunSummaryResponse))]
    [JsonSerializable(typeof(List<JobRunSummaryResponse>))]
    [JsonSerializable(typeof(JobRunSummaryListResponse))]
    [JsonSerializable(typeof(DeleteJobRunsRequest))]
    [JsonSerializable(typeof(DeleteJobRunsResponse))]
    [JsonSerializable(typeof(JobActionResponse))]
    // Cross-repository Automation import (GET /api/v1/jobs/catalog, POST /api/v1/jobs/import)
    [JsonSerializable(typeof(AutomationImportCatalogResponse))]
    [JsonSerializable(typeof(AutomationImportProjectGroup))]
    [JsonSerializable(typeof(List<AutomationImportProjectGroup>))]
    [JsonSerializable(typeof(AutomationImportCatalogEntry))]
    [JsonSerializable(typeof(List<AutomationImportCatalogEntry>))]
    [JsonSerializable(typeof(AutomationImportWorker))]
    [JsonSerializable(typeof(AutomationImportAction))]
    [JsonSerializable(typeof(List<AutomationImportAction>))]
    [JsonSerializable(typeof(AutomationImportRequest))]
    [JsonSerializable(typeof(AutomationImportResponse))]
    // Codex Settings DTOs
    [JsonSerializable(typeof(CodexSettingsDto))]
    // Claude Settings DTOs
    [JsonSerializable(typeof(ClaudeSettingsDto))]
    // Terminal Session DTOs
    [JsonSerializable(typeof(TerminalStatusResponse))]
    [JsonSerializable(typeof(TerminalTabStatusResponse))]
    [JsonSerializable(typeof(AutomationTerminalStartedPayload))]
    [JsonSerializable(typeof(AutomationTerminalClosedPayload))]
    [JsonSerializable(typeof(AgentSessionClosedPayload))]
    [JsonSerializable(typeof(List<TerminalTabStatusResponse>))]
    [JsonSerializable(typeof(TerminalTabListResponse))]
    [JsonSerializable(typeof(StartTerminalRequest))]
    [JsonSerializable(typeof(BaseLlmOptions))]
    [JsonSerializable(typeof(TerminalInputRequest))]
    [JsonSerializable(typeof(TerminalInputResponse))]
    [JsonSerializable(typeof(TerminalSnapshotResponse))]
    [JsonSerializable(typeof(TerminalXtermUiBytes))]
    [JsonSerializable(typeof(AgentToolOpenTerminalRequest))]
    [JsonSerializable(typeof(AgentToolSendInputRequest))]
    [JsonSerializable(typeof(AgentToolSnapshotRequest))]
    [JsonSerializable(typeof(AgentToolTerminalListResponse))]
    [JsonSerializable(typeof(AgentToolControlRequest))]
    [JsonSerializable(typeof(AgentToolControlResponse))]
    // Summary DTOs
    [JsonSerializable(typeof(SummaryPostDto))]
    [JsonSerializable(typeof(SummaryResponseDto))]
    [JsonSerializable(typeof(SessionHandoffRequest))]
    [JsonSerializable(typeof(SessionHandoffResponse))]
    [JsonSerializable(typeof(HandoffPostDto))]
    [JsonSerializable(typeof(HandoffRefusalDto))]
    [JsonSerializable(typeof(HandoffStreamEventDto))]
    // Version/Update DTOs
    [JsonSerializable(typeof(VersionResponse))]
    [JsonSerializable(typeof(ApiVersionResponse))]
    [JsonSerializable(typeof(MessageResponse))]
    // Push Notification DTOs
    [JsonSerializable(typeof(PushSendRequest))]
    [JsonSerializable(typeof(InternalLogResponse))]
    [JsonSerializable(typeof(UpdateInfo))]
    [JsonSerializable(typeof(AppSettingsDto))]
    [JsonSerializable(typeof(UpdateComputerNameDto))]
    [JsonSerializable(typeof(EnterpriseNetworkProxyTestRequest))]
    [JsonSerializable(typeof(EnterpriseNetworkProxyTestResponse))]
    [JsonSerializable(typeof(BoardEveryContextSettingsRecord))]
    [JsonSerializable(typeof(UpdateBoardEveryContextRequest))]
    [JsonSerializable(typeof(ProjectContextSettingsRecord))]
    [JsonSerializable(typeof(UpdateProjectContextRequest))]
    [JsonSerializable(typeof(UpdateContextNudgeRequest))]
    [JsonSerializable(typeof(AppContextSettingsRecord))]
    [JsonSerializable(typeof(UpdateAppContextRequest))]
    [JsonSerializable(typeof(SetBoardCardPinRequest))]
    [JsonSerializable(typeof(Services.HttpRelay.HttpRelayBody))]
    [JsonSerializable(typeof(Services.HttpRelay.HttpRelayRequest))]
    [JsonSerializable(typeof(Services.HttpRelay.HttpRelayResponse))]
    [JsonSerializable(typeof(Services.HttpRelay.HttpRelayError))]
    [JsonSerializable(typeof(Services.HttpRelay.HttpRelayCancel))]
    [JsonSerializable(typeof(Dictionary<string, string[]>))]
    [JsonSerializable(typeof(ProxyActivityPingPayload))]
    [JsonSerializable(typeof(TokenSavingsDto))]
    [JsonSerializable(typeof(TokenSaverPausePayload))]
    [JsonSerializable(typeof(DecoyAlertPayload))]
    [JsonSerializable(typeof(DecoyStatusResponse))]
    [JsonSerializable(typeof(TokenSavingsPostDto))]
    [JsonSerializable(typeof(TokenSavingsIncrementDto))]
    [JsonSerializable(typeof(TokenSavingsReceiptDto))]
    // Compression DTOs
    [JsonSerializable(typeof(CompressionStageTraceResponse))]
    [JsonSerializable(typeof(List<CompressionStageTraceResponse>))]
    [JsonSerializable(typeof(CompressionStageResponse))]
    [JsonSerializable(typeof(List<CompressionStageResponse>))]
    [JsonSerializable(typeof(CompressionScopeResponse))]
    [JsonSerializable(typeof(List<CompressionScopeResponse>))]
    [JsonSerializable(typeof(CompressionCatalogResponse))]
    [JsonSerializable(typeof(CompressionPreviewRequest))]
    [JsonSerializable(typeof(CompressionPreviewResponse))]
    // Remote PIN DTOs
    // Signing keys (public API projections never include the encrypted-at-rest store record).
    [JsonSerializable(typeof(SigningKeyListResponse))]
    [JsonSerializable(typeof(CreateSigningKeyRequest))]
    [JsonSerializable(typeof(SigningKeyPasswordRequest))]
    [JsonSerializable(typeof(SignPayloadRequest))]
    [JsonSerializable(typeof(SigningKeyMutationResponse))]
    [JsonSerializable(typeof(SigningKeyExportResponse))]
    [JsonSerializable(typeof(SignedPayloadResponse))]
    [JsonSerializable(typeof(RegisterSigningKeyRequest))]
    [JsonSerializable(typeof(SigningKeyChallengeRequest))]
    [JsonSerializable(typeof(SigningKeyChallengeResponse))]
    [JsonSerializable(typeof(RegisteredSigningKeyResponse))]
    [JsonSerializable(typeof(VerifySignatureRequest))]
    [JsonSerializable(typeof(PublicSignatureVerificationResponse))]
    [JsonSerializable(typeof(SetPinRequest))]
    [JsonSerializable(typeof(SecurityChallengeResponse))]
    [JsonSerializable(typeof(PinStatusResponse))]
    // Kanban board DTOs
    [JsonSerializable(typeof(BoardResearchStatus))]
    [JsonSerializable(typeof(BoardResearchHistoryResponse))]
    [JsonSerializable(typeof(BoardResearchVersionDto))]
    [JsonSerializable(typeof(BoardResearchPassage))]
    [JsonSerializable(typeof(BoardSummaryResponse))]
    [JsonSerializable(typeof(List<BoardSummaryResponse>))]
    [JsonSerializable(typeof(BoardListResponse))]
    [JsonSerializable(typeof(BoardGhostCheckResponse))]
    [JsonSerializable(typeof(CreateBoardRequest))]
    [JsonSerializable(typeof(UpdateBoardRequest))]
    [JsonSerializable(typeof(ReorderBoardsRequest))]
    [JsonSerializable(typeof(UpdateBoardContextRequest))]
    [JsonSerializable(typeof(BoardContextSettingsRecord))]
    [JsonSerializable(typeof(BoardLaneAutomationResponse))]
    [JsonSerializable(typeof(BoardLaneRunningAgentsResponse))]
    [JsonSerializable(typeof(BoardCardAutomationsResponse))]
    [JsonSerializable(typeof(BoardCheckRecord))]
    [JsonSerializable(typeof(BoardChecksResponse))]
    [JsonSerializable(typeof(BoardCheckReportResponse))]
    [JsonSerializable(typeof(VibeRails.Services.GitPreflight.GitPreflightStepResult))]
    [JsonSerializable(typeof(RunBoardCardAutomationRequest))]
    [JsonSerializable(typeof(RerunBoardCardAutomationRequest))]
    [JsonSerializable(typeof(UpdateBoardLaneAutomationRequest))]
    [JsonSerializable(typeof(BoardLaneAutomation))]
    [JsonSerializable(typeof(DeleteBoardResponse))]
    [JsonSerializable(typeof(BoardColumnResponse))]
    [JsonSerializable(typeof(List<BoardColumnResponse>))]
    [JsonSerializable(typeof(BoardColumnListResponse))]
    [JsonSerializable(typeof(CreateBoardColumnRequest))]
    [JsonSerializable(typeof(UpdateBoardColumnRequest))]
    [JsonSerializable(typeof(ReorderBoardColumnsRequest))]
    [JsonSerializable(typeof(DeleteBoardColumnResponse))]
    [JsonSerializable(typeof(BoardAuthorDto))]
    [JsonSerializable(typeof(BoardCommentDto))]
    [JsonSerializable(typeof(AutomationScriptCatalogResponse))]
    [JsonSerializable(typeof(AgentSessionEndResponse))]
    [JsonSerializable(typeof(List<BoardCommentDto>))]
    [JsonSerializable(typeof(BoardHistoryResponse))]
    [JsonSerializable(typeof(BoardSessionDto))]
    [JsonSerializable(typeof(List<BoardSessionDto>))]
    [JsonSerializable(typeof(BoardAttachmentDto))]
    [JsonSerializable(typeof(List<BoardAttachmentDto>))]
    [JsonSerializable(typeof(BoardCommitDto))]
    [JsonSerializable(typeof(List<BoardCommitDto>))]
    [JsonSerializable(typeof(BoardCardSummaryResponse))]
    [JsonSerializable(typeof(List<BoardCardSummaryResponse>))]
    [JsonSerializable(typeof(BoardCardListResponse))]
    [JsonSerializable(typeof(BoardCardActivityRequest))]
    [JsonSerializable(typeof(SkipBoardCardAutomationRequest))]
    [JsonSerializable(typeof(BoardCardActivityListResponse))]
    [JsonSerializable(typeof(BoardCardLanePage))]
    [JsonSerializable(typeof(BoardEpicDto))]
    [JsonSerializable(typeof(UpdateBoardEpicRequest))]
    [JsonSerializable(typeof(BoardCardResponse))]
    [JsonSerializable(typeof(BoardSearchResponse))]
    [JsonSerializable(typeof(LocalBoardCardResponse))]
    [JsonSerializable(typeof(BoardContextPartDto))]
    [JsonSerializable(typeof(List<BoardContextPartDto>))]
    [JsonSerializable(typeof(BoardContextBreakdown))]
    [JsonSerializable(typeof(BoardContextSampleDto))]
    [JsonSerializable(typeof(BoardContextEstimateResponse))]
    [JsonSerializable(typeof(BoardLinkedCardDto))]
    [JsonSerializable(typeof(BoardCardLinkCandidatesResponse))]
    [JsonSerializable(typeof(BoardFileSearchResponse))]
    [JsonSerializable(typeof(LinkBoardCardRequest))]
    [JsonSerializable(typeof(JiraConnectionResponse))]
    [JsonSerializable(typeof(SaveJiraConnectionRequest))]
    [JsonSerializable(typeof(JiraTestResponse))]
    [JsonSerializable(typeof(JiraBoardSummaryResponse))]
    [JsonSerializable(typeof(JiraColumnLaneResponse))]
    [JsonSerializable(typeof(JiraLaneOptionResponse))]
    [JsonSerializable(typeof(JiraPullResponse))]
    [JsonSerializable(typeof(AdoConnectionResponse))]
    [JsonSerializable(typeof(SaveAdoConnectionRequest))]
    [JsonSerializable(typeof(AdoTestResponse))]
    [JsonSerializable(typeof(AdoBoardSummaryResponse))]
    [JsonSerializable(typeof(AdoPullResponse))]
    [JsonSerializable(typeof(BoardSyncStatusResponse))]
    [JsonSerializable(typeof(ProRequiredResponse))]
    [JsonSerializable(typeof(VibeRails.Services.Integrations.VibeCodeRemote.AccountEntitlements))]
    [JsonSerializable(typeof(VibeRails.Services.Board.Sync.RemoteSafetyStatus))]
    [JsonSerializable(typeof(VibeRails.Routes.RemoteSafetyApprovalRequest))]
    [JsonSerializable(typeof(VibeRails.Services.Board.Sync.RemoteBoardPage))]
    [JsonSerializable(typeof(VibeRails.Services.Board.Sync.RemoteBoardWriteRequest))]
    [JsonSerializable(typeof(VibeRails.Services.Board.Sync.RemoteBoardActionResult))]
    [JsonSerializable(typeof(VibeRails.Services.Board.BoardSharingState))]
    [JsonSerializable(typeof(VibeRails.Services.Board.BoardSharingEmailRequest))]
    [JsonSerializable(typeof(VibeRails.Services.Board.BoardSharingResult))]
    [JsonSerializable(typeof(IReadOnlyList<VibeRails.Services.Board.BoardRemoteDescriptor>))]
    [JsonSerializable(typeof(List<VibeRails.Services.Board.BoardRemoteDescriptor>))]
    [JsonSerializable(typeof(SetBoardSyncRequest))]
    [JsonSerializable(typeof(CreateBoardCardRequest))]
    [JsonSerializable(typeof(UpdateBoardCardRequest))]
    [JsonSerializable(typeof(MoveBoardCardRequest))]
    [JsonSerializable(typeof(BoardMoveLane[]))]
    [JsonSerializable(typeof(BoardLaneEntryReport))]
    [JsonSerializable(typeof(MergeBoardCardsRequest))]
    [JsonSerializable(typeof(AddBoardCommentRequest))]
    [JsonSerializable(typeof(AddBoardNoteRequest))]
    [JsonSerializable(typeof(BoardNoteListResponse))]
    [JsonSerializable(typeof(AddBoardAttachmentRequest))]
    [JsonSerializable(typeof(LinkBoardCodeRequest))]
    [JsonSerializable(typeof(BoardCodeLink))]
    [JsonSerializable(typeof(LinkBoardCommitRequest))]
    [JsonSerializable(typeof(AddBoardSessionRequest))]
    [JsonSerializable(typeof(UpdateBoardSessionRequest))]
    [JsonSerializable(typeof(BoardReviewSettings))]
    [JsonSerializable(typeof(ReviewerRouting))]
    [JsonSerializable(typeof(ReviewLaunchSnapshot))]
    [JsonSerializable(typeof(ReviewRoutingSnapshot))]
    [JsonSerializable(typeof(ReviewLaunchRequest))]
    [JsonSerializable(typeof(EnvironmentStep))]
    [JsonSerializable(typeof(LaunchBoardCardRequest))]
    [JsonSerializable(typeof(LaunchBoardCardResponse))]
    [JsonSerializable(typeof(LaunchBoardManagerResponse))]
    [JsonSerializable(typeof(BoardManagerActiveSession))]
    [JsonSerializable(typeof(BoardManagerResponse))]
    [JsonSerializable(typeof(UpdateBoardManagerRequest))]
    [JsonSerializable(typeof(StopBoardManagerResponse))]
    [JsonSerializable(typeof(BoardManagerFeatureResponse))]
    [JsonSerializable(typeof(UpdateBoardManagerFeatureRequest))]
    [JsonSerializable(typeof(JsonElement))]
    // BERT explorer DTOs
    [JsonSerializable(typeof(BertStatusResponse))]
    [JsonSerializable(typeof(BertFileChangeResponse))]
    [JsonSerializable(typeof(List<BertFileChangeResponse>))]
    [JsonSerializable(typeof(BertCaptureSummaryResponse))]
    [JsonSerializable(typeof(List<BertCaptureSummaryResponse>))]
    [JsonSerializable(typeof(BertCaptureDetailResponse))]
    [JsonSerializable(typeof(BertCaptureListResponse))]
    [JsonSerializable(typeof(BertSearchRequest))]
    [JsonSerializable(typeof(BertSearchHitResponse))]
    [JsonSerializable(typeof(List<BertSearchHitResponse>))]
    [JsonSerializable(typeof(BertSearchResponse))]
    [JsonSerializable(typeof(UnifiedSearchRequest))]
    [JsonSerializable(typeof(UnifiedSearchHitGroup))]
    [JsonSerializable(typeof(List<UnifiedSearchHitGroup>))]
    [JsonSerializable(typeof(UnifiedSearchResponse))]
    // App Configuration (for appsettings.json VibeRails section)
    [JsonSerializable(typeof(Services.VibeRailsConfiguration))]
    [JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
    [JsonSerializable(typeof(RemoteAccountLinkStatus))]
    [JsonSerializable(typeof(DeviceLinkRequest))]
    [JsonSerializable(typeof(DeviceLinkSecret))]
    [JsonSerializable(typeof(DeviceLinkCreated))]
    [JsonSerializable(typeof(DeviceLinkToken))]
    [JsonSerializable(typeof(DeviceLinkRefusal))]
    [JsonSerializable(typeof(UserScriptLibrary))]
    [JsonSerializable(typeof(PythonScriptSettingsRequest))]
[JsonSerializable(typeof(SavePresetRequest))]
[JsonSerializable(typeof(SaveActionRequest))]
[JsonSerializable(typeof(SaveBindingRequest))]
[JsonSerializable(typeof(LaunchRequest))]
[JsonSerializable(typeof(RetireLaunchRequest))]
[JsonSerializable(typeof(ResolveUncertainLaunchRequest))]
[JsonSerializable(typeof(LaunchError))]
[JsonSerializable(typeof(LaunchCatalog))]
[JsonSerializable(typeof(QuickActionPreferencesResponse))]
[JsonSerializable(typeof(QuickActionPreferenceRequest))]
[JsonSerializable(typeof(LanePickerPreferencesResponse))]
[JsonSerializable(typeof(LanePickerPreferenceRequest))]
[JsonSerializable(typeof(IReadOnlyList<LaunchProject>))]
[JsonSerializable(typeof(SavedPreset))]
[JsonSerializable(typeof(LaunchAction))]
[JsonSerializable(typeof(LaunchAttachmentContent))]
[JsonSerializable(typeof(BoardLaunchLane))]
[JsonSerializable(typeof(IReadOnlyList<BoardLaunchEvent>))]
[JsonSerializable(typeof(LaunchPreset))]
[JsonSerializable(typeof(LaunchRun))]
[JsonSerializable(typeof(LaunchRunPage))]
[JsonSerializable(typeof(LaunchTriggerBinding))]
[JsonSerializable(typeof(IReadOnlyList<LaunchTriggerBinding>))]
[JsonSerializable(typeof(LaunchAttachment))]
[JsonSerializable(typeof(IReadOnlyList<LaunchAttachment>))]
[JsonSerializable(typeof(LaunchAttachmentRequest))]
    [JsonSerializable(typeof(Services.LlmClis.ModelCatalogSnapshot))]
    [JsonSerializable(typeof(Services.LlmClis.CachedModelCatalog))]
    internal partial class AppJsonSerializerContext : JsonSerializerContext
    {
    }
}
