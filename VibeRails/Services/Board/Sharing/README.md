# Public card sharing

## Publishing is one-way and owner-only (VIBE-235)

Everything VibeRails puts on viberails.ai is published from the owner's desktop, and the owner's
local board is the source of truth. Board sync publishes only boards this account owns; the
hosted copy shows the latest capture and can create new cards, which the owner's next pull brings
home. Board collaborators (VB-52 invitations) and card-link viewers read on the website and never
write back: the desktop has no shared-board import, never pushes a collaborator's edits, and
keeps a copy an earlier version imported as a read-only local snapshot that never syncs. The
**Remote boards** manager lists, renames and deletes hosted boards but cannot create one with no
local board. Card publications below follow the same direction: a link is a read-only capture of
the saved local card, refreshed from the desktop only. See
[SYNC.md](../SYNC.md#vb-52-shared-boards) for the Board sync side.

## Card links

Implemented locally 2026-10-10 (VB-9KWRU-16), paired with the Front CardSharing service.
The feature requires the companion hosted deployment and its additive CardSharingLinks migration.
Implementation tests never publish actual user cards or run production migrations.

The saved card editor's **Share card** section creates read-only links and lists, renames,
revokes, copies and opens them. Each link is for **anyone with the link** or **only people I
list** (email addresses, up to 10 per card across its links; each person signs in to viberails.ai
with that verified address; nobody is notified or looked up). The audience is chosen before
Create link and can be changed per link with Edit access (`PUT .../{id}/access`). `ShareAudience`
validates it locally. Before publishing for listed people the publisher asks the host what it
supports (`GET /api/v1/card-sharing-links/capabilities`, which only a server with the sharing
update answers) and fails with "no link was created" when the answer is missing or lacks `email`,
so a server that would have ignored the choice never publishes the card. The returned link must
still confirm the requested audience and people; otherwise the publisher revokes the link it just
created and reports it, so a card is never left public. New cards must be saved first. Creation and manual
refresh refuse unsaved fields/comments/files; link management never saves or replaces drafts.
The panel states that card text, discussion, documents, saved commit diffs, linked-session
recordings and future saved updates become public to anyone with the link. A link expires
one calendar month after creation. Local deletion does not revoke a publication; use the
link controls or https://viberails.ai/CardSharingLinks to revoke it.

## Capture and transport

Optional `codeLinks` carries saved GitHub PR and commit URLs with derived labels. It is
omitted for cards without links, preserving compatibility with older hosts for those cards.
The hosted contract declares the property the same way (nullable, omitted when null), so its
revision of a card without links, including after the last link is removed, equals the desktop
hash; the `CodeLinksAbsentAddedAndRemoved` round trip guards that (VIBE-181). Hosts from before
that change re-serialize a missing list as `[]`, resend the card once and log the divergence.
Cards with GitHub links require the companion Front contract/viewer update. Links do not
imply a checkout or saved diff; they are never fetched by the capture service.

`CardShareCapture` reads through IBoardStore, ISessionStore and IChatSummaryStore. It includes
full discussion/history, saved handoff/review/check evidence, attached bytes, stored commit
before/after content and session summaries. The discussion carries the card's research as it
stands (VIBE-410), in place of its first Research comment; removed research is not published.
History names each research change ("Research updated: <summary>", "Research removed: <summary>")
and never carries a version's text, so a public page cannot show an earlier version or research
that was removed. Other fields keep
their published before/after values. Repository references remain inert text, and related
cards expose labels only. It never reads arbitrary paths or fresh checkout contents. It rejects
concurrent card changes/deletion and complete publications above the 64 MiB transfer bound.
Research edits leave the card timestamp unchanged, so capture also compares the latest research
version and count again after collecting the evidence.
No data is silently truncated to fit ordinary Board-sync limits; Jira and local-only boards
use this independent publication flow.

History includes full saved portable field changes, including each saved description, rather
than just change summaries. The existing Board-sync projection filters local launch settings
and normalizes assignees before publication. Current assignees use the same portable CLI form.

`CardShareClient` sends only to https://viberails.ai/api/v1/card-sharing-links with X-Api-Key,
no redirects/cookies, bounded responses (1 MiB) and 90-second publication/refresh deadlines.
Returned card identities, numeric ordering, paths, capability encoding, expiry and requested
recording IDs must match the operation. Errors use fixed local wording, never remote prose.
A creation POST is never retried automatically. The UI rereads links after an uncertain result.

`CardSharePublisher` captures one account key for an operation and uses its fingerprint for
archive queuing even if the account changes during the request. SessionShareUploads stays behind
ISessionArchiveReader. EnsureSessionShareUploadAsync preserves pending retry backoff across
refreshes/restarts. It reopens completed work only when the server says that archive is missing.
No independent session-share capability is created by sharing a card.

Each publication privately records its immutable local row ID as well as its card key. This
separates legacy short keys shared by different projects. Neither the row ID nor session IDs
enter the public card projection. Remote IDs authorize only stored lookups, never filesystem paths.

## Local routes and automatic refresh

All routes are under `/api/v1/board/cards/{card}/sharing-links`, registered with BoardRoutes
on the active root only. CookieAuthMiddleware requires both local credentials, and the dashboard
project is derived server-side. GET lists (100 per page); POST creates (`{ displayName, access?, emails? }`); PATCH/DELETE
`/{id}` rename/revoke; PUT `/{id}/access` replaces who can view; POST `/refresh` replaces this card's
active publications on the signed-in account, whichever of its keys created them (VIBE-378).
Names accept at most 160 characters; request bodies are capped at 8 KiB, including chunked bodies.
Responses use no-store and a source-generated JSON context. Upstream failures stay domain results
so a remote 401 cannot trigger local authentication bootstrap and repeat a creation POST.

The leased root BoardSyncScheduler ticks card-share discovery after ordinary Board sync.
Discovery runs every 15 minutes while the signed-in account has publications and backs off,
doubling to a two-hour ceiling, while it has none or the host is unreachable, so a signed-in
desktop with no shared cards is not polling viberails.ai every minute. Each sweep reads up to
100 of the account's publications under a two-minute deadline, including those an earlier key of
the account created (VIBE-378); one whose card is not on this computer is skipped and its hosted
copy kept. A full page continues on the next tick. The cross-process BoardSyncLock is held only around each local capture, never during
a transfer, and Create/Refresh wait up to ten seconds for a running sync instead of failing.
The complete card is serialized once per capture; those bytes are both the transfer body and the
content hash. Confirmed hashes persist in `.card-share-state.json` beside `state.db` (account
fingerprint, local row IDs, publication numbers, hashes and the next due time; never links, keys
or content), so restarts and lease handoffs between root backends do not resend unchanged cards.
If the host keeps reporting a revision that differs from the desktop hash of unchanged content,
the desktop transfers once, logs a warning and stops rather than resending every sweep. One
publication that fails is logged and skipped; the rest of the sweep continues. Missing local
cards never delete or overwrite a remote publication. If a linked recording is absent locally,
restore it and use Refresh shared card. A failed or oversized update preserves the last complete
public version; manual Refresh reports the error. No new database diagnostics, visitor counters,
background host or listener is introduced.

Creating and refreshing a publication are Pro features of the hosted service; listing and
revoking stay free. A 403 that carries the typed `pro_required` denial becomes a `CardShareResult`
with `code: "pro_required"` and `feature: "card_sharing"`, without the "may already have created
a link" note. While the account's plan is known not to include card sharing a due sweep sends
nothing, and a refusal ends the sweep at that publication. See
[Pro plan denials](../../Integrations/VibeCodeRemote/ProPlan.md).

## Tests

- `dotnet test Tests/Tests.csproj --no-restore --filter "FullyQualifiedName~CardShare|FullyQualifiedName~SessionShare|FullyQualifiedName~BoardSyncScheduler|FullyQualifiedName~BoardRoutesTests"`
- `node --test Tests/wwwroot/js/board-card-sharing.test.mjs`
- `node UITests/node_modules/@playwright/test/cli.js test --config UITests/playwright.card-sharing.config.js`
- `dotnet test Tests/headless/BoardSync.Integration/BoardSync.Integration.csproj --filter FullyQualifiedName~CardSharingRoundTrip`

The cross-repository test uses the sibling Front checkout (or `-p:FrontRepoRoot=...`), temporary
SQLite stores, in-memory hosted storage and an intercepted transport. It verifies capture through
public document/replay reads, revision/hash compatibility, automatic refresh, rename and revoke.
It transfers the real local recording bytes to synthetic private blob storage; the existing
archive upload protocol/authentication is tested separately. Browser fixtures use the actual
editor and public viewer with synthetic requests, including narrow screens and late responses.
