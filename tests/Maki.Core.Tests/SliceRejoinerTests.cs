using System.IO.Compression;
using System.Text;
using Maki.Core.Images;

namespace Maki.Core.Tests;

public sealed class SliceRejoinerTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("rejoin").FullName;

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    private string Cbz(params (int Width, int Height)[] sizes)
    {
        var path = Path.Combine(_dir, "a.cbz");
        using var zip = ZipFile.Open(path, ZipArchiveMode.Create);
        for (var i = 0; i < sizes.Length; i++)
        {
            using var page = zip.CreateEntry($"{i + 1:000}.png").Open();
            page.Write(new Raster(sizes[i].Width, sizes[i].Height, new Rgba(200, 200, 200), 3).EncodePng());
        }

        using var info = zip.CreateEntry("ComicInfo.xml").Open();
        info.Write(Encoding.UTF8.GetBytes($"<ComicInfo><PageCount>{sizes.Length}</PageCount></ComicInfo>"));
        return path;
    }

    private static List<(string Name, int Width, int Height)> Pages(string path)
    {
        using var zip = ZipFile.OpenRead(path);
        return zip.Entries.Where(e => !e.Name.EndsWith(".xml")).Select(e =>
        {
            using var bytes = new MemoryStream();
            using (var stream = e.Open()) stream.CopyTo(bytes);
            var header = ImageCodec.Identify(bytes.ToArray());
            return (e.Name, header.Width, header.Height);
        }).ToList();
    }

    [Fact]
    public void Rejoins_sliced_pages_and_keeps_the_original()
    {
        var path = Cbz((100, 60), (100, 60), (100, 25), (100, 60), (100, 60), (100, 25),
            (100, 60), (100, 60), (100, 25), (90, 50));
        var original = File.ReadAllBytes(path);

        Assert.True(SliceRejoiner.TryRejoin(path));

        Assert.Equal(
            [("001.webp", 100, 145), ("004.webp", 100, 145), ("007.webp", 100, 145), ("010.png", 90, 50)],
            Pages(path));
        Assert.Equal(original, File.ReadAllBytes(path + ".bak"));
        using var zip = ZipFile.OpenRead(path);
        using var reader = new StreamReader(zip.GetEntry("ComicInfo.xml")!.Open());
        Assert.Contains("<PageCount>4</PageCount>", reader.ReadToEnd());
    }

    [Theory]
    // ordinary pages
    [InlineData(new[] { 145, 145, 145, 145, 145, 145 })]
    // webtoon strip: joined height is far beyond a page
    [InlineData(new[] { 60, 60, 60, 60, 60, 60, 60, 25 })]
    // only two joined pages, too little evidence
    [InlineData(new[] { 60, 60, 25, 60, 60, 25 })]
    // full slices with no leftover at the end
    [InlineData(new[] { 60, 60, 25, 60, 60, 25, 60, 60, 25, 60 })]
    public void Leaves_anything_else_alone(int[] heights)
    {
        var path = Cbz(heights.Select(h => (100, h)).ToArray());
        var original = File.ReadAllBytes(path);

        Assert.False(SliceRejoiner.TryRejoin(path));

        Assert.Equal(original, File.ReadAllBytes(path));
        Assert.False(File.Exists(path + ".bak"));
    }
}
