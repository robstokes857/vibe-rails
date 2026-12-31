# Vibe Rails design system

This is the single source of truth for customer-facing Vibe Rails UI: the public site at [viberails.ai](https://viberails.ai/) and the signed-in app. It combines the approved design target with the current implementation. Where the target sets a rule, follow it. Where the target is silent, the current implementation recorded here is the rule. Preserve the existing near-black, purple and teal identity, and follow the component standards below for buttons, forms and feedback.

To change how the UI looks, change this file first, then update the code to match. Every component section names the classes and files that implement it today, so one decision here can be applied everywhere.

Baseline checked against [viberails.ai](https://viberails.ai/) and the repository on 29 October 2026 (`master` at e4ee2ef). Publishing this reference does not apply its styles to the live site; existing screens may still differ until they are updated.

Open [DESIGN_SYSTEM.html](DESIGN_SYSTEM.html) in a browser to see and try the components. It shows the target buttons, dropdowns, validation, toggles, cards, status feedback and dialogs with the approved colors, plus the app shell, status badges, brand patterns and the full token reference in the same style. It can be opened directly from a local checkout without starting the application; example actions stay local. Fonts and icon helpers load from CDNs. With no network, text controls still work and system fonts are used, but icons may be absent. When this file and the HTML examples differ, this file wins.

## How to read this file

| Order | Source | Applies |
| --- | --- | --- |
| 1 | [Approved target choices](#approved-target-choices) | Always. They supersede older values anywhere in this file or the code. |
| 2 | Standards (the target) | New and updated UI. |
| 3 | Current implementation, codified here | Wherever 1 and 2 say nothing. Copy what ships today. |
| 4 | [Known gaps](#known-gaps-in-todays-ui) | Never copy these. Fix them in the code you touch. |

Component sections use up to three headings: **Standard** (what to build), **In the code today** (the classes and files that implement it) and **When you change it** (what to migrate as you go).

## Approved target choices

| Role | Target value | Use |
| --- | --- | --- |
| Warning (`--color-warning`) | `#F66210` | Orange text and icons on dark surfaces; attention or pending action |
| Milestone (`--color-milestone`) | `#CAD00C` | Lime accent for token-savings milestones and celebrations |
| Control corner radius | `4px` | Buttons, inputs and selects |

These choices supersede the older warning, milestone and control-radius values in the current-foundations inventory below. Apply them when implementing this design system, within the requested scope.

Keep the selected colors exact. Orange on `#33251F` has approximately 4.68:1 contrast, and lime on `#282A13` approximately 8.76:1. Use dark text when either color is a solid fill; do not assume white labels remain readable.

## Instructions for agents

- Read this file and the applicable `AGENTS.md` before UI work. Keep changes within the requested feature; do not redesign unrelated screens.
- Reuse existing tokens, Bootstrap primitives and shared components. Consolidate conflicting styles instead of adding another page-specific variant.
- The standards below guide future implementation; proposed token and class names are not APIs that already exist. Inspect the current CSS before using them.
- Use the tokens in [Tokens](#tokens) instead of literal colors, radii and sizes. If a value you need has no token, add it to this file first, then to the `:root` block of `viberails.css`.
- When you change a screen, migrate the components you touch to their standard, using their **When you change it** notes. Leave screens you were not asked to change alone.
- Preserve working form submissions, validation, accessibility and security contracts. Visual changes do not authorize changes to authentication, permissions or data access.
- Keep the app customer-facing. Do not add administration features or expose new GUIDs in routes, labels or links.
- Preview through the feature harness named in `VibeRails-Front/AGENTS.md`; do not start the configured application solely to check styling.

## Card identity and cloning

A saved card's identity lives in the card dialog's header, not in the side rail (VIBE-409).
The header is one compact row: the card's name on the left at the component size (18px),
ellipsized; then Display ID and Permanent ID as selectable code values, each with a muted
label and its own copy icon button; then a **More actions** menu (⋯, see
[Dropdowns and action menus](#dropdowns-and-action-menus)); then Close in the corner. Neither
ID is an input. Copy success uses a check icon for 1.6 seconds and a screen-reader status.
The ID labels give way before the name is squeezed (the copy buttons keep their names). When
the row is still too narrow the IDs wrap beneath the name; the menu and Close stay on the
first row. The header has 8px vertical padding: it is chrome, not a banner.

**Clone card**, with a Font Awesome clone icon, is a command in More actions. It opens the
normal new-card draft on the same board, in its default lane, with only the saved assignee and
a link to the parent. Other fields and launch options use normal new-card defaults. Nothing is
created until Create card; leaving a changed parent uses the existing unsaved-draft guard.
Shared read-only and tracker cards have no Clone card, and no More actions menu when it would
be empty.

The side rail starts with the card's fields. Provenance (which agent made the card) and the
ghost's **Recheck code** stay at the top of the rail, shown only when they apply, without a
reserved empty row.

The hosted card's header already names the card by its Display ID, so it shows the Permanent ID
beside it and gives each its copy button; its section shortcuts follow, then More actions and
Close. That row also holds the shortcuts, so below 1100px the IDs leave it and More actions
offers **Copy display ID** and **Copy permanent ID** instead, confirming the copy beside the
key. A collaborator, who has nothing to clone, gets the menu for those two commands.

## Card description tools

The description's toolbar is one row: **Code**, **Attach**, **Variables**, and the reference
hint (`@ file · ! card/session · # commit`) pushed to the right. The hint drops off before the
buttons wrap. Nothing is reserved under the field: no always-visible button strip, no helper
paragraph and no spelling button.

**Variables** opens a menu panel under its button. Each row is a button showing the
placeholder in the monospace accent style beside a few words saying what it becomes; choosing
one inserts it at the cursor and closes the panel. Under the rows, a note in the informational
style (13px muted text, an info icon, bold lead-ins, at most three entries of one sentence or
two, about 40 words in all) holds what a row cannot say in a few words: when `{{user_message}}`
is asked for, that `name` is the author's own variable, and the worktree's deletion rule and
options. Keep it to those facts; a detail the launch error already explains stays out, and it
never grows back into paragraphs. Typing `{{` in the field still offers the same placeholders.

Offline spelling marks words in the field and opens its suggestions from a click or a right-click
on a marked word, or Alt+Down. It has no button and reserves no row; its status line appears only
while it has something to say.

## Epic cards

An epic card is one big piece of work made of other cards (VIBE-443). It is a normal card with a list,
so it uses the Board's own tile, dialog and colors. Say **epic card** in sentences and on the button
that makes one, **Epics** on the tab and **Epic** on the chip. Never call it a group, a stack or a parent.

- **Where it is.** **Lanes** and **Epics** are in-page tabs at the start of the filter row, and they add
  no height to the toolbar at any width. The Epics tab hides the filters, which never apply to it. **New
  epic card** shows on the Epics tab only, beside **Create card**. On a phone it takes that button's place.
- **Every card stays in its lane.** Being in an epic never hides a card, and there is no switch for it. A
  listed card's tile gets one accent-colored line above its title with the epic's name and, when it has
  to wait, "after VIBE-12" in the warning color.
- **An epic's tile** shows a teal Epic chip in place of the type and its cards as rows in place of the
  excerpt. More than eight cards fold the finished ones into one line, then show eight and a count.
  Two thin outlines below the tile read as cards behind it.
- **The bar on the tile and the Epics tab** has one equal segment per listed card in row order, even
  when rows are folded. Use each card's actual lane color, including for cards in NOT DOING and cards
  with a working agent. Keep a neutral segment when the lane color is unavailable. Let long bars wrap.
  Leave out completion totals. The dialog counts every row.
- **Rows** read the same on the tile, the tab and in the dialog: the number in the order, or a bullet for
  any time; a dot in the lane's color; the title; the lane as a tag in the lane's own color. Finished and
  waiting cards are muted, and "after 2" is a note, never a lock: the card can still be started from its
  own tile. On an epic's tile that note takes the tag's place, because there is no room for both. A card with an agent on it has the green dot, which pulses like the one on a tile.
- **The lane tag** mixes the lane's color into the text and surface colors, so any color a person picks for
  a lane stays readable in dark and light. Color never stands alone: the tag always holds the lane's name.
- **The agent** of a listed card shows on the Epics tab only, before its button: the same mark as on the
  card's tile, or that tile's quiet mark for nobody.
- **Ticking cards** happens only inside **New epic card** and **Add cards**. The Board has no general
  select mode and no bulk delete. A bar above the lanes names the job, lists the ticks as removable
  chips, offers **Keep the order I tick them in** and ends with **Cancel** and one primary button. This
  Cancel is Destructive, not Ghost: it drops the ticks, and muted text got lost on the bar. Every tile shows a
  labelled tick box, or why it has none ("In VIBE-165", "This is an epic"). Ticks survive a search and a filter.
- **The dialog** puts **Cards in this epic** under the description: one list in order, one for any time.
  Rows move by their handle, by drag or with the up and down arrow keys. A saved epic's list saves at
  once, like Linked cards; its text waits for Save. The Type field is hidden.

On viberails.ai epics are read-only, for the owner too: the desktop owns the list. The hosted Board draws
the same chip, rows, lane colors and line on a listed card. Its **Lanes** and **Epics** tabs sit beside the
Board's name, only on a Board that has epics, and the Epics tab hides the search and filters. A card from
another Board shows what the epic's description says about it and "Not on this board".

## Board search

Use the Board's card tiles in a responsive grid, including their badges, provider marks,
activity indicators and available controls. Above the title, show the board name in the accent
color and the lane in muted text on the same line. Keep the foreign-project marker, search order,
literal highlights and two-line preview. The existing count and brief status cover search feedback.

As each card first enters view, it rises 16px and fades to full opacity over 240ms with an ease-out
curve. Keyboard-focused cards and people who prefer reduced motion see cards immediately in place.

## Board sync settings

Local Boards sync automatically with the connected viberails.ai account while a desktop backend
is open and the account has access to remote Boards. Do not show a per-board sync switch.
Show connection or pause status, the hosted-board link when available, and **Sync now** as a
secondary action. A previously paused board resumes only from **Sync now**; removing a hosted
copy must not silently recreate it. Dedicated tracker boards and retained shared copies keep
their existing exclusions.

## Automatic card research

With a linked account and an open desktop, research runs automatically on new cards created
by people or agents. This includes hosted cards after sync and items pulled from Jira or
Azure DevOps. There is no Board switch or Pro requirement. Keep research out of Board settings.
In the new-card editor, explain that
selected card details, project and Board context, attachments, related discussion and relevant text
files go through viberails.ai to OpenAI. VibeRails retains these exchanges. Research can read
uncommitted files, other projects and personal folders for all eligible cards, including imports.
It skips files ignored by Git and protected paths. Board members can see synced findings.
Preserve the description and keep findings out of the tracker.

Saved cards show a **Research** section directly under the description. It has one
plain-language status line (waiting for a description, queued, researching, completed, outdated or
failed). Automatic research waits for 15 seconds without changes. All new attempts need at least
20 characters in the saved description and stop being available when agent work starts. Research
never holds up a launch. An attempt already running can finish. Keep an accessible live status
and dispose requests when the editor closes.

In the desktop Research section, offer one secondary action for an eligible saved card that has
no findings or whose last attempt failed. Use **Research now** for a first request (including an
older card) and **Retry research** after a final failure. During the automatic retry countdown,
**Retry now** shortens that wait. Requests use the saved card. Show the source disclosure only
when creating a card: a saved card has no note, disclosure or tooltip about it. Hide duplicate
actions once queued or running. Keep the current findings and History visible during a refresh
and if it fails.

On the desktop, **More actions** offers **Research** for an eligible card that has never
queued, **Research again** for one with findings and **Retry research** after a failure.
**Research again** is only there, so nothing sits between the status line and the findings; the
status line says "Sending…" for it. During the automatic retry countdown, the command sends that
scheduled retry early. Every command uses the saved card and leaves edits in place. Hide it
while sending or once queued or running. An eligible tracker card can have a research command
on its own.

In the desktop Board, put a compact status badge at the upper right of the tile and the open
card, clear of existing controls. Show a neutral clock and **Research in 15s** counting down
from the last saved change, then **Research queued** until the desktop starts the attempt.
During either countdown, the badge reveals **Send now** on hover or keyboard focus. Keep the
action visible on touch screens. It skips the remaining wait for this saved card only. Keep
the badge in place while sending and show **Research queued** if the worker is busy.

Only running research gets an active spinner. Label the active badge **Researching** with the
current step and elapsed time. Keep it visible even with a long description. Highlight the
live status in the Research section and say when research finishes alongside the findings.
Use a static icon for reduced motion and keep ticking seconds out of live announcements.
Briefly show **Research complete** in the success tone when an attempt finishes. Show
**Research failed** in the danger tone for a final failure. The one automatic retry waits
a minute and shows its own countdown. Hide the badge for cards that need a longer description,
have been skipped or are ineligible.

Findings are shown once (VIBE-409). The Research section draws the current research as a comment
entry: the mark and name of whoever last changed it (**Card research** for the automatic
findings, otherwise the agent), the time, that change's one-line summary, Delete, and the body
clamped with **Show more** like any long comment. The body starts at the findings: a leading
"Research" heading is not repeated under the section label. Never show the findings a second
time behind a disclosure. Research comments never appear in the comment thread or its count.

Agents receive the current research when they start work on a card and keep it current through
the Board tools (VIBE-410). Every change is kept: nothing is edited in place and nothing is
removed, so each one reaches Board sync and the Board backup. Under the current research, a
collapsed **History** disclosure shows the number of changes. Open, it lists them newest first,
one row each: who, when, lines added and removed (`+4 −2`, in the success and danger text
colours) and the summary. Opening a row shows that change as a diff of plain text lines: removed
text struck through on the danger tint, added text on the success tint, and unchanged runs of
more than six lines folded to a count. The first entry reads "created" and a removal "removed".
History is read-only. Never convey added or removed by colour alone: keep the `+` and `−` signs
and the strike-through. When an agent removes the research, the section keeps one line saying
who removed it and when, above History. An owner deletion hides the findings and History.
Keep the section only if there is a research action or pending attempt to show. A change
or removal an agent makes while the dialog is open appears at the editor's next refresh, and the
owner's unsaved fields are left alone. The hosted Board has no Research section: it keeps the
Research comment in its thread and stores every later change in its card history.

## Design principles

- Make the next action clear. Give each task one primary action and keep supporting actions quieter.
- Keep work readable. Use opaque dark surfaces behind forms, menus and long text; reserve atmospheric gradients for the public homepage and restrained highlights.
- Let color carry a stable meaning. Purple advances a task, teal identifies links and accents, green confirms success, orange warns, lime celebrates milestones, and red marks errors or destructive actions.
- Use familiar controls and direct language. Prefer “Create board,” “Save changes,” “Copy command” and “Disconnect” to ambiguous labels.
- Support customer tasks such as installation, boards, sessions and sharing. Administrative interfaces are outside this system's scope.

## Tokens

The canonical variables live in the `:root` block of [`viberails.css`](VibeRails-Front/wwwroot/css/viberails.css#L6). **Status** says whether a token exists there today (`current`), exists with a value that is changing (`approved change`), or still has to be added (`proposed`). Add a proposed token to that block, with the value given here, the first time you need it. Page stylesheets use these tokens instead of literals.

### Color

| Token | Value | Status | Use |
| --- | --- | --- | --- |
| `--color-bg-base` | `#0a0a0f` | current | Page canvas and recessed inputs |
| `--color-bg-surface` | `#14141d` | current | Cards, dialogs and elevated content |
| `--color-bg-surface-hover` | `#1e1e2a` | current | Raised fills: secondary buttons, menus and hovered neutral surfaces |
| `--portal-surface` | `#191b25` | current (declared on `body.portal-page` in `vibe-portal.css`) | Cards, list rows and page headers on signed-in pages |
| `--portal-surface-hover` | `#222532` | current (as above) | Hovered list rows on signed-in pages |
| `--header-bg` | `rgba(30, 30, 36, 0.95)` | proposed (literal in `.navbar` today) | The sticky header, blurred 12px |
| `--subnav-bg` | `rgba(22, 22, 28, 0.97)` | proposed (literal in `.app-subnav` today) | The sticky section bar under the header |
| `--color-primary` | `#8b5cf6` | current | Brand purple and primary gradient start; purple text and radio accents. Not a fill under white text (4.23:1) |
| `--color-primary-dark` | `#7c3aed` | current | Deeper purple and primary gradient end; the action fill |
| `--action-primary-bg` | `var(--color-primary-dark)` | proposed | Filled primary button |
| `--action-primary-fg` | `#ffffff` | proposed | Text on filled primary button |
| `--action-primary-hover` | `#6d28d9` | proposed | Primary hover state |
| `--action-primary-active` | `#5b21b6` | proposed | Primary pressed state |
| `--color-secondary` | `#64748b` | current | Secondary neutral emphasis |
| `--control-border` | `#64748b` | proposed | Essential input and control boundaries |
| `--color-accent` | `#14b8a6` | current | Teal links and accents; selected and "you are here" states |
| `--action-accent-fg` | `var(--color-accent)` | proposed | Links on dark surfaces |
| `--focus-ring` | `var(--color-accent)` | proposed | Visible keyboard focus |
| `--color-text` | `#f8fafc` | current | Main text |
| `--color-text-muted` | `#94a3b8` | current | Supporting text, labels, resting navigation |
| `--color-border` | `#2d2d3f` | current | Quiet separators and surface edges. Not a control boundary (1.5:1); use `--control-border` |
| `--color-success` | `#10b981` | current | Positive status |
| `--color-warning` | `#F66210` | approved change (today `#f59e0b`) | Warning status; orange text and icons |
| `--color-danger` | `#ef4444` | current | Errors and destructive intent |
| `--feedback-error-fg` | `#fca5a5` | proposed | Error text on dark surfaces |
| `--color-milestone` | `#CAD00C` | approved change (today `#f2c14e`) | Token-savings milestones and celebrations only |
| `--color-wordmark` | `#a77bf3` | proposed (literal today) | Start of the brand gradient |
| `--color-mint` | `#80e7a5` | proposed (literal today) | End of the hero lead's three-stop gradient |
| `--brand-gradient` | `linear-gradient(135deg, #a77bf3 0%, #14b8a6 100%)` | proposed (literal today) | The wordmark, the hero title and nothing else |

White text on solid `#8b5cf6` is approximately **4.23:1**; on solid `#7c3aed` it is **5.70:1**. Use the deeper purple for ordinary-size filled button labels. The current gradient includes the lighter endpoint, so assess its weakest text-background pairing when implementing a shared replacement.

White on teal `#14b8a6` is approximately **2.49:1**. Teal text on the base canvas is approximately **7.93:1**. Use teal as an accent on dark backgrounds, or use dark text if a control has a filled teal background. These ratios use opaque sRGB colors; transparency, gradients and disabled styling need separate checks.

Milestone accents stay reserved for savings celebrations; do not turn them into a general primary button color. Status colors need a readable text pairing and a word or icon identifying their meaning.

### Status tones

Badges, alerts and chips take their colors from these pairs, taken from the examples. Proposed token names: `--tone-<name>-fg`, `--tone-<name>-bg`.

| Tone | Text | Fill | Border | Use |
| --- | --- | --- | --- | --- |
| Success | `#6ee7b7` | `#102c25` | `#2d6155` (alerts) | Connected, saved, valid, live |
| Saved notice | `#a5f3e5` | `#102c25` | `#2d6155` | Inline confirmation ("Your changes have been saved.") |
| Warning | `--color-warning` | `#33251f` | — | Pending, needs attention, legacy, high priority |
| Danger | `--feedback-error-fg` | `#341c26` | `#a45261` | Failed, invalid, deleted, critical |
| Active | `#c4b5fd` | `#2e2146` | — | In progress, selected agent, medium priority |
| Milestone | `--color-milestone` | `#282a13` | — | Token-savings milestones, always with a celebration icon and label |
| Neutral | `--color-text-muted` | `--color-bg-surface-hover` | — | Offline, low priority, revoked, default |

### Legacy colors to replace

These literals are still in today's CSS. Do not add new uses. When you change a component that uses one, replace it as shown.

| Literal | Where it appears | Replace with |
| --- | --- | --- |
| `#9ac6c5`, `rgba(154, 198, 197, α)` (the earlier accent) | Install cards, page headers, board inputs and badges, Signing Keys, the notifications panel, confirm dialog focus | `--color-accent` for text, icons and focus; `--color-border` or `--control-border` for lines |
| `#5b2a86`, `rgba(91, 42, 134, α)` (the earlier primary) | Install-card headers, feature icon boxes, `badge-cli`, input focus glow, primary hover glow, confirm dialog, sharing pages' buttons | `--action-primary-bg` for fills; the Active tone for tints |
| `#7785ac`, `rgba(119, 133, 172, α)` (the earlier secondary) | Notifications bell and panel borders, read-only chip, `badge-context-global` | `--control-border` or `--color-border` |
| `#2b2b36` (the earlier surface) | Confirm dialog, contact panel fallback | `--color-bg-surface` |
| `#252530`, `#33303e` | Notifications panel and row hover | `--color-bg-surface-hover`; menu hover `#343447` |
| `#242431`, `#393149` | Round header buttons and hover | `--color-bg-surface-hover`; hover `#303040` |
| `#f0f0f5`, `#b0b0c3`, `#bdbdce`, `#9494a8` | Panel and dialog text, board field labels | `--color-text`, `--color-text-muted` |
| `rgba(6, 182, 212, α)` (cyan) | Sign-in pill, inline code, savings chip | `--color-accent` tints |
| `#facc15` | Savings chip icon | `--color-milestone` |
| `#f59e0b`, `#f2c14e` | Warning and milestone today | The approved `#F66210` and `#CAD00C` |
| Page palettes: API Keys (`#111722`, `#edf2f7`, `#b3c0d2`, `#364358`, `#50627b`); Runbooks and Recipes (mint primaries); session and card sharing (`#5b2a86` buttons); Reviews and shared cards (`#213b2c` buttons) | Page stylesheets | The shared tokens and components |

### Typography

| Existing token | Family | Use |
| --- | --- | --- |
| `--font-sans` | Manrope, system sans-serif fallback | Body text, labels and controls |
| `--font-display` | Sora, Manrope fallback | Headings and prominent titles |
| `--font-mono` | JetBrains Mono, Cascadia Code, Consolas | Commands, code and aligned technical values |

The body currently uses a `1.6` line height. Font loading is declared in [`_Layout.cshtml`](VibeRails-Front/Views/Shared/_Layout.cshtml#L32) (Google Fonts); shared cards self-host the same three families from `wwwroot/assets/fonts/shared-card`. Use monospace for technical content, not ordinary navigation or paragraphs.

**Type scale (standard)**

| Role | Target size and line height | Weight |
| --- | --- | --- |
| Marketing hero | `clamp(36px, 6vw, 72px)` / 1.1 | Sora 700 |
| Page title | 32px / 1.2 | Sora 600 |
| Section heading | 24px / 1.3 | Sora 600 |
| Component heading | 18px / 1.4 | Sora 600 |
| Body and editable input | 16px / 1.6 | Manrope 400 |
| Button and field label | 14px / 1.4 | Manrope 600 |
| Supporting text | 12–14px / 1.5 | Manrope 400 |
| Command sample | 14px / 1.6 | JetBrains Mono 400 |

Keep important instructions at body size. Avoid long uppercase labels, and let text wrap instead of reducing its size to fit.

**Named styles (codified where the scale is silent)**

| Style | Spec | Where today |
| --- | --- | --- |
| Wordmark | Sora 700, 1.25rem, uppercase, `--brand-gradient` with a 5s shine | `.brand-text` in the header |
| Hero lead | Sora 600, 1.55rem / 1.22; second line in `--color-wordmark` → `--color-accent` → `--color-mint` | `.hero-lead` on Home |
| Eyebrow | JetBrains Mono 700, 0.72rem, uppercase, `--color-accent` | `.section-eyebrow` |
| Kicker | JetBrains Mono 600, 0.74rem, uppercase, `--color-text-muted` | `.install-kicker` |
| Section tab | Manrope 500, 0.8rem, uppercase; 700 when active | `.app-subnav-link` |
| Badge | Manrope 400, 11px / 1.6 | Status badges |
| Inline code | JetBrains Mono, 0.85em, `--color-accent` on a 12% teal fill | `code` |
| Command | JetBrains Mono 400, 0.875rem / 1.6, `--color-accent`, breaks anywhere like a terminal line (`word-break: break-all`) | `.install-cmd-compact code` |

The root font size is 16px from 768px and 14px below (`site.css`), so rem sizes shrink by an eighth on phones; editable fields stay at 16px. Letter-spacing is 0 except board field labels (0.04em). Text is set uppercase only by CSS, never typed in capitals. The examples use smaller demo sizes (13px buttons, 12px labels); implement the sizes in the scale above.

### Spacing and layout

Use a 4px spacing unit: **4, 8, 12, 16, 24, 32, 48 and 64px** (proposed tokens `--space-1` to `--space-8`). Start with 8px between related controls, 12px between a heading and its content, 16px inside compact components and 24px between form groups.

| Layout part | Rule |
| --- | --- |
| Header | `--navbar-height` (64px), sticky, a three-column grid with the brand centred; wraps to two rows on phones when the savings chip is present |
| Section bar | Sticky under the header at `--navbar-height` |
| Content | `.main-container`, at most 1600px wide, padded 2.5rem × 2rem; signed-in pages pad 1.25rem on top and `clamp(0.75rem, 2.5vw, 2rem)` at the sides |
| Grid | Bootstrap rows and columns (`row g-3`, `col-lg-3 col-md-6`); breakpoints 576, 768, 992 and 1200px |
| Layout gutter | 24px desktop; 16px small screens |
| Home page | Centred sections, each opened by an eyebrow and a heading |
| App pages | A page header, then left-aligned lists of row cards |

### Shape

| Element | Target geometry |
| --- | --- |
| Standard button, text field and select | 40px minimum desktop height; 4px radius |
| Touch action | 44px minimum effective target in both dimensions |
| Small desktop action | 32px visual height; preserve adequate hit area |
| Card, dialog and dropdown panel | 12px radius; 16–24px internal padding |
| Status badge | Pill radius; compact horizontal padding |
| Layout gutter | 24px desktop; 16px small screens |

| Proposed token | Value | Use |
| --- | --- | --- |
| `--radius-control` | `4px` | Buttons, inputs, selects, inline alerts, empty-state frames, icon tiles up to 40px (larger tiles take `--radius-surface`) |
| `--radius-surface` | `12px` | Cards, dialogs, menus, dropdown panels, page headers |
| `--radius-pill` | `999px` | Status badges, chips and the header's established pills |
| `--radius-round` | `50%` | Round header buttons, avatars and status dots |
| `--control-height` | `40px` (44px on touch) | Buttons, inputs and selects |

Today `--border-radius` is `8px` on buttons, inputs, cards and modals, with 6px on badges and the copy button and 12–16px on panels and tiles. Move each to the scale above when you touch it.

Do not use pills for every control. Reserve them for status, compact categories and established navigation treatments.

### Elevation

| Token | Value | Status | Use |
| --- | --- | --- | --- |
| `--shadow-soft` | `0 1px 3px rgba(0, 0, 0, 0.5)` | current | Cards at rest |
| `--shadow-hover` | `0 4px 6px rgba(0, 0, 0, 0.5)` | current | Home cards on hover |
| `--shadow-menu` | `0 12px 32px #0008` | proposed | Menus and dropdown panels |
| `--shadow-dialog` | `0 24px 80px #0009` | proposed | Dialogs, over a `#080810c9` backdrop |

Elevation comes from fill and border first; shadows are black and soft.

### Motion

Short color and border changes take `--transition-speed` (150ms); the rules are in [Responsive behavior and motion](#responsive-behavior-and-motion).

Brand moments keep their motion on the home page and in the header only: the overshoot curve `cubic-bezier(0.34, 1.56, 0.64, 1)` on the mascot's hover tilt, icon tiles and cards rising in; the wordmark and hero gradient shine; the home cards' 4px lift. They already stop under reduced motion.

### Focus

Show keyboard focus as a 2px solid `--focus-ring` outline with a 2px offset (inset 3px inside tab bars, as the header does today). Preserve the browser focus outline; a custom ring may supplement it but never replace it with something fainter. Today's shared ring (`0 0 0 0.2rem` of 25% purple) is 1.3:1 and is a [known gap](#known-gaps-in-todays-ui).

## Components

### Buttons

**Standard**

| Variant | Appearance | Example |
| --- | --- | --- |
| Primary | Deep purple fill, white text | Create board |
| Secondary | Dark surface, visible neutral border, light text | Preview |
| Ghost | Transparent surface, readable light or teal text | Cancel |
| Destructive | Red-tinted surface and border, pale red text | Disconnect |
| Icon action | Same hierarchy as text buttons; accessible name | Copy command |

| State | Required behavior |
| --- | --- |
| Default | Label and hit area remain clear against the parent surface |
| Hover | Change background or border without moving surrounding content |
| Pressed | Darken the fill; keep the label readable |
| Keyboard focus | Preserve the browser focus outline; a custom ring may supplement it |
| Loading | Keep the button width stable, show a progress label and prevent duplicate submission |
| Disabled | Use the native disabled state and explain any non-obvious prerequisite nearby |

Use a link for navigation and a button for an action. Use sentence case and a leading 16–18px icon only when it helps recognition. An icon-only control needs an accessible label such as “Copy install command.”

| Part | Value |
| --- | --- |
| Size | `--control-height`, 8px × 14px padding, `--radius-control`, 1px border, 14px Manrope 600 |
| Primary | `--action-primary-bg` fill and border, `--action-primary-fg` text; hover `--action-primary-hover`; pressed `--action-primary-active` |
| Secondary | `--color-bg-surface-hover` fill, `--control-border` border, `--color-text`; hover fill `#303040`, border `--color-text-muted` |
| Ghost | Transparent, `--color-text-muted`; hover `--color-bg-surface-hover` fill and `--color-text` |
| Destructive | `#2a171e` fill, `--feedback-error-fg` text, `#a45261` border; hover `#46212e` |
| Disabled | 45% opacity, `cursor: not-allowed` |
| Icon only | Square at `--control-height`, 15px icon |
| Labels | Verb first, sentence case: "Create key", "Send message", "Deny connection" |

**In the code today**

| Today | Look today | Becomes | Files |
| --- | --- | --- | --- |
| `btn btn-primary` | `--color-primary` → `--color-primary-dark` gradient, 8px | Primary | `viberails.css` (Buttons) over Bootstrap 5.3.3 |
| `btn-terminal-connect` | Flat `#8b5cf6`, white text (4.2:1), lifts 1px | Primary | `vibe-theme.css` |
| `rb-button-primary`, `rc-primary`, class-less sharing buttons, Reviews and shared-card buttons | Page-local mint, plum or green fills | Primary | `vibe-runbooks.css`, `vibe-recipes.css`, `session-sharing.css`, `review-requests.css`, `card-sharing.css` |
| `btn btn-secondary`, `vibe-board-button`, `keys-button`, `rb-button`, `rc-button` | Dark fills, assorted borders | Secondary | `viberails.css`, `vibe-boards.css`, `vibe-keys.css`, `vibe-runbooks.css`, `vibe-recipes.css` |
| `btn btn-outline-secondary`, `push-nudge-dismiss`, panel text buttons | Transparent, muted | Ghost | `viberails.css`, `notifications.css` |
| `btn btn-outline-primary` (billing, annual) | Violet outline | Secondary (the target has no outline primary) | `viberails.css` |
| `btn-terminal-disconnect`, `vibe-confirm-danger`, `keys-button-danger`, `rb-button-danger`, `rc-danger` | Red tints of several strengths | Destructive | `vibe-theme.css`, page stylesheets |
| `btn-copy-compact`, `api-key-dialog-close`, `vibe-board-button` with only an icon | 6px squares, assorted tints | Icon only | `viberails.css`, `vibe-api-keys.css`, `vibe-boards.css` |
| `btn-sm` | Bootstrap small | Small desktop action (32px) | Bootstrap |

**When you change it:** use the target look and drop the gradient. Set `border-color` in every state: Bootstrap's own hover, focus and disabled borders (`#0a58ca`, `#0d6efd`) still show through today. Replace page-local button sets with the shared variants.

Use **Create + item name** for creating an item, consistently in entry buttons, empty states and dialog titles/actions ("Create agent", "Create script", "Create board"). Do not alternate with "New" or "Add" for that operation. Reserve **Add** for attaching an existing item to a collection, and **Import** for bringing in an existing file.

**Refresh** is a secondary action, including icon-only refresh controls: show the dark surface and a visible 1px `--control-border` border at rest, with the secondary hover, focus and disabled states. Do not use the borderless ghost variant for Refresh.

### Icon buttons and header pills

**Standard (codified):** the header keeps its established shapes.

| Control | Shape and color | Where today |
| --- | --- | --- |
| Account settings, notifications bell | 40px circle (`--radius-round`; 42px today, 44px on touch), `--color-bg-surface-hover` fill, `--color-border` ring, 21px stroke icon in `--color-text`; hover, open or current page: `#303040` fill, `--color-accent` ring and icon | `.nav-settings-link`, `.vibe-notification-bell` |
| Notification count | Pill on the bell's top-right edge, `--color-accent` fill, `--color-bg-base` text, hidden at zero | `.vibe-notification-badge` |
| Sign in | Pill, `--color-accent` text on a 10% teal fill with a 35% teal border, `log-in` icon, "Sign In" over "or Register" | `.nav-login-btn` |
| Profile and logout | Profile pill with avatar, name and email; Logout pill in `--color-text-muted`, red on hover | `.nav-user-profile`, `.nav-logout-btn` |
| Tokens saved chip | Pill, teal tint, `--color-milestone` icon, compact figure ("1.28M") and "Tokens Saved"; the exact total in `title` and `aria-label` | `.nav-personal-savings` |

Icon buttons inside page content follow the Buttons standard (4px squares). After copying, swap the icon for a check and show the success tone for 1.6 seconds instead of a toast.

**When you change it:** replace the legacy fills (`#242431`, `#393149`), the cyan tints and the `#facc15` icon as listed in [Legacy colors](#legacy-colors-to-replace).

### Dropdowns and action menus

**Standard**

Use a native `<select>` for choosing one value from a short, stable list, such as priority or operating system. Keep the selected value visible, provide a persistent label, and preserve keyboard selection behavior.

Use a button-triggered action menu for commands such as “Rename board,” “Duplicate board” and “Archive board.” Commands are not selectable form values. Give the trigger `aria-expanded` and `aria-controls`, close on Escape, and return focus to the trigger. In a dialog, that Escape closes only the menu, never the dialog under it. If using ARIA menu roles, implement their arrow-key behavior; otherwise use a simple popover with ordinary buttons.

Keep menu surfaces opaque. Align panels to the trigger, flip them near viewport edges and allow labels to wrap. A panel taller than the window scrolls inside itself, by wheel, touch and keyboard, and keeps its place while the page behind it scrolls or the window is resized. Separate destructive commands and name the affected object before confirmation. Avoid nested menus for ordinary tasks.

| Part | Value |
| --- | --- |
| Select | A text field (see [Fields](#fields-and-validation)) with a visible arrow; `color-scheme: dark` so the open list is dark |
| Menu panel | `--color-bg-surface-hover` fill, `--control-border` border, `--radius-surface`, `--shadow-menu`, 5px padding, 6px below the trigger |
| Menu item | Full-width button, 40px tall (44px on touch), 5px radius, 15px icon; hover `#343447` |
| Destructive item | `--feedback-error-fg`, separated by a `--color-border` line |

The notifications panel is the app's popover pattern: header (title and a Refresh text button), a status sentence in `role="status"`, up to five rows (a teal mono kicker such as "BOARD INVITATION", the object's name, one sentence of what happened), then "View all invitations". It closes on Escape, an outside click or focus leaving it.

**In the code today**

| Today | Becomes | Files |
| --- | --- | --- |
| `select.form-select` (API key expiry, device link) | Select. Its Bootstrap chevron is 1.7:1 today | `viberails.css` (Forms) over Bootstrap |
| `select.vibe-board-input` (board filters and card details) | Select | `vibe-boards.css` |
| Unclassed selects in Runbooks, Recipes and terminal settings | Select | Page stylesheets |
| `.vibe-notification-panel` (`legacy` palette, 16px corners) | Menu panel | `notifications.css`, `_Notifications.cshtml`, `notifications.js` |
| `<details>` disclosures (board settings, advanced card fields, key revocation) | Disclosure (see [Dialogs](#dialogs)) | `vibe-boards.css`, `vibe-keys.css` |

No screen uses Bootstrap dropdowns, and `bootstrap.bundle.min.js` loads without any of its components in use.

### Fields and validation

**Standard**

- Put a persistent label above every field. Placeholder text may show an example but cannot replace the label.
- Put help text below the field and associate it with `aria-describedby`.
- On invalid input, use `aria-invalid="true"`, a visible boundary and a specific error such as “Enter a board name.”
- Preserve the user's input after validation. Explain how to recover instead of reporting only “Invalid.”
- Validate on submit or after a field has been used; do not announce an error on every keystroke.
- Use `<textarea>` for multiline descriptions and a native search input for filtering lists.
- State required or optional status in text. Do not rely on a red border or an asterisk alone.

Compact discussion forms put the optional question first, followed by a labelled agent
picker and a full-width **Start discussion** action at the bottom. Use a section heading
for the task and keep blank-question guidance below the textarea.

In the desktop card editor, keep this discussion section compact: 8px between related
controls, a two-row question field, and one short optional-question hint. Place the
**Needs your attention** and **Blocked** switches below discussion, separated from
it and from each other by quiet horizontal rules. These switches are draft fields;
the nearby guidance states that **Save** applies them. Keep the sidebar's top inset
compact. The rail's order is the card's fields, **Linked cards**, discussion, the two
switches, then the remaining sections: a card's links are part of what the card is, so they
sit with its fields, not below the launch controls.

Rail sections that explain a feature say it in one or two short sentences and leave the
rest to the moment it matters. **Request review** opens with one sentence on what a request
is, puts the reviewer and session limits in their fields' own hints, and keeps the full
account of what leaves the computer for the confirmation that **Send…** shows.

Board cards and AI Agent definitions share the desktop card-editor shell and controls:
wide main content, narrow settings sidebar, a divider, one shared scroller and a separate
persistent footer. Main content is the name/title, directly editable prompt/description,
existing attachment controls, then Comments (Board) or Run history (definitions).
Agent prompts, Board card descriptions and comments use one native editable field.
Nothing renders beneath the text: no live preview, rendered copy or thumbnail strip.
Inside the native prompt field, file (`@`), card/session (`!`), commit (`#`) and
`{{...}}` variable references use purple text, a subtle purple fill and an inset
outline. Keep the exact source text and the field's font metrics so typing, caret
placement, selection and Undo remain native. Decoration is non-interactive and
hidden from assistive technology; code examples remain plain. Use ordinary native
text during IME composition and in forced-color mode.
Attached files, images included, appear only in the Attachments section. A row shows
a thumbnail when the image data is already in the page, including a pending upload
before Save. Saved files open in the existing attachment viewer. Never fetch arbitrary
image URLs.
Typed caret suggestions provide file, card, session and variable references; no
Preview/Write/Edit mode switch is needed. Choosing a card inserts that card directly as
`!PERMANENT-ID`, never a session GUID or an internal row ID. Use the immutable readable
key so display-ID changes do not break the reference. Exact card-ID searches may also
show explicitly labelled session choices after the card. Hosted text fields preserve
these readable references unchanged; the hosted editor has no typed picker.
Agent prompts and Board card descriptions offer the supported `{{...}}` variables from a
**Variables** button in the field's toolbar (see [Card description tools](#card-description-tools)),
not from a strip of buttons under the input. Choosing a variable inserts it at the cursor
(replacing any selection), closes the panel and returns focus to the prompt. Rows are 32px
tall on desktop and 44px on touch.
On a hosted board, owners can set the assignee and launch options before creation or save changes
on an existing card. Beside the description, **Rewrite with ChatGPT** opens a modal with a plain-text
preview, optional revision instructions and **Try again**. The owner can use the draft as the
description, attach it as Markdown, or select both. **Apply draft** stages those choices in the
editor until **Create card** or **Save changes**. Closing the preview keeps the original text.

Agents reuse the Board provider and launch-options controls. Actions use their
script/check fields. Automatic runs name the execution project. Mobile stacks these same
slots without moving Save into the scroller.

In the desktop Board's **Linked cards** section, **Find a card** waits for a nonblank
search before showing candidates. An empty field shows a short search hint. After a
successful link, clear the search and results and return focus to the field; preserve
the query after a failed link so it can be retried.

The desktop top bar links to the Context workspace. Use native triangle disclosures
for App, Project, Board and Card context and each card type, ordered broadest first.
Only the first disclosure opens by default. Identify the current repository and use
a labelled board picker for the Board and card levels. Place one primary **Save context**
action below the editor; it saves changed levels with their own revision checks and
preserves drafts if a save fails.

The desktop Board always offers offline English spelling suggestions for titles,
descriptions and comments in browsers and the VS Code webview. There is no settings switch.
Keep native text fields, selection, undo and
reference autocomplete. A non-interactive overlay marks misspellings with a wavy
`--color-danger` underline without changing text color or field geometry. Click a
marked word, right-click it, or press Alt+Down at the word to open suggestions.
A click leaves the cursor in the word, so it can still be edited by hand: typing, or moving
the cursor out of the word, closes the suggestions. Right-click and Alt+Down move focus into
them. Place suggestions below the word, or above it when there is more room there, and never
over it. List a swapped-letter or missing-apostrophe fix first (`od` offers `do`).
Use the ordinary opaque action-popover surface and keyboard-focusable buttons for
replacements, **Ignore word** (this session), and **Add to dictionary** (this browser
profile). Escape returns focus to the field. There is no **Check spelling** button and
no row reserved for one (VIBE-409): Alt+Down in the field checks it and opens the issue at
the cursor, or the first one, and the field advertises that shortcut to assistive
technology (`aria-keyshortcuts`). Touch users tap a marked word.
Skip code, URLs, email addresses and file/card references. Spelling never blocks saving
and never sends draft text to a service; explain dictionary-load or storage failures
in a status line under the field, which takes no space while it is empty, and allow retry
with Alt+Down.

Base-LLM option editors place a **Make Default For LLM** `btn-link` action with a
padlock icon below YOLO. It saves model, speed, effort, start mode and YOLO for that
LLM on this computer. Selecting that LLM fills its saved defaults; saved card or
manager choices (including an all-default/YOLO-off choice) and edits made while
defaults load take precedence.

| Part | Value |
| --- | --- |
| Field | `--control-height`, 9px × 11px padding, `--color-bg-base` fill, `--control-border` border, `--radius-control`, 16px text |
| Focus | `--focus-ring` outline |
| Invalid | `--feedback-error-fg` border and a 12px error line below with `role="alert"` |
| Label | 14px Manrope 600 in `--color-text`, sentence case, "(optional)" or "(required)" in `--color-text-muted` |
| Help | 12–14px `--color-text-muted`, one sentence ("So we can get back to you.") |
| Placeholder | Examples only: "e.g. Work laptop CLI" |

**In the code today**

| Today | Notes | Files |
| --- | --- | --- |
| `label.form-label` + `.form-control` + `p.form-text` | Base fill, `--color-border` (1.5:1), 8px; disabled at 60% | `viberails.css` (Forms, Form Helper Text, Disabled Form Controls) |
| `.contact-panel` fields | Larger padding, 16px panel corners | `contact.css` |
| `.vibe-board-input` + `span.vibe-card-label` | 4% white fill, legacy teal border; uppercase tracked labels | `vibe-boards.css` |
| `rb-field`, `rc-field`, `.share-manage input`, `pin-digit` | Page-local | Page stylesheets |

Errors appear today as `text-danger` lines or summaries with `role="alert"`; there is no invalid border state, and `_ValidationScriptsPartial` is never rendered.

**When you change it:** use the field spec, sentence-case labels and the invalid state above.

### Checkboxes, radio buttons and switches

**Standard**

Use checkboxes for independent selections, radio buttons for one choice within a group and switches for an immediate on/off preference. Use real native inputs. Make the complete label clickable, and group related choices with `<fieldset>` and `<legend>`.

Label the preference itself, such as “Email notifications,” rather than using “Enable” without context. A checked indicator, selected dot or switch position must accompany color. If the preference needs an explicit save, make that requirement clear.

| Control | Value |
| --- | --- |
| Checkbox | Native, 17px, `accent-color: var(--color-accent)` |
| Radio | Native, 17px, `accent-color: var(--color-primary)` |
| Switch | `input[type=checkbox][role=switch]`, 42 × 24px pill, off `#303040` with a `--control-border` edge, on `--color-accent` with a `--color-bg-base` knob |
| Row | Label left, control right, at least 44px tall |
| Status line | Beside a switch that acts at once: a 9px dot and a sentence ("On — notifications enabled", "Blocked in your browser settings") |

Keep the 18px switch knob vertically centered in both states; its checked-state translation must preserve that centering.

**In the code today**

| Today | Becomes | Files |
| --- | --- | --- |
| `.form-check` lists with a bold name and a muted description (API key capabilities) | Checkbox list in a fieldset | `viberails.css`, `vibe-api-keys.css` |
| `label.vibe-card-toggle` ("Needs your attention", "Blocked") | Checkbox on hosted boards; draft switches below discussion in the desktop editor | `vibe-boards.css`, desktop `style.css` |
| `label.vibe-switch` + `.notif-status` (push notifications) | Switch with status line | `viberails.css` (Toggle switch, Notifications card) |
| Radio cards in the share-access dialog (built in script) | Radio | `share-access.css`, `share-access.js` |
| `.form-switch` | Unused; do not adopt | `viberails.css` |

### Cards

**Standard**

Cards group a meaningful object or task. Use a quiet border, one heading and a small set of actions. Let the content determine height; avoid equal-height layouts that create large empty areas. Give action buttons separate targets rather than nesting buttons in a clickable card.

Board task tiles put the assignee (including **Unassigned**) and **Start work** / **Go to agent** / **Go to manager** on one row: the assignee chip flush left, the action flush right, vertically centred on each other, with at least 8px between them. That row never wraps or stacks, at any lane width, so the two controls sit at the same height in every card. When a lane is too narrow for both, the assignee's name ellipsizes (its tooltip keeps the full name); the action label is never clipped. A manager label, when present, sits on its own line above that row. The desktop app uses a compact lane minimum of `max(288px, 18rem)` to reduce horizontal scrolling and grow with text scaling; controls must stay inside the card.

A desktop app that works on a Board card leaves a monitor icon on the tile for the life of the card. While the app is active, the icon’s accessible name says which app is working. Afterward it says which app worked on the card. The live border follows current activity. Show the app’s display name in the assignee chip when the card has no saved launch assignment.

| Part | Value |
| --- | --- |
| Card | `--color-bg-surface` (`--portal-surface` on signed-in pages), `--color-border`, `--radius-surface`, 16–24px padding |
| Heading | Component heading (Sora 600, 18px) |
| Meta | 12px `--color-text-muted`; references such as "VIBE-42" in mono teal |
| Hover | Fill or border change only on task screens; the home page may lift cards 4px |

**In the code today**

| Today | Notes | Files |
| --- | --- | --- |
| `.card` + `.card-body` (Account, Billing) | 8px, faint top sheen, `--shadow-soft` | `viberails.css` (Cards) |
| `.menu-card.border-0` (home features) | No border; lifts, sweeps and tilts its icon box on hover | `viberails.css` (Menu Cards, Feature Icon Box) |
| `.install-card` (home install row) | See [Brand and marketing](#brand-and-marketing) | `viberails.css` (Compact Install Cards) |
| Row cards: `vibe-terminal-item`, `vibe-board-list-row`, `vibe-session-item`, `keys-card`, `api-key-card` | Assorted radii and page palettes | `vibe-theme.css`, `vibe-boards.css`, `vibe-keys.css`, `vibe-api-keys.css` |

### Navigation

**Standard**

Use tabs for views of the same context, such as “Overview,” “Activity” and “Settings.” Pair selected styling with `aria-selected`, the corresponding tab panel and appropriate keyboard behavior. Use navigation links with `aria-current="page"` when selecting a different page. Do not use tab roles for ordinary navigation links.

**Header (codified):** `nav.navbar` sticky at the top: the mascot (36px, 32px on phones) and the wordmark centred; signed out, the Sign in pill on the right; signed in, the profile pill on the left and the savings chip, bell and settings on the right. Below 576px the wordmark hides and the sign-in pill shows its icon only. Rendered by `_Layout.cshtml`.

**Section bar (codified):** `nav.app-subnav` under the header, `--subnav-bg`, `--color-border` bottom line, centred links that scroll sideways when crowded. Links (`.app-subnav-link`) are at least 44px tall, use the Section tab style and `--color-text-muted`; hover turns them `--color-text` with a teal underline; the current page is `--color-accent`, bold, with a 2px teal underline and `aria-current="page"`. Signed-in and signed-out links lead with an icon. The signed-in Home link opens `/home` because `/` sends signed-in accounts to Boards. The public bar pairs bold icons with Install, Works with, Tokens saved, Features, Contact Us and Enterprises. Use a clear 20px sign-in icon and 20px copy and confirmation icons on install commands. On phones the bar scrolls sideways and the current link starts in view.

**In-page tabs:** sentence case, Manrope 600, 44px tall, a 2px teal underline on the selected tab (the examples' Component categories). Today only Runbooks' Write and Preview use tab roles; Runbooks and Recipes filters are segmented buttons with `aria-pressed`.

There are no breadcrumbs; screens use back links such as "All boards".

### Page header

**Standard (codified):** every signed-in page opens with one page header: an icon tile, the page's name, one sentence of what you can do there, and page-wide actions on the right.

| Part | Value |
| --- | --- |
| Band | `--portal-surface` with a faint teal-to-violet wash, `--color-border`, `--radius-surface`, 12px × 16px padding |
| Icon tile | 40px, `--radius-control`, 10% teal fill, `--color-accent` icon |
| Title | The Page title style (Sora 600, 32px / 1.2), `--color-text` ("Active Terminals", "API Keys"); today 1.4rem at 700 |
| Subtitle | 0.9rem `--color-text-muted`, sentence case ("Connect to your running VibeRails terminal sessions") |
| Actions | Secondary or ghost buttons; below 576px they wrap under the title |

Today: `.vibe-page-header`, `.vibe-header-icon`, `.vibe-header-title`, `.vibe-header-subtitle`, `.vibe-header-actions` in `vibe-theme.css`, on eleven pages, with 8px corners and a legacy teal border.

### Status and feedback

**Standard**

| Component | Convention |
| --- | --- |
| Status badge | Short label such as “Connected,” “In progress” or “Needs attention”; include a symbol when useful |
| Inline alert | Persistent, actionable information beside the affected content |
| Toast | Brief confirmation of a completed action; keep critical recovery information persistent |
| Loading state | Preserve layout, explain the active task and avoid fabricated progress percentages |
| Empty state | Name what is missing and provide the next useful action |
| Dialog | One clear task, concise title, explicit actions and a close control |

Use `role="status"` or a polite live region for confirmations; reserve `role="alert"` for errors needing immediate attention. Avoid repeatedly announcing counters or animation frames.

| Part | Value |
| --- | --- |
| Badge | Pill, 3px × 9px, 11px Manrope, a [status tone](#status-tones), optional 12px icon or 7px dot |
| Inline alert | `--radius-control`, 12px padding, 13px text, 18px leading icon, a tone's text, fill and border |
| Toast | `--color-bg-surface-hover`, `--control-border`, 3px left edge in `--color-accent`, one sentence and an optional Undo |
| Nudge | Bottom-right card: a teal icon tile, a bold question, one line of context, a ghost "Not now" and a small primary action |
| Milestone notice | Bottom-right card with a lime glow: `sparkles` icon and "MILESTONE" in `--color-milestone`, a Sora headline with the number in lime, a teal "See the counter" link, a ghost close button |

**Badges in the app**

| Domain | Labels and tones |
| --- | --- |
| Board card type | `task`, `feature`, `chore`, `research-spike`: Neutral; `bug`: Danger |
| Board card priority | `critical`: Danger; `high`: Warning; `medium`: Active; `low`: Neutral |
| Story points | "5 pt": Neutral |
| Card panel | "Agent running": Success with a pulsing dot; "Deleted": Danger; "Read-only": Neutral with an eye icon and an explanatory `title` |
| Agent on a terminal or board | "claude", "codex": Active |
| Terminal connection | "Connected": Success; "Connecting...": Warning; "Disconnected": Neutral; failures: Danger |
| API keys | "Active": Success; "Legacy": Warning; "Revoked" and other states: Neutral; capability chips: Neutral |
| Signing keys | "Active", "Valid": Success; "Invalid": Danger; "Revoked": Neutral |
| Push status | Dot plus sentence: on Success, working Accent (pulsing), off Neutral, blocked Danger, unsupported Warning |
| Account (desktop top bar) | "Signed in": Success with a dot; "Personal account": Neutral; "Managed": Active with a building icon |
| Plan (desktop) | "Pro": Active, beside a hosted feature the account's plan does not include; hidden otherwise |

**In the code today**

| Today | Becomes | Files |
| --- | --- | --- |
| `vibe-board-badge` (`type-*`, `priority-*`, `is-points`), `vibe-card-chip` (`-live`, `-danger`, `vibe-board-read-only`) | Badges as mapped above | `vibe-boards.css`, `board.js` |
| `badge badge-cli`, `badge-context-local`, `badge-context-global` | Badges (`badge-context-global` text is 4.2:1 today) | `viberails.css` (Badges) |
| `vibe-status-pill` + `vibe-status-indicator` (Consolas) | Badge with a dot | `vibe-theme.css` (Connection Status Pill) |
| `api-key-status-*`, `api-key-capability`, `keys-status-*` | Badges | `vibe-api-keys.css`, `vibe-keys.css` |
| Bootstrap `alert-success`, `-info`, `-warning`, `-secondary` (light fills) | Inline alerts in the matching tone | Contact, Billing, Signing Keys, Link views |
| `vibe-board-alert`, `vibe-terminal-connection-message`, `rb-notice`, `rc-notice` | Inline alerts (Danger or Neutral) | `vibe-boards.css`, `vibe-portal.css`, page stylesheets |
| `.push-nudge` | Nudge | `viberails.css` (Push nudge) |
| `.ts-toast` (gold today) | Milestone notice in lime | `viberails.css` (Milestone notice), `token-milestone.js` |

**When you change it:** never put a heading or paragraph inside a stock Bootstrap alert; the global `p` color makes it unreadable (see [Known gaps](#known-gaps-in-todays-ui)).

### Empty states

**Standard:** a 1px dashed `--control-border` frame with `--radius-control`, centred: a 26px muted icon, a Sora title naming what is missing ("No API Keys", "Your next idea starts here"), one sentence saying how to fill it, and the primary action when it can be done on this page ("Create board").

Today: `.vibe-empty-state` with an `i.empty-state-mark` or `img.vibe-empty-state-icon` and an `h4` in `vibe-theme.css` (signed-in pages add the portal fill and border in `vibe-portal.css`); page variants `keys-empty`, `rc-empty`, `vibe-card-log-empty`.

### Dialogs

**Standard:** prefer native `<dialog>` for modal tasks. Focus an appropriate control when opened, contain keyboard focus, support Escape and return focus to the opener. Destructive confirmations should identify the object and consequence, with the safe action easy to choose.

| Part | Value |
| --- | --- |
| Dialog | `--color-bg-surface`, `--control-border`, `--radius-surface`, 24px padding, up to 420px wide (600px for long forms such as Create an API key), `--shadow-dialog` over a `#080810c9` backdrop |
| Title | Sora 600, 21px; a question for confirmations ("Sign out?", "Delete this sample card?") |
| Body | One or two sentences in `--color-text-muted` naming the object and what happens |
| Actions | Right-aligned: the safe action first ("Cancel", "Keep card"), then the action named for what it does ("Sign out", "Delete sample card"), destructive when it ends or removes something |
| Disclosure | `<details>` with a `--color-border` top line, 13px summary, muted body |

**In the code today**

| Today | Becomes | Files |
| --- | --- | --- |
| `dialog.vibe-confirm-dialog` via `window.vibeRails.confirm` or `form[data-confirm-*]` | Confirmation dialog (keeps its API) | `confirmation.js`, `vibe-theme.css` |
| `dialog.api-key-dialog` (Create an API key) | Form dialog (600px) | `vibe-api-keys.css` |
| `rb-dialog`, `rc-dialog`, `share-dialog`, `share-access-dialog`, `vibe-sharing-dialog`, `vibe-board-artifact-dialog`, `home-image-dialog` | Dialog | Page stylesheets |
| Board session and agent replay (`vibe-board-artifact-dialog.vibe-board-replay-dialog`) | Full-viewport reader: 2rem inset up to 1800px wide, one-line header carrying the title, status note and Close, no inner scrolling; the replayer's own header is one row | `vibe-boards.css`, `session-replay/style.css` |
| Board card drawer (`aside.vibe-card-panel[role=dialog]`), terminal PIN and composer overlays | Keep their layouts; apply the dialog surface, focus and Escape rules | `vibe-boards.css`, `viberails.css`, `vibe-theme.css` |

Bootstrap modals and offcanvas are not used.

The desktop sign-in and upgrade prompt for Vibe Rails Pro features follows this standard; see [Desktop Pro upgrade prompt](#desktop-pro-upgrade-prompt).

### Brand and marketing

These patterns belong to the public home page and the header. Task screens do not use them.

| Pattern | Rule |
| --- | --- |
| Mascot | The green llama (`wwwroot/assets/img/logo.png`, 256px; `logo.svg` for larger sizes). Full color; never recolor or outline it. The one exception is the one-colour mascot glyph, only where a single colour is required (see [Iconography](#iconography)). On holidays a seasonal version from `wwwroot/assets/img/seasonal/` takes its place wherever the page draws it (headers, lockups and other marks on the page), by the viewer's local date; favicons, app and notification icons, page metadata and Board avatars keep the normal llama. `wwwroot/assets/img/LOGOS.md` lists the files, the dates and how to choose. Its greens are not interface colors |
| Wordmark | "Vibe Rails" in the Wordmark style, 0.75rem right of the mascot |
| Awesomeness homepage | By default, show the green llama in orbit against a navy sky with mint highlights. Keep the savings meter, original wording, commands, media and section order. Use decorative pixel art on the install cards, both llamas around Works with your stack, coins, feature illustrations and postcards. Stars stay fixed in position and size, brightening independently. Stop decorative motion for reduced motion preferences. Keep the 44px Turn off Awesomeness control at the left of the header. Remember the choice in this browser and offer Turn on Awesomeness in the ordinary view. |
| Christmas homepage | Only the explicit `?christmas=true` preview loads the winter scenery and seasonal switch. The space homepage uses the normal green logo year-round. Other pages keep their independent seasonal logo schedule. |
| Hero | `h1` "Vibe Rails" at the Marketing hero size in `--brand-gradient` with its shine; the Hero lead below; a Kicker introducing the install cards; soft violet and teal glows behind |
| Section opener | An Eyebrow ("Works with your stack") above a Section heading |
| Install card | Three cards share the row (`col-lg-4 col-md-6`): Windows, Linux and Mac. Each has a header (platform mark and name) and the command in the Command style on a recessed well (16px top and bottom, 18px left, and the copy button width plus 20px on the right so the text never runs under it) with a copy icon button. The Windows card adds a small Ghost link (`btn btn-link btn-sm`, 13px with a 12px floor on phones, `--color-accent`, 16px download icon) that opens the latest GitHub release; its label starts flush with the command text. Platform marks are tinted: Windows `#59b3f0`, Linux `#ee7339`, Apple `#f5f5f7`. There is no GitHub card; the repository link lives in `llms.txt` and the JSON-LD `sameAs` |
| Feature card | Icon tile, centred component heading, description, a teal-ticked list, and a bold closing line |
| Partner tiles | Provider logos in their own colors in "Works with your stack" |
| Token savings | The hero chip and meter count tokens saved with tabular figures and digit separators; milestones switch to the lime milestone tone |

### Responsive behavior and motion

Start with a single column. Add columns only when controls and labels fit naturally. At narrow widths, stack form groups and wrap action rows; avoid horizontal page scrolling. Test at 320px, 375px, 768px and 1024px, including enlarged text and long labels.

Hosted boards keep at least 24rem of lane height. When wrapped controls, enlarged text or a short viewport leave less room, the page scrolls vertically instead of compressing the card list. Lanes retain their own card scrolling and horizontal lane navigation. Card attachments offer owners a labelled image picker and Upload image action, format/size guidance, an inline error and a polite upload status. Shared members only read attachments.

Desktop Board Markdown attachments open in the existing nested reader, showing formatted
**Preview** by default and a **Source** toggle beside it. Use ordinary labelled buttons with
`aria-pressed` in a named group; preserve Download, Escape, focus return and the card's unsaved
draft. Prose uses the body scale, headings the display font and code the monospace font.
Tables and code scroll within the reader, including on narrow screens. Raw HTML stays literal,
images show an inert text placeholder, and only explicit HTTP(S) links open a new tab without
referrer or opener access. Keep long-file truncation visible and preserve the original download.

The session replayer (`session-replay/style.css`) puts the code and events panel beside the terminal only when its frame is wider than 1200px. From 721px to 1200px the panel sits under a full-width terminal, with its file or event view and its list side by side (VIBE-148). When the frame is too short for both (a 320px terminal and a 280px panel), the player scrolls vertically instead of squeezing either panel. At 720px and below the readable screen replaces xterm and the player scrolls. The replayer's breakpoints respond to its iframe width, not the window width.

Keep menus and dialogs inside the viewport. Do not hide essential actions behind hover. Maintain 16px editable-field text on small screens and adequate touch targets. Preserve visible focus when sticky navigation or overlays are present.

Use the existing 150ms transition duration for short color and border changes. Avoid decorative movement in task-heavy screens, and remove nonessential transitions and animation for `prefers-reduced-motion: reduce`.

### Accessible example

The markup below illustrates semantics. The proposed classes describe a future shared component layer; they are not existing application classes.

```html
<label for="board-priority">Priority</label>
<select id="board-priority" name="priority" aria-describedby="priority-help">
  <option>Normal</option>
  <option>High</option>
  <option>Low</option>
</select>
<p id="priority-help">Choose the priority for this board.</p>
<button type="submit" class="vr-action vr-action-primary">Create board</button>
```

## Voice and copy

- Speak plainly, developer to developer. The hero says what the product is in one sentence: "A developer and enterprise friendly framework that keeps vibe coding from going off the rails."
- “Rails” is primarily a nod to guardrails for AI coding. Keep the existing slogan. Avoid railway imagery, metaphors and jokes, including trains, tracks and stations. Use the green llama for visual storytelling. Past illustrations do not set a precedent.
- Write the product as two words, Vibe Rails, as the header, page titles and hero do. Some app copy runs it together ("VibeRails"); use two words in new copy.
- Buttons are verb first and sentence case. Page and empty-state titles may use Title Case ("Active Terminals", "No API Keys").
- Help, status and error text are full sentences that say what to do next: "Notifications are unavailable. Try Refresh.", "This board has no lanes yet. Add lanes in the desktop app."
- Address the reader as "you"; the team is "we" ("We'll reply to the email address you provided.").
- No emoji. Text glyphs are rare: ↗ on "Send message", ⏎ on the terminal composer's Send.
- Show token counts in full with separators and tabular figures; only the header chip abbreviates ("1.28M"), with the exact total in its tooltip.

## Iconography

- New and updated UI uses [Lucide](https://lucide.dev/) icons: 24-grid strokes with `stroke="currentColor"`, 2px wide (1.8px in the header), 15–18px beside text, `aria-hidden="true"`. In Razor views, inline the SVG as the header already does rather than adding a script. The examples load Lucide from a CDN.
- Existing screens use Font Awesome 6.5.1 Free (`fas`, `fa-solid`, `far`), loaded on every page by `_Layout.cshtml`. Keep it until a screen is updated, and do not mix the two libraries within one component.
- Brand marks (Windows, Ubuntu, Apple) come from Font Awesome Brands; Lucide has none. Partner and provider logos are image files in `wwwroot/assets/img`.
- The one-colour mascot glyph (`wwwroot/assets/img/icons/viberails-alpaca*.svg`, 24 grid) replaces the full-colour llama only where a single colour is required: icon-sized slots (24px or smaller) among other icons, product icons such as the VS Code extension's Activity Bar and Open Dashboard button, and one-colour surfaces. Wherever the mascot stands for the brand (header, lockup, hero) it stays full colour. `viberails-alpaca.svg` uses `currentColor`: inline it, or use it as a CSS mask, so it takes the text colour. In an `<img>` it renders black, so use a fixed-colour file there: `-green` (`#1B4A2B`) on white or cream, `-white` on dark or coloured surfaces, and `-on-light` (`#424242`) or `-on-dark` (`#C5C5C5`) for neutral UI chrome. The face is a cut-out that shows the surface behind it. Do not recolour parts of the glyph, add a second colour, stretch it or outline it; when colour is wanted, use the full-colour llama. Decorative uses take `alt=""` or `aria-hidden="true"`. `viberails-alpaca-play.svg`, the alpaca's silhouette with a play triangle for a face, is the VS Code Activity Bar icon; use it only for launching or running something.
- Provider tiles show one mark at a time: the provider artwork after it loads, or the contextual SVG fallback while loading, for unknown providers, or after an image failure. `provider-icons.js` sets the SVG's `hidden` attribute explicitly; `vibe-theme.css` supplies its hidden display rule.
- Icon-only controls carry an accessible name; decorative icons are hidden from assistive technology.

## Accessibility

### Adoption checks

Before adopting a component, verify keyboard operation, focus visibility, contrast in every active state, error recovery, reduced motion and narrow-screen wrapping. Aim for at least [4.5:1 ordinary text contrast and 3:1 large text contrast](https://www.w3.org/WAI/WCAG22/Understanding/contrast-minimum.html), and [3:1 for essential visual control boundaries or state indicators](https://www.w3.org/WAI/WCAG22/Understanding/non-text-contrast.html). Disabled controls are exempt from those contrast thresholds but must remain understandable in context.

Reuse existing Bootstrap primitives and consolidate shared rules deliberately. Apply the system incrementally to customer-facing features; this guideline does not change routes, authentication, data access or application behavior.

### Known gaps in today's UI

Fix these where you touch them; never copy them.

| Gap | Where | Fix |
| --- | --- | --- |
| A paragraph inside a stock Bootstrap alert renders near-white on pale green (about 1.2:1), because the global `p { color }` wins | Contact page, message sent | Use an inline alert in the Success tone |
| Hovered and focused `btn-primary` take Bootstrap's blue border (`#0a58ca`), disabled ones `#0d6efd` | Every primary button | Set `border-color` in every state |
| White on flat `#8b5cf6` is 4.23:1 | `btn-terminal-connect`, the copy button on hover | `--action-primary-bg` |
| `--color-secondary` text is 4.2:1 on the canvas | `badge-context-global` | Neutral tone |
| Control borders in `--color-border` are 1.5:1; the `.form-select` chevron is 1.7:1 | Shared fields and selects | `--control-border`, a visible arrow |
| The shared focus ring alone is 1.3:1 | `site.css` | `--focus-ring` outline |
| Disabled `.form-select` falls back to Bootstrap's light fill | Shared selects | Dark disabled style |

## Implementation map

### Shared component implementation (VIBE-117)

The migration implements the proposed tokens and component appearances in this
document. The older “In the code today” inventories describe the pre-migration
audit; use the shared layer below for the current implementation.

`wwwroot/css/vibe-components.css` implements the standards above for both Bootstrap
and the existing page component class names. It loads after page styles in every
shell. Page styles own layout; this shared layer owns control, feedback and surface
appearance. Existing class names remain valid hooks for scripts. The standalone
sharing and board-link shells use the same tokens and locally hosted fonts.

The following supporting tokens name values already specified above: `--action-secondary-hover`
(`#303040`), `--menu-item-hover` (`#343447`), `--action-danger-bg` (`#2a171e`),
`--action-danger-hover` (`#46212e`), `--dialog-backdrop` (`#080810c9`),
`--disabled-opacity` (`.45`), and `--control-height-small` (`32px`). Status borders use
`--tone-success-border` (`#2d6155`) and `--tone-danger-border` (`#a45261`);
tones without a specified border use their fill for badges and `--control-border`
for essential boundaries. Type sizes are `--text-page` (`32px`), `--text-section`
(`24px`), `--text-component` (`18px`), `--text-body` (`16px`), `--text-control`
(`14px`), `--text-support` (`13px`) and `--text-badge` (`11px`).

The old `--border-radius` is a compatibility alias for `--radius-surface`; controls
use `--radius-control` explicitly. Page-local color aliases resolve to shared tokens.
Terminal output and syntax highlighting retain their content-specific palettes.

| Concern | Where |
| --- | --- |
| Tokens | `:root` in [`viberails.css`](VibeRails-Front/wwwroot/css/viberails.css#L6); `--portal-surface*` on `body.portal-page` in `vibe-portal.css` |
| Load order on every page | `bootstrap.min.css` (5.3.3), Font Awesome 6.5.1, `viberails.css`, `site.css`, `vibe-theme.css`, `notifications.css`; `vibe-portal.css` on signed-in pages except Home ([`_Layout.cshtml`](VibeRails-Front/Views/Shared/_Layout.cshtml#L32)) |
| Page stylesheets | Loaded through `@section Head`: `vibe-boards.css`, `vibe-api-keys.css`, `vibe-keys.css`, `vibe-runbooks.css`, `vibe-recipes.css`, `session-sharing.css`, `card-sharing.css`, `share-access.css`, `review-requests.css`, `contact.css`, `home-media.css` and others in `wwwroot/css` |
| Header and section bar | `_Layout.cshtml`, `_Notifications.cshtml`, `Components/PersonalTokenSavings` |
| Shared scripts | `confirmation.js` (confirm dialog), `notifications.js`, `token-milestone.js`, `push-notifications.js` |
| Other shells | `_LinkLayout.cshtml` (device link), shared card and shared session pages: same tokens, own stylesheets |

Defined but unused, so do not build on them: Bootstrap `.table` and modal overrides, `.form-switch`, breadcrumb styles, `.terminal-mock`, `.rails-divider`, `.btn-danger-outline`, `Views/Shared/_Layout.cshtml.css` (never linked) and the Tom Select files under `wwwroot/assets/tom-select`.

### Desktop implementation

The desktop SPA maps these standards to `VibeRails/wwwroot/style.css` and its existing
Bootstrap controls. `index.html` loads Manrope, Sora and JetBrains Mono. Shared buttons,
fields, labels, badges, alerts, dialog chrome and page headings use this system; the Board
also has scoped component styles in its view template. Keep the existing single top bar,
terminal workspaces, Board drawer and specialized editor layouts. The optional VS Code
host theme continues to supply colors and fonts through the same semantic tokens.
Terminal output, Monaco and provider marks keep their own rendering contracts.
Desktop notifications use the shared app palette, including the VS Code host theme when enabled;
there is no separate notification appearance preference. Feature-specific legacy controls migrate
as those views are updated.

The desktop Quality page places its **Code quality** heading, scan status and actions
above the repository map and report. The scan guide opens directly below that header;
the scan-options menu opens downward over the report.

Quality's **Open details** opens a wide modal reader: read-only Monaco in the main
pane, saved findings and remediation actions in a right sidebar. Selecting a finding
reveals its source line; label current source separately from captured scan excerpts.
Offer the shared agent picker with **Open fix terminal** and **Ignore file** beside
the findings. A successful terminal launch closes the reader. Keep errors recoverable,
support Escape and focus return, and stack the panes on narrow screens with scrolling
inside the modal. Saved Board evidence retains its captured excerpts and does not
offer actions against a potentially different checkout.

The desktop top bar is compact: 44px tall, a 36px mascot, 8px side gutters and gaps,
and sentence-case navigation with 8px horizontal link padding. Desktop links are 36px
tall; touch/narrow layouts retain 44px targets. Hide labels at the existing compact
breakpoints and allow the center links to scroll when crowded. The terminal workspace
uses the same bar height and mascot size. From 1501px wide the bar keeps its height
while the links grow: 0.9rem text, 1.05rem icons, 12px horizontal link padding, 8px
between links and 12px side gutters.

Desktop aliases for values specified above (these add no new visual choices):

| Token | Value | Use |
| --- | --- | --- |
| `--action-secondary-hover` | `#303040` | Secondary hover fill |
| `--action-danger-bg` | `#2a171e` | Destructive action fill |
| `--action-danger-hover` | `#46212e` | Destructive hover fill |
| `--tone-danger-border` | `#a45261` | Destructive action and alert edge |
| `--tone-success-border` | `#2d6155` | Success alert edge |
| `--dialog-backdrop` | `#080810c9` | Modal overlay |
| `--menu-item-hover` | `#343447` | Menu item hover; under the VS Code theme, a 10% text tint over the menu fill |

The desktop footer (`.app-footer`) is hidden on every view. Put persistent status in the top bar, not the footer.

#### Opening a project and reading code

VibeStudio uses the shared dashboard and Quick actions. On first launch, show **Setup** in
App settings. Keep **Open a project** easy to reach. In that dialog, offer **Create project**
and **Clone from GitHub** alongside recent projects and folder selection. Show the destination,
ask for a new folder name and explain errors inline. Opening a project in VibeStudio gives it
its own window. The current project stays open.

Only VibeStudio adds a left activity bar below the shared top bar. Use outline icons for
**Explorer**, **Source control** and **History**, with accessible names and tooltips. Mark the
open tool with a contrasting edge and a pressed state. Select it again to collapse its panel.
Use flat dark surfaces, fine dividers and the shared accent and focus colors. Keep **Open a
project** available when the panel is collapsed. Leave the shared top navigation unchanged.

The sidebar stays beside the current dashboard as users switch views. Show the project name,
compact file tree, changes or recent commits. Use the existing file icons, show paths as text,
label change types in words and distinguish an empty list from a failed request. Open files
and diffs in a closable read-only Monaco preview beside the panel. Preserve the dashboard
underneath and restore focus on close. Keep the list and source independently scrollable.
On narrow screens, let users switch between the list and preview without squeezing the
dashboard. Browsers and VS Code omit the entire desktop sidebar and its file preview.

#### Desktop lane run picker

Lane settings open with **Newly created cards land here**, above Name: the shared
`card-editor-switch` with its label on the left, framed with its help sentence in
one base-surface box (`--color-border`, `--radius-control`) so the label and switch
read as one setting at any dialog width. It is a draft field; **Save lane** (or
**Create lane**) applies it, as the help sentence says.

Lane Agents and Actions run in the displayed top-to-bottom order. Each waits for
the previous process to finish, then continues regardless of its result. Show
numbered rows with Up, Down and Remove controls; Remove has a decorative trash-can icon. Do not offer a continuation-result
selector. Under each row's name, a 13px muted line gives its kind and what it runs:
an agent's saved description (else "Starts Codex with its saved prompt"), a script's
path and interpreter, or a check's scope. Keep process outcomes and review results
visible in run activity.

Each run order row has a **Card types** disclosure with a checkbox for each Board card type.
All types start selected, including on existing rows. Changes save immediately and apply when
cards next enter the lane. Clearing every checkbox keeps the step in place and pauses its
automatic runs in that lane.

A Code quality scan's row also carries a labelled **Minimum passing grade** select
under that line: None (findings are feedback only), A, B or C. It is the control
people look for on the row, so do not make them remove the scan and add it again.
A change saves at once, like Up, Down and Remove; the status line says what the
scan now does, and focus stays on the select. The form that adds a new scan uses
the same label and options. Each option leads with its value so a narrow closed
select still shows the grade. A check with pinned commits is edited in AI Agents
and shows no select.

The lane settings panel lists no card runs. A run belongs to the card it ran
for, so it is shown and managed in that card's **Automations** rail (VIBE-372).
Under **This lane**, each current lane step is a row with its name, one status
pill and its actions: **Skip** (**Stop and skip** while it runs) and, once its
run has ended without a pass, **Retry**. Under **Runs** are the card's own runs.
A row shows the report or the run's error only when it says more than the pill,
clamped behind **Show more**. Keep an expanded report expanded during refreshes,
and make a control usable again when its request is refused. Do not add a
lane-wide run list back.

The lane settings **Add to this lane** picker shows a decorative icon beside each
agent, script or check, including the selected value. Reuse the provider artwork
and filters for agents, the existing code icon for scripts, and the VibeRails
brand mark for Rules and Code quality checks (both saved and new). Keep the empty
prompt text-only. Use 18px marks with an 8px gap and allow long menu labels to wrap.
Retain the shared searchable select's keyboard, viewport and disposal behavior.

Say what each choice does (VIBE-337). Every menu option adds a second, 13px muted
line, at most two lines in the menu: an agent's saved description (else "Starts
Codex with its saved prompt"), a script's path and interpreter, or what a check
does. The selected value stays one line. Name the built-in checks for what they do:
**Rules check** (this repository's `vc.rules.md` rules; the description mentions
the older "VCA check" name) and **Code quality scan**. Never offer the same check
twice: leave out the saved check that a built-in entry reuses for its scope and
grade, so choosing the built-in entry adds it. A saved check that a built-in entry
cannot make, such as one pinned to a commit or range, keeps its own entry. After a
choice, a **What this does** line with the full text appears below the picker; a
check adds a teal link to the Rules or Quality page, then its **Check scope** field
and help. A full-width **Save** button follows with a decorative floppy-disk icon and no helper paragraph.
It saves the selected entry to the lane; nothing runs until a card enters it.

The run order saves on every change: **Save**, **Remove** and the
Up/Down moves each save at once. There is no **Save lane settings** button and no
unsaved state to discard. A 13px muted status sentence below the run order
confirms each save; a failed save keeps the last saved order and shows the error
there with **Reload latest**. After Add, the picker resets and keeps focus with
its menu closed, so it never looks as if a second entry is being added. The full
lane dialog's **Save lane** covers only the name, colour and default destination.

Below the picker, **Create Agent** is a bordered secondary button with a decorative robot icon. It opens AI Agents through guarded navigation.

A compact `btn-link` **Manage list** sits on the **Add to this lane** label row. It
toggles (`aria-expanded`, `aria-controls`) an inline panel inside lane settings,
not a separate dialog, which would close the anchored lane panel. The panel lists
every entry the picker can offer, built-in checks included, grouped as Agents,
Scripts and Checks. Each row has the icon, name, muted line and a
`card-editor-switch` labelled for showing that entry. Switches save at once as this
user's preference on this computer, with inline saving and failure text; a failed
save restores the switch. Hiding only removes an entry from this picker: it stays
enabled, stays on lanes that already run it, and is unaffected in Quick actions and
AI Agents. Hidden entries are not searchable. **Done** closes the panel and returns
focus to **Manage list**. When every remaining entry is hidden, an empty state
replaces the picker and offers **Show hidden entries**, which opens the panel.

#### Desktop Quick actions

The top-bar play button opens a compact **Quick actions** popover for Agents, Quick
Launches and signed library scripts. Saved Actions (script, Rules check and Code quality
scan definitions) are omitted from this menu, the VS Code Launch view and their shared
customization dialog. They remain available in AI Agents and Board pickers. Each launch row
matches its AI Agents catalog entry: the same provider logo or fallback icon
and name. Show a muted saved description when present; otherwise omit the preset's
provider label when its logo already identifies it. Keep a text label for unknown
providers with fallback icons.
Reuse the catalog's provider assets, filters and existing Font Awesome fallback
icons, including `code` for Scripts, without adding a colored tile behind logos.
Keep a separate secondary **Run** button matching the catalog's dark fill, border,
text color and play icon. Icons are
decorative; shared presentation logic keeps the catalog and dropdown aligned.

Agent and Quick Launch rows keep that compact row and add a small teal **Add message**
`btn-link` under the name and subtitle, aligned with them, with a chevron that turns
down while open (no rotation under reduced motion). It toggles a labelled
**User message (optional)** textarea (three rows, vertical resize). When expanded,
let the name use the space beside the logo, span the message field across the full
row below it, and place the same **Run** button at the bottom right, after the input
in keyboard order. Use 16px editable text and 8px between the label and field; omit
the helper paragraph below the field. Enter runs; Shift+Enter adds a new line.
Opening the menu focuses the first Run; opening the box focuses the textarea.
Collapsing returns Run beside the name, keeps the text and the link then reads **Edit message**; Run
sends whatever the box holds. Each opening starts collapsed and empty, and blank
input launches normally unless the saved prompt requires a user message (below).
In the VS Code Launch view, the play icon and a row click use the same launch flow.
Agent and Quick Launch rows add an inline **Run with
message…** (`comment` icon, left of play; also in the row's context menu) that asks
for the same optional message: Enter accepts a blank value, Escape cancels. Messages
fill `{{user_message}}` in the saved prompt, or append when it has no such token.
For manual saved-Agent launches, `{{user_message}}` requires a nonblank answer.
Reuse a message already supplied; otherwise open the shared prompt-values dialog
with a labelled **User message** multiline field (8,000 characters maximum), alongside
any custom template fields. Show the answer in the resolved-message preview. Cancel
or Escape starts nothing. Apply this before both native-terminal and in-app launches,
including the VS Code bridge. Keep the answer separate from the saved template so
placeholder-like text in the answer stays literal. Unattended runs do not open dialogs.
Library scripts keep their existing launch controls.

Signed scripts from the script library follow the saved launches in the same list, with
the same row: the `code` icon, the script's display name and a muted "{runtime} script"
subtitle (adding the file name when the display name differs). Scripts that are unsigned
or changed since signing are omitted here. The AI Agents catalog lists every library
script in its Scripts section after the script Actions; there a signed row offers **Run**,
and an unsigned or changed row states that in the Warning tone and offers a secondary
**Sign** in Run's place. **Remove** takes the destructive variant and leaves the file on
disk; **Delete** is reserved for saved definitions, in the catalog row and in the
definition editor's footer alike (never "Retire").

Use the Menu panel surface, 16px padding and 8px gaps. Rows use the base surface,
a quiet border and 12px padding. Keep Run visible beside long names, including on
narrow screens. After a separator, stack **Manage quick actions…** and
**Manage AI Agents** as full-width secondary buttons with an 8px gap. Use the
shared dark fill, visible neutral border, light text and hover/focus states.
Keep labels left-aligned, with a decorative gear on the right of **Manage quick
actions…** and the existing right arrow on **Manage AI Agents**, using the menu's
Font Awesome icons.
Add **Manage quick actions…** in that footer and in the VS Code Launch view. Both
open the same dialog: native show/hide switches for this project's saved Agents,
Quick Launches and signed library scripts. Changes save immediately and
apply to both Play menus on this computer. Keep hidden items in the dialog so they
can be restored; hiding a shortcut never disables its definition or changes Board
pickers. Explain saving and failures inline, keep the switch's previous value after
a failed save, and return focus to the opener when the dialog closes.
The trigger references the popover with `aria-controls` and `aria-haspopup="dialog"`;
ordinary buttons support Tab, and Escape closes it and returns focus to the trigger.
Saved Agents and Quick Launches open a native OS terminal from the catalog, Quick
actions, VS Code, Quality/Rules fixes, schedules and Git events. These launches keep
the current page open. The terminal picker opens and focuses an ordinary in-app
terminal tab with the usual controls, outside the robot menu, without opening the
definition editor. These interactive sessions stay open while idle. Board-launched
agents, including card runs, lane agents and managers, retain their in-app presentation;
Board Automation terminals stay in the robot menu.
Run on a library script opens its private, minimizable script terminal on the current page.
Show launch progress and failures explicitly; queued work must not be reported as
already running. Script and check execution keeps its existing presentation.

#### Top bar account

Settings are two pages. **App settings** (General, LLMs, Context, Setup and AI board manager)
opens from the gear button at the right end of the top bar, which stays visible signed in and
signed out. It is a 32px circle (30px in terminal focus) with the account chip's fill, ring and
hover, a 16px Lucide `settings` icon and the accessible name "App settings", and it carries
`aria-current="page"` on App settings. **Account settings** (the viberails.ai account, remote
access password, API key and signing keys) opens from **Account settings** in the account
dropdown. Each page's header links to the other, which is how a signed-out user reaches Account
settings. Launch context is the Context tab of App settings, not a section-bar link.

Signed in, the desktop top bar shows the viberails.ai account as a chip beside Exit, with a popover (VB-0U0SI-331). Signed out, the existing **Sign in / Sign up** accent pill stays the only account control, with no popup, toast or repeated reminder.

| Part | Value |
| --- | --- |
| Chip | 32px pill (30px in terminal focus), `--color-bg-surface-hover` fill, `--color-border` ring, 13px Manrope 600; hover and open: `--action-secondary-hover` fill and `--color-accent` ring. The chevron turns over while open, without motion under reduced motion |
| Avatar | 24px round (40px in the popover), Active tone, the email's first character in Sora 600. A key without an email shows a muted Lucide `key-round` on `--color-bg-surface` inside a `--control-border` ring |
| Label | The email, ending in an ellipsis past 14rem (9rem below 1500px); hidden below 1120px, leaving the avatar. A key without an email reads "API key" |
| Managed marker | A `--color-border` divider, then Lucide `building-2` and the organization name in `--tone-active-fg`; the icon alone below 1500px |
| Popover | The Menu panel standard, 320px wide, right-aligned to the chip and 6px below the top bar; below 576px it spans the window under the bar with 8px side gutters |
| Popover header | The avatar, the email (breaks anywhere), then badges: "Signed in" with "Personal account" or "Managed". The Neutral badge takes a `--color-border` edge because its fill matches the panel |
| Organization block | `--color-bg-surface`, `--color-border`, `--radius-control`, a 32px Active icon tile, the organization name and "Your organization manages sign-in for this account. Some settings may be set by your administrator." |
| Key row | "API key" and the visible end of the settings mask (`••••abcd`) in `--font-mono`, between `--color-border` lines |
| Actions | Menu items: **Account settings**, **Manage account on viberails.ai** (a link to `https://viberails.ai/Account`) and **Switch account**. A key without an email shows "Sign in to show which account this computer uses." and **Sign in to viberails.ai** in `--color-accent` instead of the last two. A managed account disables **Switch account** and explains below it: "Your administrator controls which account this computer uses." |

The popover is a simple popover of ordinary buttons (`role="dialog"`, `aria-label="viberails.ai account"`), not an ARIA menu. The chip carries `aria-haspopup`, `aria-expanded` and `aria-controls`; opening focuses the first action, Tab moves through the rest, and Escape or an outside click closes it, with Escape returning focus to the chip. The chip's accessible name states the account and any organization ("Account menu. Signed in as rob@example.com, managed by Contoso"). Email and organization names are set as text, never markup. The component uses inline Lucide icons only.

The managed state is a placeholder: nothing supplies an organization yet. The Account card in Account settings follows it ("Logged in {email}, managed by {organization}", **Switch account** disabled). Implemented by `VibeRails/wwwroot/js/modules/account-nav.js`, the `data-account-menu-host` markup in `index.html` and the `.app-account*` rules in `style.css`; the data contract is in `VibeRails/wwwroot/AGENTS.md`.

#### Desktop terminal themes and cursor

Terminal settings (the gear above the terminal) has a **Theme** and a **Cursor** section. They
restyle the terminal itself, at once, in every open tab; the app around it keeps its own colors.
Each section's header names the current choice in a pill, so it reads while closed.

**Theme** is one group of native radios drawn as cards, two to a row: **Default** first, then the
Vibe Rails themes, then a **Classics** disclosure, closed unless a classic is the current choice.
Vibe Rails themes run from the neutrals around the color wheel to the light ones, so themes that
look alike sit side by side. A card is the theme: its background, its name in the text color, a
prompt with the theme's cursor, and a ribbon of its six accents. The chosen card has the accent
border and a check. Arrow keys walk the themes and restyle the terminal as they go. A light theme
shows one line: a CLI has colors of its own, and `/theme` in it changes them. While the panel is
closed, nothing in it takes the focus.

A Vibe Rails theme is named after the llama's home in the Andes (Altiplano, Cochineal) or the color
itself (Aurora, Ember). Never give one a railway name. A new one meets every line below;
`terminal-themes.test.mjs` measures it.

| Against the background, unless noted | Contrast |
| --- | --- |
| Text | 10:1 |
| Dim text (half strength, as Codex writes most of its interface) | 4.4:1 dark, 3.2:1 light |
| Muted text (ANSI bright black), and each accent in both strengths | 4.5:1 |
| Claude Code's own fixed colors, on a dark theme | 4.5:1 |
| Selection; text on the selection | 1.5:1; 7:1 |
| Selected text on the Canvas renderer, which paints the highlight over it | 3.5:1 |
| Cursor; the letter under a block cursor | 4.5:1; 4.5:1 |
| Red and green | Distinct with protanopia and deuteranopia |

Classics keep the colors their names promise, except where those hide the selection, the cursor or
muted text.

**Cursor** has a preview line in the theme's colors, then **Shape** (Block, Bar, Underline) and
**Color**: match the theme, six presets, or a custom color. A color too close to the background is
moved toward black or white until it reaches 3:1. The program in the terminal still decides whether
the cursor shows, where it is and, when it asks, its shape; one line says so. Offer no blinking, no
hidden cursor and no separate style for an unfocused terminal: settings like those fought the
programs in the terminal before.

#### Desktop Pro upgrade prompt

Remote Boards, remote terminals, session sharing and card sharing are Vibe Rails Pro features; everything local stays free. When a signed-out or Free account activates one of them, or the hosted server refuses the action for the plan, one shared dialog replaces the action. It opens only from a user action, never from polling or a status read. Locked controls stay visible and enabled, so the feature stays discoverable.

| State | Title | Actions |
| --- | --- | --- |
| Signed out | "Sign in to use remote Boards" | **Not now**, then primary **Sign in** (the existing sign-in dialog, which also creates accounts) |
| Free | "Remote Boards need Vibe Rails Pro" | **Not now**, then primary **Upgrade to Pro** |
| Inactive subscription | "Your Vibe Rails Pro subscription is inactive" | **Not now**, then primary **Manage billing** |
| The Board's owner pays | "This Board's owner needs Vibe Rails Pro" | **Close** only; the body says "You do not need to upgrade." |

Follow the [Dialogs](#dialogs) standard at 420px: a muted body of two sentences naming the feature and what the primary action does, then a supporting line that every state repeats: "Everything local stays free, and nothing was deleted." **Upgrade to Pro** and **Manage billing** are links styled as primary buttons that open the Billing page in the browser. The link names the feature (`?feature=remote-boards`) and carries no board, session, sharing link or key. After that click a secondary **Check again** appears between the safe and primary actions. It reads the plan again, reports "Checking your plan…" and any failure in a polite status line, and on success closes the dialog with the toast "Remote Boards are ready to use." A return from the browser or anything in a URL is never treated as proof of payment.

A locked control carries a **Pro** badge in the Active tone (`.badge.pro-badge`) after its label or inside its button. The badge is hidden while the feature is available or the plan is unknown. A paused Board sync states its reason inline with a small secondary **Upgrade** button for the account that pays, and no action when the Board's owner pays.

Implemented by `VibeRails/wwwroot/js/modules/pro-upgrade.js` on `app.showModal`, with `.pro-badge` and `.pro-upgrade-dialog` in `style.css`; the data contract is in `VibeRails/wwwroot/AGENTS.md`.

On viberails.ai the same prompt is an inline alert in the Neutral tone, not a dialog: the Billing page shows it when a paid page sends a Free account there (`/Billing?feature=remote-boards`), ending in a link back to the feature once Pro is active, and a one-sentence notice with an **Upgrade to Pro** link sits above the Boards list and on the two sharing pages. Implemented in `VibeRails-Front/Views/Billing/Index.cshtml` and the Boards and sharing views.

## Decisions made while merging

The approved choices and standards were kept as written. Where the target was silent, these choices filled the gap; change any of them here.

1. One radius scale: 4px for controls and small tiles, 12px for every surface (cards, dialogs, menus, the notifications panel, page headers), pills for status, round for header buttons and avatars.
2. The header keeps its round icon buttons and pills as established navigation treatments; icon buttons inside content are 4px squares.
3. New UI uses Lucide shapes, inlined as SVG; Font Awesome stays for existing screens and brand marks.
4. Cyan tints fold into teal, and the savings chip icon uses the milestone lime.
5. The notification count becomes a teal pill with dark text.
6. The global section bar keeps short uppercase labels; in-page tabs and field labels use sentence case.
7. Every app badge maps to one status tone (see [Badges in the app](#status-and-feedback)): high priority and legacy keys are orange, medium priority and agents are violet.
8. Stock Bootstrap alerts become dark inline alerts in the matching tone.
9. This file's sizes win over the examples' smaller demo sizes.
10. `DESIGN_SYSTEM.html` is now a plain HTML page that LLMs and people can read directly. The Codex viewer plumbing (host messaging, tooltip helper and the tweak-panel hook) is gone; the approved values live in its `:root` token block, which mirrors [Tokens](#tokens).

## References

- [Vibe Rails public website](https://viberails.ai/) — public brand and installation experience.
- [DESIGN_SYSTEM.html](DESIGN_SYSTEM.html) — interactive examples and the full token reference.
- [Shared tokens and base styling](VibeRails-Front/wwwroot/css/viberails.css#L6) — existing colors, fonts and geometry.
- [Shared button styling](VibeRails-Front/wwwroot/css/viberails.css#L982) and [form styling](VibeRails-Front/wwwroot/css/viberails.css#L1339) — current component baseline.
- [Shared layout](VibeRails-Front/Views/Shared/_Layout.cshtml#L32) — font and stylesheet loading.
- [Terminal and page styling](VibeRails-Front/wwwroot/css/vibe-theme.css) — existing page header, empty state, status pill and confirm dialog treatments.
- [Notifications](VibeRails-Front/wwwroot/css/notifications.css) — the popover pattern.
- [Board styling](VibeRails-Front/wwwroot/css/vibe-boards.css) — board inputs, badges and chips.
- [WCAG 2.2](https://www.w3.org/TR/WCAG22/) — accessibility criteria for contrast, keyboard access, labels, focus and target size.
