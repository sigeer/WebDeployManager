namespace WebDeployManager.Core.Models;

/// <summary>预览与实际执行共用的更新计划：只处理更新目录中存在的文件。</summary>
public sealed class DeployPlan
{
    public required string SiteName { get; init; }
    public required string SourcePath { get; init; }
    public required string TargetPath { get; init; }

    /// <summary>需要处理的条目（新增 + 覆盖，按路径排序）。</summary>
    public required IReadOnlyList<ManifestEntry> Entries { get; init; }

    /// <summary>内容与目标一致、被跳过的文件。</summary>
    public required IReadOnlyList<string> SkippedFiles { get; init; }

    public int AddedCount => Entries.Count(e => e.Change == FileChange.Added);
    public int OverwrittenCount => Entries.Count(e => e.Change == FileChange.Overwritten);
    public int SkippedCount => SkippedFiles.Count;

    /// <summary>需要从目标复制到备份目录的文件数（即被覆盖的文件数）。</summary>
    public int BackupFileCount => Entries.Count(e => e.Original is not null);

    /// <summary>需要对目标目录做的改动数（覆盖 + 新增）。</summary>
    public int ApplyCount => OverwrittenCount + AddedCount;

    public bool HasChanges => ApplyCount > 0;
}
