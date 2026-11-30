using Maki.Api.Localization;
using Maki.Core.Opds;
using Maki.Core.Reading;
using Maki.Data;
using Microsoft.EntityFrameworkCore;

namespace Maki.Api.Services;

/// <summary>
/// Where the feed lives, so every href the catalogue emits is built one way.
/// </summary>
/// <param name="PathBase">ASP.NET's <c>Request.PathBase</c>, so an instance hosted under a
/// sub-path still emits resolvable links. Empty in the normal case.</param>
/// <param name="Token">The OPDS token, which is part of the path rather than a header because
/// most reading apps cannot be told to send one.</param>
public record OpdsContext(string PathBase, string Token)
{
    public string Base => $"{PathBase}/api/v1/opds/{Token}";

    /// <summary>
    /// Covers are served under the token, not off <c>/api/v1/mediacover</c>.
    /// <para>
    /// That route used to be anonymous so plain <c>&lt;img&gt;</c> tags in the SPA would work, and the
    /// catalogue reused it. It is authenticated now — the SPA's images ride on the session cookie —
    /// which leaves a reading app with no credential for posters. Routing them through the token both
    /// fixes that and means the whole feed, entries and artwork alike, is reachable with exactly one
    /// secret and no anonymous surface.
    /// </para>
    /// </summary>
    public string Cover(int seriesId) => $"{Base}/cover/{seriesId}";
}

/// <summary>One entry of the latest-chapters JSON feed.</summary>
/// <param name="Cover">Path (under the same token) of the series poster, or null when it has none. Relative, so the client prefixes whatever base URL it reaches Maki on.</param>
/// <param name="NewChapters">How many of the series' recently added chapters the feed folded into this entry; 1 when not grouped.</param>
public record LatestChapterItem(
    int SeriesId, string SeriesTitle, int ChapterId, string Chapter, decimal? Number, int? Volume,
    string Language, DateTime AddedAt, int NewChapters, string? Cover);

public record DeviceChapter(int ChapterId, string Chapter, decimal? Number, bool Read);

/// <param name="Added">Unix seconds the newest chapter file arrived.</param>
/// <param name="LastRead">Unix seconds of the last reading progress, or 0 when never read.</param>
public record DeviceTitle(int SeriesId, string Title, int Chapters, long Added, long LastRead);

public record DeviceSeries(
    int SeriesId, string Title, string? Authors, string? Description, string? Genres,
    IReadOnlyList<DeviceChapter> Chapters);

public record LatestChaptersFeed(DateTime GeneratedAt, int Count, IReadOnlyList<LatestChapterItem> Items);

/// <summary>The series most recently let out of the chapter bank. <c>Cover</c> is relative, as on <see cref="LatestChapterItem"/>.</summary>
public record LatestBankedFeed(int SeriesId, string SeriesTitle, DateTime ReleasedAt, string? Cover);

/// <summary>
/// What the server holds, for dashboards. <c>Chapters</c> counts chapters that have a file, the same
/// "downloaded" figure the Stats page shows; <c>ChaptersTracked</c> also counts ones only listed by a
/// source. <c>Pages</c> sums per file, not per chapter, because one volume file backs several chapters.
/// </summary>
public record LibraryTotalsFeed(
    DateTime GeneratedAt, int Series, int Chapters, int ChaptersTracked, int Files, long Pages, long Bytes);

/// <summary>
/// Builds the OPDS catalogue's feeds. Deliberately separate from the controller: these are plain
/// model objects, so the feed shape can be tested without an HTTP host.
/// </summary>
public class OpdsCatalogService(
    MakiDbContext db,
    ReaderService reader,
    ContinueReadingService continueReading,
    ILocalizer localizer)
{
    /// <summary>
    /// Series per page of the browse feed. OPDS readers render a feed as one scrolling list and
    /// several fetch every entry's thumbnail eagerly, so a whole library in one document is a bad
    /// experience even where it technically works.
    /// </summary>
    public const int SeriesPageSize = 50;

    /// <summary>
    /// Chapters per page. Every entry costs an archive read to get its page count, and those land
    /// in <see cref="ReaderArchiveCache"/>, which holds 256 entries for the whole process — a page
    /// of 100 would claim well over a third of the shared cache and evict what the built-in reader
    /// is using. Kept level with <see cref="SeriesPageSize"/> for that reason.
    /// </summary>
    public const int ChapterPageSize = 50;

    /// <summary>How many entries the flat "recently added" and "on deck" shelves hold.</summary>
    public const int ShelfSize = 60;

    /// <summary>
    /// Newest chapter files scanned for the recently-added shelf. Same index-ordered LIMIT the
    /// Home rail uses (see <c>HomeController.RecentFileScan</c>) — bounded, and not a time window,
    /// so a dormant library still has a shelf.
    /// </summary>
    private const int RecentFileScan = 500;

    /// <summary>The most entries the latest-chapters JSON feed will return in one answer.</summary>
    public const int MaxLatest = 50;

    /// <summary>Newest progress rows scanned to decide which series are "on deck".</summary>
    private const int RecentProgressScan = 2000;

    private const int OverviewLimit = 500;

    /// <summary>The catalogue root: a menu, not a shelf.</summary>
    public OpdsFeed Root(OpdsContext ctx)
    {
        var now = DateTime.UtcNow;
        OpdsEntry Nav(string slug, string title, string content) => new(
            $"urn:maki:opds:{slug}",
            title,
            now,
            content,
            Links: [new OpdsLink("subsection", $"{ctx.Base}/{slug}", OpdsXml.NavigationType)]);

        return new OpdsFeed(
            "urn:maki:opds:root",
            "Fōkurōru",
            now,
            OpdsFeedKind.Navigation,
            [
                new OpdsLink("self", ctx.Base, OpdsXml.NavigationType),
                new OpdsLink("start", ctx.Base, OpdsXml.NavigationType),
                new OpdsLink("search", $"{ctx.Base}/search.xml", OpdsXml.OpenSearchType),
            ],
            [
                Nav("series", localizer.Get("opds.series.title"), localizer.Get("opds.series.description")),
                new OpdsEntry(
                    "urn:maki:opds:on-deck",
                    localizer.Get("opds.onDeck.title"),
                    now,
                    localizer.Get("opds.onDeck.description"),
                    Links: [new OpdsLink("subsection", $"{ctx.Base}/on-deck", OpdsXml.AcquisitionType)]),
                new OpdsEntry(
                    "urn:maki:opds:recent",
                    localizer.Get("opds.recent.title"),
                    now,
                    localizer.Get("opds.recent.description"),
                    Links: [new OpdsLink("subsection", $"{ctx.Base}/recent", OpdsXml.AcquisitionType)]),
            ]);
    }

    /// <summary>Every series with at least one downloaded chapter, by title.</summary>
    public Task<OpdsFeed> SeriesFeedAsync(OpdsContext ctx, int page, CancellationToken ct) =>
        SeriesListAsync(ctx, page, query: null, ct);

    public Task<OpdsFeed> SearchFeedAsync(OpdsContext ctx, string query, int page, CancellationToken ct) =>
        SeriesListAsync(ctx, page, query, ct);

    private async Task<OpdsFeed> SeriesListAsync(OpdsContext ctx, int page, string? query, CancellationToken ct)
    {
        // Series with nothing downloaded are omitted: an OPDS reader has no concept of a series
        // Maki is merely tracking, so they would render as empty folders.
        var source = db.Series.AsNoTracking().Where(s => s.Chapters.Any(c => c.ChapterFileId != null));

        List<SeriesRow> rows;
        int total;
        if (query is { Length: > 0 })
        {
            // AltTitles is a JSON text column behind a value converter, so SQL cannot match it
            // exactly. The real match runs in memory over a narrow projection; SQL only narrows the
            // rows it has to load, and only for a needle LIKE and the stored JSON agree on.
            var needle = query.Trim();
            var filtered = source;
            if (SqlPrefilterable(needle))
            {
                var pattern = "%" + needle.Replace("%", @"\%").Replace("_", @"\_") + "%";
                var altIds = db.Database.SqlQuery<int>(
                    $"SELECT \"Id\" AS \"Value\" FROM \"Series\" WHERE \"AltTitles\" LIKE {pattern} ESCAPE '\\'");
                filtered = source.Where(s =>
                    EF.Functions.Like(s.SortTitle, pattern, @"\") ||
                    EF.Functions.Like(s.Title, pattern, @"\") ||
                    EF.Functions.Like(s.OriginalTitle, pattern, @"\") ||
                    EF.Functions.Like(s.AuthorStory, pattern, @"\") ||
                    EF.Functions.Like(s.AuthorArt, pattern, @"\") ||
                    altIds.Contains(s.Id));
            }

            var candidates = await filtered
                .Select(s => new
                {
                    s.Id, s.SortTitle, s.Title, s.OriginalTitle, s.AltTitles, s.AuthorStory, s.AuthorArt
                })
                .ToListAsync(ct);

            var ids = candidates
                .Where(s =>
                    Contains(s.SortTitle, needle) ||
                    Contains(s.Title, needle) ||
                    Contains(s.OriginalTitle, needle) ||
                    Contains(s.AuthorStory, needle) ||
                    Contains(s.AuthorArt, needle) ||
                    s.AltTitles.Any(a => Contains(a.Title, needle)))
                .OrderBy(s => s.SortTitle, StringComparer.Ordinal)
                .ThenBy(s => s.Id)
                .Select(s => s.Id)
                .ToList();

            total = ids.Count;
            var pageIds = ids.Skip(page * SeriesPageSize).Take(SeriesPageSize).ToList();
            var byId = (await db.Series.AsNoTracking()
                    .Where(s => pageIds.Contains(s.Id))
                    .Select(s => new SeriesRow(s.Id, s.Title, s.Overview, s.AuthorStory, s.Genres, s.CoverPath, s.Added, s.Year))
                    .ToListAsync(ct))
                .ToDictionary(r => r.Id);
            rows = [.. pageIds.Where(byId.ContainsKey).Select(id => byId[id])];
        }
        else
        {
            total = await source.CountAsync(ct);
            rows = await source
                .OrderBy(s => s.SortTitle)
                .ThenBy(s => s.Id)
                .Skip(page * SeriesPageSize)
                .Take(SeriesPageSize)
                .Select(s => new SeriesRow(s.Id, s.Title, s.Overview, s.AuthorStory, s.Genres, s.CoverPath, s.Added, s.Year))
                .ToListAsync(ct);
        }

        var entries = rows.Select(s =>
        {
            var links = new List<OpdsLink>
            {
                new("subsection", $"{ctx.Base}/series/{s.Id}", OpdsXml.AcquisitionType),
            };

            if (s.CoverPath is not null)
            {
                links.Add(new OpdsLink(OpdsXml.ImageRel, ctx.Cover(s.Id), "image/jpeg"));
                links.Add(new OpdsLink(OpdsXml.ThumbnailRel, ctx.Cover(s.Id), "image/jpeg"));
            }

            return new OpdsEntry(
                $"urn:maki:series:{s.Id}",
                s.Year is { } year ? $"{s.Title} ({year})" : s.Title,
                s.Added,
                Truncate(s.Overview),
                s.AuthorStory,
                links,
                Categories: s.Genres);
        }).ToList();

        var self = query is { Length: > 0 }
            ? $"{ctx.Base}/search?q={Uri.EscapeDataString(query)}"
            : $"{ctx.Base}/series";

        return new OpdsFeed(
            query is { Length: > 0 } ? $"urn:maki:opds:search:{query}" : "urn:maki:opds:series",
            query is { Length: > 0 }
                ? localizer.Get("opds.search.resultsTitle", new { query })
                : localizer.Get("opds.series.title"),
            DateTime.UtcNow,
            OpdsFeedKind.Navigation,
            PagingLinks(ctx, self, OpdsXml.NavigationType, page, SeriesPageSize, total),
            entries,
            total,
            SeriesPageSize,
            page * SeriesPageSize);
    }

    private static bool Contains(string? haystack, string needle) =>
        haystack is not null && haystack.Contains(needle, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Whether a SQL <c>LIKE</c> finds everything the in-memory match does. SQLite folds case for
    /// ASCII only, and the alt titles are stored with the default JSON encoder, which writes
    /// non-ASCII and <c>" \ &amp; ' + &lt; &gt; `</c> as escapes. Any other needle scans every row.
    /// One gap is accepted: OrdinalIgnoreCase also reads a dotless i or a long s as i or s.
    /// </summary>
    internal static bool SqlPrefilterable(string needle) =>
        needle.All(c => c is >= ' ' and <= '~' and not ('"' or '\\' or '&' or '\'' or '+' or '<' or '>' or '`'));

    private record SeriesRow(
        int Id, string Title, string? Overview, string? AuthorStory, List<string> Genres, string? CoverPath,
        DateTime Added, int? Year);

    /// <summary>A series' downloaded chapters, in reading order.</summary>
    /// <returns>Null when the series does not exist.</returns>
    public async Task<OpdsFeed?> ChaptersFeedAsync(OpdsContext ctx, int seriesId, int page, CancellationToken ct)
    {
        var series = await db.Series
            .AsNoTracking()
            .Where(s => s.Id == seriesId)
            .Select(s => new { s.Id, s.Title, s.CoverPath })
            .FirstOrDefaultAsync(ct);

        if (series is null)
        {
            return null;
        }

        var all = await db.Chapters
            .AsNoTracking()
            .Where(c => c.SeriesId == seriesId && c.ChapterFileId != null)
            .Select(c => new ChapterRow(
                c.Id, c.SeriesId, c.Number, c.Volume, c.Title, c.IsOneShot, c.Language,
                c.ChapterFile!.DateAdded))
            .ToListAsync(ct);

        // Ordered in memory, not in SQL: Chapter.Number is a decimal stored as REAL, and one-shots
        // carry no number and must sort last rather than first on a null.
        var ordered = ChapterOrder.Sort(all, c => c.Number, c => c.Volume, c => c.Id);

        var slice = ordered.Skip(page * ChapterPageSize).Take(ChapterPageSize).ToList();
        var entries = await ChapterEntriesAsync(
            ctx, slice, new Dictionary<int, string>(), includeSeriesTitle: false, ct);

        var links = PagingLinks(
            ctx, $"{ctx.Base}/series/{seriesId}", OpdsXml.AcquisitionType, page, ChapterPageSize, ordered.Count);

        if (series.CoverPath is not null)
        {
            links.Add(new OpdsLink(OpdsXml.ImageRel, ctx.Cover(series.Id), "image/jpeg"));
            links.Add(new OpdsLink(OpdsXml.ThumbnailRel, ctx.Cover(series.Id), "image/jpeg"));
        }

        return new OpdsFeed(
            $"urn:maki:series:{seriesId}",
            series.Title,
            DateTime.UtcNow,
            OpdsFeedKind.Acquisition,
            links,
            entries,
            ordered.Count,
            ChapterPageSize,
            page * ChapterPageSize);
    }

    /// <summary>Chapters whose files arrived most recently, newest first.</summary>
    public async Task<OpdsFeed> RecentFeedAsync(OpdsContext ctx, CancellationToken ct)
    {
        var recentFiles = await db.ChapterFiles
            .AsNoTracking()
            .OrderByDescending(f => f.DateAdded)
            .Take(RecentFileScan)
            .Select(f => new { f.Id, f.DateAdded })
            .ToListAsync(ct);

        var fileIds = recentFiles.Select(f => f.Id).ToList();
        var rows = await db.Chapters
            .AsNoTracking()
            .Where(c => c.ChapterFileId != null && fileIds.Contains(c.ChapterFileId!.Value))
            .Select(c => new ChapterRow(
                c.Id, c.SeriesId, c.Number, c.Volume, c.Title, c.IsOneShot, c.Language,
                c.ChapterFile!.DateAdded))
            .ToListAsync(ct);

        var ordered = rows
            .OrderByDescending(c => c.Updated)
            .ThenByDescending(c => c.Number)
            .Take(ShelfSize)
            .ToList();

        return await ShelfAsync(ctx, "recent", localizer.Get("opds.recent.title"), ordered, ct);
    }

    /// <summary>
    /// The chapters that arrived most recently as plain JSON, for dashboards (Home Assistant) that
    /// cannot read Atom. With <paramref name="groupBySeries"/> each series appears once, at its newest
    /// chapter, so one big download does not push every other series off a short list.
    /// <para>
    /// Re-downloads, repairs and relinked files are left out for the same reason the Home rail leaves
    /// them out: they restamp <c>DateAdded</c> without bringing anything new.
    /// </para>
    /// </summary>
    public async Task<LatestChaptersFeed> LatestChaptersAsync(
        OpdsContext ctx, int limit, bool groupBySeries, CancellationToken ct)
    {
        limit = Math.Clamp(limit, 1, MaxLatest);

        var recentFiles = await db.ChapterFiles
            .AsNoTracking()
            .Where(f => f.SourceName != "relink" && (f.ReplacedAtUtc == null || f.ReplacedAtUtc < f.DateAdded))
            .OrderByDescending(f => f.DateAdded)
            .Take(RecentFileScan)
            .Select(f => f.Id)
            .ToListAsync(ct);

        var rows = await db.Chapters
            .AsNoTracking()
            .Where(c => c.ChapterFileId != null && recentFiles.Contains(c.ChapterFileId!.Value))
            .Select(c => new ChapterRow(
                c.Id, c.SeriesId, c.Number, c.Volume, c.Title, c.IsOneShot, c.Language,
                c.ChapterFile!.DateAdded))
            .ToListAsync(ct);

        var ordered = rows
            .OrderByDescending(c => c.Updated)
            .ThenByDescending(c => c.Number ?? 0m)
            .ThenByDescending(c => c.Id)
            .ToList();

        var picked = groupBySeries
            ? ordered.GroupBy(c => c.SeriesId)
                .Select(g => (Row: g.First(), Count: g.Count()))
                .OrderByDescending(x => x.Row.Updated)
                .Take(limit)
                .ToList()
            : ordered.Take(limit).Select(c => (Row: c, Count: 1)).ToList();

        var seriesIds = picked.Select(p => p.Row.SeriesId).Distinct().ToList();
        var series = await db.Series
            .AsNoTracking()
            .Where(s => seriesIds.Contains(s.Id))
            .Select(s => new { s.Id, s.Title, s.CoverPath })
            .ToDictionaryAsync(s => s.Id, ct);

        var items = picked
            .Where(p => series.ContainsKey(p.Row.SeriesId))
            .Select(p =>
            {
                var row = p.Row;
                var owner = series[row.SeriesId];
                return new LatestChapterItem(
                    row.SeriesId, owner.Title, row.Id,
                    ChapterLabel.For(row.Number, row.Volume, row.Title, row.IsOneShot),
                    row.Number, row.Volume, row.Language,
                    DateTime.SpecifyKind(row.Updated, DateTimeKind.Utc), p.Count,
                    owner.CoverPath is null ? null : ctx.Cover(owner.Id));
            })
            .ToList();

        return new LatestChaptersFeed(DateTime.UtcNow, items.Count, items);
    }

    /// <summary>The series whose banked chapters were released last, or null when none has been. Global filters apply.</summary>
    public async Task<LatestBankedFeed?> LatestBankedAsync(OpdsContext ctx, CancellationToken ct)
    {
        var latest = await db.Chapters
            .AsNoTracking()
            .Where(c => c.BankReleasedAt != null)
            .OrderByDescending(c => c.BankReleasedAt)
            .Select(c => new { c.SeriesId, ReleasedAt = c.BankReleasedAt!.Value })
            .FirstOrDefaultAsync(ct);
        if (latest is null)
        {
            return null;
        }

        var series = await db.Series
            .AsNoTracking()
            .Where(s => s.Id == latest.SeriesId)
            .Select(s => new { s.Id, s.Title, s.CoverPath })
            .FirstOrDefaultAsync(ct);
        return series is null
            ? null
            : new LatestBankedFeed(
                series.Id, series.Title, DateTime.SpecifyKind(latest.ReleasedAt, DateTimeKind.Utc),
                series.CoverPath is null ? null : ctx.Cover(series.Id));
    }

    /// <summary>
    /// Library totals as JSON. Runs with the global filters on, so a token whose owner holds only some
    /// root folders gets the numbers for those folders and nothing else.
    /// </summary>
    public async Task<LibraryTotalsFeed> LibraryTotalsAsync(CancellationToken ct)
    {
        var files = db.ChapterFiles.AsNoTracking();
        return new LibraryTotalsFeed(
            DateTime.UtcNow,
            await db.Series.AsNoTracking().CountAsync(ct),
            await db.Chapters.AsNoTracking().CountAsync(c => c.ChapterFileId != null, ct),
            await db.Chapters.AsNoTracking().CountAsync(ct),
            await files.CountAsync(ct),
            // Sum over an empty table is NULL in SQL, hence the nullable projection.
            await files.SumAsync(f => (long?)f.PageCount, ct) ?? 0,
            await files.SumAsync(f => (long?)f.Size, ct) ?? 0);
    }

    /// <summary>
    /// The next unread chapter of each series read recently. Resolved through
    /// <see cref="ContinueReadingService"/> so the feed can never disagree with what the app's own
    /// Continue button opens.
    /// </summary>
    public async Task<OpdsFeed> OnDeckFeedAsync(OpdsContext ctx, CancellationToken ct)
    {
        var seriesOrder = await RecentSeriesAsync(ct);

        var next = await continueReading.NextForAsync(seriesOrder.Select(x => x.SeriesId).ToList(), ct);
        var chapterIds = seriesOrder
            .Select(x => next.GetValueOrDefault(x.SeriesId)?.ChapterId)
            .OfType<int>()
            .ToList();

        var byId = (await db.Chapters
                .AsNoTracking()
                .Where(c => chapterIds.Contains(c.Id))
                .Select(c => new ChapterRow(
                    c.Id, c.SeriesId, c.Number, c.Volume, c.Title, c.IsOneShot, c.Language,
                    c.ChapterFile!.DateAdded))
                .ToListAsync(ct))
            .ToDictionary(c => c.Id);

        // Series order, not chapter order: the shelf is "what you were reading", most recent first.
        var ordered = chapterIds.Select(byId.GetValueOrDefault).OfType<ChapterRow>().ToList();

        return await ShelfAsync(ctx, "on-deck", localizer.Get("opds.onDeck.title"), ordered, ct);
    }

    private async Task<List<(int SeriesId, DateTime Last)>> RecentSeriesAsync(CancellationToken ct)
    {
        var recent = await db.ChapterProgress
            .AsNoTracking()
            .OwnedByScopeUser(db)
            .OrderByDescending(p => p.UpdatedAt)
            .Take(RecentProgressScan)
            .Select(p => new { p.SeriesId, p.UpdatedAt })
            .ToListAsync(ct);

        return recent
            .GroupBy(p => p.SeriesId)
            .Select(g => (SeriesId: g.Key, Last: g.Max(p => p.UpdatedAt)))
            .OrderByDescending(x => x.Last)
            .Take(ShelfSize)
            .ToList();
    }

    /// <summary>The series being read with their downloaded chapters in reading order and a read flag, for a device that fetches ahead.</summary>
    public async Task<IReadOnlyList<DeviceSeries>> DeviceShelfAsync(IReadOnlyList<int>? only, CancellationToken ct)
    {
        var recent = only is { Count: > 0 }
            ? only.Distinct().Select(id => (SeriesId: id, Last: DateTime.UtcNow)).ToList()
            : await RecentSeriesAsync(ct);
        var ids = recent.Select(r => r.SeriesId).ToList();

        var titles = await db.Series.AsNoTracking()
            .Where(s => ids.Contains(s.Id))
            .Select(s => new { s.Id, s.Title, s.AuthorStory, s.AuthorArt, s.Overview, s.Genres })
            .ToDictionaryAsync(s => s.Id, ct);

        var done = (await db.ChapterProgress.AsNoTracking().OwnedByScopeUser(db)
                .Where(p => ids.Contains(p.SeriesId) && p.Completed && p.UnreadAt == null)
                .Select(p => p.ChapterId)
                .ToListAsync(ct))
            .ToHashSet();

        var rows = await db.Chapters.AsNoTracking()
            .Where(c => ids.Contains(c.SeriesId) && c.ChapterFileId != null)
            .Select(c => new ChapterRow(
                c.Id, c.SeriesId, c.Number, c.Volume, c.Title, c.IsOneShot, c.Language,
                c.ChapterFile!.DateAdded))
            .ToListAsync(ct);

        var bySeries = rows.GroupBy(r => r.SeriesId).ToDictionary(g => g.Key, g => g.ToList());
        return recent
            .Where(r => titles.ContainsKey(r.SeriesId))
            .Select(r =>
            {
                var series = titles[r.SeriesId];
                var authors = string.Join(", ", new[] { series.AuthorStory, series.AuthorArt }
                    .Where(a => !string.IsNullOrWhiteSpace(a)).Distinct());
                return new DeviceSeries(
                    r.SeriesId, series.Title,
                    authors.Length == 0 ? null : authors,
                    Truncate(series.Overview),
                    series.Genres is { Count: > 0 } ? string.Join(", ", series.Genres) : null,
                    ChapterOrder.Sort(bySeries.GetValueOrDefault(r.SeriesId) ?? [], c => c.Number, c => c.Volume, c => c.Id)
                        .Select(c => new DeviceChapter(
                            c.Id, ChapterLabel.For(c.Number, c.Volume, c.Title, c.IsOneShot), c.Number, done.Contains(c.Id)))
                        .ToList());
            })
            .ToList();
    }

    /// <summary>Every series with at least one downloaded chapter, for a device to pick which ones to keep.</summary>
    public async Task<IReadOnlyList<DeviceTitle>> DeviceTitlesAsync(CancellationToken ct)
    {
        var counts = await db.Chapters.AsNoTracking()
            .Where(c => c.ChapterFileId != null)
            .GroupBy(c => c.SeriesId)
            .Select(g => new { SeriesId = g.Key, Count = g.Count(), Added = g.Max(c => c.ChapterFile!.DateAdded) })
            .ToDictionaryAsync(g => g.SeriesId, ct);

        var lastRead = (await db.ChapterProgress.AsNoTracking().OwnedByScopeUser(db)
                .GroupBy(p => p.SeriesId)
                .Select(g => new { SeriesId = g.Key, Last = g.Max(p => p.UpdatedAt) })
                .ToListAsync(ct))
            .ToDictionary(g => g.SeriesId, g => new DateTimeOffset(DateTime.SpecifyKind(g.Last, DateTimeKind.Utc)).ToUnixTimeSeconds());

        var titles = await db.Series.AsNoTracking()
            .Select(s => new { s.Id, s.Title })
            .ToListAsync(ct);

        return titles
            .Where(s => counts.ContainsKey(s.Id))
            .OrderBy(s => s.Title, StringComparer.CurrentCultureIgnoreCase)
            .Take(2000)
            .Select(s => new DeviceTitle(
                s.Id, s.Title, counts[s.Id].Count,
                new DateTimeOffset(DateTime.SpecifyKind(counts[s.Id].Added, DateTimeKind.Utc)).ToUnixTimeSeconds(),
                lastRead.GetValueOrDefault(s.Id)))
            .ToList();
    }

    private async Task<OpdsFeed> ShelfAsync(
        OpdsContext ctx, string slug, string title, IReadOnlyList<ChapterRow> rows, CancellationToken ct)
    {
        var seriesIds = rows.Select(r => r.SeriesId).Distinct().ToList();
        var titles = await db.Series
            .AsNoTracking()
            .Where(s => seriesIds.Contains(s.Id))
            .Select(s => new { s.Id, s.Title })
            .ToDictionaryAsync(s => s.Id, s => s.Title, ct);

        var entries = await ChapterEntriesAsync(ctx, rows, titles, includeSeriesTitle: true, ct);

        return new OpdsFeed(
            $"urn:maki:opds:{slug}",
            title,
            DateTime.UtcNow,
            OpdsFeedKind.Acquisition,
            [
                new OpdsLink("self", $"{ctx.Base}/{slug}", OpdsXml.AcquisitionType),
                new OpdsLink("start", ctx.Base, OpdsXml.NavigationType),
            ],
            entries);
    }

    /// <summary>
    /// Turns chapter rows into acquisition entries: a CBZ download link, an OPDS-PSE streaming
    /// link, and a poster.
    /// <para>
    /// A chapter whose slice cannot be resolved — file gone, archive unreadable — is dropped
    /// rather than listed: PSE has no way to express an unknown page count, and an entry that
    /// 404s on page 0 is worse than an absent one.
    /// </para>
    /// </summary>
    private async Task<List<OpdsEntry>> ChapterEntriesAsync(
        OpdsContext ctx,
        IReadOnlyList<ChapterRow> rows,
        IReadOnlyDictionary<int, string> seriesTitles,
        bool includeSeriesTitle,
        CancellationToken ct)
    {
        if (rows.Count == 0)
        {
            return [];
        }

        var ids = rows.Select(r => r.Id).ToList();
        var slices = await reader.SlicesAsync(ids, ct);

        var progress = await db.ChapterProgress
            .AsNoTracking()
            .Where(p => ids.Contains(p.ChapterId))
            .Select(p => new { p.ChapterId, p.PageIndex, p.Completed, p.UpdatedAt })
            .ToDictionaryAsync(p => p.ChapterId, ct);

        var ambiguous = AmbiguousWithoutLanguage(rows);

        var entries = new List<OpdsEntry>(rows.Count);
        foreach (var row in rows)
        {
            if (!slices.TryGetValue(row.Id, out var slice))
            {
                continue;
            }

            var label = ChapterLabel.For(row.Number, row.Volume, row.Title, row.IsOneShot);
            if (ambiguous.Contains(Identity(row)))
            {
                label = $"{label} [{row.Language}]";
            }

            var name = includeSeriesTitle && seriesTitles.TryGetValue(row.SeriesId, out var seriesTitle)
                ? $"{seriesTitle} — {label}"
                : label;

            int? lastRead = null;
            DateTime? lastReadDate = null;
            if (progress.TryGetValue(row.Id, out var saved))
            {
                lastRead = saved.Completed
                    ? slice.PageCount
                    : Math.Min(saved.PageIndex + 1, slice.PageCount);
                lastReadDate = saved.UpdatedAt;
            }

            var mimeType = OpdsXml.MimeType(slice.ArchivePath);
            var links = new List<OpdsLink>
            {
                // open-access as well as plain acquisition: readers that only look for the
                // open-access relation (there is no purchase model here) otherwise show no
                // download button at all.
                new(OpdsXml.AcquisitionRel, $"{ctx.Base}/chapter/{row.Id}/file",
                    mimeType, Length: slice.ArchiveSize),
                new(OpdsXml.OpenAccessRel, $"{ctx.Base}/chapter/{row.Id}/file",
                    mimeType, Length: slice.ArchiveSize),
                new(OpdsXml.ThumbnailRel, ctx.Cover(row.SeriesId), "image/jpeg"),
            };

            entries.Add(new OpdsEntry(
                $"urn:maki:chapter:{row.Id}",
                name,
                row.Updated,
                Links: links,
                Stream: new OpdsPseStream(
                    // {pageNumber} is substituted by the client and must survive verbatim.
                    $"{ctx.Base}/chapter/{row.Id}/page/{{pageNumber}}",
                    slice.PageCount,
                    lastRead,
                    lastReadDate)));
        }

        return entries;
    }

    /// <summary>
    /// Chapter identities that appear more than once in this feed page under more than one
    /// language, and so need the language spelled out.
    /// <para>
    /// A multi-language library holds one <c>Chapter</c> row per language — identity is
    /// <c>(Number, Language)</c> — and <see cref="ChapterLabel"/> renders only the number. Left
    /// alone, a feed shows two entries both called "Ch.1" with no way to tell which is which.
    /// Decided per feed page rather than per series so it costs no extra query, and so a
    /// single-language library never sees a language tag it doesn't need.
    /// </para>
    /// </summary>
    private static HashSet<(int, decimal?, int?, bool)> AmbiguousWithoutLanguage(
        IReadOnlyList<ChapterRow> rows) =>
        rows.GroupBy(Identity)
            .Where(g => g.Select(r => r.Language).Distinct().Count() > 1)
            .Select(g => g.Key)
            .ToHashSet();

    private static (int, decimal?, int?, bool) Identity(ChapterRow row) =>
        (row.SeriesId, row.Number, row.Volume, row.IsOneShot);

    /// <summary>Self plus the next/previous pair, omitted at the ends so readers stop paging.</summary>
    private static List<OpdsLink> PagingLinks(
        OpdsContext ctx, string self, string type, int page, int pageSize, int total)
    {
        var separator = self.Contains('?') ? '&' : '?';
        var links = new List<OpdsLink>
        {
            new("self", page == 0 ? self : $"{self}{separator}page={page}", type),
            new("start", ctx.Base, OpdsXml.NavigationType),
        };

        if (page > 0)
        {
            links.Add(new OpdsLink("previous",
                page - 1 == 0 ? self : $"{self}{separator}page={page - 1}", type));
        }

        if ((page + 1) * pageSize < total)
        {
            links.Add(new OpdsLink("next", $"{self}{separator}page={page + 1}", type));
        }

        return links;
    }

    private static string? Truncate(string? text) =>
        text is { Length: > OverviewLimit } ? text[..OverviewLimit].TrimEnd() + "…" : text;

    private record ChapterRow(
        int Id, int SeriesId, decimal? Number, int? Volume, string? Title, bool IsOneShot,
        string Language, DateTime Updated);
}
