using Maki.Api.Auth;
using Maki.Api.Configuration;
using Maki.Api.Dtos;
using Maki.Api.Jobs;
using Maki.Api.Localization;
using Maki.Api.Services;
using Maki.Api.Services.Upscaling;
using Maki.Core.Configuration;
using Maki.Core.Entities;
using Maki.Core.Images;
using Maki.Core.Io;
using Maki.Core.Images.Upscaling;
using Maki.Core.Progress;
using Maki.Core.Quality;
using Maki.Core.Reading;
using Maki.Core.Security;
using Maki.Data;
using Maki.Data.Identity;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Net.Http.Headers;

namespace Maki.Api.Controllers;

/// <summary>
/// <paramref name="Seconds"/> is a delta of active reading time since the client's last report,
/// not a total: the reader knows whether its tab is on screen and its user awake, and the server
/// does not. Absent or zero simply records no time. <paramref name="Final"/> marks the write that
/// ends a sitting (tab hidden, reader closed, chapter changed), which flushes the chapter's banked
/// time instead of waiting for a report that is not coming.
/// </summary>
public record SaveProgressRequest(int PageIndex, bool? Completed, int? Seconds, bool? Final);

/// <summary>A null spec clears the series override, falling back to whatever the series resolves to.</summary>
public record SeriesReaderPrefsRequest(ReaderPrefsSpec? Prefs);

/// <summary>A null id un-pins the series, handing it back to type-based auto-selection.</summary>
public record SeriesReadingProfileRequest(int? ProfileId);

/// <summary>
/// Bulk read-state change over a set of chapters. <paramref name="State"/> is one of
/// <c>read</c>, <c>watched</c> or <c>unread</c>.
/// <para>
/// <c>watched</c> ticks chapters off without reading them — see
/// <see cref="ReaderService.MarkWatchedAsync"/> for what that does and does not record.
/// </para>
/// </summary>
public record SetChaptersStateRequest(int[] ChapterIds, string State, bool MarkUnwanted = false);

/// <summary>
/// Pages of a chapter to upscale on the server, current page first, plus the first pages of the
/// next chapter once the window runs past the last page. See <see cref="ReaderController.Enhance"/>.
/// </summary>
public record EnhancePagesRequest(string? Model, int[]? Pages, int? NextChapterId = null, int[]? NextPages = null);

/// <summary>
/// Serves pages out of the library's CBZ files and records what has been read.
/// <para>
/// Page and thumbnail requests carry no credential in the URL. An <c>&lt;img&gt;</c> tag cannot send a
/// header, but it is same-origin, so the browser attaches the session cookie itself. These used to
/// append the instance API key as a query parameter — which put a credential into browser history and
/// into the access log of every proxy the image request passed through, for the endpoint that serves
/// the content itself rather than a thumbnail.
/// </para>
/// </summary>
[ApiController]
[Route("api/v1/reader")]
public class ReaderController(
    ILocalizer localizer,
    MakiDbContext db,
    ReaderService reader,
    ContinueReadingService continueReading,
    ReadingProfileService profiles,
    KavitaReadImportService readImport,
    UserMetricsService metrics,
    AchievementService achievements,
    AppPaths paths,
    ILogger<ReaderController> logger,
    ICurrentUser currentUser,
    KavitaUserResolver kavitaUser,
    IAppSettings appSettings,
    Services.Watermarks.WatermarkPages? watermarks = null) : ControllerBase
{
    private const int ThumbnailWidth = 200;

    /// <summary>
    /// A strip thumbnail at quality 80. A narrower page is scaled up so the strip stays even, and a
    /// JPEG shrinks while it decodes, so a 2000x3000 scan never exists as full-size pixels.
    /// </summary>
    internal static byte[] ReaderThumbnail(byte[] page) => ImageCodec.JpegThumbnail(page, ThumbnailWidth, 80, enlarge: true);

    /// <summary>
    /// Loads (creating on demand) this user's state row for a series, or null when the series is not
    /// theirs to see. The existence check goes through the Series query filter, so a series in a root
    /// folder they hold no grant for is indistinguishable from one that does not exist.
    /// </summary>
    private async Task<UserSeriesState?> StateForAsync(int seriesId, CancellationToken ct)
    {
        if (!await db.Series.AnyAsync(s => s.Id == seriesId, ct))
        {
            return null;
        }

        var state = await db.UserSeriesStates.FirstOrDefaultAsync(s => s.SeriesId == seriesId, ct);
        if (state is null)
        {
            state = new UserSeriesState { SeriesId = seriesId };
            db.UserSeriesStates.Add(state);
        }

        return state;
    }

    /// <summary>
    /// Sets or clears this user's ad-hoc reader override for a series. Setting one un-pins any
    /// reading profile: two live answers would leave the picker naming a profile whose settings are
    /// not the ones on screen.
    /// </summary>
    [HttpPut("series/{seriesId:int}/prefs")]
    public async Task<IActionResult> SetSeriesPrefs(
        int seriesId, [FromBody] SeriesReaderPrefsRequest request, CancellationToken ct)
    {
        var state = await StateForAsync(seriesId, ct);
        if (state is null)
        {
            return NotFound();
        }

        state.ReaderPrefsJson = request.Prefs is null ? null : ReaderPrefsSpec.Serialize(request.Prefs);
        if (state.ReaderPrefsJson is not null)
        {
            state.ReadingProfileId = null;
        }

        state.UpdatedAt = DateTime.UtcNow;
        await db.SaveChangesAsync(ct);
        return Ok(await profiles.ResolveAsync(seriesId, ct));
    }

    /// <summary>
    /// Pins a reading profile to a series, or clears the pin so the series' type picks one again.
    /// <para>
    /// Either way this drops the ad-hoc override, which is what makes the reader's picker a single
    /// control: "Auto" has to mean *nothing series-specific*, and clearing only the pin would leave
    /// a series that still ignored its type because of an override the picker was no longer showing.
    /// Going the other way is not symmetric — <see cref="SetSeriesPrefs"/> with a null spec clears
    /// only the override, falling back to the pin.
    /// </para>
    /// </summary>
    [HttpPut("series/{seriesId:int}/profile")]
    public async Task<IActionResult> SetSeriesProfile(
        int seriesId, [FromBody] SeriesReadingProfileRequest request, CancellationToken ct)
    {
        var state = await StateForAsync(seriesId, ct);
        if (state is null)
        {
            return NotFound();
        }

        // Through the profile query filter: another user's profile id resolves to nothing here
        // rather than being pinned to a series it could never be read from.
        if (request.ProfileId is int id && !await db.ReadingProfiles.AnyAsync(p => p.Id == id, ct))
        {
            return this.NotFoundMessage(localizer, "error.reader.profileNotFound");
        }

        state.ReadingProfileId = request.ProfileId;
        state.ReaderPrefsJson = null;
        state.UpdatedAt = DateTime.UtcNow;
        await db.SaveChangesAsync(ct);
        return Ok(await profiles.ResolveAsync(seriesId, ct));
    }

    /// <summary>
    /// Wanted, undownloaded, unread chapters of the same language that sort after <paramref name="chapter"/>
    /// and before <paramref name="nextOnDisk"/> (or anywhere after it when nothing further is on disk).
    /// </summary>
    private async Task<List<int>> UnreadGapAsync(Chapter chapter, int? nextOnDisk, CancellationToken ct)
    {
        var siblings = await db.Chapters.AsNoTracking()
            .Where(c => c.SeriesId == chapter.SeriesId && c.Language == chapter.Language)
            .Select(c => new { c.Id, c.Number, c.Volume, c.Wanted, HasFile = c.ChapterFileId != null })
            .ToListAsync(ct);
        var completed = (await db.ChapterProgress
                .Where(p => p.SeriesId == chapter.SeriesId && p.Completed)
                .Select(p => p.ChapterId)
                .ToListAsync(ct))
            .ToHashSet();

        var ordered = ChapterOrder.Sort(siblings, c => c.Number, c => c.Volume, c => c.Id);
        var from = ordered.FindIndex(c => c.Id == chapter.Id) + 1;
        var to = nextOnDisk is int n ? ordered.FindIndex(c => c.Id == n) : ordered.Count;
        if (from <= 0 || to < 0)
        {
            return [];
        }

        return ordered.Skip(from).Take(Math.Max(0, to - from))
            .Where(c => !c.HasFile && c.Wanted && !completed.Contains(c.Id))
            .Select(c => c.Id)
            .ToList();
    }

    [HttpGet("chapter/{id:int}")]
    public async Task<IActionResult> Manifest(int id, [FromServices] DownloadQueueService queue, [FromServices] SettingsService settings, [FromServices] IAppSettings appSettings, [FromServices] EnhanceAvailability enhanceAvailability, CancellationToken ct)
    {
        var slice = await reader.SliceAsync(id, ct);
        if (slice is null)
        {
            return this.NotFoundMessage(localizer, "error.reader.chapterNotReadable");
        }

        var (previous, next) = await reader.NeighboursAsync(
            slice.Chapter, ct, slice.PageCount == slice.Pages.Count ? slice.ChapterFileId : null);

        // Neighbours only sees chapters on disk, so a wanted chapter that hasn't downloaded yet would be
        // jumped over (and its story spoiled). While one sits between here and the next downloaded
        // chapter there is no "next": queue the gap and let the end screen say more is coming.
        var gap = await UnreadGapAsync(slice.Chapter, next, ct);
        if (gap.Count > 0)
        {
            next = null;
            // Same batch size Smart download uses; a long gap fills in ten at a time as they land.
            var batch = int.TryParse(await settings.GetAsync(SettingKeys.SmartDownloadChaptersCount, ct), out var n) && n > 0 ? n : 10;
            await queue.EnqueueChaptersAsync(gap.Take(batch).ToList(), DownloadOrigin.Manual, currentUser.UserId, ct);
        }

        // New releases held back for this reader are not somewhere the reader leads on to, and are not
        // counted in the series totals below.
        var banked = await ChapterBanking.BankedForCallerAsync(db, appSettings, [slice.Series.Id], ct);
        var hidden = banked.GetValueOrDefault(slice.Series.Id) ?? [];
        if (next is int upNext && hidden.Contains(upNext))
        {
            next = null;
        }

        var saved = await reader.ProgressAsync(id, ct);
        var resolved = await profiles.ResolveAsync(slice.Series.Id, ct);

        // How far through the series this chapter sits, for the reader's own read meter. Same pair
        // of numbers the series page draws, so the two can never disagree: downloaded chapters as
        // the denominator (not every known chapter — an undownloaded one isn't something you can
        // read next), and ReadCounts for the numerator. Both are counted at manifest time and go
        // stale within the chapter, which is exactly right: they only move when a chapter is
        // finished, and finishing one refetches this.
        var seriesChapterCount = await db.Chapters
            .CountAsync(c => c.SeriesId == slice.Series.Id && (c.ChapterFileId != null || c.FileRemovedAt != null) && !hidden.Contains(c.Id), ct);
        var seriesReadCount = await ReadCounts.Read(db)
            .CountAsync(p => p.SeriesId == slice.Series.Id, ct);

        // How long the series actually is, which the two counts above deliberately can't say. Same
        // rule the series page's denominator uses. The toolbar shows it as a trailing hint so
        // someone reading a series that downloads in batches can tell there is more coming.
        var seriesWantedCount = await db.Chapters
            .CountAsync(c => c.SeriesId == slice.Series.Id && (c.Wanted || c.ChapterFileId != null || c.FileRemovedAt != null) && !hidden.Contains(c.Id), ct);

        // Named on the end-of-chapter screen, and its number is how that screen tells a straight
        // continuation from a jump over chapters that were never downloaded.
        var nextChapter = next is int nextId
            ? await db.Chapters.AsNoTracking().FirstOrDefaultAsync(c => c.Id == nextId, ct)
            : null;

        var enhanceServer = await enhanceAvailability.GetAsync(ct);
        var tier = await db.ChapterFiles.AsNoTracking()
            .Where(f => f.Id == slice.ChapterFileId)
            .Select(f => f.Tier)
            .FirstOrDefaultAsync(ct);

        return Ok(new
        {
            chapterId = slice.Chapter.Id,
            seriesId = slice.Series.Id,
            seriesTitle = slice.Series.Title,
            label = ChapterLabel.For(slice.Chapter),
            number = slice.Chapter.Number,
            volume = slice.Chapter.Volume,
            language = slice.Chapter.Language,
            pageCount = slice.PageCount,
            seriesChapterCount,
            seriesReadCount,
            seriesWantedCount,
            resumePage = saved?.Completed == true ? 0 : saved?.PageIndex ?? 0,
            completed = saved?.Completed ?? false,
            previousChapterId = previous,
            nextChapterId = next,
            nextChapterLabel = nextChapter is null ? null : ChapterLabel.For(nextChapter),
            nextChapterNumber = nextChapter?.Number,
            seriesCoverUrl = SeriesDto.CoverUrlFor(slice.Series.Id, slice.Series.CoverPath, slice.Series.LastMetadataRefresh),
            seriesSpineColor = slice.Series.SpineColor,
            prefs = resolved.Prefs,
            prefsSource = resolved.Source.ToString(),
            profileId = resolved.ProfileId,
            profileName = resolved.ProfileName,
            pinnedProfileId = resolved.PinnedProfileId,
            autoProfileId = resolved.AutoProfileId,
            seriesType = slice.Series.Type,
            pageVersion = PageVersion(slice.ChapterFileId, slice.ArchiveSize, slice.ArchivePath),
            tier = QualitySnapshot.TierName(tier),
            enhanceServer
        });
    }

    [HttpGet("chapter/{id:int}/page/{page:int}")]
    public async Task<IActionResult> Page(int id, int page, CancellationToken ct)
    {
        var slice = await reader.PageSliceAsync(id, ct);
        if (slice is null || page < 0 || page >= slice.PageCount)
        {
            return NotFound();
        }

        var entry = slice.Pages[slice.StartPage + page];
        var absIndex = slice.StartPage + page;
        watermarks?.NoteServed();

        var etag = new EntityTagHeaderValue($"\"{PageVersion(slice.ChapterFileId, slice.ArchiveSize, slice.ArchivePath)}-{slice.StartPage + page}\"");
        if (Request.GetTypedHeaders().IfNoneMatch?.Any(t => t.Compare(etag, useStrongComparison: false)) == true)
        {
            return StatusCode(StatusCodes.Status304NotModified);
        }

        if (ComicFile.IsPdf(slice.ArchivePath))
        {
            var cached = await GetOrRenderFullPageAsync(slice, slice.StartPage + page, entry, ct);
            if (cached is null)
            {
                return NotFound();
            }

            SetPageCacheControl(slice);
            return PhysicalFile(cached, CbzReader.ContentType(entry), lastModified: null, entityTag: etag, enableRangeProcessing: false);
        }

        var stream = await reader.OpenPageAsync(slice, entry, ct);
        if (stream is null)
        {
            return NotFound();
        }

        SetPageCacheControl(slice);
        if (watermarks?.Current(slice.ChapterFileId, slice.ArchiveSize) is { } marks && marks.Pages.ContainsKey(absIndex))
        {
            byte[] original;
            await using (stream)
            {
                using var buffer = new MemoryStream();
                await stream.CopyToAsync(buffer, ct);
                original = buffer.ToArray();
            }

            if (await watermarks.CleanAsync(marks, slice.ChapterFileId, absIndex, original, ct) is { } clean)
            {
                return File(clean.Bytes, clean.ContentType, lastModified: null, entityTag: etag);
            }

            // Not cleaned after all, so this is not the page the ETag names; never let it be kept.
            Response.Headers.CacheControl = "no-store";
            return File(original, CbzReader.ContentType(entry));
        }

        return File(stream, CbzReader.ContentType(entry), lastModified: null, entityTag: etag);
    }

    // The write time is in it because a reversed PDF keeps its byte size, so size alone would leave old pages cached.
    private string PageVersion(int chapterFileId, long archiveSize, string path) =>
        $"{chapterFileId}-{archiveSize}-{System.IO.File.GetLastWriteTimeUtc(path).Ticks}{watermarks?.Suffix(chapterFileId, archiveSize)}";

    /// <summary>
    /// Page URLs are the same before and after a re-download, so a year-long immutable response is
    /// only safe when the URL carries the manifest's <c>pageVersion</c> and it still matches the
    /// file on disk. Anything else revalidates against the ETag.
    /// </summary>
    private void SetPageCacheControl(ReaderService.PageSlice slice) =>
        Response.Headers.CacheControl = Request.Query["v"] == PageVersion(slice.ChapterFileId, slice.ArchiveSize, slice.ArchivePath)
            ? "private, max-age=31536000, immutable"
            : "private, no-cache";

    /// <summary>
    /// Full-size PDF page render, disk-cached alongside the thumbnail cache for the same chapter
    /// file so a page opened twice (once by the reader, once to build its thumbnail) is only ever
    /// rendered once. Named <c>{ArchiveSize}-{index}.full.jpg</c> so it shares the thumbnail
    /// cache's per-directory eviction (missing ChapterFile row, stale archive size) without
    /// colliding with the thumbnail's own <c>{ArchiveSize}-{index}.jpg</c> name.
    /// </summary>
    private async Task<string?> GetOrRenderFullPageAsync(ReaderService.PageSlice slice, int absoluteIndex, string entry, CancellationToken ct)
    {
        var dir = Path.Combine(paths.ReaderCacheDir, slice.ChapterFileId.ToString());
        var cached = Path.Combine(dir, $"{slice.ArchiveSize}-{absoluteIndex}.full.jpg");
        if (System.IO.File.Exists(cached))
        {
            return cached;
        }

        await using var source = await CbzReader.OpenPageAsync(slice.ArchivePath, entry, ct);
        if (source is null)
        {
            return null;
        }

        Directory.CreateDirectory(dir);
        var tmp = Path.Combine(dir, $"{Guid.NewGuid():N}.tmp");
        try
        {
            await using (var file = System.IO.File.Create(tmp))
            {
                await source.CopyToAsync(file, ct);
            }

            try
            {
                System.IO.File.Move(tmp, cached, overwrite: true);
            }
            catch (Exception moveError) when (moveError is IOException or UnauthorizedAccessException &&
                                              System.IO.File.Exists(cached))
            {
                // Another request already finished rendering the same page and has it open for
                // reading (Windows refuses to replace an open file); the bytes are deterministic,
                // so the loser can just use what is there.
                System.IO.File.Delete(tmp);
            }
        }
        catch
        {
            if (System.IO.File.Exists(tmp)) System.IO.File.Delete(tmp);
            throw;
        }

        return cached;
    }

    /// <summary>
    /// Asks for server upscales of a window of pages. Pages already cached answer <c>ready</c>; a page
    /// that just failed or was skipped answers that instead of queueing again. The rest become this
    /// reader's pending work, replacing what they had pending for another chapter or model. Each one
    /// is pushed as <c>pageEnhanced</c> when the worker starts it (<c>working</c>) and when it finishes.
    /// Pages of the next chapter queue after them in whatever room is left under the cap, so the next
    /// chapter opens on pages already upscaled. They are not answered here; that chapter's own request
    /// picks them up.
    /// </summary>
    [HttpPost("chapter/{id:int}/enhance")]
    public async Task<IActionResult> Enhance(
        int id,
        [FromBody] EnhancePagesRequest request,
        [FromServices] UpscaleModelStore store,
        [FromServices] UpscaleQueue queue,
        [FromServices] UpscaleCache cache,
        CancellationToken ct)
    {
        var (refusal, model) = await EnhanceAvailability.CheckAsync(appSettings, store, request.Model, ct);
        if (refusal is not null)
        {
            return this.Conflict(localizer, refusal);
        }

        var slice = await reader.PageSliceAsync(id, ct);
        if (slice is null)
        {
            return NotFound();
        }

        var pages = (request.Pages ?? []).Distinct().Take(UpscaleQueue.MaxPendingPerUser).ToList();
        var states = new string[pages.Count];
        var wanted = new List<(int Index, UpscaleRequestItem Item)>();
        for (var i = 0; i < pages.Count; i++)
        {
            var page = pages[i];
            if (page < 0 || page >= slice.PageCount)
            {
                states[i] = "skipped";
                continue;
            }

            var key = new UpscaleWorkKey(slice.ChapterFileId, slice.ArchiveVersion, slice.StartPage + page, model.Value);
            if (cache.TryGet(key) is not null)
            {
                states[i] = "ready";
                continue;
            }

            switch (queue.RecentOutcome(key))
            {
                case UpscaleOutcome.Failed:
                    states[i] = "failed";
                    continue;
                case UpscaleOutcome.Skipped:
                    states[i] = "skipped";
                    continue;
            }

            wanted.Add((i, new UpscaleRequestItem(key, new UpscaleTarget(id, page), slice)));
        }

        var items = wanted.Select(w => w.Item).ToList();
        var room = UpscaleQueue.MaxPendingPerUser - items.Count;
        if (request.NextChapterId is { } nextId && nextId != id && request.NextPages is { Length: > 0 } nextPages && room > 0
            && await reader.PageSliceAsync(nextId, ct) is { } next)
        {
            // Two chapters served from one whole archive share keys; the page asked for as this chapter's keeps its waiter.
            var asked = items.Select(item => item.Key).ToHashSet();
            items.AddRange(nextPages
                .Distinct()
                .Where(page => page >= 0 && page < next.PageCount)
                .Select(page => new UpscaleRequestItem(
                    new UpscaleWorkKey(next.ChapterFileId, next.ArchiveVersion, next.StartPage + page, model.Value),
                    new UpscaleTarget(nextId, page), next))
                .Where(item => !asked.Contains(item.Key) && cache.TryGet(item.Key) is null && queue.RecentOutcome(item.Key) is null)
                .Take(room));
        }

        var queued = queue.Replace(currentUser.UserId, id, model.Value, items);
        for (var i = 0; i < wanted.Count; i++)
        {
            states[wanted[i].Index] = queued[i] == UpscaleJobState.Working ? "working" : "queued";
        }

        return Ok(new { pages = pages.Select((page, i) => new { page, state = states[i] }).ToList() });
    }

    /// <summary>A server upscale from the cache. 404 until it is there; this never queues one.</summary>
    [HttpGet("chapter/{id:int}/page/{page:int}/enhanced")]
    public async Task<IActionResult> EnhancedPage(
        int id,
        int page,
        [FromQuery] string? model,
        [FromServices] UpscaleModelStore store,
        [FromServices] UpscaleCache cache,
        CancellationToken ct)
    {
        var (refusal, modelId) = await EnhanceAvailability.CheckAsync(appSettings, store, model, ct);
        if (refusal is not null)
        {
            return this.Conflict(localizer, refusal);
        }

        var slice = await reader.PageSliceAsync(id, ct);
        if (slice is null || page < 0 || page >= slice.PageCount)
        {
            return NotFound();
        }

        var key = new UpscaleWorkKey(slice.ChapterFileId, slice.ArchiveVersion, slice.StartPage + page, modelId.Value);
        var cached = cache.TryGet(key);
        if (cached is null)
        {
            return NotFound();
        }

        reader.EnhancedPageServed(slice);
        var etag = new EntityTagHeaderValue($"\"{key.ChapterFileId}-{key.ArchiveVersion}-{key.AbsIndex}-{key.Model}{watermarks?.Suffix(slice.ChapterFileId, slice.ArchiveSize)}\"");
        SetPageCacheControl(slice);
        if (Request.GetTypedHeaders().IfNoneMatch?.Any(t => t.Compare(etag, useStrongComparison: false)) == true)
        {
            return StatusCode(StatusCodes.Status304NotModified);
        }

        // The browser keeps the page as immutable, so the server rarely reads it again; without this its
        // pages stay in the container's page cache up to the upscale cache cap.
        Response.OnCompleted(() =>
        {
            PageCache.DropAfterScan(cached);
            return Task.CompletedTask;
        });
        return PhysicalFile(cached, UpscaleCache.ContentType(cached), lastModified: null, entityTag: etag, enableRangeProcessing: false);
    }

    [HttpGet("chapter/{id:int}/thumb/{page:int}")]
    public async Task<IActionResult> Thumbnail(int id, int page, CancellationToken ct)
    {
        var slice = await reader.PageSliceAsync(id, ct);
        if (slice is null || page < 0 || page >= slice.PageCount)
        {
            return NotFound();
        }

        var absoluteIndex = slice.StartPage + page;
        var dir = Path.Combine(paths.ReaderCacheDir, slice.ChapterFileId.ToString());
        var cached = Path.Combine(dir, $"{slice.ArchiveSize}-{absoluteIndex}.jpg");

        if (!System.IO.File.Exists(cached))
        {
            var entry = slice.Pages[absoluteIndex];
            try
            {
                // A PDF page is resized from its own cached full render rather than re-rendered,
                // so opening a chapter's thumbnail strip does not re-run PDFium for every page it
                // already rendered full-size. That render is already gated by ImageWorkGate on its
                // own (PdfReader.RenderPageAsync), so it stays outside the gate below - nesting
                // would be a reentrant wait on a semaphore that is not reentrant.
                string? fullCached = null;
                if (ComicFile.IsPdf(slice.ArchivePath))
                {
                    fullCached = await GetOrRenderFullPageAsync(slice, absoluteIndex, entry, ct);
                    if (fullCached is null)
                    {
                        return NotFound();
                    }
                }

                var missing = false;

                // Gated. A client prefetching a chapter's whole thumbnail strip arrives as dozens
                // of concurrent requests, each decoding a full page to produce a 200px JPEG, and
                // nothing else in this path bounds them. The source page is opened inside the gate
                // too, so a request queued behind it holds no page buffer until its turn comes.
                await ImageWorkGate.RunAsync(async () =>
                {
                    var source = fullCached is not null
                        ? System.IO.File.OpenRead(fullCached)
                        : await reader.OpenPageAsync(slice, entry, ct);

                    if (source is null)
                    {
                        missing = true;
                        return;
                    }

                    byte[] bytes;
                    await using (source)
                    {
                        using var copy = new MemoryStream();
                        await source.CopyToAsync(copy, ct);
                        bytes = copy.ToArray();
                    }

                    var thumbnail = ReaderThumbnail(bytes);

                    // Written aside and moved into place: an aborted request would otherwise leave a
                    // truncated JPEG at the final path, served as immutable for a year.
                    Directory.CreateDirectory(dir);
                    var tmp = Path.Combine(dir, $"{Guid.NewGuid():N}.tmp");
                    try
                    {
                        await System.IO.File.WriteAllBytesAsync(tmp, thumbnail, ct);
                        try
                        {
                            System.IO.File.Move(tmp, cached, overwrite: true);
                        }
                        catch (Exception moveError) when (moveError is IOException or UnauthorizedAccessException &&
                                                          System.IO.File.Exists(cached))
                        {
                            // Another request finished the same thumbnail and is serving it (Windows
                            // refuses to replace an open file); the bytes match, so use that one.
                            System.IO.File.Delete(tmp);
                        }
                    }
                    catch
                    {
                        if (System.IO.File.Exists(tmp)) System.IO.File.Delete(tmp);
                        throw;
                    }
                }, ct);

                if (missing)
                {
                    return NotFound();
                }
            }
            catch (Exception e)
            {
                // A page format libvips is not allowed to open (BMP among them) has no thumbnail.
                logger.LogDebug(e, "Thumbnail failed for chapter {ChapterId} page {Page}", id, page);
                return NotFound();
            }
        }

        SetPageCacheControl(slice);
        return PhysicalFile(cached, "image/jpeg");
    }

    /// <summary>
    /// The credit, recruitment and notice pages the reader leaves out of the chapter: whole pages at
    /// its start and end, and how far down the first page it shows a banner fused into that page ends.
    /// All zero when nothing repeats at the chapter's edges. The first search decodes the edges of up
    /// to seven chapters, so the reader asks ahead while the previous chapter ends. The manifest's
    /// <c>pageVersion</c> comes back too: the answer belongs to that file, and a replaced file needs its own.
    /// </summary>
    [HttpGet("chapter/{id:int}/credits")]
    public async Task<IActionResult> Credits(int id, [FromServices] ReaderCreditsCache credits,
        [FromServices] CreditStore store, CancellationToken ct)
    {
        var slice = await reader.SliceAsync(id, ct);
        if (slice is null)
        {
            return this.NotFoundMessage(localizer, "error.reader.chapterNotReadable");
        }

        var found = CreditPages.None;
        if (ReaderCreditsCache.Applies(slice))
        {
            found = await store.GetAsync(slice, ct) ?? await SearchCreditsAsync(slice, credits, ct);
        }

        return Ok(new
        {
            headPages = found.HeadPages, headOffset = found.HeadOffset, tailPages = found.TailPages, tailOffset = found.TailOffset,
            pageVersion = PageVersion(slice.ChapterFileId, slice.ArchiveSize, slice.ArchivePath),
        });
    }

    private async Task<CreditPages> SearchCreditsAsync(ReaderService.ChapterSlice slice, ReaderCreditsCache credits, CancellationToken ct)
    {
        var (before, after) = await reader.NearbySlicesAsync(
            slice.Chapter, CreditDetector.References, ReaderCreditsCache.Usable, ct);
        return await credits.FindAsync(slice, [.. before, .. after], ct);
    }

    /// <summary>
    /// Starts the credit page search for a chapter the reader is likely to open next (the series
    /// page's and Home's Continue), when the admin turned the background credit scan on, the series'
    /// resolved settings hide credit pages, no answer is stored yet and no other warm-up is running, and
    /// returns at once (202 when one started). The reader's own <see cref="Credits"/> request then finds
    /// the answer ready or joins the run. The settings are resolved here because the client only
    /// learns them from the manifest.
    /// </summary>
    [HttpPost("chapter/{id:int}/credits/warm")]
    public async Task<IActionResult> WarmCredits(int id, [FromServices] ReaderCreditsCache credits,
        [FromServices] CreditStore store, [FromServices] CreditScanWorker scan, CancellationToken ct)
    {
        if (!scan.Enabled)
        {
            return NoContent();
        }

        var slice = await reader.SliceAsync(id, ct);
        if (slice is null || !ReaderCreditsCache.Applies(slice) || !(await profiles.ResolveAsync(slice.Series.Id, ct)).Prefs.HideCredits)
        {
            return NoContent();
        }

        if (await store.GetAsync(slice, ct) is not null)
        {
            return NoContent();
        }

        var (before, after) = await reader.NearbySlicesAsync(
            slice.Chapter, CreditDetector.References, ReaderCreditsCache.Usable, ct);
        return credits.Warm(slice, [.. before, .. after]) ? Accepted() : NoContent();
    }

    [HttpPut("chapter/{id:int}/progress")]
    public async Task<IActionResult> SaveProgress(int id, [FromBody] SaveProgressRequest request,
        CancellationToken ct)
    {
        var slice = await reader.SliceAsync(id, ct);
        if (slice is null)
        {
            return NotFound();
        }

        var finished = await reader.SaveProgressAsync(
            slice, request.PageIndex, request.Completed,
            new ReaderService.TimeReport(request.Seconds ?? 0, request.Final ?? false), ct);

        return Ok(new
        {
            chapterId = id,
            pageIndex = request.PageIndex,
            completed = finished || request.Completed == true,
            unlocked = finished ? await UnlockedAsync(ct) : [],
        });
    }

    /// <summary>
    /// Evaluates achievements after a chapter completes and hands back whatever it earned, so the
    /// reader can show a toast on the same round trip.
    /// <para>
    /// Carried on the response rather than pushed over SignalR: the hub addresses admins and
    /// root-folder audiences and has no per-user method, and adding the first one to deliver a toast
    /// the client is already waiting on would be pure ceremony. Reads that arrive any other way (the
    /// Kavita pass, OPDS) are caught by the lazy evaluation on the progress endpoints instead.
    /// </para>
    /// <para>
    /// Never fails the write. The progress is already committed by the time this runs, and a badge
    /// that shows up on the next page load is not worth turning a successful read into a 500.
    /// </para>
    /// </summary>
    private async Task<object[]> UnlockedAsync(CancellationToken ct)
    {
        var userId = db.Scope.UserId;
        if (userId == 0)
        {
            return [];
        }

        try
        {
            metrics.Invalidate(userId);
            var unlocked = await achievements.EvaluateAsync(userId, ct);

            // One toast per achievement, not per tier. Crossing several rungs in one go is normal
            // and the reader experiences it as a single thing happening; acknowledging the top tier
            // marks the rest seen too (see AchievementService.MarkSeenAsync).
            return [.. unlocked
                .GroupBy(u => u.Key, StringComparer.Ordinal)
                .Select(g => g.OrderByDescending(u => u.Tier).First())
                .Select(u => new
            {
                id = u.Id,
                key = u.Key,
                tier = u.Tier,
                name = localizer.Get($"achievement.{u.Key}.name"),
                tierName = AchievementCatalog.Find(u.Key) is { } d
                    ? AchievementCatalog.TierName(d, u.Tier)
                    : null,
            })];
        }
        catch (Exception e)
        {
            logger.LogWarning(e, "Achievement evaluation failed for user {UserId}", userId);
            return [];
        }
    }

    [HttpPost("chapter/{id:int}/read")]
    public async Task<IActionResult> MarkRead(int id, CancellationToken ct)
    {
        var slice = await reader.SliceAsync(id, ct);
        if (slice is null)
        {
            return NotFound();
        }

        // No time: ticking a chapter off from the chapter table is not a sitting with it.
        await reader.SaveProgressAsync(
            slice, slice.PageCount - 1, completed: true, ReaderService.TimeReport.None, ct);
        return Ok(new { chapterId = id, completed = true });
    }

    [HttpPost("chapter/{id:int}/unread")]
    public async Task<IActionResult> MarkUnread(int id, CancellationToken ct)
    {
        await reader.ClearProgressAsync(id, ct);
        return Ok(new { chapterId = id, completed = false });
    }

    /// <summary>Largest set one call will act on. Bounds the <c>read</c> pass, which still opens
    /// the archive of any chapter whose page count was never measured.</summary>
    internal const int MaxBulkChapters = 2000;

    /// <summary>
    /// Bulk read-state change, for the chapter table's select mode and for ticking a whole anime
    /// season off at once.
    /// <para>
    /// The ids are narrowed against <c>db.Chapters</c> first rather than trusted: that query rides
    /// the series-derived global filter, so an id outside the caller's root folders silently drops
    /// out instead of letting a hand-written body reach another user's library.
    /// </para>
    /// </summary>
    [HttpPost("chapters/state")]
    public async Task<IActionResult> SetChaptersState(SetChaptersStateRequest req, CancellationToken ct)
    {
        var ids = (req.ChapterIds ?? []).Distinct().ToArray();
        if (ids.Length > MaxBulkChapters)
        {
            return this.Fail(localizer, "error.reader.tooManyChapters", new { max = MaxBulkChapters });
        }

        var state = (req.State ?? string.Empty).ToLowerInvariant();
        if (req.MarkUnwanted && !currentUser.Permissions.Grants(MakiPermission.EditMetadata))
        {
            return Forbid();
        }
        if (state is not ("read" or "watched" or "unread"))
        {
            return this.Fail(localizer, "error.reader.invalidState");
        }

        var visible = await db.Chapters
            .Where(c => ids.Contains(c.Id))
            .Select(c => c.Id)
            .ToListAsync(ct);
        if (visible.Count == 0)
        {
            return Ok(new { updated = 0 });
        }

        if (state == "watched")
        {
            return Ok(new { updated = await reader.MarkWatchedAsync(visible, ct) });
        }

        if (state == "unread")
        {
            await reader.ClearProgressAsync(visible, ct);
            return Ok(new { updated = visible.Count });
        }

        return Ok(new { updated = await reader.MarkReadAsync(visible, ct, req.MarkUnwanted) });
    }

    /// <summary>
    /// Whether the built-in reader has ever been used, and whether Kavita is connected. The UI ORs
    /// the two to decide whether to show read progress at all: the Kavita check alone used to be
    /// that gate and would hide a reader-only user's progress. Kavita's state is answered here
    /// rather than read off <c>GET settings/kavita</c>, which is admin-only and 403'd every page
    /// load for everyone else.
    /// </summary>
    [HttpGet("used")]
    public async Task<IActionResult> Used(CancellationToken ct) =>
        Ok(new
        {
            used = await db.ChapterProgress.AnyAsync(ct),
            kavita = !string.IsNullOrWhiteSpace(await appSettings.GetAsync(SettingKeys.KavitaUrl, ct)) &&
                     !string.IsNullOrWhiteSpace(await appSettings.GetAsync(SettingKeys.KavitaApiKey, ct))
        });

    /// <summary>
    /// Imports read status from Kavita. Runs in the background — a large library is one Kavita
    /// call per series — so this returns immediately and the UI polls <c>GET import/kavita</c>.
    /// </summary>
    [HttpPost("import/kavita")]
    public async Task<IActionResult> StartKavitaImport(CancellationToken ct)
    {
        if (!await MayUseKavitaImportAsync(ct))
        {
            return this.Forbidden(localizer, "error.reader.kavitaImportForbidden");
        }

        return readImport.Start()
            ? Accepted(new { started = true })
            : this.Conflict(localizer, "error.reader.importAlreadyRunning");
    }

    [HttpGet("import/kavita")]
    public async Task<IActionResult> KavitaImportStatus(CancellationToken ct)
    {
        if (!await MayUseKavitaImportAsync(ct))
        {
            return this.Forbidden(localizer, "error.reader.kavitaImportForbidden");
        }

        // The raw text comes from outside Maki and can carry the Kavita URL, so only an admin sees
        // it. It is already logged by the import service.
        var state = readImport.State;
        string? error = state.ErrorKey is { } key
            ? localizer.Get(key)
            : state.RawError is null
                ? null
                : currentUser.Has(MakiPermission.Admin)
                    ? state.RawError
                    : localizer.Get("error.reader.kavitaImportFailed");
        return Ok(new
        {
            running = state.Running,
            finishedAt = state.FinishedAt,
            result = state.Result,
            error,
        });
    }

    /// <summary>The import writes the Kavita-bound user's progress, so only that user or an admin may run it.</summary>
    private async Task<bool> MayUseKavitaImportAsync(CancellationToken ct) =>
        currentUser.Has(MakiPermission.Admin) || await kavitaUser.ResolveAsync(ct) == currentUser.UserId;

    [HttpGet("chapter/{id:int}/bookmarks")]
    public async Task<IActionResult> Bookmarks(int id, CancellationToken ct) =>
        Ok(await db.ReaderBookmarks
            .Where(b => b.ChapterId == id)
            .OrderBy(b => b.PageIndex)
            .Select(b => new { b.Id, b.ChapterId, b.PageIndex, b.CreatedAt })
            .ToListAsync(ct));

    /// <summary>
    /// Adds or removes a bookmark on a page. Idempotent per (chapter, page), so a double-tap of
    /// the toolbar button toggles rather than stacking duplicates.
    /// </summary>
    [HttpPut("chapter/{id:int}/bookmark/{page:int}")]
    public async Task<IActionResult> ToggleBookmark(int id, int page, CancellationToken ct)
    {
        var chapter = await db.Chapters.FirstOrDefaultAsync(c => c.Id == id, ct);
        if (chapter is null)
        {
            return NotFound();
        }

        var existing = await db.ReaderBookmarks
            .FirstOrDefaultAsync(b => b.ChapterId == id && b.PageIndex == page, ct);
        if (existing is not null)
        {
            db.ReaderBookmarks.Remove(existing);
            await db.SaveChangesAsync(ct);
            return Ok(new { chapterId = id, page, bookmarked = false });
        }

        db.ReaderBookmarks.Add(new ReaderBookmark
        {
            SeriesId = chapter.SeriesId,
            ChapterId = id,
            PageIndex = page,
            CreatedAt = DateTime.UtcNow,
        });
        await db.SaveChangesAsync(ct);
        return Ok(new { chapterId = id, page, bookmarked = true });
    }

    /// <summary>
    /// Per-chapter read state for a series, for the chapter table. These rows are the whole story:
    /// read state is never inferred from <c>ReadingState.MaxChapter</c>, which is forward-only and
    /// therefore reports chapters read that never were.
    /// <para>
    /// <c>External</c> rides along so the table can distinguish a chapter read here from one Kavita
    /// reported, and <c>UnreadAt</c> so a tombstone (explicitly marked unread, kept to stop the
    /// Kavita tick re-marking it) reads as unread rather than as an unfinished chapter.
    /// <c>Watched</c> is completed-but-not-read, and the table labels it as such: it is still read
    /// for the purpose of every count, but it was ticked off rather than opened.
    /// </para>
    /// </summary>
    [HttpGet("series/{seriesId:int}/progress")]
    public async Task<IActionResult> SeriesProgress(
        int seriesId, [FromServices] IAppSettings settings, CancellationToken ct)
    {
        var rows = await db.ChapterProgress
            .Where(p => p.SeriesId == seriesId)
            .Select(p => new
            {
                p.ChapterId, p.PageIndex, p.PageCount, p.Completed, p.External, p.Watched,
                p.UnreadAt, p.UpdatedAt, p.CompletedAt
            })
            .ToListAsync(ct);

        // When auto-delete will take each chapter's file, for the table to count down to. Only the
        // chapters it would actually take: read, with a file, and not the one held back as the last read.
        var days = await AutoDeleteReadChaptersJob.DaysAsync(settings, ct);
        var withFile = days > 0
            ? (await db.Chapters.Where(c => c.SeriesId == seriesId && c.ChapterFileId != null).Select(c => c.Id).ToListAsync(ct)).ToHashSet()
            : [];
        var kept = days > 0 && await AutoDeleteReadChaptersJob.KeepLastAsync(settings, ct)
            ? await AutoDeleteReadChaptersJob.LastReadChapterIdsAsync(db, ct)
            : [];
        return Ok(rows.Select(p => new
        {
            p.ChapterId, p.PageIndex, p.PageCount, p.Completed, p.External, p.Watched, p.UnreadAt, p.UpdatedAt,
            DeleteAt = days > 0 && p.Completed && p.UnreadAt == null && p.CompletedAt is { } done
                       && withFile.Contains(p.ChapterId) && !kept.Contains(p.ChapterId)
                ? (DateTime?)DateTime.SpecifyKind(done, DateTimeKind.Utc).AddDays(days)
                : null,
        }));
    }

    /// <summary>
    /// Where to resume: the most recently touched unfinished chapter, else the first
    /// downloaded chapter that has not been read. With <paramref name="includeMissing"/>, the next
    /// unread wanted chapter whether or not it is on disk, flagged with <c>downloaded</c> so the
    /// caller can fetch it first.
    /// </summary>
    [HttpGet("series/{seriesId:int}/continue")]
    public async Task<IActionResult> Continue(int seriesId, CancellationToken ct, [FromQuery] bool includeMissing = false)
    {
        // Tombstones excluded: a chapter the user just marked unread is the most recently touched
        // incomplete row, and resuming into it would hijack "Continue reading". It is still unread,
        // so the ordered fallback below picks it up in its proper place.
        var inProgress = await db.ChapterProgress
            .Where(p => p.SeriesId == seriesId && !p.Completed && p.UnreadAt == null && p.PageIndex > 0 &&
                        db.Chapters.Any(c => c.Id == p.ChapterId && c.ChapterFileId != null))
            .OrderByDescending(p => p.UpdatedAt)
            .FirstOrDefaultAsync(ct);
        if (inProgress is not null)
        {
            return Ok(new { chapterId = inProgress.ChapterId, page = inProgress.PageIndex, downloaded = true });
        }

        var next = await continueReading.NextForAsync(seriesId, ct, includeMissing);

        return next is null
            ? this.NotFoundMessage(localizer, "error.reader.nothingToRead")
            : Ok(new { chapterId = next.ChapterId, page = 0, downloaded = next.Downloaded });
    }

    /// <summary>
    /// "Download &amp; read": queues one chapter so the reader can open it once it lands. Ignores
    /// <see cref="Chapter.Wanted"/> like every other hand-picked download, and is a no-op for a
    /// chapter already on disk or already in the queue, so a double click or a reload of the splash
    /// just resumes watching.
    /// </summary>
    [Authorize(Policy = Policies.DownloadChapters)]
    [HttpPost("chapters/{chapterId:int}/prepare")]
    public async Task<IActionResult> Prepare(
        int chapterId, [FromServices] DownloadQueueService queue, [FromServices] SettingsService settings, CancellationToken ct)
    {
        var chapter = await db.Chapters.AsNoTracking()
            .Where(c => c.Id == chapterId)
            .Select(c => new { c.ChapterFileId })
            .FirstOrDefaultAsync(ct);
        if (chapter is null)
        {
            return NotFound();
        }

        if (chapter.ChapterFileId is null)
        {
            try
            {
                await queue.EnqueueChapterAsync(chapterId, ct, DownloadOrigin.Manual, currentUser.UserId);

                // Reading ahead is what comes next, so queue the following wanted chapters too, within
                // the Smart download batch size, rather than stalling again at the next one.
                var batch = int.TryParse(await settings.GetAsync(SettingKeys.SmartDownloadChaptersCount, ct), out var n) && n > 0 ? n : 10;
                var current = await db.Chapters.AsNoTracking().FirstAsync(c => c.Id == chapterId, ct);
                var ahead = (await UnreadGapAsync(current, null, ct)).Take(batch - 1).ToList();
                await queue.EnqueueChaptersAsync(ahead, DownloadOrigin.Manual, currentUser.UserId, ct);
            }
            catch (InvalidOperationException ex)
            {
                return BadRequest(new { error = ex.Message });
            }
        }

        return await DownloadState(chapterId, ct);
    }

    /// <summary>
    /// What the "Download &amp; read" splash polls: whether the chapter is on disk yet, and the latest
    /// queue row for it (status, pages, error) while it isn't.
    /// </summary>
    [HttpGet("chapters/{chapterId:int}/download-state")]
    public async Task<IActionResult> DownloadState(int chapterId, CancellationToken ct)
    {
        var chapter = await db.Chapters.AsNoTracking()
            .Include(c => c.Series)
            .FirstOrDefaultAsync(c => c.Id == chapterId, ct);
        if (chapter is null)
        {
            return NotFound();
        }

        var item = await db.DownloadQueue.AsNoTracking()
            .Where(q => q.ChapterId == chapterId)
            .OrderByDescending(q => q.Id)
            .FirstOrDefaultAsync(ct);

        return Ok(new
        {
            downloaded = chapter.ChapterFileId != null,
            item = item is null ? null : QueueItemDto.FromEntity(item, chapter, chapter.Series!, ""),
        });
    }
}
