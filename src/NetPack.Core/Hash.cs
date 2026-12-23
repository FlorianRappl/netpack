namespace NetPack;

using System.Buffers;
using System.Security.Cryptography;
using System.Text;

public static class Hash
{
    public static async Task<string> ComputeHash(Stream stream)
    {
        stream.Position = 0;
        // The one-shot API: a SHA256 instance owns a native handle, and leaving one
        // per module to the finalizer costs more than the hashing itself.
        var hash = await SHA256.HashDataAsync(stream);
        stream.Position = 0;
        return ToKey(hash);
    }

    /// <summary>
    /// A digest over the UTF-8 bytes of <c>{name}:{content}</c>, without materializing
    /// that combined text. It decides whether something cached is still valid, so it is
    /// longer than what is used in file names.
    /// </summary>
    public static string OfContent(string name, string content)
    {
        var encoding = Encoding.UTF8;
        var buffer = ArrayPool<byte>.Shared.Rent(encoding.GetMaxByteCount(name.Length + 1 + content.Length));

        try
        {
            var length = encoding.GetBytes(name, buffer);
            buffer[length++] = (byte)':';
            length += encoding.GetBytes(content, buffer.AsSpan(length));

            Span<byte> hash = stackalloc byte[SHA256.HashSizeInBytes];
            SHA256.HashData(buffer.AsSpan(0, length), hash);
            return Convert.ToHexString(hash[..16]).ToLowerInvariant();
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    private static string ToKey(ReadOnlySpan<byte> hash) => Convert.ToHexString(hash[..3]).ToLowerInvariant();

    /// <summary>
    /// A short, stable hex digest of <paramref name="value"/> (default 6 chars).
    /// Used e.g. to derive per-file suffixes for CSS-module class names.
    /// </summary>
    public static string Short(string value, int length = 6)
    {
        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes(value));
        var sb = new StringBuilder(length);

        for (var i = 0; sb.Length < length && i < bytes.Length; i++)
        {
            sb.Append(bytes[i].ToString("x2"));
        }

        return sb.ToString()[..length];
    }
}
