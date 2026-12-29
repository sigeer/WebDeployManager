using WebDeployManager.Core.Progress;
using WebDeployManager.Core.Services;

namespace WebDeployManager.Core.Tests;

[TestClass]
public sealed class AspNetCoreOfflineTests
{
    private const string MarkerName = OfflineManager.FileName;

    private static TestWorkspace CreateAspNetCoreWorkspace()
    {
        var ws = new TestWorkspace();
        ws.Sites.Update(TestWorkspace.DefaultSite, ws.SiteDir, aspNetCore: true);
        return ws;
    }

    [TestMethod]
    public async Task Deploy_AspNetCoreSite_WritesOfflineFileBeforeOverwriting_AndRemovesItAfterwards()
    {
        using var ws = CreateAspNetCoreWorkspace();
        ws.WriteSite("index.html", "old-index");
        ws.WriteSource("index.html", "new-index");
        ws.WriteSource("new.txt", "new-file");
        var markerPath = ws.SiteFullPath(MarkerName);

        var applyingSawMarker = new List<bool>();
        var backingUpSawMarker = new List<bool>();
        var progress = new InlineProgress(p =>
        {
            if (p.Stage == OperationStage.Applying)
            {
                applyingSawMarker.Add(File.Exists(markerPath));
            }
            else if (p.Stage == OperationStage.BackingUp)
            {
                backingUpSawMarker.Add(File.Exists(markerPath));
            }
        });

        var result = await ws.Deploy.DeployAsync(TestWorkspace.DefaultSite, ws.SourceDir, progress);

        Assert.AreEqual(2, applyingSawMarker.Count, "应覆盖 1 个文件并新增 1 个文件");
        Assert.IsTrue(applyingSawMarker.All(x => x), "覆盖/新增每个文件时 app_offline.htm 都必须已存在");
        Assert.IsTrue(backingUpSawMarker.Count > 0);
        Assert.IsTrue(backingUpSawMarker.All(x => !x), "备份阶段站点应仍在线");

        Assert.IsFalse(File.Exists(markerPath), "更新成功后应移除 app_offline.htm");
        Assert.AreEqual("new-index", ws.ReadSite("index.html"));
        Assert.AreEqual("new-file", ws.ReadSite("new.txt"));
        Assert.IsFalse(result.Manifest!.Entries.Any(e => string.Equals(e.Path, MarkerName, StringComparison.OrdinalIgnoreCase)));
        Assert.IsFalse(File.Exists(Path.Combine(result.BackupDirectory!, "files", MarkerName)));
    }

    [TestMethod]
    public async Task Deploy_AspNetCoreSite_PreservesExistingOfflineFile_AndIgnoresPackageCopy()
    {
        using var ws = CreateAspNetCoreWorkspace();
        ws.WriteSite(MarkerName, "original-maintenance-page");
        ws.WriteSite("index.html", "old-index");
        ws.WriteSource(MarkerName, "from-package");
        ws.WriteSource("index.html", "new-index");
        var markerPath = ws.SiteFullPath(MarkerName);

        string? markerDuringApply = null;
        var progress = new InlineProgress(p =>
        {
            if (p.Stage == OperationStage.Applying)
            {
                markerDuringApply = File.ReadAllText(markerPath);
            }
        });

        var result = await ws.Deploy.DeployAsync(TestWorkspace.DefaultSite, ws.SourceDir, progress);

        Assert.AreEqual(1, result.Plan.OverwrittenCount);
        Assert.AreEqual(0, result.Plan.AddedCount);
        CollectionAssert.Contains(result.Plan.SkippedFiles.ToList(), MarkerName);
        Assert.IsNotNull(markerDuringApply);
        Assert.AreNotEqual("from-package", markerDuringApply);
        StringAssert.Contains(markerDuringApply, "站点正在更新");

        // 结束后写回站点原有的离线页，而不是删除或保留程序生成的页面。
        Assert.AreEqual("original-maintenance-page", File.ReadAllText(markerPath));
        Assert.AreEqual("new-index", ws.ReadSite("index.html"));
    }

    [TestMethod]
    public async Task Deploy_AspNetCoreSite_WhenApplyFails_RestoresFilesAndRemovesOfflineFile()
    {
        using var ws = CreateAspNetCoreWorkspace();
        ws.WriteSite("a.txt", "old-a");
        ws.WriteSite("b.txt/keep.txt", "blocking-directory");
        ws.WriteSource("a.txt", "new-a");
        ws.WriteSource("b.txt", "new-b");
        var markerPath = ws.SiteFullPath(MarkerName);

        var applyingSawMarker = new List<bool>();
        var progress = new InlineProgress(p =>
        {
            if (p.Stage == OperationStage.Applying)
            {
                applyingSawMarker.Add(File.Exists(markerPath));
            }
        });

        await Assert.ThrowsExceptionAsync<DeployFailedException>(
            () => ws.Deploy.DeployAsync(TestWorkspace.DefaultSite, ws.SourceDir, progress));

        Assert.IsTrue(applyingSawMarker.Count >= 1);
        Assert.IsTrue(applyingSawMarker.All(x => x), "应用阶段（含失败前）app_offline.htm 应存在");
        Assert.AreEqual("old-a", ws.ReadSite("a.txt"));
        Assert.AreEqual("blocking-directory", ws.ReadSite("b.txt/keep.txt"));
        Assert.IsFalse(File.Exists(markerPath), "失败恢复后必须移除 app_offline.htm，让站点重新上线");
    }

    [TestMethod]
    public async Task Rollback_AspNetCoreSite_TakesOfflineDuringRestore_AndRemovesMarkerAfterwards()
    {
        using var ws = CreateAspNetCoreWorkspace();
        ws.WriteSite("index.html", "old-index");
        ws.WriteSource("index.html", "new-index");
        ws.WriteSource("added.txt", "added");
        await ws.Deploy.DeployAsync(TestWorkspace.DefaultSite, ws.SourceDir);
        var markerPath = ws.SiteFullPath(MarkerName);
        Assert.IsFalse(File.Exists(markerPath));

        var restoringSawMarker = new List<bool>();
        var progress = new InlineProgress(p =>
        {
            if (p.Stage == OperationStage.Restoring)
            {
                restoringSawMarker.Add(File.Exists(markerPath));
            }
        });

        await ws.Rollback.RollbackAsync(TestWorkspace.DefaultSite, progress: progress);

        Assert.AreEqual(2, restoringSawMarker.Count, "应还原 1 个文件并删除 1 个新增文件");
        Assert.IsTrue(restoringSawMarker.All(x => x), "回滚覆盖/删除文件时 app_offline.htm 必须存在");
        Assert.IsFalse(File.Exists(markerPath), "回滚完成后应移除 app_offline.htm");
        Assert.AreEqual("old-index", ws.ReadSite("index.html"));
        Assert.IsFalse(File.Exists(ws.SiteFullPath("added.txt")));
    }

    [TestMethod]
    public async Task Deploy_PlainSite_DoesNotCreateOfflineFile()
    {
        using var ws = new TestWorkspace(); // 默认不是 ASP.NET Core 站点
        ws.WriteSite("index.html", "old");
        ws.WriteSource("index.html", "new");
        var markerPath = ws.SiteFullPath(MarkerName);

        var sawMarker = false;
        var progress = new InlineProgress(p =>
        {
            if (File.Exists(markerPath))
            {
                sawMarker = true;
            }
        });

        await ws.Deploy.DeployAsync(TestWorkspace.DefaultSite, ws.SourceDir, progress);

        Assert.IsFalse(sawMarker);
        Assert.IsFalse(File.Exists(markerPath));
    }

    [TestMethod]
    public async Task Deploy_AspNetCoreSite_WhenMarkerPathIsDirectory_FailsValidationBeforeBackup()
    {
        using var ws = CreateAspNetCoreWorkspace();
        ws.WriteSite("index.html", "old");
        Directory.CreateDirectory(ws.SiteFullPath(MarkerName));
        ws.WriteSource("index.html", "new");

        await Assert.ThrowsExceptionAsync<DeployValidationException>(
            () => ws.Deploy.DeployAsync(TestWorkspace.DefaultSite, ws.SourceDir));

        Assert.AreEqual("old", ws.ReadSite("index.html"));
        var backupRoot = ws.SiteBackupRoot();
        Assert.IsTrue(!Directory.Exists(backupRoot) || Directory.GetDirectories(backupRoot).Length == 0);
    }

    private sealed class InlineProgress(Action<OperationProgress> handler) : IProgress<OperationProgress>
    {
        public void Report(OperationProgress value) => handler(value);
    }
}
