# Upstream sync (OrbitMPGH/Maki)

Fōkurōru is based on Maki v0.31.1. Upstream is triaged commit by commit, never merged wholesale.

## 2026-12-07

- Upstream checked through `upstream/main` (v0.39.0, last commit 2026-12-03). Merge base `667248fc5` (2026-10-04).
- 1,708 commits since the base: 139 already ported, 60 clean, 908 soft (only locale, docs or package files conflict), 601 hard.
- Merged on branch `upstream-sync-2026-12-07`: 12 clean fixes, builds, all tests pass.

### Merged
- f88c9a5a7 feat(api): try failing sources last
- 5b73256c2 fix(ui): space the measure alerts below the Sources header
- 4d2d589b8 fix(logging): do not warn about slow WebSocket and SignalR connections
- 21d9a14aa fix(logging): escape control characters in logged values
- a76e09bc4 fix(settings): segmented fields sit under their label
- a0c885682 fix(downloads): read a torrent file's group from its name when the title has none
- f7822e2b9 perf(recommendations): tick the artifact and embedder unload every minute
- 1384df106 perf(runtime): turn TieredPGO off
- 647530201 fix(reader): keep margin lettering inside the border crop
- 7493cc372 fix(health): stop warning about optional connections with no URL
- fa453eeaf perf(reader): dispose the browser enhance engine 15 s after the reader closes
- d91e17228 fix(reader): cut cropped pages on a canvas before the browser upscaler

### Rejected
- `78bdcbc45` fix(downloads): browser navigation timeout as a network failure. Needs PuppeteerSharp, which the fork does not use.

### Clean on their own but did not apply in sequence (retry next time)
- 85ad3d073 fix(library): fit long file names into the recycle bin
- 62c015c0c fix(reader): retry a refused wake lock on later input
- 194c99ab2 fix(settings): stop Manage sources waiting on an unreachable Suwayomi
- f233bd39e fix(suwayomi): clear the stored password when auth mode is set to none
- 8ed96dd2d fix(suwayomi): stop handing Suwayomi's address to every user as a series URL
- 2a6d10e99 fix(library): recreate a bin folder the purge removed before a move retries
- 873727c61 fix(library): cap ClaimedAsync's name prefilter at sixteen names
- 993202392 fix(library): keep one unreadable bin file from failing the bin listing
- 38523e1cb fix(library): remove bin entries one statement at a time on delete, empty and purge
- 464435b36 fix(library): name the conversion pass start StartPassAsync
- ecbb6f53a fix(downloads): refuse a bencode string length that overflows
- 1aac64fa9 fix(reader): start every touch gesture with a fresh multi-touch flag
- 8718336e6 feat(reader): mark the page on screen with a thumb in the page bar
- 06e983acf fix(enhance): cut tiles with a 2D canvas instead of a cropped ImageBitmap
- cb6430d51 fix(recommendations): stop capping candidate tags at 12

### Not yet triaged
- The 908 soft commits. Most are small fixes whose only conflict is the locale catalogues; take them area by area (reader, library, settings), regenerate catalogues, build and test each batch.

### Backlog: incompatible improvements worth building into Fōkurōru
- **Offline PWA** (`feat(pwa)`, ~9 commits): save chapters to the device, offline reading, queued progress replay, push notifications. Large; overlaps the Android app and KOReader plugin.
- **Stored page conversion to WebP/AVIF** (`feat(library)`): already being ported by hand on `port/page-conversion`.
- **ComicInfo scan group and age rating, `{Chapter Group}` naming token** (`feat(comicinfo)`). Small to medium.
- **Security-change alerts to account owners** (`feat(auth)`). Medium; read `.claude/rules/auth*` first.
- **Resizable chapter table columns, chapter rows as a table of contents** (`feat(ui)`, `feat(series)`). Medium.
- **Phone layout for home and nav, cover-tinted continue cards, longer home rails** (`feat(ui)`, `feat(home)`). Medium; touches the fork's redesigned home.
- 34 hard reader fixes and 20 series fixes: review for anything the fork's reader still suffers from.
