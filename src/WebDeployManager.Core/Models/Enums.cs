namespace WebDeployManager.Core.Models;

/// <summary>一次更新备份记录的状态。</summary>
public enum BackupStatus
{
    /// <summary>更新已完成（可回滚）。</summary>
    Completed,

    /// <summary>应用更新时失败，已尝试自动恢复。</summary>
    Failed,

    /// <summary>已经回滚过。</summary>
    RolledBack,
}

/// <summary>单个文件在本次更新中的变更类型。</summary>
public enum FileChange
{
    /// <summary>目标中已有该文件，内容被替换（有备份）。</summary>
    Overwritten,

    /// <summary>目标中原本没有该文件，更新后新增（无备份，回滚时删除）。</summary>
    Added,
}
