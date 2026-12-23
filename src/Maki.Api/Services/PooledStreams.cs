namespace Maki.Api.Services;

internal static class PooledStreams
{
    public static async Task<byte[]> ReadAllBytesAsync(Stream source, string tag, CancellationToken ct)
    {
        using var buffer = new MemoryStream();
        await source.CopyToAsync(buffer, ct);
        return buffer.ToArray();
    }
}
