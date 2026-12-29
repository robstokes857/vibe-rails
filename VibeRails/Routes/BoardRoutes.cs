using Microsoft.AspNetCore.Http.Features;
using VibeRails.DTOs;
using VibeRails.Services.AzureDevOps;
using VibeRails.Services.Board;
using VibeRails.Services.Board.Sync;
using VibeRails.Services.Board.Tracker;
using VibeRails.Services.Integrations.VibeCodeRemote;
using VibeRails.Services.Jira;
using VibeRails.Utils;

namespace VibeRails.Routes;

/// <summary>
/// Kanban board API. Every path contains <c>/api/</c>, so CookieAuthMiddleware already requires
/// both the session and tab credentials — nothing to register here. Mapped on the active root
/// backend only (terminal-tab children have no board UI). Ordinary routes use the dashboard's
/// project; explicit local-card routes resolve ownership from stored identities. Project paths
/// are never read from the request.
/// </summary>
public static partial class BoardRoutes
{
    public static void Map(WebApplication app)
    {
        MapResearch(app);
        MapCardSharing(app);
        MapLocalSearch(app);
        MapRemoteBoards(app);
        // Attachment uploads are not size-limited. This has to run as middleware, before model
        // binding reads the body: a RequestSizeLimitAttribute on the endpoint does nothing here,
        // because only the MVC filter pipeline honours it and a MapPost lambda never runs those —
        // Kestrel's 30 MB default applied instead. The board is a single local user's own files;
        // what they can fill is their own disk.
        app.Use(async (context, next) =>
        {
            if (HttpMethods.IsPost(context.Request.Method)
                && context.Request.Path.StartsWithSegments("/api/v1/board/cards")
                && context.Request.Path.Value?.EndsWith("/attachments", StringComparison.Ordinal) == true)
            {
                var feature = context.Features.Get<IHttpMaxRequestBodySizeFeature>();
                if (feature is { IsReadOnly: false }) feature.MaxRequestBodySize = null;
            }
            await next(context);
        });

        var reviewRoutes = app.MapGroup("/api/v1/board/cards/{card}/reviews");
        reviewRoutes.AddEndpointFilter((context, next) =>
        {
            context.HttpContext.Response.Headers.CacheControl = "no-store";
            return next(context);
        });
        reviewRoutes.MapGet("/settings", ([Microsoft.AspNetCore.Mvc.FromServices] IBoardStore store, string card, CancellationToken ct) =>
            RunAsync(async () =>
            {
                var current = await store.FindCardAsync(Project(), card, ct);
                return current is null ? NotFound("Card", card) : Results.Ok(await store.GetReviewSettingsAsync(Project(), current.Id, ct) ?? new BoardReviewSettings());
            }));
        reviewRoutes.MapPut("/settings", ([Microsoft.AspNetCore.Mvc.FromServices] ReviewRoutingService routing, string card, BoardReviewSettings request, CancellationToken ct) =>
            RunAsync(async () => OkOrNotFound(await routing.SaveSettingsAsync(Project(), card, request, ct), "Card")));
        reviewRoutes.MapPost("/preview", ([Microsoft.AspNetCore.Mvc.FromServices] ReviewRoutingService routing, [Microsoft.AspNetCore.Mvc.FromServices] IBoardStore store,
            string card, ReviewLaunchRequest request, CancellationToken ct) => RunAsync(async () =>
            {
                var current = await store.FindCardAsync(Project(), card, ct);
                if (current is null) return NotFound("Card", card);
                var settings = await store.GetReviewSettingsAsync(Project(), current.Id, ct);
                return Results.Ok((await routing.ResolveAsync(Project(), current.Key, request.Routing ?? settings?.Routing ?? ReviewerRouting.SwitchDefault(), request.Override, ct)).Resolution);
            }));
        reviewRoutes.MapGet("", ([Microsoft.AspNetCore.Mvc.FromServices] BoardReviewService reader, string card, int? offset, CancellationToken ct) =>
            RunAsync(async () => OkOrNotFound(await reader.ReadAsync(Project(), card, offset ?? 0, ct), "Card")));
        reviewRoutes.MapGet("/{reviewId}", ([Microsoft.AspNetCore.Mvc.FromServices] BoardReviewService reader, string card, string reviewId, bool? verify, CancellationToken ct) =>
            RunAsync(async () => OkOrNotFound(await reader.ReportAsync(Project(), card, reviewId, verify == true, Project(), ct), "Review")));

        var checks = app.MapGroup("/api/v1/board/cards/{card}/checks");
        checks.AddEndpointFilter((context, next) =>
        {
            context.HttpContext.Response.Headers.CacheControl = "no-store";
            return next(context);
        });
        checks.MapGet("", ([Microsoft.AspNetCore.Mvc.FromServices] BoardChecksReader reader, string card, int? offset, CancellationToken ct) =>
            RunAsync(async () => OkOrNotFound(await reader.ReadAsync(Project(), card, offset ?? 0, ct), "Card")));
        checks.MapGet("/{checkId}", ([Microsoft.AspNetCore.Mvc.FromServices] BoardChecksReader reader, string card, string checkId, bool? verify, CancellationToken ct) =>
            RunAsync(async () => OkOrNotFound(await reader.ReportAsync(Project(), card, checkId, ct, verify == true), "Check")));

        // ---------------------------------------------------------------- boards
        var sharingRoutes = app.MapGroup("/api/v1/board");
        sharingRoutes.AddEndpointFilter((context, next) =>
        {
            context.HttpContext.Response.Headers.CacheControl = "no-store";
            return next(context);
        });
        // VIBE-235: collaborators read shared boards on viberails.ai; there is no import route.
        sharingRoutes.MapGet("/boards/{boardId}/sharing", ([Microsoft.AspNetCore.Mvc.FromServices] BoardSharingService sharing, string boardId, CancellationToken ct) =>
            RunAsync(async () => Results.Ok(await sharing.GetAsync(Project(), boardId, ct))));
        sharingRoutes.MapPost("/boards/{boardId}/sharing", ([Microsoft.AspNetCore.Mvc.FromServices] BoardSharingService sharing, string boardId, BoardSharingEmailRequest body, CancellationToken ct) =>
            RunAsync(async () => Results.Ok(await sharing.SaveAsync(Project(), boardId, null, body, ct))));
        sharingRoutes.MapPut("/boards/{boardId}/sharing/{inviteId}", ([Microsoft.AspNetCore.Mvc.FromServices] BoardSharingService sharing, string boardId, string inviteId, BoardSharingEmailRequest body, CancellationToken ct) =>
            RunAsync(async () => Results.Ok(await sharing.SaveAsync(Project(), boardId, inviteId, body, ct))));
        sharingRoutes.MapDelete("/boards/{boardId}/sharing/{inviteId}", ([Microsoft.AspNetCore.Mvc.FromServices] BoardSharingService sharing, string boardId, string inviteId, CancellationToken ct) =>
            RunAsync(async () => Results.Ok(await sharing.RemoveAsync(Project(), boardId, inviteId, ct))));
        //
        // Lane and card lists take ?board=<id>; omitted means the project's first board, which is
        // what every client before boards existed was reading.

        app.MapGet("/api/v1/board/boards", (IBoardService board, bool? existingOnly, CancellationToken cancellationToken) =>
            RunAsync(async () => Results.Ok(existingOnly == true
                ? await board.GetExistingBoardsAsync(Project(), cancellationToken)
                : await board.GetBoardsAsync(Project(), cancellationToken))))
            .WithName("GetBoards");

        app.MapPost("/api/v1/board/boards", (IBoardService board, CreateBoardRequest request, CancellationToken cancellationToken) =>
            RunAsync(async () => Results.Ok(await board.CreateBoardAsync(Project(), request, cancellationToken))))
            .WithName("CreateBoard");

        app.MapPut("/api/v1/board/boards/order", (IBoardService board, ReorderBoardsRequest request, CancellationToken cancellationToken) =>
            RunAsync(async () => Results.Ok(await board.ReorderBoardsAsync(Project(), request.OrderedIds ?? [], cancellationToken))))
            .WithName("ReorderBoards");

        app.MapPut("/api/v1/board/boards/{boardId}", (IBoardService board, string boardId, UpdateBoardRequest request, CancellationToken cancellationToken) =>
            RunAsync(async () => OkOrNotFound(await board.UpdateBoardAsync(Project(), boardId, request, cancellationToken), "Board")))
            .WithName("UpdateBoard");

        app.MapDelete("/api/v1/board/boards/{boardId}", (IBoardService board, string boardId, CancellationToken cancellationToken) =>
            RunAsync(async () => OkOrNotFound(await board.DeleteBoardAsync(Project(), boardId, cancellationToken), "Board")))
            .WithName("DeleteBoard");

        // Human inspection only. History is not part of card responses or MCP tools.
        app.MapGet("/api/v1/board/boards/{boardId}/history", (IBoardService board, string boardId, string? card, int? offset, CancellationToken cancellationToken) =>
            RunAsync(async () =>
            {
                if (offset is < 0 or > 1_000_000) throw new BoardValidationException("Invalid history offset.");
                var rows = await board.GetHistoryAsync(Project(), boardId, card, offset ?? 0, cancellationToken);
                return rows is null ? Results.NotFound(new ErrorResponse("Board or card not found."))
                    : Results.Ok(new BoardHistoryResponse(rows.Take(100).ToList(), rows.Count > 100, (offset ?? 0) + Math.Min(rows.Count, 100)));
            })).WithName("GetBoardHistory");

        // ---------------------------------------------------------------- columns

        app.MapGet("/api/v1/board/boards/{boardId}/context", (IBoardService board, string boardId, CancellationToken cancellationToken) =>
            RunAsync(async () => OkOrNotFound(await board.GetContextSettingsAsync(Project(), boardId, cancellationToken), "Board")))
            .WithName("GetBoardContext");

        app.MapPut("/api/v1/board/boards/{boardId}/context", (IBoardService board, string boardId, UpdateBoardContextRequest request, CancellationToken cancellationToken) =>
            RunAsync(async () => OkOrNotFound(await board.SaveContextSettingsAsync(Project(), boardId, request, cancellationToken), "Board")))
            .WithName("SaveBoardContext");

        app.MapPut("/api/v1/board/cards/{card}/pin", (IBoardService board, string card, SetBoardCardPinRequest request, CancellationToken cancellationToken) =>
            RunAsync(async () => OkOrNotFound(await board.SetCardPinnedAsync(Project(), card, request.Pinned, cancellationToken), "Card")))
            .WithName("SetBoardCardPin");

        app.MapGet("/api/v1/board/boards/{boardId}/every-context", (IBoardService board, string boardId, CancellationToken cancellationToken) =>
            RunAsync(async () => OkOrNotFound(await board.GetEveryContextSettingsAsync(Project(), boardId, cancellationToken), "Board")))
            .WithName("GetBoardEveryContext");

        app.MapPut("/api/v1/board/boards/{boardId}/every-context", (IBoardService board, string boardId, UpdateBoardEveryContextRequest request, CancellationToken cancellationToken) =>
            RunAsync(async () => OkOrNotFound(await board.SaveEveryContextSettingsAsync(Project(), boardId, request, cancellationToken), "Board")))
            .WithName("SaveBoardEveryContext");

        // App context (VIBE-229) is above every board and project, so it takes no board or project scope.
        app.MapGet("/api/v1/board/app-context", (IBoardService board, CancellationToken cancellationToken) =>
            RunAsync(async () => Results.Ok(await board.GetAppContextSettingsAsync(cancellationToken))))
            .WithName("GetAppContext");

        app.MapPut("/api/v1/board/app-context", (IBoardService board, UpdateAppContextRequest request, CancellationToken cancellationToken) =>
            RunAsync(async () => Results.Ok(await board.SaveAppContextSettingsAsync(request, cancellationToken))))
            .WithName("SaveAppContext");

        app.MapGet("/api/v1/board/project-context", (IBoardService board, HttpContext context, CancellationToken cancellationToken) =>
            RunAsync(async () =>
            {
                context.Response.Headers.CacheControl = "no-store";
                return Results.Ok(await board.GetProjectContextSettingsAsync(RepositoryProject(), cancellationToken));
            })).WithName("GetProjectContext");

        app.MapPut("/api/v1/board/project-context", (IBoardService board, UpdateProjectContextRequest request, HttpContext context, CancellationToken cancellationToken) =>
            RunAsync(async () =>
            {
                context.Response.Headers.CacheControl = "no-store";
                return Results.Ok(await board.SaveProjectContextSettingsAsync(RepositoryProject(), request, cancellationToken));
            })).WithName("SaveProjectContext");

        // The AI board manager switch (VIBE-204): machine-wide like App context, so no board or project
        // scope. Off by default; while it is off the manager routes below refuse to save or start one.
        app.MapGet("/api/v1/board/ai-board-manager", ([Microsoft.AspNetCore.Mvc.FromServices] BoardManagerService manager, CancellationToken cancellationToken) =>
            RunAsync(async () => Results.Ok(await manager.GetFeatureAsync(cancellationToken))))
            .WithName("GetAiBoardManager");

        app.MapPut("/api/v1/board/ai-board-manager", ([Microsoft.AspNetCore.Mvc.FromServices] BoardManagerService manager, UpdateBoardManagerFeatureRequest request, CancellationToken cancellationToken) =>
            RunAsync(async () => Results.Ok(await manager.SetFeatureAsync(request, cancellationToken))))
            .WithName("SaveAiBoardManager");

        // The board manager (VIBE-52 follow-up): settings with their revision plus the live session,
        // a launch that starts it or hands back the one already running, and a stop that closes its tab.
        app.MapGet("/api/v1/board/boards/{boardId}/manager", ([Microsoft.AspNetCore.Mvc.FromServices] BoardManagerService manager, string boardId, CancellationToken cancellationToken) =>
            RunAsync(async () => OkOrNotFound(await manager.GetAsync(Project(), boardId, cancellationToken), "Board")))
            .WithName("GetBoardManager");

        app.MapPut("/api/v1/board/boards/{boardId}/manager", ([Microsoft.AspNetCore.Mvc.FromServices] BoardManagerService manager, string boardId, UpdateBoardManagerRequest request, CancellationToken cancellationToken) =>
            RunAsync(async () => OkOrNotFound(await manager.SaveAsync(Project(), boardId, request, cancellationToken), "Board")))
            .WithName("SaveBoardManager");

        app.MapPost("/api/v1/board/boards/{boardId}/manager/launch", ([Microsoft.AspNetCore.Mvc.FromServices] BoardManagerService manager, string boardId, CancellationToken cancellationToken) =>
            RunAsync(async () => OkOrNotFound(await manager.LaunchAsync(Project(), boardId, cancellationToken), "Board")))
            .WithName("LaunchBoardManager");

        app.MapPost("/api/v1/board/boards/{boardId}/manager/stop", ([Microsoft.AspNetCore.Mvc.FromServices] BoardManagerService manager, string boardId, CancellationToken cancellationToken) =>
            RunAsync(async () => OkOrNotFound(await manager.StopAsync(Project(), boardId, cancellationToken), "Board")))
            .WithName("StopBoardManager");

        app.MapGet("/api/v1/board/columns", (IBoardService board, string? boardId, CancellationToken cancellationToken) =>
            RunAsync(async () => Results.Ok(await board.GetColumnsAsync(Project(), cancellationToken, boardId))))
            .WithName("GetBoardColumns");

        app.MapPost("/api/v1/board/columns", (IBoardService board, CreateBoardColumnRequest request, CancellationToken cancellationToken) =>
            RunAsync(async () => Results.Ok(await board.CreateColumnAsync(Project(), request, cancellationToken))))
            .WithName("CreateBoardColumn");

        // Mapped before /{id} so "order" is never taken for a lane id.
        app.MapPut("/api/v1/board/columns/order", (IBoardService board, ReorderBoardColumnsRequest request, CancellationToken cancellationToken) =>
            RunAsync(async () => Results.Ok(await board.ReorderColumnsAsync(Project(), request.OrderedIds ?? [], cancellationToken, request.BoardId))))
            .WithName("ReorderBoardColumns");

        app.MapPut("/api/v1/board/columns/{columnId}", (IBoardService board, string columnId, UpdateBoardColumnRequest request, CancellationToken cancellationToken) =>
            RunAsync(async () => OkOrNotFound(await board.UpdateColumnAsync(Project(), columnId, request, cancellationToken), "Lane")))
            .WithName("UpdateBoardColumn");

        app.MapDelete("/api/v1/board/columns/{columnId}", (IBoardService board, string columnId, CancellationToken cancellationToken) =>
            RunAsync(async () => OkOrNotFound(await board.DeleteColumnAsync(Project(), columnId, cancellationToken), "Lane")))
            .WithName("DeleteBoardColumn");

        // ---------------------------------------------------------------- cards

        // excerpt=true (paged only): descriptions are cut to what a lane tile's preview needs (VIBE-321).
        app.MapGet("/api/v1/board/cards", (IBoardService board, string? boardId, int? pageSize, string? columnId,
            int? offset, string? continuationToken, string? q, string? assignee, string? type, string? priority, string? tag,
            string? origin, bool? ghost, bool? excerpt, CancellationToken cancellationToken) =>
            RunAsync(async () =>
            {
                if (pageSize is not int size) return Results.Ok(await board.GetCardsAsync(Project(), cancellationToken, boardId));
                var page = await board.GetCardsPageAsync(Project(), new BoardCardPageQuery(size, columnId, offset ?? 0,
                    q, assignee, type, priority, tag, continuationToken, origin, ghost), cancellationToken, boardId);
                return Results.Ok(excerpt == true
                    ? page with { Cards = page.Cards.Select(card => card with { Description = BoardCardExcerpt.For(card.Description) }).ToList() }
                    : page);
            }))
            .WithName("GetBoardCards");

        app.MapPost("/api/v1/board/cards", (IBoardService board, CreateBoardCardRequest request, CancellationToken cancellationToken) =>
            RunAsync(async () => Results.Ok(await board.CreateCardAsync(Project(), request, cancellationToken))))
            .WithName("CreateBoardCard");

        app.MapPost("/api/v1/board/cards/activity", (IBoardService board, BoardCardActivityRequest request, CancellationToken cancellationToken) =>
            RunAsync(async () => Results.Ok(await board.GetCardActivityAsync(Project(), request, cancellationToken))))
            .WithName("GetBoardCardActivity");

        app.MapGet("/api/v1/board/cards/{card}", (IBoardService board, string card, CancellationToken cancellationToken) =>
            RunAsync(async () => OkOrNotFound(await board.GetCardAsync(Project(), card, cancellationToken), "Card")))
            .WithName("GetBoardCard");

        app.MapPut("/api/v1/board/cards/{card}", (IBoardService board, string card, UpdateBoardCardRequest request, CancellationToken cancellationToken) =>
            RunAsync(async () => OkOrNotFound(await board.UpdateCardAsync(Project(), card, request, cancellationToken), "Card")))
            .WithName("UpdateBoardCard");

        // An epic card's list (VIBE-443): the cards it names and their order, never the rest of its description.
        app.MapPut("/api/v1/board/cards/{card}/epic", (IBoardService board, string card, UpdateBoardEpicRequest request, CancellationToken cancellationToken) =>
            RunAsync(async () => OkOrNotFound(await board.UpdateEpicAsync(Project(), card, request, cancellationToken), "Card")))
            .WithName("UpdateBoardEpic");

        app.MapPost("/api/v1/board/cards/{card}/ghost/recheck", (IBoardService board, string card, CancellationToken cancellationToken) =>
            RunAsync(async () => OkOrNotFound(await board.RecheckGhostAsync(Project(), card, cancellationToken), "Card")))
            .WithName("RecheckBoardGhost");

        app.MapDelete("/api/v1/board/cards/{card}", (IBoardService board, string card, CancellationToken cancellationToken) =>
            RunAsync(async () => await board.DeleteCardAsync(Project(), card, cancellationToken)
                ? Results.Ok(new OK("Card deleted"))
                : NotFound("Card", card)))
            .WithName("DeleteBoardCard");

        app.MapGet("/api/v1/board/move-destinations", (IBoardStore store, HttpContext context, CancellationToken ct) =>
            RunAsync(async () =>
            {
                context.Response.Headers.CacheControl = "no-store";
                return Results.Ok((await store.GetMoveLanesAsync(null, ct)).ToArray());
            })).WithName("GetBoardMoveDestinations");

        app.MapGet("/api/v1/board/cards/{card}/move-preview", (IBoardService board, string card, string boardId, string columnId,
            HttpContext context, CancellationToken ct) => RunAsync(async () =>
            {
                context.Response.Headers.CacheControl = "no-store";
                return OkOrNotFound(await board.PreviewMoveAsync(Project(), card, columnId, false, ct, boardId), "Card");
            })).WithName("PreviewBoardCardMove");

        app.MapPost("/api/v1/board/cards/{card}/move", (IBoardService board, string card, MoveBoardCardRequest request, CancellationToken cancellationToken) =>
            RunAsync(async () => OkOrNotFound((await board.MoveCardAsync(Project(), card,
                new BoardCardMoveRequest(request.ColumnId ?? string.Empty, request.Position, request.SkipAutomations, BoardAuthor.User(),
                    BoardId: request.BoardId, RefreshResearch: request.RefreshResearch), cancellationToken))?.Card, "Card")))
            .WithName("MoveBoardCard");

        app.MapPost("/api/v1/board/cards/{card}/merge", (IBoardService board, string card, MergeBoardCardsRequest request, CancellationToken cancellationToken) =>
            RunAsync(async () => OkOrNotFound(await board.MergeCardsAsync(Project(), card, request.TargetCard ?? string.Empty, cancellationToken), "Card")))
            .WithName("MergeBoardCards");

        app.MapDelete("/api/v1/board/cards/{card}/comments/{commentId}", (IBoardService board, string card, string commentId, CancellationToken cancellationToken) =>
            RunAsync(async () => await board.DeleteCommentAsync(Project(), card, commentId, BoardAuthor.User(), cancellationToken)
                ? Results.Ok(new OK("Comment deleted")) : NotFound("Comment", commentId)))
            .WithName("DeleteBoardComment");

        app.MapPost("/api/v1/board/cards/{card}/launch", (IBoardLaunchService launcher, HttpContext http, string card, LaunchBoardCardRequest? request, CancellationToken cancellationToken) =>
            RunAsync(async () =>
            {
                var launch = LaunchRequestFor(http, request);
                // A tool contact is an agent's start_board_agent call. Derived from the credentials the
                // middleware authenticated, never from the body: a reviewer started this way runs unattended.
                var agentRequested = http.Items[typeof(VibeRails.Auth.AgentCredentialService.Contact)] is VibeRails.Auth.AgentCredentialService.Contact;
                return OkOrNotFound(await launcher.LaunchAsync(await LaunchProjectAsync(http, cancellationToken), card, launch?.Selection, cancellationToken, launch?.Intent ?? "work", launch?.Review, launch?.Question, launch?.Task, agentRequested), "Card");
            }))
            .WithName("LaunchBoardCard");

        // The context an agent launched on this card right now would receive (VB-63): the launch
        // prompt plus the first Board tool reads, as characters and estimated tokens, with the
        // latest recorded launch sample. Read-only; nothing is stored by asking.
        app.MapGet("/api/v1/board/cards/{card}/context", (IBoardContextEstimator context, string card, CancellationToken cancellationToken) =>
            RunAsync(async () => OkOrNotFound(await context.EstimateAsync(Project(), card, cancellationToken), "Card")))
            .WithName("GetBoardCardContext");

        // ---------------------------------------------------------------- files
        //
        // Repo-wide file names for the composer's `@path` typeahead (VB-35): names only, never
        // contents, and only under the dashboard's root path. The text a user writes is the
        // reference; nothing is stored here.

        app.MapGet("/api/v1/board/files", (IBoardFileIndexService files, string? q, CancellationToken cancellationToken) =>
            RunAsync(async () => Results.Ok(await files.SearchAsync(Project(), q, cancellationToken))))
            .WithName("SearchBoardFiles");

        // ---------------------------------------------------------------- rails

        app.MapGet("/api/v1/board/cards/link-candidates", (IBoardService board, string? q, bool? currentProjectOnly, CancellationToken cancellationToken) =>
            RunAsync(async () => Results.Ok(await board.GetCardLinkCandidatesAsync(Project(), null, q, cancellationToken,
                currentProjectOnly: currentProjectOnly == true))))
            .WithName("GetNewBoardCardLinkCandidates");

        app.MapGet("/api/v1/board/cards/{card}/links/candidates", (IBoardService board, string card, string? q, CancellationToken cancellationToken) =>
            RunAsync(async () => OkOrNotFound(await board.GetCardLinkCandidatesAsync(Project(), card, q, cancellationToken), "Card")))
            .WithName("GetBoardCardLinkCandidates");

        app.MapPost("/api/v1/board/cards/{card}/links", (IBoardService board, string card, LinkBoardCardRequest request, CancellationToken cancellationToken) =>
            RunAsync(async () => OkOrNotFound(await board.LinkCardAsync(Project(), card, request.Card, cancellationToken), "Card")))
            .WithName("LinkBoardCard");

        app.MapDelete("/api/v1/board/cards/{card}/links/{linkedCard}", (IBoardService board, string card, string linkedCard, CancellationToken cancellationToken) =>
            RunAsync(async () => await board.UnlinkCardAsync(Project(), card, linkedCard, cancellationToken)
                ? Results.Ok(new OK("Card unlinked"))
                : NotFound("Card link", linkedCard)))
            .WithName("UnlinkBoardCard");

        app.MapPost("/api/v1/board/cards/{card}/comments", (IBoardService board, string card, AddBoardCommentRequest request, CancellationToken cancellationToken) =>
            RunAsync(async () => OkOrNotFound(await board.AddCommentAsync(Project(), card, BoardAuthor.User(), request.Body ?? string.Empty, cancellationToken, request.Sync), "Card")))
            .WithName("AddBoardComment");

        // Agent notes: the scratchpad agents append over MCP. The dashboard reads it and may add
        // a user note; it is never part of the comment stream.
        app.MapGet("/api/v1/board/cards/{card}/notes", (IBoardService board, string card, CancellationToken cancellationToken) =>
            RunAsync(async () =>
            {
                var notes = await board.GetNotesAsync(Project(), card, cancellationToken);
                return notes is null ? NotFound("Card", card) : Results.Ok(new BoardNoteListResponse(notes));
            }))
            .WithName("GetBoardCardNotes");

        app.MapPost("/api/v1/board/cards/{card}/notes", (IBoardService board, string card, AddBoardNoteRequest request, CancellationToken cancellationToken) =>
            RunAsync(async () => OkOrNotFound(await board.AddNoteAsync(Project(), card, BoardAuthor.User(), request.Body ?? string.Empty, cancellationToken, request.Sync), "Card")))
            .WithName("AddBoardCardNote");

        app.MapPost("/api/v1/board/cards/{card}/attachments", (IBoardService board, string card, AddBoardAttachmentRequest request, CancellationToken cancellationToken) =>
            RunAsync(async () => OkOrNotFound(await board.AddAttachmentAsync(Project(), card, request, cancellationToken), "Card")))
            .WithName("AddBoardAttachment");

        app.MapGet("/api/v1/board/cards/{card}/attachments/{attachmentId}/content", (IBoardService board, HttpContext context, string card, string attachmentId, CancellationToken cancellationToken) =>
            RunAsync(async () =>
            {
                var content = await board.GetAttachmentContentAsync(Project(), card, attachmentId, cancellationToken);
                if (content is null) return NotFound("Attachment", attachmentId);
                context.Response.Headers.ContentSecurityPolicy = "default-src 'none'; sandbox";
                context.Response.Headers.XContentTypeOptions = "nosniff";
                context.Response.Headers.CacheControl = "no-store";
                return Results.File(content.Content, "application/octet-stream", content.Attachment.Name);
            }))
            .WithName("GetBoardAttachmentContent");

        app.MapDelete("/api/v1/board/cards/{card}/attachments/{attachmentId}", (IBoardService board, string card, string attachmentId, CancellationToken cancellationToken) =>
            RunAsync(async () => await board.DeleteAttachmentAsync(Project(), card, attachmentId, cancellationToken)
                ? Results.Ok(new OK("Attachment removed"))
                : NotFound("Attachment", attachmentId)))
            .WithName("DeleteBoardAttachment");

        app.MapPost("/api/v1/board/cards/{card}/code-links", (IBoardService board, string card, LinkBoardCodeRequest request, CancellationToken cancellationToken) =>
            RunAsync(async () => OkOrNotFound(await board.LinkCodeAsync(Project(), card, request.Url ?? string.Empty, cancellationToken), "Card")))
            .WithName("LinkBoardCardCode");

        app.MapDelete("/api/v1/board/cards/{card}/code-links/{linkId}", (IBoardService board, string card, string linkId, CancellationToken cancellationToken) =>
            RunAsync(async () => await board.UnlinkCodeAsync(Project(), card, linkId, cancellationToken)
                ? Results.Ok(new OK("GitHub link removed")) : NotFound("GitHub link", linkId)))
            .WithName("UnlinkBoardCardCode");

        app.MapGet("/api/v1/board/cards/{card}/commits", (IBoardService board, string card, CancellationToken cancellationToken) =>
            RunAsync(async () => OkOrNotFound(await board.GetCommitsAsync(Project(), card, cancellationToken), "Card")))
            .WithName("GetBoardCardCommits");

        app.MapPost("/api/v1/board/cards/{card}/commits", (IBoardService board, string card, LinkBoardCommitRequest request, CancellationToken cancellationToken) =>
            RunAsync(async () => OkOrNotFound(await board.LinkCommitAsync(Project(), card, request.Sha ?? string.Empty, cancellationToken), "Card")))
            .WithName("LinkBoardCardCommit");

        app.MapDelete("/api/v1/board/cards/{card}/commits/{sha}", (IBoardService board, string card, string sha, CancellationToken cancellationToken) =>
            RunAsync(async () => await board.UnlinkCommitAsync(Project(), card, sha, cancellationToken)
                ? Results.Ok(new OK("Commit unlinked"))
                : NotFound("Commit", sha)))
            .WithName("UnlinkBoardCardCommit");

        app.MapGet("/api/v1/board/cards/{card}/commits/{sha}/diff", (IBoardService board, string card, string sha, CancellationToken cancellationToken) =>
            RunAsync(async () => OkOrNotFound(await board.GetCommitDiffAsync(Project(), card, sha, cancellationToken), "Card")))
            .WithName("GetBoardCardCommitDiff");

        app.MapGet("/api/v1/board/cards/{card}/sessions", (IBoardService board, string card, CancellationToken cancellationToken) =>
            RunAsync(async () => OkOrNotFound(await board.GetSessionsAsync(Project(), card, cancellationToken), "Card")))
            .WithName("GetBoardCardSessions");

        app.MapPost("/api/v1/board/cards/{card}/sessions", (IBoardService board, string card, AddBoardSessionRequest request, CancellationToken cancellationToken) =>
            RunAsync(async () => OkOrNotFound(await board.LinkSessionAsync(Project(), card,
                string.IsNullOrWhiteSpace(request.Id) ? Guid.NewGuid().ToString() : request.Id!,
                tabId: null, selection: string.Empty, cli: string.Empty,
                request.DisplayName ?? string.Empty, BoardSessionRecord.ManualOrigin, cancellationToken), "Card")))
            .WithName("LinkBoardCardSession");

        app.MapPut("/api/v1/board/cards/{card}/sessions/{sessionId}", (IBoardService board, string card, string sessionId, UpdateBoardSessionRequest request, CancellationToken cancellationToken) =>
            RunAsync(async () => OkOrNotFound(await board.RenameSessionAsync(Project(), card, sessionId, request.DisplayName ?? string.Empty, cancellationToken), "Session")))
            .WithName("RenameBoardCardSession");

        app.MapDelete("/api/v1/board/cards/{card}/sessions/{sessionId}", (IBoardService board, string card, string sessionId, CancellationToken cancellationToken) =>
            RunAsync(async () => await board.UnlinkSessionAsync(Project(), card, sessionId, cancellationToken)
                ? Results.Ok(new OK("Session unlinked"))
                : NotFound("Session", sessionId)))
            .WithName("UnlinkBoardCardSession");

        // Jira Cloud, one Jira board (or saved JQL filter) per board. The token is accepted on save
        // and never returned. Pull is one-way and only adds new issues. ?settings=true adds
        // what the settings form shows, including the repository's git user.email as a suggestion.
        app.MapGet("/api/v1/board/boards/{boardId}/jira", (IJiraPullService jira, string boardId, bool? settings, CancellationToken cancellationToken) =>
            RunAsync(async () => settings == true
                ? Results.Ok(ToResponse(await jira.GetDetailsAsync(Project(), boardId, cancellationToken), boardId))
                : Results.Ok(ToResponse(await jira.GetAsync(Project(), boardId, cancellationToken), boardId))))
            .WithName("GetJiraConnection");

        app.MapPut("/api/v1/board/boards/{boardId}/jira", (IJiraPullService jira, string boardId, SaveJiraConnectionRequest request, CancellationToken cancellationToken) =>
            RunAsync(async () => Results.Ok(ToResponse(await jira.SaveAsync(Project(), boardId, new BoardJiraConnectionSave(
                request.SiteUrl ?? string.Empty, request.Email ?? string.Empty, request.StoryPointsFieldId,
                request.Jql ?? string.Empty, request.Enabled, request.BoardLink, request.NarrowJql, request.SkipOldDone,
                request.ColumnMap?.ToDictionary(pair => pair.Key, pair => (string?)pair.Value), request.NewBoard),
                request.ApiToken, cancellationToken), boardId))))
            .WithName("SaveJiraConnection");

        app.MapDelete("/api/v1/board/boards/{boardId}/jira", (IJiraPullService jira, string boardId, CancellationToken cancellationToken) =>
            RunAsync(async () => await jira.UnlinkAsync(Project(), boardId, cancellationToken)
                ? Results.Ok(new OK("Jira unlinked. Board and cards kept."))
                : NotFound("Board", boardId)))
            .WithName("UnlinkJiraConnection");

        // Connect: checks the token and, for a board link, reads the board, its columns and its issue count.
        app.MapPost("/api/v1/board/boards/{boardId}/jira/test", (IJiraPullService jira, string boardId, CancellationToken cancellationToken) =>
            RunAsync(async () =>
            {
                var result = await jira.TestAsync(Project(), boardId, cancellationToken);
                return Results.Ok(new JiraTestResponse(result.Ok, result.Account, result.Error,
                    result.Board is { } board ? ToResponse(board) : null));
            }))
            .WithName("TestJiraConnection");

        app.MapPost("/api/v1/board/boards/{boardId}/jira/pull", (IJiraPullService jira, string boardId, bool? dryRun, CancellationToken cancellationToken) =>
            RunAsync(async () =>
            {
                var report = await jira.PullAsync(Project(), boardId, dryRun == true, cancellationToken);
                return Results.Ok(new JiraPullResponse(report.DryRun, report.Outcome, report.Created, report.AlreadyImported, report.Skipped, report.Failed, report.Message, report.BoardId));
            }))
            .WithName("PullJiraFilter");

        // Azure DevOps Services (https://dev.azure.com only), one team board or saved query per
        // board, mirroring Jira. The personal access token is accepted on save and never returned.
        // Pull is one-way and only adds new work items; it never changes a card after import.
        // ?settings=true adds the column map and this board's lanes for the settings form.
        app.MapGet("/api/v1/board/boards/{boardId}/ado", (IAdoPullService ado, string boardId, bool? settings, CancellationToken cancellationToken) =>
            RunAsync(async () => settings == true
                ? Results.Ok(ToResponse(await ado.GetDetailsAsync(Project(), boardId, cancellationToken), boardId))
                : Results.Ok(ToResponse(await ado.GetAsync(Project(), boardId, cancellationToken), boardId))))
            .WithName("GetAdoConnection");

        // Save also gives the connection its dedicated board, which is this board when nothing else
        // uses it (unless newBoard); the response's boardId is that board.
        app.MapPut("/api/v1/board/boards/{boardId}/ado", (IAdoPullService ado, string boardId, SaveAdoConnectionRequest request, CancellationToken cancellationToken) =>
            RunAsync(async () => Results.Ok(ToResponse(await ado.SaveAsync(Project(), boardId, new AdoConnectionSave(
                request.BoardLink, request.Enabled, request.PointsField, request.NarrowWiql, request.SkipOldDone,
                request.ColumnMap?.ToDictionary(pair => pair.Key, pair => (string?)pair.Value), request.NewBoard),
                request.PersonalAccessToken, cancellationToken), boardId))))
            .WithName("SaveAdoConnection");

        app.MapDelete("/api/v1/board/boards/{boardId}/ado", (IAdoPullService ado, string boardId, CancellationToken cancellationToken) =>
            RunAsync(async () => await ado.UnlinkAsync(Project(), boardId, cancellationToken)
                ? Results.Ok(new OK("Azure DevOps unlinked. Board and cards kept."))
                : NotFound("Board", boardId)))
            .WithName("UnlinkAdoConnection");

        // Connect: checks the token and reads the board (columns, team scope, a work item count) or the saved query.
        app.MapPost("/api/v1/board/boards/{boardId}/ado/test", (IAdoPullService ado, string boardId, CancellationToken cancellationToken) =>
            RunAsync(async () =>
            {
                var result = await ado.TestAsync(Project(), boardId, cancellationToken);
                var connection = await ado.GetAsync(Project(), boardId, cancellationToken);
                return Results.Ok(new AdoTestResponse(result.Ok, result.Project, result.Error,
                    result.Board is { } board ? ToResponse(board) : null, connection?.BoardId ?? boardId));
            }))
            .WithName("TestAdoConnection");

        app.MapPost("/api/v1/board/boards/{boardId}/ado/pull", (IAdoPullService ado, string boardId, bool? dryRun, CancellationToken cancellationToken) =>
            RunAsync(async () =>
            {
                var report = await ado.PullAsync(Project(), boardId, dryRun == true, cancellationToken);
                return Results.Ok(new AdoPullResponse(report.DryRun, report.Outcome, report.Created, report.AlreadyImported, report.Skipped, report.Failed, report.Message, report.BoardId));
            }))
            .WithName("PullAdoBoard");

        // ---------------------------------------------------------------- viberails.ai sync (VB-51)
        //
        // Status, the per-board Publish switch, and a manual sync. Outbound only: the desktop talks
        // to viberails.ai with the saved API key, which never appears in these responses.
        app.MapGet("/api/v1/board/boards/{boardId}/sync", (IBoardSyncService sync, string boardId, CancellationToken cancellationToken) =>
            RunAsync(async () => OkOrNotFound(ToResponse(await sync.GetStatusAsync(Project(), boardId, cancellationToken)), "Board")))
            .WithName("GetBoardSyncStatus");

        app.MapPut("/api/v1/board/boards/{boardId}/sync", (IBoardSyncService sync, string boardId, SetBoardSyncRequest request, CancellationToken cancellationToken) =>
            RunAsync(async () => OkOrNotFound(ToResponse(await sync.SetPublishedAsync(Project(), boardId, request.Enabled, cancellationToken, request.IncludeActivity)), "Board")))
            .WithName("SetBoardSync");

        app.MapPost("/api/v1/board/boards/{boardId}/sync/now", (IBoardSyncService sync, string boardId, CancellationToken cancellationToken) =>
            RunAsync(async () => OkOrNotFound(ToResponse(await sync.SyncNowAsync(Project(), boardId, cancellationToken)), "Board")))
            .WithName("SyncBoardNow");
    }

    private static BoardSyncStatusResponse? ToResponse(BoardSyncStatus? status) =>
        status is null
            ? null
            : new BoardSyncStatusResponse(status.BoardId, status.Published, status.Enabled, status.RemoteBoardId, status.RemoteUrl,
                status.Cursor, status.Unsent, status.LastSyncUtc, status.LastError, status.Configured, status.Rejected, status.RejectedEntries,
                status.Skipped, status.SkippedEntries, status.ActivityEnabled, status.IsJiraBoard, status.RemoteProvider,
                status.PausedCode, status.PausedPayer);

    private static JiraConnectionResponse ToResponse(BoardJiraConnectionRecord? connection, string boardId) =>
        connection is null
            ? new JiraConnectionResponse(boardId, null, null, false, BoardJiraAuthStatus.None, null, null, false, null, null, null, null, true)
            : new JiraConnectionResponse(connection.BoardId, connection.SiteUrl, connection.Email, connection.HasToken,
                connection.AuthStatus, connection.StoryPointsFieldId, connection.Jql, connection.Enabled,
                connection.DisabledReason, connection.LastTestedUtc, connection.LastPullUtc, connection.LastReport, true,
                connection.BoardLink, connection.JiraBoardId, connection.JiraBoardName, connection.NarrowJql, connection.SkipOldDone);

    private static JiraConnectionResponse ToResponse(JiraConnectionDetails details, string boardId) =>
        ToResponse(details.Connection, boardId) with
        {
            Columns = details.Columns.Select(ToResponse).ToList(),
            Lanes = details.Lanes.Select(lane => new JiraLaneOptionResponse(lane.Id, lane.Name)).ToList(),
            SuggestedEmail = details.SuggestedEmail
        };

    private static JiraColumnLaneResponse ToResponse(TrackerColumnLane column) =>
        new(column.Name, column.LaneId, column.LaneName, column.Automatic);

    private static JiraBoardSummaryResponse ToResponse(JiraBoardSummary board) =>
        new(board.Id, board.Name, board.Type, board.ProjectKey, board.IssueCount, board.StoryPointsFieldId,
            board.StoryPointsFieldName, board.Jql, board.Columns.Select(ToResponse).ToList(), board.Warnings.ToList());

    private static AdoConnectionResponse ToResponse(BoardAdoConnectionRecord? connection, string boardId) =>
        connection is null
            ? new AdoConnectionResponse(boardId, null, null, null, null, null, null, null, false, BoardAdoAuthStatus.None,
                null, null, null, false, null, false, null, null, null, true)
            : new AdoConnectionResponse(connection.BoardId, connection.Organization, connection.Project, connection.Team,
                connection.BacklogLevel, connection.QueryId, connection.BoardLink, connection.AdoBoardName, connection.HasToken,
                connection.AuthStatus, connection.PointsField, connection.NarrowWiql, connection.SkipOldDone, connection.Enabled,
                connection.DisabledReason, connection.DedicatedBoard, connection.LastTestedUtc, connection.LastPullUtc,
                connection.LastReport, true);

    private static AdoConnectionResponse ToResponse(AdoConnectionDetails details, string boardId) =>
        ToResponse(details.Connection, boardId) with
        {
            Columns = details.Columns.Select(ToResponse).ToList(),
            Lanes = details.Lanes.Select(lane => new JiraLaneOptionResponse(lane.Id, lane.Name)).ToList()
        };

    private static AdoBoardSummaryResponse ToResponse(AdoBoardSummary board) =>
        new(board.Name, board.Team, board.BacklogLevel, board.QueryId, board.QueryType, board.WorkItemCount, board.CountCapped,
            board.PointsField, board.Columns.Select(ToResponse).ToList(), board.Warnings.ToList());

    private static string Project() => ParserConfigs.GetRootPath();

    private static string RepositoryProject() => ParserConfigs.GetIsInGit()
        ? Project()
        : throw new BoardValidationException("Open a Git repository to edit Project context.");

    // Only middleware-authenticated contacts can select the project captured by their run.
    // No request field or header supplied by a caller is a project capability.
    /// <summary>
    /// What this caller may ask of the launch route. The dashboard sends the whole request. A CLI's
    /// tool contact (start_board_agent) may send only what that tool sends: a picker key, one of its
    /// four intents and a worker task. Reviewer routing carries launch options (model, mode, YOLO)
    /// and a question opens a discussion session; both stay with the dashboard credentials, so a
    /// tool can never choose the flags its launch runs with (API_SEC.md, "MCP and agent launches").
    /// </summary>
    internal static LaunchBoardCardRequest? LaunchRequestFor(HttpContext http, LaunchBoardCardRequest? request)
    {
        if (http.Items[typeof(VibeRails.Auth.AgentCredentialService.Contact)] is not VibeRails.Auth.AgentCredentialService.Contact)
            return request;
        if ((request?.Intent ?? "work") is not ("work" or "manager" or "worker" or "code_review"))
            throw new BoardValidationException("A CLI tool can start work, manager, worker or code_review launches only.");
        if (request?.Review is not null || request?.Question is not null)
            throw new BoardValidationException("Reviewer routing and discussion questions are set in the dashboard, not by a CLI tool.");
        return request;
    }

    internal static async Task<string> LaunchProjectAsync(HttpContext http, CancellationToken ct)
    {
        if (http.Items[typeof(VibeRails.Auth.AgentCredentialService.Contact)] is VibeRails.Auth.AgentCredentialService.Contact { SessionId: { } session } contact
            && http.RequestServices.GetService<VibeRails.Launches.ILaunchStore>() is { } runs)
        {
            var run = (await runs.GetActiveRunsAsync(ct)).SingleOrDefault(r => r.SessionId == session && r.TabId == contact.Owner);
            // The cased root, never run.ProjectPath: that is the upper-cased comparison key, which a
            // case-sensitive volume cannot open as a nested launch's working directory (VIBE-296).
            if (run is not null) return run.Snapshot.Context.Root;
        }
        return Project();
    }

    private static IResult OkOrNotFound<T>(T? value, string kind) where T : class =>
        value is null ? Results.NotFound(new ErrorResponse($"{kind} not found.")) : Results.Ok(value);

    private static IResult NotFound(string kind, string id) =>
        Results.NotFound(new ErrorResponse($"{kind} not found: {id}"));

    /// <summary>Board rule violations become readable 400/409 bodies; everything else propagates as a 500.</summary>
    private static async Task<IResult> RunAsync(Func<Task<IResult>> action)
    {
        try
        {
            return await action();
        }
        catch (BoardValidationException ex)
        {
            return Results.BadRequest(new ErrorResponse(ex.Message));
        }
        catch (JiraConfigException ex)
        {
            // Bad site/email/JQL/field, no token, or an expired connection: the message says which.
            return Results.BadRequest(new ErrorResponse(ex.Message));
        }
        catch (AdoConfigException ex)
        {
            // Bad link/WIQL/field, no token, a busy lock or an expired connection: the message says which.
            return Results.BadRequest(new ErrorResponse(ex.Message));
        }
        catch (BoardConflictException ex)
        {
            return Results.Conflict(new ErrorResponse(ex.Message));
        }
        catch (BoardSyncClientException ex) when (ex.Code == ProDenial.Code)
        {
            // The plan refused the feature, not the key: the dashboard offers Upgrade for the
            // account payer and only explains for board_owner. 403, never a 401 (which the
            // dashboard would read as its own credentials failing).
            return Results.Json(new ProRequiredResponse(ex.Message, ProDenial.Code, ex.Feature ?? ProFeatures.RemoteBoards,
                ex.Payer ?? ProDenial.AccountPayer), AppJsonSerializerContext.Default.ProRequiredResponse, statusCode: StatusCodes.Status403Forbidden);
        }
        catch (BoardSyncClientException ex)
        {
            return Results.Json(new ErrorResponse(ex.Message), statusCode: ex.Status is >= 400 and <= 599 ? ex.Status : 502);
        }
        catch (Services.Jobs.JobServiceException ex)
        {
            return Results.Json(new ErrorResponse(ex.Message), statusCode: ex.StatusCode);
        }
        catch (Services.Environments.PromptTooLongException ex)
        {
            return Results.BadRequest(new ErrorResponse(ex.Message));
        }
        catch (InvalidOperationException ex)
        {
            Serilog.Log.Warning(ex, "[Board] Could not complete Board request");
            return Results.BadRequest(new ErrorResponse("Could not complete the Board request. Try again or check the application log."));
        }
    }
}
