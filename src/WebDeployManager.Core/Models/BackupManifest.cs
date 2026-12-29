namespace WebDeployManager.Core.Models;

/// <summary>文件内容指纹（SHA-256 小写十六进制 + 字节数）。</summary>
public sealed record FileFingerprint(string Sha256, long Size);

/// <summary>更新计划与备份清单中的一个文件条目。</summary>
public sealed class ManifestEntry
{
    /// <summary>相对目标根目录的路径，统一使用 / 分隔。</summary>
    public required string Path { get; set; }

    public FileChange Change { get; set; }

    /// <summary>更新前（备份）内容指纹；为 null 表示更新前目标中不存在该文件。</summary>
    public FileFingerprint? Original { get; set; }

    /// <summary>更新后内容指纹；为 null 表示更新后目标中不存在该文件。</summary>
    public FileFingerprint? Deployed { get; set; }

    public ManifestEntry Clone() => new()
    {
        Path = Path,
        Change = Change,
        Original = Original,
        Deployed = Deployed,
    };
}

/// <summary>每个备份目录下的 manifest.json 结构。</summary>
public sealed class BackupManifest
{
    public const int CurrentSchemaVersion = 1;

    public int SchemaVersion { get; set; } = CurrentSchemaVersion;
    public required string Id { get; set; }
    public required string SiteName { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public required string SourcePath { get; set; }
    public required string TargetPath { get; set; }
    public BackupStatus Status { get; set; }
    public DateTimeOffset? RolledBackAt { get; set; }
    public string? Error { get; set; }
    public List<ManifestEntry> Entries { get; set; } = [];
}
