# VibeRails logos

The logos live in this folder: the normal logo next to this file, the seasonal ones in `seasonal/` and the one-colour icons in `icons/`. Every repo carries the same files:

- vibe-rails: `VibeRails/wwwroot/assets/img/`
- VibeRails-Front: `VibeRails-Front/wwwroot/assets/img/`

## Normal logo

| File | What it is |
| --- | --- |
| `logo.svg` | The full-colour alpaca, vector. Use it for large sizes. |
| `logo.png` | 256 × 256 PNG of `logo.svg`. The header mascot and most pages use this one. |
| `logo.ico` | Favicon, 16 to 256 px. VibeRails-Front also serves a copy as `wwwroot/favicon.ico`, for pages and responses without an icon link. |
| `vs-logo.png` | Same image as `logo.png`. The VS Code Marketplace icon is a copy of it (`vscode-viberails/media/vs-logo.png` in vibe-rails). |

The Windows installer's icon is built from the same artwork, kept in vibe-rails as `docs/brand/viberails-mark.*`.

## One-colour icons

For small icon slots where only one colour works. The design system (DESIGN_SYSTEM.md, Iconography) says when to use them.

| File | What it is |
| --- | --- |
| `icons/viberails-alpaca.svg` | The alpaca in the surrounding text colour (`currentColor`). Inline it or use it as a CSS mask. |
| `icons/viberails-alpaca-green.svg`, `-white.svg`, `-on-light.svg`, `-on-dark.svg` | The same alpaca in a fixed colour, for `<img>` tags. |
| `icons/viberails-alpaca-play.svg` | The alpaca's silhouette with a play triangle for a face, in `currentColor`. It is the VS Code Activity Bar icon; use it only for launching or running something. |

The VS Code extension keeps its own copies in `vscode-viberails/media/`: `viberails-activitybar.svg` (the play icon) and `viberails-light.svg` / `viberails-dark.svg` (the alpaca on the Open Dashboard button).

## Seasonal logos

Use the **normal logo by default**. Show a seasonal logo during the date ranges below. Both the first and last days are included.

| From | Through | Logo | Files |
| --- | --- | --- | --- |
| January 1 | January 31 | New Year’s Eve | `seasonal/logo-new-year-<year>.svg` and `.png` (so far: `logo-new-year-2027`) |
| February 1 | February 14 | Valentine’s Day | `seasonal/logo-valentines.svg` and `.png` |
| March 1 | March 17 | St. Patrick’s Day | `seasonal/logo-st-patricks.svg` and `.png` |
| June 1 | July 4 | Independence Day | `seasonal/logo-independence-day.svg` and `.png` |
| October 1 | October 31 | Halloween | `seasonal/logo-halloween.svg` and `.png` |
| November 1 | November 30 | Thanksgiving | `seasonal/logo-thanksgiving.svg` and `.png` |
| December 1 | December 31 | Christmas | `seasonal/logo-christmas.svg` and `.png` |

### Choosing the logo for a date

1. Find the date's month and day in the table. The ranges never overlap, so at most one row matches.
2. If no row matches, use the normal logo. These stretches always do: February 15 to the end of February, March 18 to May 31, and July 5 to September 30.
3. If a row matches, use that row's logo, except in January.
4. **January is optional.** The New Year's logo has the year written on it, so each year gets its own file, and `logo-new-year-2027` is only for January 2027. In January, use `logo-new-year-<that year>` if it exists. If it doesn't, use the normal logo. Never fall back to an earlier year's file.

| Date | Logo |
| --- | --- |
| 25 December 2026 | Christmas |
| 15 January 2027 | New Year’s 2027 |
| 15 January 2028, with no 2028 file | Normal |
| 14 February 2027 | Valentine’s Day |
| 15 February 2027 | Normal |
| 17 March 2027 | St. Patrick’s Day |
| 4 July 2027 | Independence Day |
| 5 July 2027 | Normal |

### Swapping in a seasonal logo

- A seasonal file replaces the normal file of the same type: `seasonal/logo-christmas.svg` for `logo.svg`, `seasonal/logo-christmas.png` for `logo.png`. The canvas, the alpaca and its position are identical, so nothing around the logo has to move.
- Keep the normal logo's alt text.
- Only the full-colour logo has seasonal versions. The favicons, the VS Code Marketplace icon, the installer icon and the one-colour icons stay the same all year.

### Making a new one

- Each seasonal logo is `logo.svg` with one costume group added as the last element of the file. The alpaca itself is not changed.
- Keep the costume inside the logo's canvas (`viewBox="109 82.6 292.9 292.9"`), outline it in the logo's dark green `#1B4A2B` the way the alpaca is outlined (an 18-unit stroke under the fill), and check that it still reads at 36 px, the header size.
- Export the PNG at 256 × 256 with a transparent background, put both files in `seasonal/`, and add them to every repo listed at the top.
- For another year's New Year's logo, start from `seasonal/logo-new-year-2027.svg`, redraw the year on the ribbon, and save it as `logo-new-year-<year>.svg` and `.png`.
