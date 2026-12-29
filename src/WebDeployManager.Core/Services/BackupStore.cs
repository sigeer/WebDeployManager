using System.Globalization;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using WebDeployManager.Core.Models;

namespace WebDeployManager.Core.Services;

/// <summary>
/// 备份布局：Backups/&lt;站点名&gt;/{manifest.json, manifest.sha256, files/...}。
/// 每个站点只保留最近一次更新的备份（不记录历史，回滚也只针对这一次）。
/// 新更新的备份文件先写入站点目录下的 .staging-* 暂存目录，备份阶段全部完成后再替换旧备份，
/// 因此备份阶段的失败或取消不会破坏已有的上一次备份。
/// </summary>
public sealed class BackupStore
{
    private const string StagingPrefix = ".staging-";

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        Converters = { new JsonStringEnumConverter() },
    };

    private readonly AppPaths _paths;

    public BackupStore(AppPaths paths)
    {
        _paths = paths;
    }

    /// <summary>站点备份目录（Backups/&lt;站点名&gt;），其中直接存放当前备份的清单与 files。</summary>
    public string GetBackupDirectory(string siteName) => _paths.GetSiteBackupRoot(siteName);

    public string GetBackupFilesRoot(string backupDirectory) =>
        Path.Combine(backupDirectory, AppPaths.FilesFolderName);

    /// <summary>备份文件按原相对路径保存在备份目录的 files 下。</summary>
    public string GetBackupFilePath(string backupDirectory, string relativePath) =>
        PathGuard.ResolveWithin(GetBackupFilesRoot(backupDirectory), relativePath);

    /// <summary>生成本次更新的备份 ID（写入清单用于标识和显示，不再作为目录名）。</summary>
    public string CreateBackupId() => DateTime.Now.ToString("yyyyMMdd-HHmmss-fff", CultureInfo.InvariantCulture);

    /// <summary>创建用于暂存新备份的临时目录（站点目录下的 .staging-*，不包含清单）。</summary>
    public string CreateStagingDirectory(string siteName)
    {
        var siteRoot = GetBackupDirectory(siteName);
        Directory.CreateDirectory(siteRoot);
        var staging = Path.Combine(siteRoot, StagingPrefix + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(staging);
        return staging;
    }

    /// <summary>
    /// 备份阶段成功后调用：删除站点备份目录中的旧备份（manifest.json、manifest.sha256、files/），
    /// 把暂存目录中的 files/ 移入站点备份目录，并删除暂存目录。
    /// </summary>
    public void CommitStaging(string siteName, string stagingDirectory)
    {
        var siteRoot = GetBackupDirectory(siteName);
        var stagedFiles = Path.Combine(stagingDirectory, AppPaths.FilesFolderName);
        var finalFiles = GetBackupFilesRoot(siteRoot);

        DeleteFileIfExists(Path.Combine(siteRoot, AppPaths.ManifestFileName));
        DeleteFileIfExists(Path.Combine(siteRoot, AppPaths.ManifestChecksumFileName));
        if (Directory.Exists(finalFiles))
        {
            Directory.Delete(finalFiles, recursive: true);
        }

        if (Directory.Exists(stagedFiles))
        {
            Directory.Move(stagedFiles, finalFiles);
        }

        TryDeleteDirectory(stagingDirectory);
    }

    /// <summary>原子写入站点备份目录下的 manifest.json，并写入覆盖其字节的 manifest.sha256。</summary>
    public async Task WriteManifestAsync(string siteName, BackupManifest manifest, CancellationToken ct = default)
    {
        var siteRoot = GetBackupDirectory(siteName);
        Directory.CreateDirectory(siteRoot);
        var manifestBytes = JsonSerializer.SerializeToUtf8Bytes(manifest, JsonOptions);
        var checksumBytes = Encoding.ASCII.GetBytes(FileHash.HashBytes(manifestBytes) + "\n");
        await WriteBytesAtomicAsync(Path.Combine(siteRoot, AppPaths.ManifestFileName), manifestBytes, ct).ConfigureAwait(false);
        await WriteBytesAtomicAsync(Path.Combine(siteRoot, AppPaths.ManifestChecksumFileName), checksumBytes, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// 读取站点当前备份的清单并校验。校验失败（缺少校验文件、哈希不符、结构无效、站点不匹配）抛出
    /// <see cref="BackupIntegrityException"/>。
    /// </summary>
    public async Task<BackupManifest> ReadManifestAsync(string siteName, bool verifyChecksum = true, CancellationToken ct = default)
    {
        var siteRoot = GetBackupDirectory(siteName);
        var manifestPath = Path.Combine(siteRoot, AppPaths.ManifestFileName);
        if (!File.Exists(manifestPath))
        {
            throw new BackupIntegrityException($"站点“{siteName}”的备份清单不存在：{manifestPath}");
        }

        byte[] bytes;
        try
        {
            bytes = await File.ReadAllBytesAsync(manifestPath, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new BackupIntegrityException($"无法读取备份清单：{ex.Message}");
        }

        if (verifyChecksum)
        {
            var checksumError = await CheckChecksumAsync(siteRoot, bytes, ct).ConfigureAwait(false);
            if (checksumError is not null)
            {
                throw new BackupIntegrityException(checksumError);
            }
        }

        var manifest = ParseManifest(bytes);
        var issues = ValidateManifest(manifest, expectedSiteName: siteName);
        if (issues.Count > 0)
        {
            throw new BackupIntegrityException("备份清单内容无效：" + string.Join("；", issues));
        }

        return manifest;
    }

    /// <summary>
    /// 取站点当前（最近一次）的备份。没有备份时返回 null；清单损坏时抛出
    /// <see cref="BackupIntegrityException"/>。
    /// </summary>
    public async Task<CurrentBackup?> GetCurrentAsync(string siteName, CancellationToken ct = default)
    {
        var siteRoot = GetBackupDirectory(siteName);
        if (!File.Exists(Path.Combine(siteRoot, AppPaths.ManifestFileName)))
        {
            return null;
        }

        var manifest = await ReadManifestAsync(siteName, verifyChecksum: true, ct).ConfigureAwait(false);
        return new CurrentBackup(manifest.Id, siteRoot, manifest);
    }

    /// <summary>独立校验当前备份：清单校验和、清单结构、每个备份文件的大小与 SHA-256。</summary>
    public async Task<BackupVerification> VerifyAsync(string siteName, CancellationToken ct = default)
    {
        var backupDirectory = GetBackupDirectory(siteName);
        var manifestPath = Path.Combine(backupDirectory, AppPaths.ManifestFileName);
        if (!File.Exists(manifestPath))
        {
            throw new DeployValidationException($"站点“{siteName}”还没有更新备份。");
        }

        var issues = new List<string>();
        byte[] bytes;
        try
        {
            bytes = await File.ReadAllBytesAsync(manifestPath, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            issues.Add($"无法读取备份清单：{ex.Message}");
            return new BackupVerification { BackupId = string.Empty, BackupDirectory = backupDirectory, Issues = issues };
        }

        var checksumError = await CheckChecksumAsync(backupDirectory, bytes, ct).ConfigureAwait(false);
        if (checksumError is not null)
        {
            issues.Add(checksumError);
        }

        BackupManifest manifest;
        try
        {
            manifest = ParseManifest(bytes);
        }
        catch (BackupIntegrityException ex)
        {
            issues.Add(ex.Message);
            return new BackupVerification { BackupId = string.Empty, BackupDirectory = backupDirectory, Issues = issues };
        }

        var structureIssues = ValidateManifest(manifest, expectedSiteName: siteName);
        if (structureIssues.Count > 0)
        {
            issues.AddRange(structureIssues);
            return new BackupVerification { BackupId = manifest.Id, BackupDirectory = backupDirectory, Issues = issues };
        }

        foreach (var entry in manifest.Entries.Where(e => e.Original is not null))
        {
            ct.ThrowIfCancellationRequested();
            var backupPath = GetBackupFilePath(backupDirectory, entry.Path);
            if (!File.Exists(backupPath))
            {
                issues.Add($"备份文件缺失：{entry.Path}");
                continue;
            }

            var size = new FileInfo(backupPath).Length;
            if (size != entry.Original!.Size)
            {
                issues.Add($"备份文件大小不一致：{entry.Path}");
                continue;
            }

            var hash = await FileHash.HashFileAsync(backupPath, ct).ConfigureAwait(false);
            if (!FileHash.EqualsHash(hash, entry.Original.Sha256))
            {
                issues.Add($"备份文件 SHA-256 不一致：{entry.Path}");
            }
        }

        return new BackupVerification { BackupId = manifest.Id, BackupDirectory = backupDirectory, Issues = issues };
    }

    private static void DeleteFileIfExists(string path)
    {
        if (File.Exists(path))
        {
            File.Delete(path);
        }
    }

    private static void TryDeleteDirectory(string directory)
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
            // 暂存目录清理失败不影响主流程。
        }
    }

    private static async Task<string?> CheckChecksumAsync(string backupDirectory, byte[] manifestBytes, CancellationToken ct)
    {
        var checksumPath = Path.Combine(backupDirectory, AppPaths.ManifestChecksumFileName);
        if (!File.Exists(checksumPath))
        {
            return "缺少清单校验文件 manifest.sha256。";
        }

        string expected;
        try
        {
            expected = (await File.ReadAllTextAsync(checksumPath, ct).ConfigureAwait(false)).Trim();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return $"无法读取 manifest.sha256：{ex.Message}";
        }

        var actual = FileHash.HashBytes(manifestBytes);
        return FileHash.EqualsHash(expected, actual)
            ? null
            : "备份清单校验失败：manifest.json 与 manifest.sha256 不一致（清单可能被修改或损坏）。";
    }

    private static BackupManifest ParseManifest(byte[] bytes)
    {
        try
        {
            var manifest = JsonSerializer.Deserialize<BackupManifest>(bytes, JsonOptions);
            return manifest ?? throw new BackupIntegrityException("备份清单为空。");
        }
        catch (JsonException ex)
        {
            throw new BackupIntegrityException($"备份清单格式无效：{ex.Message}");
        }
        catch (NotSupportedException ex)
        {
            throw new BackupIntegrityException($"备份清单格式无效：{ex.Message}");
        }
    }

    /// <summary>校验清单结构并顺便把条目路径规范化为 / 分隔。返回问题列表。</summary>
    private static List<string> ValidateManifest(BackupManifest manifest, string? expectedSiteName)
    {
        var issues = new List<string>();
        if (manifest.SchemaVersion != BackupManifest.CurrentSchemaVersion)
        {
            issues.Add($"不支持的清单版本：{manifest.SchemaVersion}");
        }

        if (string.IsNullOrWhiteSpace(manifest.Id))
        {
            issues.Add("清单缺少 Id。");
        }

        if (string.IsNullOrWhiteSpace(manifest.SiteName))
        {
            issues.Add("清单缺少 SiteName。");
        }
        else if (expectedSiteName is not null && !string.Equals(manifest.SiteName, expectedSiteName, StringComparison.OrdinalIgnoreCase))
        {
            issues.Add($"清单站点名（{manifest.SiteName}）与当前站点（{expectedSiteName}）不一致。");
        }

        if (string.IsNullOrWhiteSpace(manifest.TargetPath))
        {
            issues.Add("清单缺少 TargetPath。");
        }

        if (!Enum.IsDefined(manifest.Status))
        {
            issues.Add($"清单状态无效：{manifest.Status}");
        }

        manifest.Entries ??= [];
        var seen = new HashSet<string>(PathGuard.PathComparer);
        foreach (var entry in manifest.Entries)
        {
            if (entry is null)
            {
                issues.Add("清单包含空条目。");
                continue;
            }

            try
            {
                entry.Path = PathGuard.NormalizeRelative(entry.Path);
            }
            catch (DeployValidationException ex)
            {
                issues.Add(ex.Message);
                continue;
            }

            if (!seen.Add(entry.Path))
            {
                issues.Add($"清单包含重复路径：{entry.Path}");
            }

            switch (entry.Change)
            {
                case FileChange.Overwritten:
                    if (entry.Original is null)
                    {
                        issues.Add($"覆盖条目 {entry.Path} 缺少原始文件指纹。");
                    }

                    if (entry.Deployed is null)
                    {
                        issues.Add($"覆盖条目 {entry.Path} 缺少更新后文件指纹。");
                    }

                    break;
                case FileChange.Added:
                    if (entry.Original is not null)
                    {
                        issues.Add($"新增条目 {entry.Path} 不应包含原始文件指纹。");
                    }

                    if (entry.Deployed is null)
                    {
                        issues.Add($"新增条目 {entry.Path} 缺少更新后文件指纹。");
                    }

                    break;
                default:
                    issues.Add($"条目 {entry.Path} 的变更类型无效：{entry.Change}");
                    break;
            }

            ValidateFingerprint(entry.Original, "原始", entry.Path, issues);
            ValidateFingerprint(entry.Deployed, "更新后", entry.Path, issues);
        }

        return issues;
    }

    private static void ValidateFingerprint(FileFingerprint? fingerprint, string label, string path, List<string> issues)
    {
        if (fingerprint is null)
        {
            return;
        }

        if (!FileHash.IsValidSha256(fingerprint.Sha256))
        {
            issues.Add($"条目 {path} 的{label} SHA-256 无效。");
        }

        if (fingerprint.Size < 0)
        {
            issues.Add($"条目 {path} 的{label}文件大小无效。");
        }
    }

    private static async Task WriteBytesAtomicAsync(string path, byte[] bytes, CancellationToken ct)
    {
        var temp = path + ".tmp-" + Guid.NewGuid().ToString("N");
        try
        {
            await File.WriteAllBytesAsync(temp, bytes, ct).ConfigureAwait(false);
            File.Move(temp, path, overwrite: true);
        }
        finally
        {
            if (File.Exists(temp))
            {
                try { File.Delete(temp); } catch { /* 忽略清理失败 */ }
            }
        }
    }
}
