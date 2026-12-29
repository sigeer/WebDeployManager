namespace WebDeployManager.Core;

/// <summary>所有业务异常的基类。</summary>
public class DeployException : Exception
{
    public DeployException(string message) : base(message)
    {
    }

    public DeployException(string message, Exception innerException) : base(message, innerException)
    {
    }
}

/// <summary>参数或前置条件不满足（未做任何修改）。</summary>
public sealed class DeployValidationException : DeployException
{
    public DeployValidationException(string message) : base(message)
    {
    }

    public DeployValidationException(string message, Exception innerException) : base(message, innerException)
    {
    }
}

/// <summary>备份文件或清单校验失败。</summary>
public sealed class BackupIntegrityException : DeployException
{
    public BackupIntegrityException(string message) : base(message)
    {
    }
}

/// <summary>同一站点正在被另一个操作占用。</summary>
public sealed class SiteBusyException : DeployException
{
    public SiteBusyException(string message, Exception innerException) : base(message, innerException)
    {
    }
}

/// <summary>回滚前发现目标文件在更新后被修改过。</summary>
public sealed class RollbackConflictException : DeployException
{
    public RollbackConflictException(IReadOnlyList<string> conflicts)
        : base($"有 {conflicts.Count} 个文件在更新后发生了变化，默认拒绝回滚：\n" +
               string.Join("\n", conflicts.Select(c => "  - " + c)))
    {
        Conflicts = conflicts;
    }

    public IReadOnlyList<string> Conflicts { get; }
}

/// <summary>执行阶段失败（更新或回滚中途出错）。</summary>
public sealed class DeployFailedException : DeployException
{
    public DeployFailedException(string message, Exception innerException) : base(message, innerException)
    {
    }
}
