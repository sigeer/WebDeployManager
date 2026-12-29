using System.Text;
using System.Text.Json;
using WebDeployManager.Core.Models;
using WebDeployManager.Core.Services;

namespace WebDeployManager.Core.Tests;

[TestClass]
public sealed class ValidationAndStoreTests
{
    [DataTestMethod]
    [DataRow("../evil.txt")]
    [DataRow("a/../../evil.txt")]
    [DataRow("/abs/path.txt")]
    [DataRow("C:/windows/win.ini")]
    [DataRow("a//b.txt")]
    [DataRow("a/./b.txt")]
    [DataRow("a/")]
    [DataRow("a/b:stream")]
    [DataRow("a/trailing.")]
    [DataRow("")]
    [DataRow("   ")]
    public void NormalizeRelative_RejectsUnsafePaths(string path)
    {
        Assert.ThrowsException<DeployValidationException>(() => PathGuard.NormalizeRelative(path));
    }

    [TestMethod]
    public void NormalizeRelative_NormalizesSeparators()
    {
        Assert.AreEqual("bin/app.dll", PathGuard.NormalizeRelative("bin\\app.dll"));
        Assert.AreEqual("a/b/c.txt", PathGuard.NormalizeRelative("a/b/c.txt"));
        Assert.AreEqual("中文/静态 文件.txt", PathGuard.NormalizeRelative("中文\\静态 文件.txt"));
    }

    [TestMethod]
    public void ResolveWithin_StaysInsideRoot()
    {
        using var ws = new TestWorkspace();
        var root = ws.SiteDir;
        var resolved = PathGuard.ResolveWithin(root, "sub/file.txt");
        Assert.AreEqual(Path.GetFullPath(Path.Combine(root, "sub", "file.txt")), resolved);

        Assert.ThrowsException<DeployValidationException>(() => PathGuard.ResolveWithin(root, "../outside.txt"));
    }

    [TestMethod]
    public void EnsureDisjoint_RejectsSameAndNestedDirectories()
    {
        using var ws = new TestWorkspace();
        var nested = Path.Combine(ws.SiteDir, "nested");
        Directory.CreateDirectory(nested);

        Assert.ThrowsException<DeployValidationException>(() => PathGuard.EnsureDisjoint(ws.SiteDir, ws.SiteDir, "A", "B"));
        Assert.ThrowsException<DeployValidationException>(() => PathGuard.EnsureDisjoint(nested, ws.SiteDir, "A", "B"));
        Assert.ThrowsException<DeployValidationException>(() => PathGuard.EnsureDisjoint(ws.SiteDir, nested, "A", "B"));
        Assert.ThrowsException<DeployValidationException>(() => PathGuard.EnsureDisjoint(ws.SiteDir, ws.SiteDir, "A", "B"));
        PathGuard.EnsureDisjoint(ws.SiteDir, ws.SourceDir, "A", "B"); // 无关目录，正常
    }

    [TestMethod]
    public void PathGuard_DoesNotTreatNamePrefixAsNested()
    {
        using var ws = new TestWorkspace();
        var sibling = ws.SiteDir + "-backup";
        Directory.CreateDirectory(sibling);
        PathGuard.EnsureDisjoint(ws.SiteDir, sibling, "A", "B");
    }

    [DataTestMethod]
    [DataRow("")]
    [DataRow("bad name")]
    [DataRow("../escape")]
    [DataRow("a/b")]
    [DataRow(".hidden")]
    [DataRow("CON")]
    [DataRow("a:b")]
    public void ValidateSiteName_RejectsInvalidNames(string name)
    {
        Assert.ThrowsException<DeployValidationException>(() => PathGuard.ValidateSiteName(name));
    }

    [TestMethod]
    public void SiteStore_AddListUpdateRemove_AndKeepsBackupsOnRemove()
    {
        using var ws = new TestWorkspace(registerSite: false);
        var store = ws.Sites;

        var site = store.Add("portal", ws.SiteDir);
        Assert.AreEqual("portal", site.Name);
        Assert.AreEqual(Path.GetFullPath(ws.SiteDir), site.TargetPath);
        Assert.AreEqual(1, store.GetAll().Count);
        Assert.IsTrue(File.Exists(ws.Paths.SettingsFile));

        // 名称大小写不敏感唯一，目标目录不可重复。
        Assert.ThrowsException<DeployValidationException>(() => store.Add("PORTAL", ws.SiteDir));
        var other = Path.Combine(ws.Root, "site2");
        Directory.CreateDirectory(other);
        Assert.ThrowsException<DeployValidationException>(() => store.Add("other", ws.SiteDir));

        // 更新目标目录与站点类型。
        var updated = store.Update("Portal", other, aspNetCore: true);
        Assert.AreEqual("portal", updated.Name);
        Assert.AreEqual(Path.GetFullPath(other), updated.TargetPath);
        Assert.IsTrue(updated.AspNetCore);
        Assert.IsTrue(store.Get("portal").AspNetCore);
        Assert.AreEqual(1, store.GetAll().Count);

        // 移除站点不删除备份目录。
        var siteBackups = ws.SiteBackupRoot("portal");
        Directory.CreateDirectory(siteBackups);
        Assert.IsTrue(store.Remove("portal"));
        Assert.IsTrue(Directory.Exists(siteBackups));
        Assert.AreEqual(0, store.GetAll().Count);
        Assert.IsFalse(store.Remove("portal"));
    }

    [TestMethod]
    public void SiteStore_RejectsInvalidTargets()
    {
        using var ws = new TestWorkspace(registerSite: false);
        var store = ws.Sites;

        Assert.ThrowsException<DeployValidationException>(() => store.Add("missing", Path.Combine(ws.Root, "does-not-exist")));

        // 站点目录不能包含应用数据目录，否则更新/备份可能互相破坏。
        var parent = Path.Combine(ws.DataDir, "www");
        Directory.CreateDirectory(parent);
        var ex = Assert.ThrowsException<DeployValidationException>(() => store.Add("inside", parent));
        StringAssert.Contains(ex.Message, "应用数据目录");

        var containsData = ws.Root;
        Assert.ThrowsException<DeployValidationException>(() => store.Add("containsdata", containsData));
    }

    [TestMethod]
    public async Task Deploy_RejectsUnsafeOrMissingPaths()
    {
        using var ws = new TestWorkspace();
        var nestedSource = Path.Combine(ws.SiteDir, "publish");
        Directory.CreateDirectory(nestedSource);

        await Assert.ThrowsExceptionAsync<DeployValidationException>(
            () => ws.Deploy.PlanAsync(TestWorkspace.DefaultSite, nestedSource));
        await Assert.ThrowsExceptionAsync<DeployValidationException>(
            () => ws.Deploy.PlanAsync(TestWorkspace.DefaultSite, ws.SiteDir));
        await Assert.ThrowsExceptionAsync<DeployValidationException>(
            () => ws.Deploy.PlanAsync(TestWorkspace.DefaultSite, Path.Combine(ws.Root, "missing")));
        await Assert.ThrowsExceptionAsync<DeployValidationException>(
            () => ws.Deploy.PlanAsync("unknown-site", ws.SourceDir));

        // 更新目录不能位于应用数据目录内（否则可能把备份当成更新文件）。
        var sourceInData = Path.Combine(ws.DataDir, "publish-inside");
        Directory.CreateDirectory(sourceInData);
        await Assert.ThrowsExceptionAsync<DeployValidationException>(
            () => ws.Deploy.PlanAsync(TestWorkspace.DefaultSite, sourceInData));
    }

    [TestMethod]
    public async Task Deploy_RejectsSiteThatContainsDataDirectory()
    {
        using var ws = new TestWorkspace(registerSite: false);
        // 手工写入配置：站点目录是数据目录的上级（通过正常 Add 会被拒绝）。
        var json = JsonSerializer.Serialize(new AppSettings
        {
            Sites = [new SiteConfig { Name = "parent", TargetPath = ws.Root }],
        }, new JsonSerializerOptions(JsonSerializerDefaults.Web));
        File.WriteAllText(ws.Paths.SettingsFile, json, Encoding.UTF8);

        var ex = await Assert.ThrowsExceptionAsync<DeployValidationException>(
            () => ws.Deploy.PlanAsync("parent", ws.SourceDir));
        StringAssert.Contains(ex.Message, "应用数据目录");
    }

    [TestMethod]
    public void SiteLock_RejectsConcurrentOperation_AndAllowsAfterDispose()
    {
        using var ws = new TestWorkspace();
        var paths = ws.Paths;

        using (var first = SiteLock.Acquire(paths, TestWorkspace.DefaultSite))
        {
            Assert.ThrowsException<SiteBusyException>(() => SiteLock.Acquire(paths, TestWorkspace.DefaultSite));
        }

        using var again = SiteLock.Acquire(paths, TestWorkspace.DefaultSite);
        Assert.IsNotNull(again);
    }

    [TestMethod]
    public async Task Manifest_WriteRead_NormalizesBackslashPaths_AndRejectsInvalidEntries()
    {
        using var ws = new TestWorkspace();
        var id = ws.Backups.CreateBackupId();
        var good = new BackupManifest
        {
            Id = id,
            SiteName = TestWorkspace.DefaultSite,
            CreatedAt = DateTimeOffset.UtcNow,
            SourcePath = ws.SourceDir,
            TargetPath = ws.SiteDir,
            Status = BackupStatus.Completed,
            Entries =
            [
                new ManifestEntry
                {
                    Path = "sub\\file.txt",
                    Change = FileChange.Overwritten,
                    Original = new FileFingerprint(new string('a', 64), 1),
                    Deployed = new FileFingerprint(new string('b', 64), 2),
                },
            ],
        };

        await ws.Backups.WriteManifestAsync(TestWorkspace.DefaultSite, good);
        Assert.IsTrue(File.Exists(Path.Combine(ws.SiteBackupRoot(), "manifest.json")));
        Assert.IsTrue(File.Exists(Path.Combine(ws.SiteBackupRoot(), "manifest.sha256")));
        var read = await ws.Backups.ReadManifestAsync(TestWorkspace.DefaultSite);
        Assert.AreEqual("sub/file.txt", read.Entries[0].Path);

        // 结构无效的清单（新增条目却带有 Original、路径越界）必须被拒绝。
        var bad = new BackupManifest
        {
            Id = id,
            SiteName = TestWorkspace.DefaultSite,
            CreatedAt = DateTimeOffset.UtcNow,
            SourcePath = ws.SourceDir,
            TargetPath = ws.SiteDir,
            Status = BackupStatus.Completed,
            Entries =
            [
                new ManifestEntry
                {
                    Path = "../evil.txt",
                    Change = FileChange.Added,
                    Original = new FileFingerprint(new string('a', 64), 1),
                    Deployed = new FileFingerprint(new string('b', 64), 2),
                },
            ],
        };
        await ws.Backups.WriteManifestAsync(TestWorkspace.DefaultSite, bad);
        await Assert.ThrowsExceptionAsync<BackupIntegrityException>(() => ws.Backups.ReadManifestAsync(TestWorkspace.DefaultSite));
    }

    [TestMethod]
    public async Task GetCurrentAsync_ReturnsOnlyTheLatestBackup_AndFailsWhenItsManifestIsCorrupt()
    {
        using var ws = new TestWorkspace();
        ws.WriteSite("a.txt", "v0");
        ws.WriteSource("a.txt", "v1");
        var first = await ws.Deploy.DeployAsync(TestWorkspace.DefaultSite, ws.SourceDir);
        ws.WriteSource("a.txt", "v2");
        var second = await ws.Deploy.DeployAsync(TestWorkspace.DefaultSite, ws.SourceDir);
        Assert.AreNotEqual(first.BackupId, second.BackupId);

        var current = await ws.Backups.GetCurrentAsync(TestWorkspace.DefaultSite);
        Assert.IsNotNull(current);
        Assert.AreEqual(second.BackupId, current.Id);
        Assert.AreEqual(ws.SiteBackupRoot(), current.Directory);

        // 每个站点只有一个备份目录：第二次更新替换了第一次的备份，当前备份文件是第二次更新前的 v1。
        Assert.AreEqual("v1", File.ReadAllText(Path.Combine(current.Directory, "files", "a.txt")));
        var backupSubdirs = Directory.GetDirectories(current.Directory);
        Assert.AreEqual(1, backupSubdirs.Length);
        Assert.AreEqual("files", Path.GetFileName(backupSubdirs[0]));

        // 清单损坏时直接报错，且不会留下可用的旧备份。
        File.WriteAllText(Path.Combine(current.Directory, "manifest.json"), "{ not json");
        await Assert.ThrowsExceptionAsync<BackupIntegrityException>(
            () => ws.Backups.GetCurrentAsync(TestWorkspace.DefaultSite));
    }

    [TestMethod]
    public async Task GetCurrentAsync_WhenNoBackups_ReturnsNull()
    {
        using var ws = new TestWorkspace();
        Assert.IsNull(await ws.Backups.GetCurrentAsync(TestWorkspace.DefaultSite));
        Assert.IsNull(await ws.Backups.GetCurrentAsync("site-without-any-backup"));
    }
}
