using WebDeployManager.Core.Services;

namespace WebDeployManager.Core.Tests;

[TestClass]
public sealed class ZipSourceTests
{
    [TestMethod]
    public async Task Deploy_FromZip_OverwritesAddsSkips_AndRecordsZipPathInManifest()
    {
        using var ws = new TestWorkspace();
        ws.WriteSite("index.html", "old-index");
        ws.WriteSite("same.js", "same-js");
        ws.WriteSite("keep.txt", "keep");
        var zipPath = ws.CreateZip(
            "packages/publish.zip",
            ("index.html", "new-index"),
            ("same.js", "same-js"),
            ("css/site.css", "new-css"),
            ("sub/dir/new.txt", "nested"));

        var result = await ws.Deploy.DeployAsync(TestWorkspace.DefaultSite, zipPath);

        Assert.IsFalse(result.NoChanges);
        Assert.AreEqual(1, result.Plan.OverwrittenCount);
        Assert.AreEqual(2, result.Plan.AddedCount);
        Assert.AreEqual(1, result.Plan.SkippedCount);
        Assert.AreEqual(Path.GetFullPath(zipPath), result.Plan.SourcePath);
        Assert.AreEqual("new-index", ws.ReadSite("index.html"));
        Assert.AreEqual("same-js", ws.ReadSite("same.js"));
        Assert.AreEqual("new-css", ws.ReadSite("css/site.css"));
        Assert.AreEqual("nested", ws.ReadSite("sub/dir/new.txt"));
        Assert.AreEqual("keep", ws.ReadSite("keep.txt"));

        // 清单记录的是 zip 路径；只备份被覆盖的文件。
        Assert.IsNotNull(result.BackupDirectory);
        var manifest = ws.ReadManifest();
        Assert.AreEqual(Path.GetFullPath(zipPath), manifest.SourcePath);
        Assert.AreEqual("old-index", File.ReadAllText(Path.Combine(result.BackupDirectory, "files", "index.html")));
        Assert.IsFalse(File.Exists(Path.Combine(result.BackupDirectory, "files", "same.js")));
        Assert.IsFalse(File.Exists(Path.Combine(result.BackupDirectory, "files", "css", "site.css")));
        Assert.IsTrue((await ws.Backups.VerifyAsync(TestWorkspace.DefaultSite)).IsValid);

        // 回滚只依赖备份目录，不依赖 zip。
        File.Delete(zipPath);
        var rollback = await ws.Rollback.RollbackAsync(TestWorkspace.DefaultSite);
        Assert.AreEqual(1, rollback.RestoredCount);
        Assert.AreEqual(2, rollback.DeletedCount);
        Assert.AreEqual("old-index", ws.ReadSite("index.html"));
        Assert.IsFalse(File.Exists(ws.SiteFullPath("css/site.css")));
        Assert.IsFalse(Directory.Exists(Path.Combine(ws.SiteDir, "css")));
    }

    [TestMethod]
    public async Task Deploy_FromZip_WhenNothingDiffers_CreatesNoBackup()
    {
        using var ws = new TestWorkspace();
        ws.WriteSite("index.html", "same");
        var zipPath = ws.CreateZip("publish.zip", ("index.html", "same"));

        var result = await ws.Deploy.DeployAsync(TestWorkspace.DefaultSite, zipPath);

        Assert.IsTrue(result.NoChanges);
        Assert.IsNull(result.BackupId);
        Assert.AreEqual(1, result.Plan.SkippedCount);
        Assert.IsTrue(!Directory.Exists(ws.SiteBackupRoot()) || Directory.GetDirectories(ws.SiteBackupRoot()).Length == 0);
    }

    [TestMethod]
    public async Task Deploy_FromEmptyZip_DoesNothing()
    {
        using var ws = new TestWorkspace();
        ws.WriteSite("index.html", "keep");
        var zipPath = ws.CreateZip("empty.zip");

        var result = await ws.Deploy.DeployAsync(TestWorkspace.DefaultSite, zipPath);

        Assert.IsTrue(result.NoChanges);
        Assert.AreEqual("keep", ws.ReadSite("index.html"));
    }

    [TestMethod]
    public async Task Deploy_FromZip_DoesNotStripTopLevelFolder()
    {
        using var ws = new TestWorkspace();
        var zipPath = ws.CreateZip("publish.zip", ("publish/index.html", "from-zip"));

        await ws.Deploy.DeployAsync(TestWorkspace.DefaultSite, zipPath);

        // zip 内路径直接对应站点根目录下的相对路径。
        Assert.AreEqual("from-zip", ws.ReadSite("publish/index.html"));
        Assert.IsFalse(File.Exists(ws.SiteFullPath("index.html")));
    }

    [DataTestMethod]
    [DataRow("../evil.txt")]
    [DataRow("a/../../evil.txt")]
    [DataRow("/abs.txt")]
    [DataRow("C:/abs.txt")]
    public async Task Deploy_FromZip_WithUnsafeEntryPath_IsRejectedWithoutTouchingSite(string entryPath)
    {
        using var ws = new TestWorkspace();
        ws.WriteSite("index.html", "old");
        var zipPath = ws.CreateZip("evil.zip", ("index.html", "new"), (entryPath, "evil"));

        await Assert.ThrowsExceptionAsync<DeployValidationException>(
            () => ws.Deploy.DeployAsync(TestWorkspace.DefaultSite, zipPath));

        Assert.AreEqual("old", ws.ReadSite("index.html"));
        Assert.IsFalse(File.Exists(Path.Combine(ws.Root, "evil.txt")));
        Assert.IsFalse(File.Exists(ws.SiteFullPath("index.html.tmp")));
        Assert.IsTrue(!Directory.Exists(ws.SiteBackupRoot()) || Directory.GetDirectories(ws.SiteBackupRoot()).Length == 0);
    }

    [TestMethod]
    public async Task Deploy_FromZip_WithDuplicateEntries_IsRejected()
    {
        using var ws = new TestWorkspace();
        ws.WriteSite("index.html", "old");
        var zipPath = ws.CreateZip("dup.zip", ("index.html", "one"), ("index.html", "two"));

        var ex = await Assert.ThrowsExceptionAsync<DeployValidationException>(
            () => ws.Deploy.DeployAsync(TestWorkspace.DefaultSite, zipPath));
        StringAssert.Contains(ex.Message, "重复");
        Assert.AreEqual("old", ws.ReadSite("index.html"));
    }

    [TestMethod]
    public async Task Deploy_FromCorruptZipOrNonZipFile_IsRejected()
    {
        using var ws = new TestWorkspace();
        ws.WriteSite("index.html", "old");
        var brokenZip = Path.Combine(ws.Root, "broken.zip");
        File.WriteAllText(brokenZip, "this is not a zip archive");
        var textFile = Path.Combine(ws.Root, "notes.txt");
        File.WriteAllText(textFile, "not a zip");

        var ex1 = await Assert.ThrowsExceptionAsync<DeployValidationException>(
            () => ws.Deploy.DeployAsync(TestWorkspace.DefaultSite, brokenZip));
        StringAssert.Contains(ex1.Message, "zip");

        var ex2 = await Assert.ThrowsExceptionAsync<DeployValidationException>(
            () => ws.Deploy.DeployAsync(TestWorkspace.DefaultSite, textFile));
        StringAssert.Contains(ex2.Message, "必须是目录或 .zip 文件");

        Assert.AreEqual("old", ws.ReadSite("index.html"));
    }

    [TestMethod]
    public async Task Deploy_FromZipInsideDataDirectory_IsRejected()
    {
        using var ws = new TestWorkspace();
        ws.WriteSite("index.html", "old");
        var zipPath = ws.CreateZip("app/pack.zip", ("index.html", "new"));

        var ex = await Assert.ThrowsExceptionAsync<DeployValidationException>(
            () => ws.Deploy.PlanAsync(TestWorkspace.DefaultSite, zipPath));
        StringAssert.Contains(ex.Message, "应用数据目录");
    }

    [TestMethod]
    public async Task Plan_FromZip_ReturnsSameChangesAsDeploy()
    {
        using var ws = new TestWorkspace();
        ws.WriteSite("index.html", "old");
        var zipPath = ws.CreateZip("publish.zip", ("index.html", "new"), ("added.txt", "added"));

        var plan = await ws.Deploy.PlanAsync(TestWorkspace.DefaultSite, zipPath);

        Assert.AreEqual(1, plan.OverwrittenCount);
        Assert.AreEqual(1, plan.AddedCount);
        Assert.AreEqual(Path.GetFullPath(zipPath), plan.SourcePath);
        Assert.AreEqual("old", ws.ReadSite("index.html"), "预览不应修改站点");
    }

    [TestMethod]
    public async Task Deploy_FromZip_ForAspNetCoreSite_StillManagesOfflineFile()
    {
        using var ws = new TestWorkspace();
        ws.Sites.Update(TestWorkspace.DefaultSite, ws.SiteDir, aspNetCore: true);
        ws.WriteSite("index.html", "old");
        var zipPath = ws.CreateZip("publish.zip", ("index.html", "new"));
        var marker = ws.SiteFullPath(OfflineManager.FileName);

        var sawMarker = false;
        var progress = new InlineProgress(p =>
        {
            if (p.Stage == WebDeployManager.Core.Progress.OperationStage.Applying && File.Exists(marker))
            {
                sawMarker = true;
            }
        });

        await ws.Deploy.DeployAsync(TestWorkspace.DefaultSite, zipPath, progress);

        Assert.IsTrue(sawMarker);
        Assert.IsFalse(File.Exists(marker));
        Assert.AreEqual("new", ws.ReadSite("index.html"));
    }

    private sealed class InlineProgress(Action<WebDeployManager.Core.Progress.OperationProgress> handler)
        : IProgress<WebDeployManager.Core.Progress.OperationProgress>
    {
        public void Report(WebDeployManager.Core.Progress.OperationProgress value) => handler(value);
    }
}
