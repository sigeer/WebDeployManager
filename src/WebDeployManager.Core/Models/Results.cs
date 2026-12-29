namespace WebDeployManager.Core.Models;

/// <summary>一次更新执行的结果。</summary>
public sealed class DeployResult
{
    public required DeployPlan Plan { get; init; }

    /// <summary>备份 ID；为 null 表示没有产生任何改动，也未创建备份。</summary>
    public string? BackupId { get; init; }

    public string? BackupDirectory { get; init; }
    public BackupManifest? Manifest { get; init; }

    public bool NoChanges => BackupId is null;
}

/// <summary>站点当前（最近一次）更新留下的备份记录（只用于回滚这一次更新，不提供历史浏览）。</summary>
public sealed record CurrentBackup(string Id, string Directory, BackupManifest Manifest);

/// <summary>一次回滚执行的结果。</summary>
public sealed class RollbackResult
{
    public required string BackupId { get; init; }
    public required string BackupDirectory { get; init; }
    public required BackupManifest Manifest { get; init; }

    /// <summary>从备份还原的文件数。</summary>
    public int RestoredCount { get; init; }

    /// <summary>删除的更新新增文件数。</summary>
    public int DeletedCount { get; init; }
}

/// <summary>备份完整性校验结果。</summary>
public sealed class BackupVerification
{
    public required string BackupId { get; init; }
    public required string BackupDirectory { get; init; }
    public required IReadOnlyList<string> Issues { get; init; }

    public bool IsValid => Issues.Count == 0;
}
