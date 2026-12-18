using System.Security.Cryptography;

namespace MediaSweep;

/// <summary>Byte-identical detection: size → head/tail hash → full SHA-256, so big videos are only fully read when needed.</summary>
public static class ContentHasher
{
    private const int Chunk = 64 * 1024;

    public static string QuickHash(string path, long size)
    {
        using var fs = Open(path);
        using var h = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buf = new byte[Chunk];
        int read = fs.ReadAtLeast(buf, (int)Math.Min(Chunk, size), throwOnEndOfStream: false);
        h.AppendData(buf, 0, read);
        if (size > Chunk * 2)
        {
            fs.Seek(size - Chunk, SeekOrigin.Begin);
            read = fs.ReadAtLeast(buf, Chunk, throwOnEndOfStream: false);
            h.AppendData(buf, 0, read);
        }
        else if (size > Chunk)
        {
            read = fs.ReadAtLeast(buf, (int)(size - Chunk), throwOnEndOfStream: false);
            h.AppendData(buf, 0, read);
        }

        h.AppendData(BitConverter.GetBytes(size));
        return Convert.ToHexString(h.GetHashAndReset());
    }

    public static async Task<string> FullHashAsync(string path, CancellationToken ct)
    {
        using var fs = Open(path);
        return Convert.ToHexString(await SHA256.HashDataAsync(fs, ct));
    }

    /// <summary>Files up to two chunks are read completely by <see cref="QuickHash"/>, so it already identifies them.</summary>
    public static bool QuickHashIsFull(long size) => size <= Chunk * 2;

    private static FileStream Open(string path) =>
        new(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1 << 16, FileOptions.SequentialScan);
}
