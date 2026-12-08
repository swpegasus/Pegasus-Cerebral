using System.Net;
using System.Security.Cryptography;
using System.Text;

namespace Cerebral.Core;

/// <summary>One data-only fingerprint format for an actual retained service-file cohort.
/// The caller owns the streams and filesystem admission. This digest grants no authority.</summary>
public static class ServiceComponentPackageFingerprint
{
    public const int MaximumFiles = 512;
    public const long MaximumBytes = 268_435_456;

    public static string Compute(IReadOnlyList<KeyValuePair<string, Stream>> files, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(files);
        if (files.Count > MaximumFiles) throw new IOException("Service packages are limited to 512 files and 256 MiB.");
        var ordered = files.OrderBy(file => file.Key, StringComparer.Ordinal).ToArray();
        if (ordered.Select(file => file.Key).Distinct(StringComparer.Ordinal).Count() != ordered.Length)
            throw new InvalidDataException("Service fingerprint paths must be unique.");
        using var digest = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        Append(digest, ordered.Length);
        long total = 0;
        var buffer = new byte[81_920];
        foreach (var file in ordered)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (string.IsNullOrEmpty(file.Key) || file.Value is not { CanRead: true, CanSeek: true } input)
                throw new InvalidDataException("Service fingerprint inputs require named readable seekable streams.");
            var path = Encoding.UTF8.GetBytes(file.Key);
            Append(digest, path.Length);
            digest.AppendData(path);
            var length = input.Length;
            if (length < 0 || length > MaximumBytes - total)
                throw new IOException("Service package bytes exceed the bounded package closure.");
            Append(digest, length);
            input.Position = 0;
            using var content = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            long readBytes = 0;
            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var read = input.Read(buffer, 0, buffer.Length);
                if (read == 0) break;
                readBytes = checked(readBytes + read);
                if (readBytes > length || readBytes > MaximumBytes - total)
                    throw new IOException("A service package file changed during fingerprinting.");
                content.AppendData(buffer, 0, read);
            }
            if (readBytes != length || input.Position != length || input.Length != length)
                throw new IOException("A service package file changed during fingerprinting.");
            total += readBytes;
            digest.AppendData(content.GetHashAndReset());
        }
        return Convert.ToHexStringLower(digest.GetHashAndReset());
    }

    private static void Append(IncrementalHash digest, int value) =>
        digest.AppendData(BitConverter.GetBytes(IPAddress.HostToNetworkOrder(value)));
    private static void Append(IncrementalHash digest, long value) =>
        digest.AppendData(BitConverter.GetBytes(IPAddress.HostToNetworkOrder(value)));
}
