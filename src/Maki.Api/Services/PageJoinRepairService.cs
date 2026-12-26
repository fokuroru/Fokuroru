using Maki.Api.Configuration;
using Maki.Core.Entities;
using Maki.Core.Images;
using Maki.Core.Reading;
using Maki.Core.Import;
using Maki.Data;
using Microsoft.EntityFrameworkCore;

namespace Maki.Api.Services;

/// <summary>
/// Joins pages in archives that reached the library still cut into pieces, once. It runs in the
/// background after startup, keeps each original as <c>.bak</c>, and moves reading positions onto
/// the new page numbers. Later arrivals are joined on their way in.
/// </summary>
public class PageJoinRepairService(
    IServiceScopeFactory scopes,
    ReaderArchiveCache archives,
    ILogger<PageJoinRepairService> logger,
    AppPaths? paths = null) : BackgroundService
{
    public const string MarkerKey = "library.cutPagesJoined";

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            await Task.Delay(TimeSpan.FromMinutes(1), stoppingToken);
            await RunOnceAsync(stoppingToken);
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Joining cut pages stopped; it starts again after the next restart");
        }
    }

    public async Task RunOnceAsync(CancellationToken ct)
    {
        using var scope = scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<MakiDbContext>();
        if (await db.AppConfig.AnyAsync(c => c.Key == MarkerKey, ct)) return;

        var files = await (
                from f in db.ChapterFiles.IgnoreQueryFilters()
                join s in db.Series.IgnoreQueryFilters() on f.SeriesId equals s.Id
                join r in db.RootFolders.IgnoreQueryFilters() on s.RootFolderId equals r.Id
                select new { f.Id, f.SeriesId, f.RelativePath, Root = r.Path })
            .ToListAsync(ct);

        var joined = 0;
        var complete = true;
        foreach (var file in files)
        {
            ct.ThrowIfCancellationRequested();
            if (!ComicFile.IsCbz(file.RelativePath)) continue;
            if (!Directory.Exists(file.Root))
            {
                complete = false;
                continue;
            }

            var path = Path.Combine(file.Root, file.RelativePath);
            if (!File.Exists(path)) continue;

            try
            {
                using var seriesLock = await SeriesLocks.SeriesAsync(file.SeriesId, ct);
                if (await RepairAsync(file.Id, path, ct)) joined++;
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                logger.LogWarning(ex, "Could not join cut pages in {File}", path);
            }
        }

        if (complete)
        {
            db.AppConfig.Add(new AppConfigEntry { Key = MarkerKey, Value = joined.ToString() });
            await db.SaveChangesAsync(ct);
        }

        logger.LogInformation("Joined cut pages in {Count} of {Total} library files", joined, files.Count);
    }

    private async Task<bool> RepairAsync(int fileId, string path, CancellationToken ct)
    {
        using var scope = scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<MakiDbContext>();
        var file = await db.ChapterFiles.IgnoreQueryFilters().FirstOrDefaultAsync(f => f.Id == fileId, ct);
        if (file is null) return false;

        var chapters = await db.Chapters.IgnoreQueryFilters().Where(c => c.ChapterFileId == fileId).ToListAsync(ct);
        var ids = chapters.Select(c => c.Id).ToList();
        var progress = await db.ChapterProgress.IgnoreQueryFilters().Where(p => ids.Contains(p.ChapterId)).ToListAsync(ct);
        var bookmarks = await db.ReaderBookmarks.IgnoreQueryFilters().Where(b => ids.Contains(b.ChapterId)).ToListAsync(ct);

        // shortcut: positions inside a shared archive are counted from each chapter's start, so such a
        // file is left alone once someone has a position in it. Map per chapter if that ever happens.
        if (chapters.Count > 1 && (progress.Count > 0 || bookmarks.Count > 0))
        {
            logger.LogWarning("Not joining {File}: several chapters share it and hold reading positions", path);
            return false;
        }

        var join = await PageJoiner.JoinAsync(path, keepOriginal: true, ct);
        if (join is null) return false;

        int Moved(int page) => join.NewIndex[Math.Clamp(page, 0, join.NewIndex.Count - 1)];

        file.Size = new FileInfo(path).Length;
        file.PageCount = join.PageCount;
        file.MeasuredAtUtc = null;
        file.ResetConversion();
        if (chapters.Count == 1) chapters[0].PageCount = join.PageCount;

        foreach (var row in progress)
        {
            row.PageIndex = Moved(row.PageIndex);
            if (row.PageCount > 0) row.PageCount = join.PageCount;
        }

        // Replaced, not edited: two pieces of one page would collide on the unique index.
        db.ReaderBookmarks.RemoveRange(bookmarks);
        db.ReaderBookmarks.AddRange(bookmarks
            .GroupBy(b => (b.UserId, Page: Moved(b.PageIndex)))
            .Select(g => new ReaderBookmark
            {
                UserId = g.Key.UserId,
                SeriesId = g.First().SeriesId,
                ChapterId = g.First().ChapterId,
                PageIndex = g.Key.Page,
                CreatedAt = g.Min(b => b.CreatedAt),
            }));

        // Keyed by page number, so they are scanned again.
        db.ChapterCredits.RemoveRange(await db.ChapterCredits.IgnoreQueryFilters().Where(c => ids.Contains(c.ChapterId)).ToListAsync(ct));
        db.ChapterCreditNotices.RemoveRange(await db.ChapterCreditNotices.IgnoreQueryFilters().Where(c => ids.Contains(c.ChapterId)).ToListAsync(ct));
        db.ChapterFilePageHashes.RemoveRange(await db.ChapterFilePageHashes.IgnoreQueryFilters().Where(h => h.ChapterFileId == fileId).ToListAsync(ct));
        await db.SaveChangesAsync(ct);

        archives.Invalidate(fileId);
        if (paths is not null)
        {
            var cache = Path.Combine(paths.ReaderCacheDir, fileId.ToString());
            if (Directory.Exists(cache)) Directory.Delete(cache, true);
        }

        logger.LogInformation("Joined cut pages in {File}: {Before} to {After} pages", path, join.NewIndex.Count, join.PageCount);
        return true;
    }
}
