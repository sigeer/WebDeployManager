using WebDeployManager.Core.Models;
using WebDeployManager.Core.Progress;

namespace WebDeployManager.Core.Services;

/// <summary>
/// 执行手动更新：先备份将被覆盖的文件，再原子替换/新增；应用阶段失败时自动恢复到更新前状态。
/// 对 ASP.NET Core 站点，覆盖文件前会放置 app_offline.htm 停止站点，结束（含失败恢复）后移除。
/// </summary>
public sealed class DeployService
{
    public static readonly TimeSpan DefaultOfflineWaitTime = TimeSpan.FromSeconds(2);

    private readonly AppPaths _paths;
    private readonly SiteStore _sites;
    private readonly BackupStore _backups;
    private readonly DeployPlanner _planner = new();
    private readonly TimeSpan _offlineWaitTime;

    public DeployService(AppPaths paths, TimeSpan? offlineWaitTime = null)
    {
        _paths = paths;
        _sites = new SiteStore(paths);
        _backups = new BackupStore(paths);
        _offlineWaitTime = offlineWaitTime ?? DefaultOfflineWaitTime;
    }

    /// <summary>只读预览，不修改任何文件，也不会放置 app_offline.htm。</summary>
    public async Task<DeployPlan> PlanAsync(
        string siteName,
        string sourcePath,
        IProgress<OperationProgress>? progress = null,
        CancellationToken ct = default)
    {
        var site = _sites.Get(siteName);
        var displaySource = PathGuard.NormalizeFullPath(sourcePath);
        ValidateBeforeResolve(site, displaySource);
        using var source = await SourceResolver.ResolveAsync(displaySource, ct).ConfigureAwait(false);
        ValidateResolved(site, source);
        return await _planner.BuildAsync(site, source.DirectoryPath, source.DisplayPath, progress, ct).ConfigureAwait(false);
    }

    public async Task<DeployResult> DeployAsync(
        string siteName,
        string sourcePath,
        IProgress<OperationProgress>? progress = null,
        CancellationToken ct = default)
    {
        var site = _sites.Get(siteName);
        var displaySource = PathGuard.NormalizeFullPath(sourcePath);
        ValidateBeforeResolve(site, displaySource);
        using var source = await SourceResolver.ResolveAsync(displaySource, ct).ConfigureAwait(false);
        ValidateResolved(site, source);

        using var siteLock = SiteLock.Acquire(_paths, site.Name);
        ValidateResolved(site, source);

        var plan = await _planner.BuildAsync(site, source.DirectoryPath, source.DisplayPath, progress, ct).ConfigureAwait(false);
        if (!plan.HasChanges)
        {
            return new DeployResult { Plan = plan };
        }

        ct.ThrowIfCancellationRequested();

        var target = plan.TargetPath;
        var sourceRoot = source.DirectoryPath;
        var backupDirectory = _backups.GetBackupDirectory(site.Name);
        var manifest = new BackupManifest
        {
            Id = _backups.CreateBackupId(),
            SiteName = site.Name,
            CreatedAt = DateTimeOffset.UtcNow,
            SourcePath = plan.SourcePath,
            TargetPath = target,
            Status = BackupStatus.Completed,
            Entries = plan.Entries.Select(e => e.Clone()).ToList(),
        };
        var entriesToBackup = manifest.Entries.Where(e => e.Original is not null).ToList();
        var entriesToApply = manifest.Entries
            .Where(e => e.Change is FileChange.Overwritten or FileChange.Added)
            .ToList();

        // 阶段 1：只备份将被覆盖（已存在于目标）的文件，写入暂存目录并立即校验哈希。此时站点仍在线。
        var stagingDirectory = _backups.CreateStagingDirectory(site.Name);
        try
        {
            for (var i = 0; i < entriesToBackup.Count; i++)
            {
                ct.ThrowIfCancellationRequested();
                var entry = entriesToBackup[i];
                var originalPath = PathGuard.ResolveWithin(target, entry.Path);
                var backupPath = _backups.GetBackupFilePath(stagingDirectory, entry.Path);
                Directory.CreateDirectory(Path.GetDirectoryName(backupPath)!);

                var (hash, size) = await FileHash.CopyFileAsync(originalPath, backupPath, ct).ConfigureAwait(false);
                if (!FileHash.EqualsHash(hash, entry.Original!.Sha256) || size != entry.Original.Size)
                {
                    throw new BackupIntegrityException($"文件“{entry.Path}”在更新前发生了变化，备份校验失败，已中止更新。");
                }

                progress?.Report(new OperationProgress(OperationStage.BackingUp, i + 1, entriesToBackup.Count, entry.Path));
            }

            // 取消只在此处之前生效：备份未提交时丢弃暂存目录，站点和上一次备份都不受影响。
            ct.ThrowIfCancellationRequested();
            _backups.CommitStaging(site.Name, stagingDirectory);
        }
        catch (OperationCanceledException)
        {
            TryDeleteDirectory(stagingDirectory);
            throw;
        }
        catch (Exception ex)
        {
            // 此时目标目录尚未做任何修改，丢弃未提交的暂存目录。
            TryDeleteDirectory(stagingDirectory);
            if (ex is DeployException)
            {
                throw;
            }

            throw new DeployFailedException($"备份阶段失败，未对站点做任何修改：{ex.Message}", ex);
        }

        // 阶段 2：应用改动。备份已提交，之后不再响应取消；失败则自动撤销已尝试的条目。
        using var offline = site.AspNetCore ? new OfflineManager(target, _offlineWaitTime) : null;
        var attempted = new List<ManifestEntry>();
        Exception? applyError = null;
        try
        {
            if (offline is not null)
            {
                await offline.TakeOfflineAsync().ConfigureAwait(false);
            }

            var total = entriesToApply.Count;
            for (var i = 0; i < total; i++)
            {
                var entry = entriesToApply[i];
                attempted.Add(entry);
                var sourceFilePath = PathGuard.ResolveWithin(sourceRoot, entry.Path);
                var destinationPath = PathGuard.ResolveWithin(target, entry.Path);
                await FileOperations.CopyAtomicAsync(sourceFilePath, destinationPath, entry.Deployed!.Sha256, CancellationToken.None)
                    .ConfigureAwait(false);
                progress?.Report(new OperationProgress(OperationStage.Applying, i + 1, total, entry.Path));
            }

            await _backups.WriteManifestAsync(site.Name, manifest, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            applyError = ex;
        }

        if (applyError is not null)
        {
            // 站点仍处于离线状态，先撤销已尝试的改动，再恢复在线。
            var undoErrors = await UndoAsync(target, backupDirectory, attempted).ConfigureAwait(false);
            var onlineError = await TryBringOnlineAsync(offline).ConfigureAwait(false);

            manifest.Status = BackupStatus.Failed;
            var details = new List<string> { applyError.Message };
            if (undoErrors.Count > 0)
            {
                details.Add("自动恢复时出错：" + string.Join("；", undoErrors));
            }

            if (onlineError is not null)
            {
                details.Add($"移除 {OfflineManager.FileName} 失败，站点可能仍处于离线状态，请手动删除：{onlineError}");
            }

            var errorText = string.Join("；", details);
            manifest.Error = errorText;
            try
            {
                await _backups.WriteManifestAsync(site.Name, manifest, CancellationToken.None).ConfigureAwait(false);
            }
            catch
            {
                // 保留原始错误；失败清单写不进去时仍有备份文件可供人工处理。
            }

            var message = undoErrors.Count == 0
                ? $"更新失败，已自动恢复到更新前状态：{errorText}"
                : $"更新失败，且自动恢复未能完全成功，请检查并手动处理：{errorText}";
            throw new DeployFailedException(message, applyError);
        }

        // 更新与清单都已完成，恢复站点在线。
        var bringOnlineError = await TryBringOnlineAsync(offline).ConfigureAwait(false);
        if (bringOnlineError is not null)
        {
            throw new DeployFailedException(
                $"文件已更新完成，但移除 {OfflineManager.FileName} 失败，站点仍处于离线状态，请手动删除该文件：{bringOnlineError}",
                new IOException(bringOnlineError));
        }

        return new DeployResult
        {
            Plan = plan,
            BackupId = manifest.Id,
            BackupDirectory = backupDirectory,
            Manifest = manifest,
        };
    }

    private static async Task<string?> TryBringOnlineAsync(OfflineManager? offline)
    {
        if (offline is null)
        {
            return null;
        }

        try
        {
            await offline.BringOnlineAsync().ConfigureAwait(false);
            return null;
        }
        catch (Exception ex)
        {
            return ex.Message;
        }
    }

    private async Task<List<string>> UndoAsync(string target, string backupDirectory, List<ManifestEntry> attempted)
    {
        var errors = new List<string>();
        for (var i = attempted.Count - 1; i >= 0; i--)
        {
            var entry = attempted[i];
            try
            {
                var destinationPath = PathGuard.ResolveWithin(target, entry.Path);
                if (entry.Change == FileChange.Added)
                {
                    if (File.Exists(destinationPath))
                    {
                        File.Delete(destinationPath);
                        FileOperations.DeleteEmptyParents(target, Path.GetDirectoryName(destinationPath)!);
                    }
                }
                else if (entry.Original is not null)
                {
                    var backupPath = _backups.GetBackupFilePath(backupDirectory, entry.Path);
                    await FileOperations.CopyAtomicAsync(backupPath, destinationPath, entry.Original.Sha256, CancellationToken.None)
                        .ConfigureAwait(false);
                }
            }
            catch (Exception ex)
            {
                errors.Add($"{entry.Path}：{ex.Message}");
            }
        }

        return errors;
    }

    /// <summary>解析更新源之前的校验：站点目录与用户给出的更新源路径。</summary>
    private void ValidateBeforeResolve(SiteConfig site, string displaySource)
    {
        var target = PathGuard.NormalizeFullPath(site.TargetPath);
        if (!Directory.Exists(target))
        {
            throw new DeployValidationException($"站点目录不存在：{target}");
        }

        PathGuard.EnsureDisjoint(target, _paths.DataDir, "站点目录", "应用数据目录");
        PathGuard.EnsureDisjoint(displaySource, _paths.DataDir, "更新源", "应用数据目录");
        PathGuard.EnsureDisjoint(displaySource, target, "更新源", "站点目录");
        if (site.AspNetCore && Directory.Exists(Path.Combine(target, OfflineManager.FileName)))
        {
            throw new DeployValidationException($"站点目录中存在名为 {OfflineManager.FileName} 的文件夹，无法放置离线标记文件。");
        }
    }

    /// <summary>解析更新源之后（以及在站点锁内再次）校验实际读取的目录与站点目录互不包含。</summary>
    private void ValidateResolved(SiteConfig site, ResolvedSource source)
    {
        var target = PathGuard.NormalizeFullPath(site.TargetPath);
        if (!Directory.Exists(target))
        {
            throw new DeployValidationException($"站点目录不存在：{target}");
        }

        PathGuard.EnsureDisjoint(target, _paths.DataDir, "站点目录", "应用数据目录");
        PathGuard.EnsureDisjoint(source.DirectoryPath, target, "更新源", "站点目录");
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
            // 清理失败不影响主流程。
        }
    }
}
