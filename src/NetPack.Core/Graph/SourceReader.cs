namespace NetPack.Graph;

using System;
using System.IO;

internal static class SourceReader
{
    /// <summary>
    /// Reads a whole file. Other than <see cref="File.ReadAllBytes(string)"/> this does not
    /// insist on nobody writing to it, which on Unix means to lock and unlock every file (two
    /// more calls to the system for each).
    /// </summary>
    public static byte[] ReadAllBytes(string fileName)
    {
        using (var file = File.OpenHandle(fileName, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
        {
            // Something else than an ordinary file does not know its length.
            if (GetLength(file) is var length and > 0 and < int.MaxValue / 2)
            {
                var bytes = GC.AllocateUninitializedArray<byte>((int)length);
                var count = 0;

                while (count < bytes.Length && RandomAccess.Read(file, bytes.AsSpan(count), count) is var read and > 0)
                {
                    count += read;
                }

                return count == bytes.Length ? bytes : bytes[..count];
            }
        }

        return File.ReadAllBytes(fileName);
    }

    private static long GetLength(Microsoft.Win32.SafeHandles.SafeFileHandle file)
    {
        try
        {
            return RandomAccess.GetLength(file);
        }
        catch (NotSupportedException)
        {
            return 0;
        }
    }
}
