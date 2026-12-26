using System.IO.Compression;
using System.Text;
using Maki.Core.Images;

namespace Maki.Core.Tests;

public sealed class PageJoinerTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("join").FullName;

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    private static List<(int Width, int Height)> Sizes(int width, params int[] heights) =>
        heights.Select(h => (width, h)).ToList();

    private static List<(int Width, int Height)> Repeat(int times, List<(int, int)> page) =>
        Enumerable.Range(0, times).SelectMany(_ => page).ToList();

    private static int[] Counts(List<(int Width, int Height)> sizes) =>
        PageJoiner.Plan(sizes).Select(g => g.Count).ToArray();

    // Smoking Behind the Supermarket with You ch.69
    [Fact]
    public void Pages_cut_in_three_are_joined() =>
        Assert.Equal([3, 3, 3, 3], Counts(Repeat(4, Sizes(2160, 1500, 1500, 100))));

    // Ko Iu no ga Ii ch.35: a spread in the middle and a whole page at the end
    [Fact]
    public void An_odd_page_does_not_cancel_the_chapter()
    {
        List<(int, int)> sizes = [.. Repeat(3, Sizes(1200, 1500, 207)), (1400, 996),
            .. Repeat(3, Sizes(1200, 1500, 207)), (1200, 1500)];

        Assert.Equal([2, 2, 2, 1, 2, 2, 2, 1], Counts(sizes));
    }

    [Fact]
    public void A_full_slice_credit_page_between_cut_pages_only_spoils_itself()
    {
        List<(int, int)> sizes = [.. Repeat(3, Sizes(100, 70, 70, 5)), (90, 70), (90, 140)];

        Assert.Equal([3, 3, 3, 1, 1], Counts(sizes));
    }

    // What's Wrong With This Family ch.34: a webtoon
    [Fact]
    public void A_webtoon_is_left_alone()
    {
        var sizes = Sizes(720, 1500, 1500, 1500, 1500, 1500, 1500, 310, 1500, 1500, 1500, 1500, 1500, 1080,
            1500, 1500, 1500, 1500, 1500, 1370, 1500, 1500, 1500, 1500, 1500, 1500, 95, 1500, 1500, 1500, 517);

        Assert.All(Counts(sizes), c => Assert.Equal(1, c));
        Assert.False(PageJoiner.LooksCut(sizes));
    }

    [Theory]
    [InlineData(800, 1000, 800, 200, true)]
    [InlineData(800, 1000, 800, 600, false)]
    [InlineData(800, 1000, 700, 200, false)]
    [InlineData(800, 3000, 800, 200, false)]
    [InlineData(800, 300, 800, 100, false)]
    public void A_single_strip_goes_back_under_its_page(int pw, int ph, int sw, int sh, bool joined) =>
        Assert.Equal(joined ? [2] : [1, 1], Counts([(pw, ph), (sw, sh)]));

    [Fact]
    public void Ordinary_pages_are_left_alone() =>
        Assert.All(Counts(Sizes(100, 145, 145, 145, 145, 145)), c => Assert.Equal(1, c));

    [Fact]
    public void Cut_pages_are_reported()
    {
        Assert.True(PageJoiner.LooksCut(Repeat(3, Sizes(2160, 1500, 1500, 100))));
        Assert.False(PageJoiner.LooksCut(Sizes(100, 145, 145, 145)));
    }

    private string Cbz(params (string Name, byte[] Bytes)[] pages)
    {
        var path = Path.Combine(_dir, "a.cbz");
        using var zip = ZipFile.Open(path, ZipArchiveMode.Create);
        foreach (var (name, bytes) in pages)
        {
            using var page = zip.CreateEntry(name).Open();
            page.Write(bytes);
        }

        using var info = zip.CreateEntry("ComicInfo.xml").Open();
        info.Write(Encoding.UTF8.GetBytes($"<ComicInfo><PageCount>{pages.Length}</PageCount></ComicInfo>"));
        return path;
    }

    private static byte[] Png(int width, int height) =>
        new Raster(width, height, new Rgba(200, 200, 200), 3).EncodePng();

    [Fact]
    public async Task Rewrites_the_archive_and_says_where_each_page_went()
    {
        var path = Cbz(("001.png", Png(400, 500)), ("002.png", Png(400, 100)), ("003.png", Png(400, 500)));
        var original = File.ReadAllBytes(path);

        var join = await PageJoiner.JoinAsync(path, keepOriginal: true);

        Assert.Equal([0, 0, 1], join!.NewIndex);
        Assert.Equal(2, join.PageCount);
        Assert.Equal(original, File.ReadAllBytes(path + ".bak"));
        using var zip = ZipFile.OpenRead(path);
        Assert.Equal(["001.webp", "003.png", "ComicInfo.xml"], zip.Entries.Select(e => e.Name));
        using var page = new MemoryStream();
        using (var stream = zip.GetEntry("001.webp")!.Open()) stream.CopyTo(page);
        Assert.Equal(600, ImageCodec.Identify(page.ToArray()).Height);
        using var reader = new StreamReader(zip.GetEntry("ComicInfo.xml")!.Open());
        Assert.Contains("<PageCount>2</PageCount>", reader.ReadToEnd());
    }

    [Fact]
    public async Task A_page_that_does_not_decode_is_kept_as_it_is()
    {
        var avif = new byte[256];
        avif[3] = 0x1C;
        "ftypavif"u8.CopyTo(avif.AsSpan(4));
        var path = Cbz(("001.png", Png(400, 500)), ("002.avif", avif));
        var original = File.ReadAllBytes(path);

        Assert.Null(await PageJoiner.JoinAsync(path, keepOriginal: false));
        Assert.Equal(original, File.ReadAllBytes(path));
    }
}
