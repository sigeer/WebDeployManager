using WebDeployManager.Core.Models;
using WebDeployManager.Core.Progress;

namespace WebDeployManager.Core.Services;

/// <summary>
/// 只读比对更新目录与站点目录，生成计划。只处理更新目录中存在的文件：
/// 目标没有则新增；目标已有且SHA-256不同则覆盖（需备份）；内容相同则跳过。目标中多出的文件不受影响。
/// </summary>
public sealed class DeployPlanner
{
    /// <param name="site">站点配置。</param>
    /// <param name="sourceDirectory">实际读取更新文件的目录（zip 更新源为解压后的临时目录）。</param>
    /// <param name="displaySourcePath">用户给出的更新源路径（目录或 zip 文件），写入计划用于显示。</param>
    public async Task<DeployPlan> BuildAsync(
        SiteConfig site,
        string sourceDirectory,
        string displaySourcePath,
        IProgress<OperationProgress>? progress = null,
        CancellationToken ct = default)
    {
        var target = PathGuard.NormalizeFullPath(site.TargetPath);
        var source = PathGuard.NormalizeFullPath(sourceDirectory);
        if (!Directory.Exists(source))
        {
            throw new DeployValidationException($"更新源不存在：{displaySourcePath}");
        }

        if (!Directory.Exists(target))
        {
            throw new DeployValidationException($"站点目录不存在：{target}");
        }

        PathGuard.EnsureDisjoint(source, target, "更新源", "站点目录");

        var sourceFiles = PathGuard.EnumerateFiles(source);
        var targetFiles = PathGuard.EnumerateFiles(target);
        var targetMap = new Dictionary<string, FileEntry>(PathGuard.PathComparer);
        foreach (var file in targetFiles)
        {
            targetMap[file.RelativePath] = file;
        }

        var entries = new List<ManifestEntry>();
        var skipped = new List<string>();
        var total = sourceFiles.Count;
        var done = 0;

        foreach (var src in sourceFiles)
        {
            ct.ThrowIfCancellationRequested();
            progress?.Report(new OperationProgress(OperationStage.Planning, done, total, src.RelativePath));

            // ASP.NET Core 站点的 app_offline.htm 由程序在更新时管理，忽略更新目录中的同名文件。
            if (site.AspNetCore && string.Equals(src.RelativePath, OfflineManager.FileName, StringComparison.OrdinalIgnoreCase))
            {
                skipped.Add(src.RelativePath);
                done++;
                continue;
            }

            var sourceHash = await FileHash.HashFileAsync(src.FullPath, ct).ConfigureAwait(false);
            if (targetMap.TryGetValue(src.RelativePath, out var tgt))
            {
                var targetHash = await FileHash.HashFileAsync(tgt.FullPath, ct).ConfigureAwait(false);
                if (FileHash.EqualsHash(sourceHash, targetHash))
                {
                    skipped.Add(src.RelativePath);
                }
                else
                {
                    entries.Add(new ManifestEntry
                    {
                        Path = src.RelativePath,
                        Change = FileChange.Overwritten,
                        Original = new FileFingerprint(targetHash, tgt.Size),
                        Deployed = new FileFingerprint(sourceHash, src.Size),
                    });
                }
            }
            else
            {
                entries.Add(new ManifestEntry
                {
                    Path = src.RelativePath,
                    Change = FileChange.Added,
                    Deployed = new FileFingerprint(sourceHash, src.Size),
                });
            }

            done++;
        }

        progress?.Report(new OperationProgress(OperationStage.Planning, total, total, null));

        entries.Sort(static (a, b) => string.CompareOrdinal(a.Path, b.Path));
        skipped.Sort(StringComparer.Ordinal);
        return new DeployPlan
        {
            SiteName = site.Name,
            SourcePath = PathGuard.NormalizeFullPath(displaySourcePath),
            TargetPath = target,
            Entries = entries,
            SkippedFiles = skipped,
        };
    }
}
