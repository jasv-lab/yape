using System.Security.Cryptography;

namespace Yape.Host.Library;

/// <summary>
/// Identifies a photo's content cheaply enough to do for every file on every new scan: SHA-256 over the
/// size, the first and the last 64 KB. Hashing whole files would read gigabytes for one trip's folder;
/// the head holds the EXIF block (capture time, serial, thumbnail) and the tail the end of the pixel data,
/// so two different photos colliding is not a practical worry. A renamed or moved file keeps its
/// fingerprint (and so its ratings and edits); an edited one gets a new one.
/// </summary>
public static class Fingerprint
{
    const int Chunk = 64 * 1024;

    public static string Of(string path)
    {
        using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 4096, FileOptions.RandomAccess);
        var length = file.Length;
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        hash.AppendData(BitConverter.GetBytes(length));
        var buffer = new byte[Chunk];
        hash.AppendData(buffer, 0, file.ReadAtLeast(buffer, (int)Math.Min(Chunk, length), throwOnEndOfStream: false));
        if (length > Chunk)
        {
            file.Position = Math.Max(Chunk, length - Chunk);
            hash.AppendData(buffer, 0, file.ReadAtLeast(buffer, (int)(length - file.Position), throwOnEndOfStream: false));
        }
        return Convert.ToHexString(hash.GetHashAndReset(), 0, 16).ToLowerInvariant();
    }
}
