namespace WebDeployManager.Core.Progress;

public enum OperationStage
{
    Planning,
    BackingUp,
    Applying,
    Verifying,
    Restoring,
    Completed,
}

/// <summary>更新/回滚过程中的进度通知，CLI 与 WPF 共用。</summary>
public sealed record OperationProgress(OperationStage Stage, int Completed, int Total, string? CurrentFile = null);
