using System.Security.Cryptography;

namespace WebDeployManager.Core.Services;

/// <summary>SHA-256 计算与带哈希的流式复制。</summary>
public static class FileHash
{
    private const int BufferSize = 81920;

    public static async Task<string> HashFileAsync(string path, CancellationToken ct = default)
    {
        await using var stream = new FileStream(
            path, FileMode.Open, FileAccess.Read, FileShare.Read, BufferSize,
            FileOptions.Asynchronous | FileOptions.SequentialScan);
        return await HashStreamAsync(stream, ct).ConfigureAwait(false);
    }

    public static async Task<string> HashStreamAsync(Stream stream, CancellationToken ct = default)
    {
        var hash = await SHA256.HashDataAsync(stream, ct).ConfigureAwait(false);
        return Convert.ToHexStringLower(hash);
    }

    public static string HashBytes(ReadOnlySpan<byte> data) => Convert.ToHexStringLower(SHA256.HashData(data));

    /// <summary>把 sourcePath 复制到 destinationPath（覆盖），同时返回所复制内容的 SHA-256 与字节数。</summary>
    public static async Task<(string Sha256, long Size)> CopyFileAsync(string sourcePath, string destinationPath, CancellationToken ct = default)
    {
        await using var input = new FileStream(
            sourcePath, FileMode.Open, FileAccess.Read, FileShare.Read, BufferSize,
            FileOptions.Asynchronous | FileOptions.SequentialScan);
        await using var output = new FileStream(
            destinationPath, FileMode.Create, FileAccess.Write, FileShare.None, BufferSize,
            FileOptions.Asynchronous | FileOptions.SequentialScan);

        using var hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = new byte[BufferSize];
        long size = 0;
        int read;
        while ((read = await input.ReadAsync(buffer.AsMemory(0, BufferSize), ct).ConfigureAwait(false)) > 0)
        {
            hasher.AppendData(buffer, 0, read);
            await output.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);
            size += read;
        }

        await output.FlushAsync(ct).ConfigureAwait(false);
        return (Convert.ToHexStringLower(hasher.GetHashAndReset()), size);
    }

    public static bool IsValidSha256(string? value)
    {
        if (value is null || value.Length != 64)
        {
            return false;
        }

        foreach (var c in value)
        {
            if (!char.IsAsciiHexDigit(c))
            {
                return false;
            }
        }

        return true;
    }

    public static bool EqualsHash(string? a, string? b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);
}
