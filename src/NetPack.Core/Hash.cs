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

    // Small enough for the pool to keep one per thread.
    private const int BufferSize = 16 * 1024;

    /// <summary>
    /// A digest over the UTF-8 bytes of <c>{name}:{content}</c>, without materializing
    /// that combined text. It decides whether something cached is still valid, so it is
    /// longer than what is used in file names.
    ///
    /// The content may consist of several parts. They are encoded piece by piece: a buffer
    /// for all of it would be kept by the pool, for each thread that ever had a large file.
    /// </summary>
    public static string OfContent(string name, params ReadOnlySpan<string> content)
    {
        var buffer = ArrayPool<byte>.Shared.Rent(BufferSize);
        var encoder = Encoding.UTF8.GetEncoder();
        var sha = default(IncrementalHash);
        var used = 0;

        try
        {
            Append(name, flush: true);
            Append(":", flush: true);

            foreach (var part in content)
            {
                Append(part, flush: false);
            }

            Append("", flush: true);

            Span<byte> hash = stackalloc byte[SHA256.HashSizeInBytes];

            if (sha is null)
            {
                SHA256.HashData(buffer.AsSpan(0, used), hash);
            }
            else
            {
                sha.AppendData(buffer, 0, used);
                sha.GetHashAndReset(hash);
            }

            return Convert.ToHexString(hash[..16]).ToLowerInvariant();
        }
        finally
        {
            sha?.Dispose();
            ArrayPool<byte>.Shared.Return(buffer);
        }

        void Append(ReadOnlySpan<char> text, bool flush)
        {
            while (true)
            {
                // Needs some space even for a single character.
                if (buffer.Length - used < 16)
                {
                    sha ??= IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                    sha.AppendData(buffer, 0, used);
                    used = 0;
                }

                encoder.Convert(text, buffer.AsSpan(used), flush, out var chars, out var bytes, out var completed);
                text = text[chars..];
                used += bytes;

                if (completed)
                {
                    return;
                }

                // There was no space for the next character.
                sha ??= IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                sha.AppendData(buffer, 0, used);
                used = 0;
            }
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
