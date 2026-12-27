# Upstream sync (OrbitMPGH/Maki)

Fōkurōru is based on Maki v0.31.1. Upstream is triaged commit by commit, never merged wholesale.

## 2026-12-27

- Upstream checked through `d046b604b` (v0.42.0, 2026-12-26). 308 new commits since `8f659278e`: 10 clean, 74 soft (nearly all upstream's own notes), 224 hard.
- Merged 10 on branch `upstream-sync-2026-12-27`, plus a dependency update.

### Merged
- 9c62df5ca docs(reco): correct what the pool key rounds seed weights to
- 9a9b4fe92 perf(discover): keep the score standings across a restart
- 4330ce340 perf(ui): keep a page transition from restyling every element
- 55b3b7f17 perf(discover): read scattered dump rows on several connections
- 84947237a perf(data): read alternative titles without a JSON document
- 35c2c3d11 perf(series): read other series' folders only when a file sits elsewhere
- 7485b4375 perf(search): look titles up while the query model runs
- 68de915bb i18n: show the number for Russian counts ending in 1
- 342845c6e fix(i18n): correct outdated and wrong server translations
- 50fdda6a4 perf(recommendations): find owned editions without reading every row

50fdda6a4 was resolved by hand: it keeps the fork's parallel row reads and adds upstream's lookup of related titles first. The lookup table is written when a MangaBaka dump is installed, so an existing dump is read the old way until the next one. The two translation commits keep the fork's wording where both sides changed it.

### Dependencies
`npm audit fix` in place of 459df215c, which conflicts: vite, es-toolkit, react-router and others, lock file only. `npm audit` reports 0 advisories (7 before, 1 critical in the vite dev server).

### Held back
- 58818b5c7 (Discover Weekly picks in the reader's own order): does not compile against the fork's Discover Weekly.
- 2abe3e26d, 811256e84, f79c4cc9d and the other soft commits: upstream's agent tests, notes and screenshots.
- cf7394b78, 7e5e8d8c9: translations for features the fork lacks.
- 978ea4050 (TypeScript 7): tooling only.

### Recommended hand ports
- Titles that differ only in where their words break match automatically ("15-fun Mae" and "15-funmae"): e781c1655, together with cc3f815e9 so the exact title still wins. Small.

### Ported by hand after the check (branch `port/source-moves`)
- ec79f231c: MangaWorld, Anime-Sama and Team-X follow their new sites. Checked on 2026-12-27 against the live sites: search, chapter lists and a page image from each.

### Ported by hand (branch `port/reader-conversion-fixes`)
- e322076cc, db873d6c1: a conversion pass leaves a file alone while someone reads it, and comes back to it once nobody has for ten minutes. Not taken: the parts for upstream's queue of new files and its memory hand-back, which the fork lacks. afda4b106 fixes that worker's sleep, so it is not needed.
- Fork only: the watermark scan no longer marks the files it reads as being read. It would have held them back from conversion.

### Checked and not needed
- 1e12ba662 (queued upscales lost on turning into the next chapter): comes from upstream's Whole chapter option, which the fork lacks. The fork's queue keeps the next chapter's pages.
- db27e75f8 (end screen asks for chapters already on disk): the fork counts switched-off chapters on disk in both totals, so the difference is right.
- cc3f815e9 (exact title loses to one spaced differently): the tie comes from e781c1655, which the fork lacks. Tested on 2026-12-27: the exact title wins in either order.
- 02740869a (moved-file search fails past 32,766 missing files): the fork has no moved-file search. The same limit is in `HealthScanService.RunAsync` (`retired.Contains`): it fails once more than 32,766 unlinked files disappear between two scans. `EF.Parameter` on that list, as upstream does, would fix it.

### Backlog: larger features
- Volume archives as downloads (a69800d3a, bd3a037e6, d68d0ef97, aa8d6df65). Large.
- Reading progress import from connected trackers (89c02cc1f, b20203115). Medium to large.
- Scheduled search for new sources (f503316b2, 5fb448281, 798e5f6bb). Medium to large.
- Madokami source with login (362eeae0c and follow-ups). Medium.
- Warning when the next chapter skips one (90f7e0cc6, deb7375e0). Medium.
- Joining chapters that sources list only in parts (de6ce9286 and follow-ups). Medium.
- Maki 2x Pro upscaling model (5e28d24c8, 72abf6a95). Medium.
- Faster pages and library list (the `perf(ui)`, `perf(library)`, `perf(series)` group, about 35 commits). Take one area at a time.
- New recommendation ranking (about 60 commits). Large, needs upstream's data files.

### Test notes
`SqliteFilesTests.An_abandoned_shm_is_deleted_and_the_rows_in_the_wal_survive` fails on macOS on `main` too. `UserSnapshotCacheTests.Disabled_user_is_rejected_on_the_next_request_after_the_admin_disables_it` failed once with every suite running at once, then passed alone and in a full rerun.

## 2026-12-23: feature ports (branch port/features)

Ported: MangaTaro, Voyce.me and Tapas sources; AniList reviews and Kitsu reactions; new sequel and spin-off alerts; adaptive scrolling; credit page hiding and release groups.

Fork limits of these ports:
- Adaptive scrolling is wired into the fork's screen step; upstream's debug panel is not included.
- Credit hiding drops whole pages only, not a banner fused into a page, and does not warm the next chapter ahead.
- Naming a release group never renames files.
- Sequel alerts do not skip shortlisted works (no shortlist here).

Discover Weekly is ported onto the fork's current engine, with a small screen of its own: no earlier-weeks browser, seen tracking or Home placement.

The recommendation engine library (`Maki.Metadata`, `Maki.Core/Recommendations`) is taken from upstream/main, keeping the fork's online MangaBaka provider, the "use local database" setting and `ContentRating.Lower`. The API services that rank and show picks are still the fork's.

Not ported: upstream's newer ranking logic in `RecommendationService`, `DiscoverService` and the rails (lanes, known-title demotion), and any settings switches for the new channels.

## 2026-12-23

- Upstream checked through `8f659278e` (v0.41.0, 2026-12-18). 622 new commits since v0.39.0: 27 clean, 42 soft, 550 hard, 3 already in.
- The 15 "did not apply" commits from 2026-12-07 are all in `main` already.
- Merged 18 on branch `upstream-sync-2026-12-23`.

### Merged
- 1eec2fa06 fix(housekeeping): keep page caches a requeued download is using
- 9d5bc0349 fix(auth): refuse events hub connections from another origin
- 255d940a6 fix(frontend): restore @emnapi/runtime entry in package-lock.json
- 6ed88004b test: run the repack lane test alone so other import tests cannot hold its lanes
- 4b26ec179 fix(discover): stop the hop glide showing a horizontal scrollbar
- 02e5d8257 fix(downloads): stop Deluge remembering "no labels" after a passing error
- 777f66028 fix(scrobble): prefer the manga over a light novel of the same title
- 6ade03547 fix(upgrades): treat a release with no size as over the auto-grab ceiling
- d3165fec9 fix(library): refuse a series rename onto a folder another series owns
- b6d998179 fix(import): cap how far an archive may expand when repacked
- de5c31cd6 fix(requests): cap a series request's note at 1000 characters
- 50513999f fix(metadata): check free disk space before downloading the MangaBaka dump
- 9672b6354 fix(shell): ignore palette keys while an IME is composing
- 62cf867bb fix(discover): don't reopen the preview reader on its own
- a39ca6429 fix(discover): finish an add even when the card closes before it answers
- 2c1058df6 fix(enhance): disable Save on the upscaling card while no model is ticked
- d24be6ae2 fix(requests): cap a request note at the server's 1,000 characters
- c23cbec2e perf(recommendations): drop the dump from page cache after the recommendable count and the embedding pass

The events hub now refuses other origins (9d5bc0349): a reverse proxy must pass the original `Host`.

### Watermark removal (ported by hand, branch `port/watermarks`)
From 6803ee77f, e1e8aecb0 and 2dd877232 plus the settings switch (b2036c765). Off by default; files on disk are never written. Not taken: scan progress on the card and Health page (d827cfed2, fd9318a6f), the later memory and speed work (needs upstream's NativeRaster), and the separate upscale cache key per watermark state (e1e8aecb0 UpscaleWorker part).

### Held back
- efc014f08 (turns adaptive scrolling on in saved reader prefs): rewrites user settings; upstream's matching default change (b31fa274f) does not apply.
- e92e22e2d (OPDS folded last page): its tests fail against the fork's progress policy.
- 59fdf4ca1 (tracker outage back-off): needs `TrackerBackOffException` and the sync-loop handling.
- 7a636808f (quieter bin logging): depends on recycle bin code the fork lacks. Cosmetic.
- 1e25b5928, f8f644c4c, 5945d3d96, 40e35969c, 7711a523e, 9af2d4867, e08e9b4ad (page conversion): conflict with the fork's hand port.

### Recommended hand ports
- Upgrade safety, originals can be lost: 4c1e76a80, 7f0ec1a53, ea9f896d0. Medium.
- SSO links by email only to a verified address: f3507a433. Small.
- API key and OPDS token minting needs this session's own sign-in: 2c9dccbd8, cd4a73400. Small to medium.
- Saving an empty tracker secret no longer deletes it: 500bfd599 (plus 19227877d, 63d2a2ba1). Small to medium.
- Torrent import and deleted-chapter edge cases: a4d061845, 2c01eca10. Small.
- Offline screen instead of sign-in while the server restarts (6116cc75b), refetch after reconnect (1534cd820), Discover grid crash on fast scroll (c5e848fc9). Small.
- Review d4d7fb32f (bundle of API and auth fixes) item by item.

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

### Security and privacy review (2026-12-07)
Checked against the fork by behaviour, not commit subject:
- Already in Fōkurōru: ImageSharp replaced by NetVips (`15456837b`), cached account data dropped on a 401 and at sign-in (`77ef624fc`), late 401 from an old session ignored (`6f3a1746a`), login names hidden from other readers in metadata history and on the leaderboard (`8869b84b1`, `4a761dab6`), sign-in rate limited before authentication.
- Ported by hand: the sign-in limit buckets IPv4-mapped addresses with IPv4 and IPv6 per /64 (from `cff4dd36b`).
- Not taken: `aca0d468d` (replaces the rate-limit middleware for fewer idle wakeups; performance only).

### Backlog: incompatible improvements worth building into Fōkurōru
- **OPDS chapter thumbnails** (`b60a93ac9`, `9488b5d08`): each chapter entry gets its own first-page thumbnail, falling back to the series cover. Upstream moved the reader thumbnail code into a shared service first, which the fork's reader has diverged from; port by calling the fork's own thumbnail path from an OPDS route. Medium.
- **Offline PWA** (`feat(pwa)`, ~9 commits): save chapters to the device, offline reading, queued progress replay, push notifications. Large; overlaps the Android app and KOReader plugin.
- **Stored page conversion to WebP/AVIF** (`feat(library)`): already being ported by hand on `port/page-conversion`.
- **ComicInfo scan group and age rating, `{Chapter Group}` naming token** (`feat(comicinfo)`). Small to medium.
- **Security-change alerts to account owners** (`feat(auth)`). Medium; read `.claude/rules/auth*` first.
- **Resizable chapter table columns, chapter rows as a table of contents** (`feat(ui)`, `feat(series)`). Medium.
- **Phone layout for home and nav, cover-tinted continue cards, longer home rails** (`feat(ui)`, `feat(home)`). Medium; touches the fork's redesigned home.
- 34 hard reader fixes and 20 series fixes: review for anything the fork's reader still suffers from.
