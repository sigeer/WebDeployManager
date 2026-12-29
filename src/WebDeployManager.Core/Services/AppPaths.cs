namespace WebDeployManager.Core.Services;

/// <summary>
/// 数据目录布局。默认使用应用根目录（可执行文件所在目录），备份放在其下的 Backups，
/// 每个站点一个子目录。
/// </summary>
public sealed class AppPaths
{
    public const string SettingsFileName = "webdeploy.settings.json";
    public const string BackupsFolderName = "Backups";
    public const string ManifestFileName = "manifest.json";
    public const string ManifestChecksumFileName = "manifest.sha256";
    public const string FilesFolderName = "files";

    public AppPaths(string? dataDir = null)
    {
        var dir = string.IsNullOrWhiteSpace(dataDir) ? AppContext.BaseDirectory : dataDir;
        DataDir = Path.TrimEndingDirectorySeparator(Path.GetFullPath(dir));
    }

    /// <summary>应用根目录（站点配置与 Backups 所在目录）。</summary>
    public string DataDir { get; }

    public string SettingsFile => Path.Combine(DataDir, SettingsFileName);

    public string BackupsRoot => Path.Combine(DataDir, BackupsFolderName);

    public string GetSiteBackupRoot(string siteName) =>
        Path.Combine(BackupsRoot, PathGuard.ValidateSiteName(siteName));

    public string GetSiteLockFile(string siteName) =>
        Path.Combine(GetSiteBackupRoot(siteName), ".lock");
}
