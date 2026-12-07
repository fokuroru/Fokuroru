using Maki.Api.Dtos;
using Maki.Core.Entities;
using Maki.Core.Reading;
using Maki.Data;
using Microsoft.EntityFrameworkCore;

namespace Maki.Api.Services;

/// <summary>One series on Home's rail of new chapters for series the reader had caught up on.</summary>
/// <param name="ChapterId">The oldest of the new chapters still unread, for the card's Read button.</param>
/// <param name="NewChapterCount">New chapters still unread and on disk.</param>
public record HomeFreshItem(
    int SeriesId,
    string SeriesTitle,
    string? CoverUrl,
    int ChapterId,
    string ChapterLabel,
    int NewChapterCount,
    DateTime DiscoveredAt,
    string? SpineColor);

/// <summary>
/// The chapters that arrived for series the caller was up to date on.
/// <para>
/// A chapter counts when sync first listed it as a new release (<see cref="Chapter.DiscoveredAt"/>,
/// null for backfill), within <see cref="Window"/>, it is on disk, and the caller has not read it.
/// The series must have been up to date <em>before</em> those arrived: every main chapter below
/// the fresh set read (whether or not it was downloaded), and only fresh chapters before the first unread gap count, and the series still running. Reading or deleting a fresh chapter takes it
/// off the rail; once nothing fresh is left the series leaves too.
/// </para>
/// </summary>
public class FreshChaptersService(MakiDbContext db, Maki.Core.Configuration.IAppSettings? settings = null)
{
    public static readonly TimeSpan Window = TimeSpan.FromDays(7);

    public async Task<IReadOnlyList<HomeFreshItem>> RailAsync(DateTime now, int limit, CancellationToken ct)
    {
        var cutoff = now - Window;

        var fresh = await db.Chapters
            .AsNoTracking()
            .Where(c => c.DiscoveredAt != null && c.DiscoveredAt >= cutoff && c.ChapterFileId != null)
            .Select(c => new { c.Id, c.SeriesId, c.Number, c.Volume, c.Title, c.IsOneShot, DiscoveredAt = c.DiscoveredAt!.Value })
            .ToListAsync(ct);
        // Held back until enough pages are waiting; the release job moves their discovery date when they come out.
        var banked = await ChapterBanking.BankedForCallerAsync(db, settings, null, ct);
        fresh = fresh
            .Where(c => ReadingStatuses.IsMain(c.Number) && banked.GetValueOrDefault(c.SeriesId)?.Contains(c.Id) != true)
            .ToList();
        if (fresh.Count == 0)
        {
            return [];
        }

        var seriesIds = fresh.Select(c => c.SeriesId).Distinct().ToList();
        var series = await db.Series
            .AsNoTracking()
            .Where(s => seriesIds.Contains(s.Id))
            .Select(s => new { s.Id, s.Title, s.Status, s.CoverPath, s.LastMetadataRefresh, s.SpineColor })
            .ToDictionaryAsync(s => s.Id, ct);

        // Read by number, in any language and whether or not the file survived: history, as in
        // SeriesReadingService.
        var readNumbers = (await (from p in db.ChapterProgress
                                  join c in db.Chapters on p.ChapterId equals c.Id
                                  where p.Completed && seriesIds.Contains(c.SeriesId)
                                  select new { c.SeriesId, c.Number }).ToListAsync(ct))
            .Where(x => ReadingStatuses.IsMain(x.Number))
            .GroupBy(x => x.SeriesId)
            .ToDictionary(g => g.Key, g => g.Select(x => x.Number!.Value).ToHashSet());

        // Every listed main chapter, readable or not: one that isn't fresh (not downloaded, banked)
        // still has to be read for the reader to count as caught up past it.
        var listed = (await db.Chapters
                .AsNoTracking()
                .Where(c => seriesIds.Contains(c.SeriesId) && c.Number != null)
                .Select(c => new { c.SeriesId, c.Number })
                .ToListAsync(ct))
            .Where(x => ReadingStatuses.IsMain(x.Number))
            .GroupBy(x => x.SeriesId)
            .ToDictionary(g => g.Key, g => g.Select(x => x.Number!.Value).ToHashSet());

        var items = new List<(HomeFreshItem Item, DateTime At)>();
        foreach (var group in fresh.GroupBy(c => c.SeriesId))
        {
            if (!series.TryGetValue(group.Key, out var s))
            {
                continue;
            }

            var read = readNumbers.GetValueOrDefault(group.Key) ?? [];
            var freshNumbers = group.Select(c => c.Number!.Value).ToHashSet();
            var others = (listed.GetValueOrDefault(group.Key) ?? []).Where(n => !freshNumbers.Contains(n)).ToList();
            var firstFresh = freshNumbers.Min();
            var before = ReadingStatuses.For(s.Status, others.Where(n => n < firstFresh).ToHashSet(), read);
            if (before != ReadingStatus.UpToDate)
            {
                continue;
            }

            // Stop at the first unread chapter that isn't fresh: nothing past a gap is offered.
            var gap = others.Where(n => n > firstFresh && !read.Contains(n)).DefaultIfEmpty(decimal.MaxValue).Min();
            var unread = group.Where(c => !read.Contains(c.Number!.Value) && c.Number < gap).OrderBy(c => c.Number).ToList();
            if (unread.Count == 0)
            {
                continue;
            }

            var first = unread[0];
            items.Add((new HomeFreshItem(
                s.Id,
                s.Title,
                SeriesDto.CoverUrlFor(s.Id, s.CoverPath, s.LastMetadataRefresh),
                first.Id,
                ChapterLabel.For(first.Number, first.Volume, first.Title, first.IsOneShot),
                unread.Count,
                unread.Max(c => c.DiscoveredAt),
                s.SpineColor), unread.Max(c => c.DiscoveredAt)));
        }

        return items.OrderByDescending(i => i.At).Take(limit).Select(i => i.Item).ToList();
    }
}
