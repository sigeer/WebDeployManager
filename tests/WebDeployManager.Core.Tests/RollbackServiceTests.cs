using System.Security.Cryptography;
using System.Text;
using WebDeployManager.Core.Models;
using WebDeployManager.Core.Services;

namespace WebDeployManager.Core.Tests;

[TestClass]
public sealed class RollbackServiceTests
{
    [TestMethod]
    public async Task Rollback_RestoresOverwrittenFiles_RemovesAddedFiles_AndLeavesUnrelatedFiles()
    {
        using var ws = new TestWorkspace();
        ws.WriteSite("index.html", "old-index");
        ws.WriteSite("keep.txt", "keep");
        ws.WriteSite("old-only.txt", "old-only");
        ws.WriteSource("index.html", "new-index");
        ws.WriteSource("css/site.css", "new-css");
        ws.WriteSource("js/app.js", "new-js");
        var before = TestWorkspace.Snapshot(ws.SiteDir);

        var deploy = await ws.Deploy.DeployAsync(TestWorkspace.DefaultSite, ws.SourceDir);
        Assert.IsNotNull(deploy.BackupId);
        Assert.AreEqual(TestWorkspace.Sha256OfText("new-index"), TestWorkspace.Sha256OfFile(ws.SiteFullPath("index.html")));

        var rollback = await ws.Rollback.RollbackAsync(TestWorkspace.DefaultSite);

        Assert.AreEqual(deploy.BackupId, rollback.BackupId);
        Assert.AreEqual(1, rollback.RestoredCount);
        Assert.AreEqual(2, rollback.DeletedCount);
        TestWorkspace.AssertSameSnapshot(before, TestWorkspace.Snapshot(ws.SiteDir));
        Assert.IsFalse(Directory.Exists(Path.Combine(ws.SiteDir, "css")), "新增文件产生的空目录应一并清理");
        Assert.IsFalse(Directory.Exists(Path.Combine(ws.SiteDir, "js")));

        // 清单状态与校验文件同步更新。
        var manifest = ws.ReadManifest();
        Assert.AreEqual(BackupStatus.RolledBack, manifest.Status);
        Assert.IsNotNull(manifest.RolledBackAt);
        var manifestBytes = File.ReadAllBytes(Path.Combine(rollback.BackupDirectory, "manifest.json"));
        var checksum = File.ReadAllText(Path.Combine(rollback.BackupDirectory, "manifest.sha256")).Trim();
        Assert.AreEqual(Convert.ToHexStringLower(SHA256.HashData(manifestBytes)), checksum);
        Assert.IsTrue((await ws.Backups.VerifyAsync(TestWorkspace.DefaultSite)).IsValid);
    }

    [TestMethod]
    public async Task Rollback_OnlyRollsBackTheLatestUpdate()
    {
        using var ws = new TestWorkspace();
        ws.WriteSite("index.html", "v0");
        ws.WriteSource("index.html", "v1");
        var deploy1 = await ws.Deploy.DeployAsync(TestWorkspace.DefaultSite, ws.SourceDir);

        ws.WriteSource("index.html", "v2");
        ws.WriteSource("added-in-v2.txt", "v2-add");
        var deploy2 = await ws.Deploy.DeployAsync(TestWorkspace.DefaultSite, ws.SourceDir);
        Assert.AreNotEqual(deploy1.BackupId, deploy2.BackupId);

        var rollback = await ws.Rollback.RollbackAsync(TestWorkspace.DefaultSite);

        // 只回到 v1，而不是 v0。
        Assert.AreEqual(deploy2.BackupId, rollback.BackupId);
        Assert.AreEqual("v1", ws.ReadSite("index.html"));
        Assert.IsFalse(File.Exists(ws.SiteFullPath("added-in-v2.txt")));

        // 每个站点只保留最近一次备份：第二次更新的备份替换了第一次，没有历史备份目录。
        var backupSubdirs = Directory.GetDirectories(ws.SiteBackupRoot());
        Assert.AreEqual(1, backupSubdirs.Length);
        Assert.AreEqual("files", Path.GetFileName(backupSubdirs[0]));
        Assert.AreEqual("v1", File.ReadAllText(Path.Combine(ws.SiteBackupRoot(), "files", "index.html")),
            "当前备份保存的是第二次更新前的原文件（v1）");
        var ex = await Assert.ThrowsExceptionAsync<DeployValidationException>(
            () => ws.Rollback.RollbackAsync(TestWorkspace.DefaultSite));
        StringAssert.Contains(ex.Message, "回滚过");
    }

    [TestMethod]
    public async Task Rollback_WhenLatestBackupFileTampered_FailsIntegrityCheckEvenWithForce()
    {
        using var ws = new TestWorkspace();
        ws.WriteSite("index.html", "old");
        ws.WriteSource("index.html", "new");
        var deploy = await ws.Deploy.DeployAsync(TestWorkspace.DefaultSite, ws.SourceDir);

        // 篡改备份文件内容（保持长度不变，确保命中 SHA-256 校验而不是大小校验）。
        File.WriteAllText(Path.Combine(deploy.BackupDirectory!, "files", "index.html"), "bad");

        var verification = await ws.Backups.VerifyAsync(TestWorkspace.DefaultSite);
        Assert.IsFalse(verification.IsValid);
        Assert.IsTrue(verification.Issues.Any(i => i.Contains("SHA-256", StringComparison.Ordinal)));

        await Assert.ThrowsExceptionAsync<BackupIntegrityException>(
            () => ws.Rollback.RollbackAsync(TestWorkspace.DefaultSite, force: true));
        Assert.AreEqual("new", ws.ReadSite("index.html"), "校验失败时不应修改目标文件");
    }

    [TestMethod]
    public async Task Rollback_WhenManifestTampered_FailsChecksum()
    {
        using var ws = new TestWorkspace();
        ws.WriteSite("index.html", "old");
        ws.WriteSource("index.html", "new");
        var deploy = await ws.Deploy.DeployAsync(TestWorkspace.DefaultSite, ws.SourceDir);

        // 直接改清单（例如把状态改成已回滚）而不更新 manifest.sha256。
        var manifestPath = Path.Combine(deploy.BackupDirectory!, "manifest.json");
        File.WriteAllText(manifestPath, File.ReadAllText(manifestPath).Replace("Completed", "RolledBack"));

        var ex = await Assert.ThrowsExceptionAsync<BackupIntegrityException>(
            () => ws.Rollback.RollbackAsync(TestWorkspace.DefaultSite));
        StringAssert.Contains(ex.Message, "manifest.sha256");
        Assert.AreEqual("new", ws.ReadSite("index.html"));
    }

    [TestMethod]
    public async Task Rollback_WhenTargetModifiedAfterDeploy_RefusesUnlessForced()
    {
        using var ws = new TestWorkspace();
        ws.WriteSite("index.html", "old");
        ws.WriteSite("untouched.txt", "same");
        ws.WriteSource("index.html", "new");
        await ws.Deploy.DeployAsync(TestWorkspace.DefaultSite, ws.SourceDir);

        ws.WriteSite("index.html", "manual-edit");

        var ex = await Assert.ThrowsExceptionAsync<RollbackConflictException>(
            () => ws.Rollback.RollbackAsync(TestWorkspace.DefaultSite));
        CollectionAssert.Contains(ex.Conflicts.ToList(), "index.html（更新后被修改）");
        Assert.AreEqual("manual-edit", ws.ReadSite("index.html"));

        var rollback = await ws.Rollback.RollbackAsync(TestWorkspace.DefaultSite, force: true);
        Assert.AreEqual(1, rollback.RestoredCount);
        Assert.AreEqual("old", ws.ReadSite("index.html"));
        Assert.AreEqual("same", ws.ReadSite("untouched.txt"));
    }

    [TestMethod]
    public async Task Rollback_WhenAddedFileModifiedAfterDeploy_RefusesUnlessForced()
    {
        using var ws = new TestWorkspace();
        ws.WriteSource("new.txt", "added");
        await ws.Deploy.DeployAsync(TestWorkspace.DefaultSite, ws.SourceDir);
        ws.WriteSite("new.txt", "manual-edit");

        await Assert.ThrowsExceptionAsync<RollbackConflictException>(
            () => ws.Rollback.RollbackAsync(TestWorkspace.DefaultSite));
        Assert.AreEqual("manual-edit", ws.ReadSite("new.txt"));

        var rollback = await ws.Rollback.RollbackAsync(TestWorkspace.DefaultSite, force: true);
        Assert.AreEqual(0, rollback.RestoredCount);
        Assert.AreEqual(1, rollback.DeletedCount);
        Assert.IsFalse(File.Exists(ws.SiteFullPath("new.txt")));
    }

    [TestMethod]
    public async Task Rollback_WhenOverwrittenFileDeletedAfterDeploy_RestoresIt()
    {
        using var ws = new TestWorkspace();
        ws.WriteSite("index.html", "old");
        ws.WriteSource("index.html", "new");
        await ws.Deploy.DeployAsync(TestWorkspace.DefaultSite, ws.SourceDir);
        File.Delete(ws.SiteFullPath("index.html"));

        var rollback = await ws.Rollback.RollbackAsync(TestWorkspace.DefaultSite);

        Assert.AreEqual(1, rollback.RestoredCount);
        Assert.AreEqual("old", ws.ReadSite("index.html"));
    }

    [TestMethod]
    public async Task Rollback_WhenNoBackupExists_FailsWithValidationError()
    {
        using var ws = new TestWorkspace();
        var ex = await Assert.ThrowsExceptionAsync<DeployValidationException>(
            () => ws.Rollback.RollbackAsync(TestWorkspace.DefaultSite));
        StringAssert.Contains(ex.Message, "没有任何更新备份");
    }

    [TestMethod]
    public async Task Rollback_WhenLatestBackupHadNoChangedFiles_NoBackupWasCreated_SoPreviousBackupIsRolledBack()
    {
        using var ws = new TestWorkspace();
        ws.WriteSite("index.html", "old");
        ws.WriteSource("index.html", "new");
        var deploy = await ws.Deploy.DeployAsync(TestWorkspace.DefaultSite, ws.SourceDir);

        // 第二次发布内容完全相同：不产生备份，也就没有可回滚的新记录。
        var second = await ws.Deploy.DeployAsync(TestWorkspace.DefaultSite, ws.SourceDir);
        Assert.IsTrue(second.NoChanges);

        var rollback = await ws.Rollback.RollbackAsync(TestWorkspace.DefaultSite);
        Assert.AreEqual(deploy.BackupId, rollback.BackupId);
        Assert.AreEqual("old", ws.ReadSite("index.html"));
    }
}
