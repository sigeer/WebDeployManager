using System.Security.Cryptography;
using System.Text;
using WebDeployManager.Core.Models;
using WebDeployManager.Core.Services;

namespace WebDeployManager.Core.Tests;

/// <summary>每个测试独立的临时工作目录：app（数据目录）、site（站点目录）、publish（更新目录）。</summary>
internal sealed class TestWorkspace : IDisposable
{
    public const string DefaultSite = "portal";

    public TestWorkspace(string siteName = DefaultSite, bool registerSite = true)
    {
        Root = Path.Combine(Path.GetTempPath(), "wdm-tests", Guid.NewGuid().ToString("N"));
        DataDir = Path.Combine(Root, "app");
        SiteDir = Path.Combine(Root, "site");
        SourceDir = Path.Combine(Root, "publish");
        Directory.CreateDirectory(DataDir);
        Directory.CreateDirectory(SiteDir);
        Directory.CreateDirectory(SourceDir);

        if (registerSite)
        {
            Sites.Add(siteName, SiteDir);
        }
    }

    public string Root { get; }
    public string DataDir { get; }
    public string SiteDir { get; }
    public string SourceDir { get; }

    public AppPaths Paths => new(DataDir);
    public SiteStore Sites => new(Paths);
    public BackupStore Backups => new(Paths);
    public DeployService Deploy => new(Paths, TimeSpan.Zero);
    public RollbackService Rollback => new(Paths, TimeSpan.Zero);

    public string SiteBackupRoot(string siteName = DefaultSite) => Path.Combine(DataDir, "Backups", siteName);

    public void WriteSource(string relativePath, string content) => WriteFile(SourceDir, relativePath, content);

    public void WriteSite(string relativePath, string content) => WriteFile(SiteDir, relativePath, content);

    public string ReadSite(string relativePath) =>
        File.ReadAllText(Path.Combine(SiteDir, relativePath.Replace('/', Path.DirectorySeparatorChar)));

    public string SourceFullPath(string relativePath) => Path.Combine(SourceDir, relativePath.Replace('/', Path.DirectorySeparatorChar));

    /// <summary>在工作目录根下创建一个 zip 更新包（相对 zip 根写入条目），返回 zip 的完整路径。</summary>
    public string CreateZip(string relativePath, params (string Path, string Content)[] files)
    {
        var zipPath = Path.Combine(Root, relativePath.Replace('/', Path.DirectorySeparatorChar));
        Directory.CreateDirectory(Path.GetDirectoryName(zipPath)!);
        using var stream = new FileStream(zipPath, FileMode.Create);
        using var archive = new System.IO.Compression.ZipArchive(stream, System.IO.Compression.ZipArchiveMode.Create);
        foreach (var (path, content) in files)
        {
            var entry = archive.CreateEntry(path, System.IO.Compression.CompressionLevel.Optimal);
            using var entryStream = entry.Open();
            entryStream.Write(Encoding.UTF8.GetBytes(content));
        }

        return zipPath;
    }

    public string SiteFullPath(string relativePath) => Path.Combine(SiteDir, relativePath.Replace('/', Path.DirectorySeparatorChar));

    public BackupManifest ReadManifest(string siteName = DefaultSite) =>
        Backups.ReadManifestAsync(siteName, verifyChecksum: true).GetAwaiter().GetResult();

    public static void WriteFile(string root, string relativePath, string content)
    {
        var full = Path.Combine(root, relativePath.Replace('/', Path.DirectorySeparatorChar));
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        File.WriteAllText(full, content, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
    }

    public static string Sha256OfText(string content) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(content)));

    public static string Sha256OfFile(string path) =>
        Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(path)));

    /// <summary>目录快照：相对路径 → 实际文件内容的 SHA-256。</summary>
    public static Dictionary<string, string> Snapshot(string root)
    {
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        if (!Directory.Exists(root))
        {
            return result;
        }

        var options = new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = 0 };
        foreach (var file in Directory.EnumerateFiles(root, "*", options))
        {
            var relative = Path.GetRelativePath(root, file).Replace('\\', '/');
            result[relative] = Sha256OfFile(file);
        }

        return result;
    }

    public static void AssertSameSnapshot(Dictionary<string, string> expected, Dictionary<string, string> actual)
    {
        Assert.AreEqual(expected.Count, actual.Count, $"文件数不一致。期望: {string.Join(", ", expected.Keys)}；实际: {string.Join(", ", actual.Keys)}");
        foreach (var (path, hash) in expected)
        {
            Assert.IsTrue(actual.TryGetValue(path, out var actualHash), $"缺少文件：{path}");
            Assert.AreEqual(hash, actualHash, $"文件内容不一致：{path}");
        }
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(Root))
            {
                // 清除可能残留的只读属性后删除。
                foreach (var file in Directory.EnumerateFiles(Root, "*", new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = 0 }))
                {
                    File.SetAttributes(file, FileAttributes.Normal);
                }

                Directory.Delete(Root, recursive: true);
            }
        }
        catch
        {
            // 临时目录清理失败不影响测试结果。
        }
    }
}
