using System.IO.Compression;

namespace WebDeployManager.Core.Services;

/// <summary>
/// 已解析的更新源。普通目录直接使用；zip 文件解压到系统临时目录，释放时删除临时目录。
/// </summary>
public sealed class ResolvedSource : IDisposable
{
    private readonly bool _ownsDirectory;

    internal ResolvedSource(string directoryPath, string displayPath, bool ownsDirectory)
    {
        DirectoryPath = directoryPath;
        DisplayPath = displayPath;
        _ownsDirectory = ownsDirectory;
    }

    /// <summary>实际读取更新文件的目录（zip 为解压后的临时目录）。</summary>
    public string DirectoryPath { get; }

    /// <summary>用户给出的更新源路径（目录或 zip 文件），用于显示与写入清单。</summary>
    public string DisplayPath { get; }

    public void Dispose()
    {
        if (_ownsDirectory)
        {
            TryDelete(DirectoryPath);
        }
    }

    internal static void TryDelete(string directory)
    {
        try
        {
            if (Directory.Exists(directory))
            {
                Directory.Delete(directory, recursive: true);
            }
        }
        catch
        {
            // 临时目录清理失败不影响主流程，系统临时目录会被定期清理。
        }
    }
}

/// <summary>把更新源（目录或 zip 文件）解析为可直接读取的文件目录。</summary>
public static class SourceResolver
{
    private const int BufferSize = 81920;

    public static Task<ResolvedSource> ResolveAsync(string sourcePath, CancellationToken ct = default)
    {
        var full = PathGuard.NormalizeFullPath(sourcePath);

        if (Directory.Exists(full))
        {
            return Task.FromResult(new ResolvedSource(full, full, ownsDirectory: false));
        }

        if (!File.Exists(full))
        {
            throw new DeployValidationException($"更新源不存在：{full}");
        }

        if (!full.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
        {
            throw new DeployValidationException($"更新源必须是目录或 .zip 文件：{full}");
        }

        return ExtractZipAsync(full, ct);
    }

    private static async Task<ResolvedSource> ExtractZipAsync(string zipPath, CancellationToken ct)
    {
        var extractDirectory = Path.Combine(Path.GetTempPath(), "WebDeployManager", "extract", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(extractDirectory);

        try
        {
            using var archive = ZipFile.OpenRead(zipPath);
            var seen = new HashSet<string>(PathGuard.PathComparer);

            foreach (var entry in archive.Entries)
            {
                ct.ThrowIfCancellationRequested();

                var raw = entry.FullName.Replace('\\', '/');
                if (raw.EndsWith('/'))
                {
                    // 目录条目：同样校验路径，防止越界。
                    var directoryName = raw.TrimEnd('/');
                    if (directoryName.Length > 0)
                    {
                        PathGuard.NormalizeRelative(directoryName);
                    }

                    continue;
                }

                var relativePath = PathGuard.NormalizeRelative(raw);
                if (!seen.Add(relativePath))
                {
                    throw new DeployValidationException($"zip 中包含重复的文件路径：{relativePath}");
                }

                if (IsSymlink(entry))
                {
                    throw new DeployValidationException($"zip 中包含符号链接，无法安全解压：{relativePath}");
                }

                var destinationPath = PathGuard.ResolveWithin(extractDirectory, relativePath);
                Directory.CreateDirectory(Path.GetDirectoryName(destinationPath)!);

                await using var input = entry.Open();
                await using var output = new FileStream(
                    destinationPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, BufferSize, FileOptions.Asynchronous);
                await input.CopyToAsync(output, ct).ConfigureAwait(false);
            }

            return new ResolvedSource(extractDirectory, zipPath, ownsDirectory: true);
        }
        catch (OperationCanceledException)
        {
            ResolvedSource.TryDelete(extractDirectory);
            throw;
        }
        catch (DeployException)
        {
            ResolvedSource.TryDelete(extractDirectory);
            throw;
        }
        catch (InvalidDataException ex)
        {
            ResolvedSource.TryDelete(extractDirectory);
            throw new DeployValidationException($"zip 文件损坏、格式无效或已加密，无法解压：{ex.Message}");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            ResolvedSource.TryDelete(extractDirectory);
            throw new DeployValidationException($"无法读取或解压 zip 文件：{ex.Message}");
        }
    }

    /// <summary>Unix 权限位中的文件类型为符号链接（S_IFLNK）时拒绝，避免解压出链接。</summary>
    private static bool IsSymlink(ZipArchiveEntry entry)
    {
        var unixFileType = (entry.ExternalAttributes >> 16) & 0xF000;
        return unixFileType == 0xA000;
    }
}
