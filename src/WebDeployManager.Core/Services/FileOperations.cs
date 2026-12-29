namespace WebDeployManager.Core.Services;

internal static class FileOperations
{
    /// <summary>
    /// 先复制到目标目录中的临时文件并校验哈希，再原子替换目标文件；失败时目标文件保持原样。
    /// expectedSha256 不为 null 时要求复制内容与其一致（用于发现源/备份文件在操作过程中被改动）。
    /// </summary>
    public static async Task CopyAtomicAsync(string sourceFile, string destinationFile, string? expectedSha256, CancellationToken ct)
    {
        var directory = Path.GetDirectoryName(destinationFile)
                        ?? throw new IOException($"无法确定目标目录：{destinationFile}");
        Directory.CreateDirectory(directory);
        var temp = Path.Combine(directory, "." + Path.GetFileName(destinationFile) + ".wdm-tmp-" + Guid.NewGuid().ToString("N"));
        try
        {
            var (hash, _) = await FileHash.CopyFileAsync(sourceFile, temp, ct).ConfigureAwait(false);
            if (expectedSha256 is not null && !FileHash.EqualsHash(hash, expectedSha256))
            {
                throw new IOException($"文件内容在操作过程中发生了变化，SHA-256 与预期不一致：{sourceFile}");
            }

            File.Move(temp, destinationFile, overwrite: true);
        }
        finally
        {
            if (File.Exists(temp))
            {
                try { File.Delete(temp); } catch { /* 忽略清理失败 */ }
            }
        }
    }

    /// <summary>从 startDirectory 向上删除空目录，直到 root（不含 root）或遇到非空目录。</summary>
    public static void DeleteEmptyParents(string root, string startDirectory)
    {
        var rootFull = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
        var prefix = rootFull.EndsWith(Path.DirectorySeparatorChar) ? rootFull : rootFull + Path.DirectorySeparatorChar;
        var current = Path.GetFullPath(startDirectory);
        while (!string.Equals(current, rootFull, PathGuard.PathComparison) &&
               current.StartsWith(prefix, PathGuard.PathComparison))
        {
            try
            {
                if (!Directory.Exists(current) || Directory.EnumerateFileSystemEntries(current).Any())
                {
                    break;
                }

                Directory.Delete(current);
            }
            catch
            {
                break;
            }

            var parent = Path.GetDirectoryName(current);
            if (parent is null)
            {
                break;
            }

            current = parent;
        }
    }
}
