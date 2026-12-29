using WebDeployManager.Core.Models;
using WebDeployManager.Core.Services;

namespace WebDeployManager.Core.Tests;

[TestClass]
public sealed class DeployServiceTests
{
    [TestMethod]
    public async Task Deploy_OnlyBacksUpAndReplacesChangedFiles_AddsNewFiles_AndSkipsIdenticalFiles()
    {
        using var ws = new TestWorkspace();
        ws.WriteSite("index.html", "old-index");
        ws.WriteSite("app.js", "same-js");
        ws.WriteSite("keep.txt", "keep");
        ws.WriteSource("index.html", "new-index");
        ws.WriteSource("app.js", "same-js");
        ws.WriteSource("css/site.css", "new-css");

        var result = await ws.Deploy.DeployAsync(TestWorkspace.DefaultSite, ws.SourceDir);

        Assert.IsFalse(result.NoChanges);
        Assert.IsNotNull(result.BackupId);
        Assert.IsNotNull(result.Manifest);
        Assert.AreEqual(BackupStatus.Completed, result.Manifest.Status);
        Assert.AreEqual(1, result.Manifest.Entries.Count(e => e.Change == FileChange.Overwritten));
        Assert.AreEqual(1, result.Manifest.Entries.Count(e => e.Change == FileChange.Added));
        Assert.AreEqual(1, result.Plan.SkippedCount);

        // 目标目录：更新的已替换、新增的已写入、相同与无关文件保持原样。
        Assert.AreEqual("new-index", ws.ReadSite("index.html"));
        Assert.AreEqual("same-js", ws.ReadSite("app.js"));
        Assert.AreEqual("new-css", ws.ReadSite("css/site.css"));
        Assert.AreEqual("keep", ws.ReadSite("keep.txt"));

        // 每个站点只有一个备份目录（Backups/<站点名>），清单与 files 直接放在其中，不再按备份 ID 分子目录。
        Assert.IsNotNull(result.BackupDirectory);
        Assert.IsNotNull(result.BackupId);
        Assert.IsFalse(string.IsNullOrWhiteSpace(result.BackupId));
        Assert.AreEqual(ws.SiteBackupRoot(), result.BackupDirectory);
        var backupSubdirs = Directory.GetDirectories(result.BackupDirectory);
        Assert.AreEqual(1, backupSubdirs.Length);
        Assert.AreEqual("files", Path.GetFileName(backupSubdirs[0]));

        // 只备份被覆盖的文件，且保持原相对路径。
        var backupIndex = Path.Combine(result.BackupDirectory, "files", "index.html");
        Assert.IsTrue(File.Exists(backupIndex));
        Assert.AreEqual("old-index", File.ReadAllText(backupIndex));
        Assert.IsFalse(File.Exists(Path.Combine(result.BackupDirectory, "files", "app.js")), "内容相同的文件不应备份");
        Assert.IsFalse(File.Exists(Path.Combine(result.BackupDirectory, "files", "css", "site.css")), "新增文件不应备份");
        Assert.IsFalse(File.Exists(Path.Combine(result.BackupDirectory, "files", "keep.txt")), "未涉及的文件不应备份");

        // 清单记录了备份文件与更新后文件的 SHA-256。
        var manifest = ws.ReadManifest();
        var overwritten = manifest.Entries.Single(e => e.Path == "index.html");
        Assert.AreEqual(FileChange.Overwritten, overwritten.Change);
        Assert.AreEqual(TestWorkspace.Sha256OfText("old-index"), overwritten.Original!.Sha256);
        Assert.AreEqual(TestWorkspace.Sha256OfText("new-index"), overwritten.Deployed!.Sha256);

        var added = manifest.Entries.Single(e => e.Path == "css/site.css");
        Assert.AreEqual(FileChange.Added, added.Change);
        Assert.IsNull(added.Original);
        Assert.AreEqual(TestWorkspace.Sha256OfText("new-css"), added.Deployed!.Sha256);

        // manifest.sha256 覆盖 manifest.json 的实际字节。
        var manifestBytes = File.ReadAllBytes(Path.Combine(result.BackupDirectory, "manifest.json"));
        var checksum = File.ReadAllText(Path.Combine(result.BackupDirectory, "manifest.sha256")).Trim();
        Assert.AreEqual(Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(manifestBytes)), checksum);

        var verification = await ws.Backups.VerifyAsync(TestWorkspace.DefaultSite);
        Assert.IsTrue(verification.IsValid, string.Join("; ", verification.Issues));
    }

    [TestMethod]
    public async Task Deploy_WhenNothingChanged_CreatesNoBackupAndTouchesNothing()
    {
        using var ws = new TestWorkspace();
        ws.WriteSite("index.html", "same");
        ws.WriteSource("index.html", "same");
        var before = TestWorkspace.Snapshot(ws.SiteDir);

        var result = await ws.Deploy.DeployAsync(TestWorkspace.DefaultSite, ws.SourceDir);

        Assert.IsTrue(result.NoChanges);
        Assert.IsNull(result.BackupId);
        Assert.AreEqual(1, result.Plan.SkippedCount);
        TestWorkspace.AssertSameSnapshot(before, TestWorkspace.Snapshot(ws.SiteDir));
        // 只可能留下站点锁文件，不应产生任何备份记录目录。
        var backupRoot = ws.SiteBackupRoot();
        Assert.IsTrue(!Directory.Exists(backupRoot) || Directory.GetDirectories(backupRoot).Length == 0, "没有改动时不应创建备份目录");
    }

    [TestMethod]
    public async Task Deploy_TargetFilesNotInSourceAreLeftUntouched()
    {
        using var ws = new TestWorkspace();
        ws.WriteSite("extra/old.txt", "extra");
        ws.WriteSource("new.txt", "new");

        var result = await ws.Deploy.DeployAsync(TestWorkspace.DefaultSite, ws.SourceDir);

        Assert.AreEqual(1, result.Plan.AddedCount);
        Assert.AreEqual(0, result.Plan.OverwrittenCount);
        Assert.AreEqual("extra", ws.ReadSite("extra/old.txt"));
        Assert.AreEqual("new", ws.ReadSite("new.txt"));
    }

    [TestMethod]
    public async Task Deploy_WhenApplyFailsMidway_AutoRestoresSiteAndRecordsFailedManifest()
    {
        using var ws = new TestWorkspace();
        ws.WriteSite("a.txt", "old-a");
        // 目标里先放一个与更新文件同名的目录（非空），让写入 b.txt 必然失败。
        ws.WriteSite("b.txt/keep.txt", "blocking-directory");
        ws.WriteSource("a.txt", "new-a");
        ws.WriteSource("b.txt", "new-b");

        var ex = await Assert.ThrowsExceptionAsync<DeployFailedException>(
            () => ws.Deploy.DeployAsync(TestWorkspace.DefaultSite, ws.SourceDir));
        StringAssert.Contains(ex.Message, "已自动恢复");

        // a.txt 已被覆盖过，失败后被还原；b.txt 目录保持原样；没有残留临时文件。
        Assert.AreEqual("old-a", ws.ReadSite("a.txt"));
        Assert.AreEqual("blocking-directory", ws.ReadSite("b.txt/keep.txt"));
        var snapshot = TestWorkspace.Snapshot(ws.SiteDir);
        Assert.AreEqual(2, snapshot.Count, string.Join(", ", snapshot.Keys));
        Assert.IsFalse(snapshot.Keys.Any(k => k.Contains(".wdm-tmp-", StringComparison.Ordinal)));

        // 失败记录保留，状态为 Failed，备份了 a.txt 的原内容。
        var record = await ws.Backups.GetCurrentAsync(TestWorkspace.DefaultSite);
        Assert.IsNotNull(record);
        Assert.AreEqual(BackupStatus.Failed, record.Manifest.Status);
        Assert.IsFalse(string.IsNullOrWhiteSpace(record.Manifest.Error));
        var backupA = Path.Combine(record.Directory, "files", "a.txt");
        Assert.AreEqual("old-a", File.ReadAllText(backupA));

        // 失败记录仍可回滚（幂等：a.txt 已是原始内容，不算冲突；b.txt 是目录而非文件，安全跳过）。
        var rollback = await ws.Rollback.RollbackAsync(TestWorkspace.DefaultSite);
        Assert.AreEqual(1, rollback.RestoredCount);
        Assert.AreEqual(0, rollback.DeletedCount);
        Assert.AreEqual("old-a", ws.ReadSite("a.txt"));
        Assert.AreEqual("blocking-directory", ws.ReadSite("b.txt/keep.txt"));
    }

    [TestMethod]
    public async Task Deploy_ReportsProgressStages()
    {
        using var ws = new TestWorkspace();
        ws.WriteSite("a.txt", "old-a");
        ws.WriteSource("a.txt", "new-a");
        ws.WriteSource("b.txt", "new-b");
        var reports = new List<WebDeployManager.Core.Progress.OperationProgress>();
        var progress = new ImmediateProgress(reports.Add);

        await ws.Deploy.DeployAsync(TestWorkspace.DefaultSite, ws.SourceDir, progress);

        Assert.IsTrue(reports.Any(r => r.Stage == WebDeployManager.Core.Progress.OperationStage.Planning));
        Assert.IsTrue(reports.Any(r => r.Stage == WebDeployManager.Core.Progress.OperationStage.BackingUp && r.Completed == 1 && r.Total == 1));
        Assert.IsTrue(reports.Any(r => r.Stage == WebDeployManager.Core.Progress.OperationStage.Applying && r.Completed == 2 && r.Total == 2));
    }

    [TestMethod]
    public async Task Deploy_TwoSites_UseSeparateBackupDirectories()
    {
        using var ws = new TestWorkspace();
        var siteB = Path.Combine(ws.Root, "site-b");
        Directory.CreateDirectory(siteB);
        ws.WriteSite("a.txt", "old-a");
        TestWorkspace.WriteFile(siteB, "a.txt", "old-b");
        ws.Sites.Add("siteB", siteB);
        ws.WriteSource("a.txt", "new-a");

        var resultA = await ws.Deploy.DeployAsync(TestWorkspace.DefaultSite, ws.SourceDir);
        var resultB = await ws.Deploy.DeployAsync("siteB", ws.SourceDir);

        Assert.IsNotNull(resultA.BackupDirectory);
        Assert.IsNotNull(resultB.BackupDirectory);
        Assert.AreEqual(ws.SiteBackupRoot("portal"), resultA.BackupDirectory);
        Assert.AreEqual(ws.SiteBackupRoot("siteB"), resultB.BackupDirectory);
        Assert.AreEqual("old-a", File.ReadAllText(Path.Combine(resultA.BackupDirectory, "files", "a.txt")));
        Assert.AreEqual("old-b", File.ReadAllText(Path.Combine(resultB.BackupDirectory, "files", "a.txt")));
    }

    [TestMethod]
    public async Task Deploy_CancelledDuringBackup_DiscardsStagingAndKeepsPreviousBackup()
    {
        using var ws = new TestWorkspace();
        ws.WriteSite("a.txt", "a0");
        ws.WriteSite("b.txt", "b0");
        ws.WriteSource("a.txt", "a1");
        ws.WriteSource("b.txt", "b1");
        var first = await ws.Deploy.DeployAsync(TestWorkspace.DefaultSite, ws.SourceDir);
        Assert.IsNotNull(first.BackupId);

        ws.WriteSource("a.txt", "a2");
        ws.WriteSource("b.txt", "b2");
        using var cts = new CancellationTokenSource();
        var progress = new ImmediateProgress(p =>
        {
            if (p.Stage == WebDeployManager.Core.Progress.OperationStage.BackingUp && p.Completed == 1)
            {
                cts.Cancel();
            }
        });

        await Assert.ThrowsExceptionAsync<OperationCanceledException>(
            () => ws.Deploy.DeployAsync(TestWorkspace.DefaultSite, ws.SourceDir, progress, cts.Token));

        // 站点保持第一次更新后的内容；新备份没有提交，上一次备份保持完整可用。
        Assert.AreEqual("a1", ws.ReadSite("a.txt"));
        Assert.AreEqual("b1", ws.ReadSite("b.txt"));
        var current = await ws.Backups.GetCurrentAsync(TestWorkspace.DefaultSite);
        Assert.IsNotNull(current);
        Assert.AreEqual(first.BackupId, current.Id);
        Assert.AreEqual(BackupStatus.Completed, current.Manifest.Status);
        Assert.AreEqual("a0", File.ReadAllText(Path.Combine(current.Directory, "files", "a.txt")));
        Assert.AreEqual("b0", File.ReadAllText(Path.Combine(current.Directory, "files", "b.txt")));
        var remainingDirs = Directory.GetDirectories(ws.SiteBackupRoot());
        Assert.IsTrue(remainingDirs.All(d => Path.GetFileName(d) == "files"), "不应残留 .staging 目录");
        Assert.IsTrue((await ws.Backups.VerifyAsync(TestWorkspace.DefaultSite)).IsValid);
    }

    private sealed class ImmediateProgress(Action<WebDeployManager.Core.Progress.OperationProgress> handler)
        : IProgress<WebDeployManager.Core.Progress.OperationProgress>
    {
        public void Report(WebDeployManager.Core.Progress.OperationProgress value) => handler(value);
    }
}
