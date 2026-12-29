namespace WebDeployManager.Core.Services;

/// <summary>同一站点同一时间只允许一个更新/回滚操作（独占打开站点备份目录下的 .lock 文件）。</summary>
public sealed class SiteLock : IDisposable
{
    private FileStream? _stream;

    private SiteLock(FileStream stream)
    {
        _stream = stream;
    }

    public static SiteLock Acquire(AppPaths paths, string siteName)
    {
        var siteRoot = paths.GetSiteBackupRoot(siteName);
        Directory.CreateDirectory(siteRoot);
        var lockFile = paths.GetSiteLockFile(siteName);
        try
        {
            // FileShare.None：其他进程/操作再以同样方式打开会失败。
            var stream = new FileStream(lockFile, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            return new SiteLock(stream);
        }
        catch (IOException ex)
        {
            throw new SiteBusyException($"站点“{siteName}”正在执行其他更新或回滚操作，请稍后重试。", ex);
        }
        catch (UnauthorizedAccessException ex)
        {
            throw new DeployException($"无法锁定站点“{siteName}”：{ex.Message}", ex);
        }
    }

    public void Dispose()
    {
        _stream?.Dispose();
        _stream = null;
    }
}
