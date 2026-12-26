using System.IO.Compression;
using System.Text;
using System.Text.RegularExpressions;
using Maki.Core.Reading;

namespace Maki.Core.Images;

/// <param name="NewIndex">For each page of the old archive, the page it is part of now.</param>
public sealed record PageJoin(IReadOnlyList<int> NewIndex)
{
    public int PageCount => NewIndex[^1] + 1;
}

/// <summary>
/// The one place pages that arrive cut into pieces are put back together, for downloads, imports and
/// the library repair alike. Two shapes: every page sliced at one fixed height with a shorter leftover,
/// and a single short strip cut from the bottom of an ordinary page. Each page is judged on its own,
/// and anything unclear stays as it is.
/// </summary>
public static class PageJoiner
{
    private const double MinPageRatio = 1.2;
    private const double MaxPageRatio = 1.7;
    private const double MaxStripAspect = 1.0 / 3;
    private const double MaxStripMergedAspect = 1.6;

    /// <summary>Fewer pages than this is not evidence that a chapter was sliced.</summary>
    private const int MinEvidence = 3;

    /// <returns>Consecutive runs covering every image; a run longer than one is a page to join.</returns>
    public static List<(int Start, int Count)> Plan(IReadOnlyList<(int Width, int Height)> sizes)
    {
        var sliced = SlicedPages(sizes);
        var groups = new List<(int Start, int Count)>();
        var height = 0;
        var fixedGroup = false;
        for (var i = 0; i < sizes.Count; i++)
        {
            if (sliced.TryGetValue(i, out var count))
            {
                groups.Add((i, count));
                i += count - 1;
                fixedGroup = true;
                continue;
            }

            var (w, h) = sizes[i];
            if (groups.Count > 0 && !fixedGroup && IsStrip(sizes[groups[^1].Start].Width, height, w, h))
            {
                groups[^1] = (groups[^1].Start, groups[^1].Count + 1);
                height += h;
                continue;
            }

            groups.Add((i, 1));
            height = h;
            fixedGroup = false;
        }

        return groups;
    }

    /// <summary>Whether an archive still holds pieces of pages, joinable or not.</summary>
    public static bool LooksCut(IReadOnlyList<(int Width, int Height)> sizes)
    {
        if (Plan(sizes).Any(g => g.Count > 1)) return true;

        var strips = 0;
        for (var i = 1; i < sizes.Count; i++)
        {
            var (w, h) = sizes[i];
            if (w > 0 && sizes[i - 1].Width == w && h <= w * MaxStripAspect && sizes[i - 1].Height + h <= w * MaxPageRatio)
            {
                strips++;
            }
        }

        return strips >= MinEvidence;
    }

    private static bool IsStrip(int pageWidth, int pageHeight, int width, int height) =>
        width > 0 && width == pageWidth
        && height <= pageWidth * MaxStripAspect
        && pageHeight >= pageWidth
        && pageHeight + height <= pageWidth * MaxStripMergedAspect;

    /// <summary>Start index to piece count, for pages cut at one fixed height.</summary>
    private static Dictionary<int, int> SlicedPages(IReadOnlyList<(int Width, int Height)> sizes)
    {
        var none = new Dictionary<int, int>();
        var known = sizes.Where(s => s.Width > 0).ToList();
        if (known.Count == 0) return none;

        var slice = known.GroupBy(s => s.Height).OrderByDescending(g => g.Count()).ThenByDescending(g => g.Key).First().Key;
        var found = new Dictionary<int, int>();
        var pageShaped = 0;
        var tooTall = 0;
        var start = 0;
        for (var i = 0; i < sizes.Count; i++)
        {
            var (width, height) = sizes[i];
            // A width change, a taller image or an unreadable one ends the run; its slices stay as they are.
            if (width == 0 || height > slice)
            {
                start = i + 1;
                continue;
            }

            if (width != sizes[start].Width) start = i;
            if (height == slice) continue;

            var count = i - start + 1;
            if (count > 1)
            {
                var ratio = (double)((count - 1) * slice + height) / width;
                if (ratio > MaxPageRatio)
                {
                    tooTall++;
                }
                else
                {
                    found[start] = count;
                    if (ratio >= MinPageRatio) pageShaped++;
                }
            }

            start = i + 1;
        }

        // A webtoon is cut at a fixed height too, but its runs add up to far more than a page.
        return pageShaped >= MinEvidence && pageShaped > tooTall ? found : none;
    }

    /// <summary>Rewrites the CBZ in place when it holds cut pages.</summary>
    /// <param name="keepOriginal">Leave the untouched archive at <c>path.bak</c>.</param>
    /// <returns>Null when nothing was changed.</returns>
    public static async Task<PageJoin?> JoinAsync(string path, bool keepOriginal, CancellationToken ct = default)
    {
        var partial = path + ".partial";
        int[] newIndex;
        using (var source = ZipFile.OpenRead(path))
        {
            var names = CbzReader.PageNames(source);
            var sizes = new List<(int Width, int Height)>(names.Count);
            foreach (var name in names)
            {
                ct.ThrowIfCancellationRequested();
                var header = ImageCodec.TryIdentify(Read(source.GetEntry(name)!));
                sizes.Add(header is { } h ? (h.Width, h.Height) : (0, 0));
            }

            var groups = Plan(sizes);
            if (groups.All(g => g.Count == 1)) return null;

            // Stitch first: a group that will not decode stays split, and that changes the page numbers.
            newIndex = new int[names.Count];
            var joined = new Dictionary<string, (string Name, byte[] Bytes)>();
            var dropped = new HashSet<string>();
            var page = 0;
            foreach (var (start, count) in groups)
            {
                var pieces = names.GetRange(start, count);
                if (count > 1)
                {
                    try
                    {
                        var jpeg = Path.GetExtension(pieces[0]).ToLowerInvariant() is ".jpg" or ".jpeg";
                        var bytes = await ImageWorkGate.RunAsync(() => Task.FromResult(Stitch(source, pieces, jpeg)), ct);
                        var name = jpeg ? pieces[0] : pieces[0][..^Path.GetExtension(pieces[0]).Length] + ".webp";
                        joined[pieces[0]] = (name, bytes);
                        dropped.UnionWith(pieces.Skip(1));
                        for (var i = start; i < start + count; i++) newIndex[i] = page;
                        page++;
                        continue;
                    }
                    catch (Exception) when (!ct.IsCancellationRequested)
                    {
                    }
                }

                for (var i = start; i < start + count; i++) newIndex[i] = page++;
            }

            if (joined.Count == 0) return null;

            File.Delete(partial); // left over from an interrupted run
            using var target = ZipFile.Open(partial, ZipArchiveMode.Create);
            foreach (var entry in source.Entries)
            {
                if (dropped.Contains(entry.FullName) || entry.FullName.EndsWith('/')) continue;

                var name = entry.FullName;
                byte[] bytes;
                if (joined.TryGetValue(name, out var whole))
                {
                    (name, bytes) = whole;
                }
                else
                {
                    bytes = Read(entry);
                    if (entry.Name.Equals("ComicInfo.xml", StringComparison.OrdinalIgnoreCase))
                    {
                        bytes = Encoding.UTF8.GetBytes(Regex.Replace(Encoding.UTF8.GetString(bytes),
                            @"<PageCount>\d+</PageCount>", $"<PageCount>{page}</PageCount>"));
                    }
                }

                using var stream = target.CreateEntry(name, CompressionLevel.NoCompression).Open();
                stream.Write(bytes);
            }
        }

        // A .bak already there is the earlier original, so it stays.
        if (keepOriginal && !File.Exists(path + ".bak")) File.Copy(path, path + ".bak");
        File.Move(partial, path, overwrite: true);
        return new PageJoin(newIndex);
    }

    private static byte[] Stitch(ZipArchive source, List<string> names, bool jpeg)
    {
        var pieces = names.Select(n => Raster.Decode(Read(source.GetEntry(n)!), 3)).ToList();
        var page = new Raster(pieces[0].Width, pieces.Sum(p => p.Height), 3);
        var y = 0;
        foreach (var piece in pieces)
        {
            page.CopyFrom(piece, 0, 0, piece.Width, piece.Height, 0, y);
            y += piece.Height;
        }

        return jpeg ? page.EncodeJpeg(92) : page.EncodeWebp(92);
    }

    private static byte[] Read(ZipArchiveEntry entry)
    {
        using var buffer = new MemoryStream();
        using (var stream = entry.Open()) stream.CopyTo(buffer);
        return buffer.ToArray();
    }
}
