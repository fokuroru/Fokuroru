using System.IO.Compression;
using System.Text;
using System.Text.RegularExpressions;
using Maki.Core.Reading;

namespace Maki.Core.Images;

/// <summary>
/// Puts manga pages back together when an archive holds them cut into equal-height strips, each page
/// ending in a shorter leftover. Anything that does not clearly match that is left untouched, webtoon
/// strips included, because their joined height is nothing like a page.
/// </summary>
public static class SliceRejoiner
{
    private const double MinPageRatio = 1.2;
    private const double MaxPageRatio = 1.7;
    private const int MinPageShaped = 3;

    /// <summary>Rewrites the CBZ in place, leaving the original at <c>path.bak</c>.</summary>
    public static bool TryRejoin(string path)
    {
        var partial = path + ".partial";
        using (var source = ZipFile.OpenRead(path))
        {
            var names = CbzReader.PageNames(source);
            var sizes = new List<(int Width, int Height)>(names.Count);
            foreach (var name in names)
            {
                if (ImageCodec.TryIdentify(Read(source.GetEntry(name)!)) is not { } header) return false;
                sizes.Add((header.Width, header.Height));
            }

            if (Plan(sizes) is not { } groups) return false;

            var joined = groups.Where(g => g.Count > 1).ToDictionary(g => names[g.Start], g => g);
            var dropped = groups.SelectMany(g => Enumerable.Range(g.Start + 1, g.Count - 1))
                .Select(i => names[i]).ToHashSet();

            File.Delete(partial); // left over from an interrupted run
            using var target = ZipFile.Open(partial, ZipArchiveMode.Create);
            foreach (var entry in source.Entries)
            {
                if (dropped.Contains(entry.FullName) || entry.FullName.EndsWith('/')) continue;

                var name = entry.FullName;
                byte[] bytes;
                if (joined.TryGetValue(name, out var group))
                {
                    bytes = Stitch(source, names.GetRange(group.Start, group.Count), sizes.GetRange(group.Start, group.Count));
                    name = name[..^Path.GetExtension(name).Length] + ".webp";
                }
                else
                {
                    bytes = Read(entry);
                    if (entry.Name.Equals("ComicInfo.xml", StringComparison.OrdinalIgnoreCase))
                    {
                        bytes = Encoding.UTF8.GetBytes(Regex.Replace(Encoding.UTF8.GetString(bytes),
                            @"<PageCount>\d+</PageCount>", $"<PageCount>{groups.Count}</PageCount>"));
                    }
                }

                using var stream = target.CreateEntry(name, CompressionLevel.NoCompression).Open();
                stream.Write(bytes);
            }
        }

        // A .bak already there is the earlier original, so it stays.
        if (!File.Exists(path + ".bak")) File.Copy(path, path + ".bak");
        File.Move(partial, path, overwrite: true);
        return true;
    }

    private static List<(int Start, int Count)>? Plan(List<(int Width, int Height)> sizes)
    {
        if (sizes.Count == 0) return null;
        var slice = sizes.GroupBy(s => s.Height).MaxBy(g => g.Count())!.Key;
        var groups = new List<(int Start, int Count)>();
        var start = 0;
        var pageShaped = 0;
        for (var i = 0; i < sizes.Count; i++)
        {
            var (width, height) = sizes[i];
            if (i > start && (width != sizes[start].Width || height > slice)) return null;
            if (height == slice) continue;

            var count = i - start + 1;
            if (count > 1)
            {
                var ratio = (double)((count - 1) * slice + height) / width;
                if (ratio > MaxPageRatio) return null;
                if (ratio >= MinPageRatio) pageShaped++;
            }

            groups.Add((start, count));
            start = i + 1;
        }

        return start == sizes.Count && pageShaped >= MinPageShaped ? groups : null;
    }

    private static byte[] Stitch(ZipArchive source, List<string> names, List<(int Width, int Height)> sizes)
    {
        var page = new Raster(sizes[0].Width, sizes.Sum(s => s.Height), 3);
        var y = 0;
        foreach (var name in names)
        {
            var slice = Raster.Decode(Read(source.GetEntry(name)!), 3);
            page.CopyFrom(slice, 0, 0, slice.Width, slice.Height, 0, y);
            y += slice.Height;
        }

        return page.EncodeWebp(92);
    }

    private static byte[] Read(ZipArchiveEntry entry)
    {
        using var buffer = new MemoryStream();
        using (var stream = entry.Open()) stream.CopyTo(buffer);
        return buffer.ToArray();
    }
}
