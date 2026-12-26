using System.IO.Compression;
using Maki.Api.Services;
using Maki.Core.Entities;
using Maki.Core.Images;
using Microsoft.Extensions.Logging.Abstractions;

namespace Maki.Api.Tests;

public sealed class PageJoinRepairServiceTests : IDisposable
{
    private readonly TestDb _db = new();
    private readonly string _root = Directory.CreateTempSubdirectory("pagejoin").FullName;

    public void Dispose()
    {
        _db.Dispose();
        Directory.Delete(_root, recursive: true);
    }

    private PageJoinRepairService Service() => new(
        _db.ScopeFactory(),
        new ReaderArchiveCache(NullLogger<ReaderArchiveCache>.Instance),
        NullLogger<PageJoinRepairService>.Instance);

    [Fact]
    public async Task Joins_an_existing_chapter_and_moves_reading_positions_with_it()
    {
        var seriesId = _db.SeedSeries("S");
        var path = Path.Combine(_root, "S", "c1.cbz");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        using (var zip = ZipFile.Open(path, ZipArchiveMode.Create))
        {
            // Three pages, each cut 70 + 70 + 5.
            for (var i = 0; i < 9; i++)
            {
                using var page = zip.CreateEntry($"{i:000}.png").Open();
                page.Write(new Raster(100, i % 3 == 2 ? 5 : 70, new Rgba(200, 200, 200), 3).EncodePng());
            }
        }

        int chapterId;
        using (var db = _db.NewContext())
        {
            db.RootFolders.Single().Path = _root;
            var file = new ChapterFile { SeriesId = seriesId, RelativePath = Path.Combine("S", "c1.cbz"), PageCount = 9 };
            db.ChapterFiles.Add(file);
            db.SaveChanges();
            var chapter = new Chapter { SeriesId = seriesId, Number = 1, Language = "en", ChapterFileId = file.Id, PageCount = 9 };
            db.Chapters.Add(chapter);
            db.SaveChanges();
            chapterId = chapter.Id;
            db.ChapterProgress.Add(new ChapterProgress { UserId = 1, SeriesId = seriesId, ChapterId = chapterId, PageIndex = 7, PageCount = 9 });
            // Two bookmarks on pieces of one page become one.
            db.ReaderBookmarks.Add(new ReaderBookmark { UserId = 1, SeriesId = seriesId, ChapterId = chapterId, PageIndex = 3 });
            db.ReaderBookmarks.Add(new ReaderBookmark { UserId = 1, SeriesId = seriesId, ChapterId = chapterId, PageIndex = 4 });
            db.SaveChanges();
        }

        await Service().RunOnceAsync(CancellationToken.None);

        using var after = _db.NewContext();
        var progress = after.ChapterProgress.Single();
        Assert.Equal((2, 3), (progress.PageIndex, progress.PageCount));
        Assert.Equal(1, after.ReaderBookmarks.Single().PageIndex);
        Assert.Equal(3, after.ChapterFiles.Single().PageCount);
        Assert.Equal(new FileInfo(path).Length, after.ChapterFiles.Single().Size);
        Assert.Equal(3, after.Chapters.Single().PageCount);
        Assert.True(File.Exists(path + ".bak"));
        Assert.Contains(after.AppConfig, c => c.Key == PageJoinRepairService.MarkerKey);
    }

    [Fact]
    public async Task Waits_for_a_library_folder_that_is_not_there()
    {
        var seriesId = _db.SeedSeries("S");
        using (var db = _db.NewContext())
        {
            db.ChapterFiles.Add(new ChapterFile { SeriesId = seriesId, RelativePath = "S/c1.cbz" });
            db.SaveChanges();
        }

        await Service().RunOnceAsync(CancellationToken.None);

        using var after = _db.NewContext();
        Assert.DoesNotContain(after.AppConfig, c => c.Key == PageJoinRepairService.MarkerKey);
    }
}
