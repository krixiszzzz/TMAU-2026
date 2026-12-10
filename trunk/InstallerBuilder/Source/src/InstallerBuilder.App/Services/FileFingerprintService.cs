using System.IO;
using System.Security.Cryptography;

namespace InstallerBuilder.App.Services;

public sealed record FileFingerprint(long SizeBytes, string Sha256);

public static class FileFingerprintService
{
    public static FileFingerprint Compute(string path, CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 128 * 1024, FileOptions.SequentialScan);
        var length = stream.Length;
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = new byte[128 * 1024];
        while (true)
        {
            token.ThrowIfCancellationRequested();
            var count = stream.Read(buffer, 0, buffer.Length);
            if (count == 0) break;
            hash.AppendData(buffer, 0, count);
        }
        token.ThrowIfCancellationRequested();
        if (stream.Length != length) throw new IOException("Размер файла изменился во время чтения.");
        return new(length, Convert.ToHexString(hash.GetHashAndReset()));
    }
}
