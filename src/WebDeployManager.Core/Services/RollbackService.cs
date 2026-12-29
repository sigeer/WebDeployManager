using WebDeployManager.Core.Models;
using WebDeployManager.Core.Progress;

namespace WebDeployManager.Core.Services;

/// <summary>
/// 回滚最近一次更新：覆盖过的文件从备份还原，新增的文件删除。只针对站点最新的一次备份，
/// 用于更新后立即发现问题的场景；更新失败时 <see cref="DeployService"/> 已会自动恢复。
/// 回滚前校验清单与全部备份文件的 SHA-256；目标文件在更新后被改动过时默认拒绝，force 才继续。
/// </summary>
public sealed class RollbackService
{
    private readonly AppPaths _paths;
    private readonly SiteStore _sites;
    private readonly BackupStore _backups;
    private readonly TimeSpan _offlineWaitTime;

    public RollbackService(AppPaths paths, TimeSpan? offlineWaitTime = null)
    {
        _paths = paths;
        _sites = new SiteStore(paths);
        _backups = new BackupStore(paths);
        _offlineWaitTime = offlineWaitTime ?? DeployService.DefaultOfflineWaitTime;
    }

    /// <summary>取站点当前（最近一次）更新的备份记录，没有时返回 null。</summary>
    public Task<CurrentBackup?> GetCurrentAsync(string siteName, CancellationToken ct = default) =>
        _backups.GetCurrentAsync(siteName, ct);

    public async Task<RollbackResult> RollbackAsync(
        string siteName,
        bool force = false,
        IProgress<OperationProgress>? progress = null,
        CancellationToken ct = default)
    {
        var site = _sites.Get(siteName);
        var target = PathGuard.NormalizeFullPath(site.TargetPath);
        PathGuard.EnsureDisjoint(target, _paths.DataDir, "站点目录", "应用数据目录");

        using var siteLock = SiteLock.Acquire(_paths, site.Name);

        var current = await _backups.GetCurrentAsync(site.Name, ct).ConfigureAwait(false)
                      ?? throw new DeployValidationException($"站点“{site.Name}”还没有任何更新备份，无法回滚。");
        var backupId = current.Id;
        var backupDirectory = current.Directory;
        var manifest = current.Manifest;

        if (manifest.Status == BackupStatus.RolledBack)
        {
            var at = manifest.RolledBackAt?.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss") ?? "未知时间";
            throw new DeployValidationException($"最近一次更新（{backupId}）已于 {at} 回滚过，没有可回滚的内容。");
        }

        // 1. 校验清单与全部备份文件的 SHA-256（备份损坏时 force 也不能绕过）。
        var verification = await _backups.VerifyAsync(site.Name, ct).ConfigureAwait(false);
        if (!verification.IsValid)
        {
            throw new BackupIntegrityException(
                "备份文件校验失败，无法回滚：\n" + string.Join("\n", verification.Issues.Select(i => "  - " + i)));
        }

        if (File.Exists(target))
        {
            throw new DeployValidationException($"站点路径是一个文件而不是目录：{target}");
        }

        if (!Directory.Exists(target))
        {
            Directory.CreateDirectory(target);
        }

        // 同时拒绝目标目录内的符号链接/重解析点。
        var targetFiles = PathGuard.EnumerateFiles(target);
        var targetMap = targetFiles.ToDictionary(f => f.RelativePath, PathGuard.PathComparer);

        var backupEntries = manifest.Entries.Where(e => e.Original is not null).ToList();
        var addedEntries = manifest.Entries.Where(e => e.Change == FileChange.Added).ToList();
        var totalSteps = backupEntries.Count + addedEntries.Count;

        // 2. 检查更新后是否有人改过目标文件；已经是原始内容的视为已还原，不算冲突。
        var conflicts = new List<string>();
        foreach (var entry in manifest.Entries)
        {
            ct.ThrowIfCancellationRequested();
            targetMap.TryGetValue(entry.Path, out var targetFile);
            if (targetFile is null)
            {
                continue;
            }

            var hash = await FileHash.HashFileAsync(targetFile.FullPath, ct).ConfigureAwait(false);
            if (entry.Change == FileChange.Overwritten)
            {
                if (!FileHash.EqualsHash(hash, entry.Deployed!.Sha256) && !FileHash.EqualsHash(hash, entry.Original!.Sha256))
                {
                    conflicts.Add(entry.Path + "（更新后被修改）");
                }
            }
            else if (entry.Change == FileChange.Added)
            {
                if (!FileHash.EqualsHash(hash, entry.Deployed!.Sha256))
                {
                    conflicts.Add(entry.Path + "（更新后被修改）");
                }
            }
        }

        if (conflicts.Count > 0 && !force)
        {
            throw new RollbackConflictException(conflicts);
        }

        // 3. 恢复。一旦开始就不再响应取消。ASP.NET Core 站点先放置 app_offline.htm 再还原文件。
        ct.ThrowIfCancellationRequested();
        if (site.AspNetCore && Directory.Exists(Path.Combine(target, OfflineManager.FileName)))
        {
            throw new DeployValidationException($"站点目录中存在名为 {OfflineManager.FileName} 的文件夹，无法放置离线标记文件。");
        }

        using var offline = site.AspNetCore ? new OfflineManager(target, _offlineWaitTime) : null;
        var restored = 0;
        var deleted = 0;
        var completed = 0;
        Exception? restoreError = null;
        try
        {
            if (offline is not null)
            {
                await offline.TakeOfflineAsync().ConfigureAwait(false);
            }

            foreach (var entry in backupEntries)
            {
                var backupPath = _backups.GetBackupFilePath(backupDirectory, entry.Path);
                var destinationPath = PathGuard.ResolveWithin(target, entry.Path);
                await FileOperations.CopyAtomicAsync(backupPath, destinationPath, entry.Original!.Sha256, CancellationToken.None)
                    .ConfigureAwait(false);
                restored++;
                completed++;
                progress?.Report(new OperationProgress(OperationStage.Restoring, completed, totalSteps, entry.Path));
            }

            foreach (var entry in addedEntries)
            {
                var destinationPath = PathGuard.ResolveWithin(target, entry.Path);
                if (File.Exists(destinationPath))
                {
                    File.Delete(destinationPath);
                    FileOperations.DeleteEmptyParents(target, Path.GetDirectoryName(destinationPath)!);
                    deleted++;
                }

                completed++;
                progress?.Report(new OperationProgress(OperationStage.Restoring, completed, totalSteps, entry.Path));
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            restoreError = ex;
        }

        string? onlineError = null;
        if (offline is not null)
        {
            try
            {
                await offline.BringOnlineAsync().ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                onlineError = ex.Message;
            }
        }

        if (restoreError is not null)
        {
            var message = $"回滚过程中出错，目标站点可能处于部分恢复状态；排除问题后可重试回滚：{restoreError.Message}";
            if (onlineError is not null)
            {
                message += $"；移除 {OfflineManager.FileName} 失败，站点可能仍处于离线状态，请手动删除：{onlineError}";
            }

            throw new DeployFailedException(message, restoreError);
        }

        if (onlineError is not null)
        {
            throw new DeployFailedException(
                $"文件已回滚完成，但移除 {OfflineManager.FileName} 失败，站点仍处于离线状态，请手动删除该文件：{onlineError}",
                new IOException(onlineError));
        }

        manifest.Status = BackupStatus.RolledBack;
        manifest.RolledBackAt = DateTimeOffset.UtcNow;
        manifest.Error = null;
        await _backups.WriteManifestAsync(site.Name, manifest, CancellationToken.None).ConfigureAwait(false);
        progress?.Report(new OperationProgress(OperationStage.Completed, totalSteps, totalSteps, null));

        return new RollbackResult
        {
            BackupId = backupId,
            BackupDirectory = backupDirectory,
            Manifest = manifest,
            RestoredCount = restored,
            DeletedCount = deleted,
        };
    }
}
