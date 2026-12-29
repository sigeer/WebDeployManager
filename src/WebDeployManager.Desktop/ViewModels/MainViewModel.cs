using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Windows;
using Microsoft.Win32;
using WebDeployManager.Core;
using WebDeployManager.Core.Models;
using WebDeployManager.Core.Progress;
using WebDeployManager.Core.Services;
using WebDeployManager.Desktop.Views;

namespace WebDeployManager.Desktop.ViewModels;

public sealed class SiteItem
{
    public SiteItem(SiteConfig config)
    {
        Name = config.Name;
        TargetPath = config.TargetPath;
        AspNetCore = config.AspNetCore;
    }

    public string Name { get; }

    public string TargetPath { get; }

    public bool AspNetCore { get; }

    public string Detail => $"{TargetPath}  ·  {(AspNetCore ? "ASP.NET Core 站点" : "普通站点")}";

    public SiteConfig ToConfig() => new() { Name = Name, TargetPath = TargetPath, AspNetCore = AspNetCore };
}

public sealed record PlanRow(string Path, string ChangeText, string DetailText);

public sealed class MainViewModel : ObservableObject
{
    private readonly AppPaths _paths;
    private readonly SiteStore _sites;
    private readonly DeployService _deploy;
    private readonly RollbackService _rollback;

    private SiteItem? _selectedSite;
    private string _sourcePath = string.Empty;
    private string _planSummary = "选择站点并填写更新源（目录或 zip 文件）后，点击“预览变更”查看将要新增和覆盖的文件。";
    private string _statusText = "就绪";
    private string _latestBackupText = "尚未选择站点。";
    private string? _latestBackupId;
    private bool _canRollback;
    private bool _isBusy;
    private double _progressValue;
    private CancellationTokenSource? _cts;

    public MainViewModel()
    {
        _paths = new AppPaths();
        _sites = new SiteStore(_paths);
        _deploy = new DeployService(_paths);
        _rollback = new RollbackService(_paths);

        AddSiteCommand = new RelayCommand(AddSite, () => !IsBusy);
        EditSiteCommand = new RelayCommand(EditSite, () => SelectedSite is not null && !IsBusy);
        RemoveSiteCommand = new RelayCommand(RemoveSite, () => SelectedSite is not null && !IsBusy);
        BrowseSourceCommand = new RelayCommand(BrowseSource, () => !IsBusy);
        BrowseSourceZipCommand = new RelayCommand(BrowseSourceZip, () => !IsBusy);
        PreviewCommand = new AsyncRelayCommand(PreviewAsync, CanOperate);
        DeployCommand = new AsyncRelayCommand(DeployAsync, CanOperate);
        CancelCommand = new RelayCommand(Cancel, () => IsBusy && _cts is { IsCancellationRequested: false });
        RollbackCommand = new AsyncRelayCommand(RollbackAsync, () => SelectedSite is not null && !IsBusy && CanRollback && _latestBackupId is not null);
        OpenBackupFolderCommand = new RelayCommand(OpenBackupFolder, () => SelectedSite is not null && !IsBusy);

        LoadSites();
    }

    public ObservableCollection<SiteItem> Sites { get; } = [];

    public ObservableCollection<PlanRow> PlanRows { get; } = [];

    public RelayCommand AddSiteCommand { get; }
    public RelayCommand EditSiteCommand { get; }
    public RelayCommand RemoveSiteCommand { get; }
    public RelayCommand BrowseSourceCommand { get; }
    public RelayCommand BrowseSourceZipCommand { get; }
    public AsyncRelayCommand PreviewCommand { get; }
    public AsyncRelayCommand DeployCommand { get; }
    public RelayCommand CancelCommand { get; }
    public AsyncRelayCommand RollbackCommand { get; }
    public RelayCommand OpenBackupFolderCommand { get; }

    public string DataRootText => $"数据目录（备份位于其下 Backups 文件夹）：{_paths.DataDir}";

    public SiteItem? SelectedSite
    {
        get => _selectedSite;
        set
        {
            if (SetProperty(ref _selectedSite, value))
            {
                ClearPlan();
                StatusText = value is null ? "请先添加并选择一个站点。" : "就绪";
                _ = RefreshLatestAsync();
                RaiseCommands();
            }
        }
    }

    public string SourcePath
    {
        get => _sourcePath;
        set
        {
            if (SetProperty(ref _sourcePath, value))
            {
                RaiseCommands();
            }
        }
    }

    public string PlanSummary
    {
        get => _planSummary;
        private set => SetProperty(ref _planSummary, value);
    }

    public string StatusText
    {
        get => _statusText;
        private set => SetProperty(ref _statusText, value);
    }

    public string LatestBackupText
    {
        get => _latestBackupText;
        private set => SetProperty(ref _latestBackupText, value);
    }

    public bool CanRollback
    {
        get => _canRollback;
        private set
        {
            if (SetProperty(ref _canRollback, value))
            {
                RollbackCommand.RaiseCanExecuteChanged();
            }
        }
    }

    public bool IsBusy
    {
        get => _isBusy;
        private set
        {
            if (SetProperty(ref _isBusy, value))
            {
                RaiseCommands();
            }
        }
    }

    public double ProgressValue
    {
        get => _progressValue;
        private set => SetProperty(ref _progressValue, value);
    }

    // ---------- 命令实现 ----------

    private void AddSite()
    {
        var dialog = new SiteEditWindow { Owner = Application.Current.MainWindow };
        if (dialog.ShowDialog() != true)
        {
            return;
        }

        try
        {
            var site = _sites.Add(dialog.SiteName, dialog.TargetPath, dialog.AspNetCore);
            LoadSites(site.Name);
            StatusText = $"已添加站点“{site.Name}”。";
        }
        catch (DeployException ex)
        {
            ShowMessage(ex.Message, "无法添加站点", MessageBoxImage.Warning);
        }
    }

    private void EditSite()
    {
        if (SelectedSite is null)
        {
            return;
        }

        var current = SelectedSite.ToConfig();
        var dialog = new SiteEditWindow(current) { Owner = Application.Current.MainWindow };
        if (dialog.ShowDialog() != true)
        {
            return;
        }

        try
        {
            var site = _sites.Update(current.Name, dialog.TargetPath, dialog.AspNetCore);
            LoadSites(site.Name);
            StatusText = $"已更新站点“{site.Name}”的设置。";
        }
        catch (DeployException ex)
        {
            ShowMessage(ex.Message, "无法更新站点", MessageBoxImage.Warning);
        }
    }

    private void RemoveSite()
    {
        if (SelectedSite is null)
        {
            return;
        }

        var name = SelectedSite.Name;
        var confirm = MessageBox.Show(
            Application.Current.MainWindow,
            $"确定移除站点“{name}”吗？\n\n只移除站点配置，已经生成的备份目录与文件会保留在数据目录的 Backups 下。",
            "移除站点", MessageBoxButton.OKCancel, MessageBoxImage.Question);
        if (confirm != MessageBoxResult.OK)
        {
            return;
        }

        try
        {
            _sites.Remove(name);
            LoadSites();
            StatusText = $"已移除站点“{name}”。";
        }
        catch (DeployException ex)
        {
            ShowMessage(ex.Message, "无法移除站点", MessageBoxImage.Warning);
        }
    }

    private void BrowseSource()
    {
        var dialog = new OpenFolderDialog { Title = "选择更新目录（发布文件所在目录）", Multiselect = false };
        var current = SourcePath.Trim();
        if (Directory.Exists(current))
        {
            dialog.InitialDirectory = current;
        }

        if (dialog.ShowDialog(Application.Current.MainWindow) == true)
        {
            SourcePath = dialog.FolderName;
        }
    }

    private void BrowseSourceZip()
    {
        var dialog = new OpenFileDialog
        {
            Title = "选择更新 zip 压缩包",
            Filter = "zip 压缩包 (*.zip)|*.zip|所有文件 (*.*)|*.*",
            CheckFileExists = true,
            Multiselect = false,
        };
        var current = SourcePath.Trim();
        var currentDirectory = File.Exists(current) ? Path.GetDirectoryName(current) : current;
        if (!string.IsNullOrEmpty(currentDirectory) && Directory.Exists(currentDirectory))
        {
            dialog.InitialDirectory = currentDirectory;
        }

        if (dialog.ShowDialog(Application.Current.MainWindow) == true)
        {
            SourcePath = dialog.FileName;
        }
    }

    private async Task PreviewAsync()
    {
        if (!TryGetInputs(out var site, out var source))
        {
            return;
        }

        SetBusy(true);
        PlanRows.Clear();
        PlanSummary = "正在分析变更…";
        StatusText = "正在分析变更…";
        ProgressValue = 0;
        try
        {
            var progress = CreateProgress();
            var plan = await Task.Run(() => _deploy.PlanAsync(site.Name, source, progress));
            ApplyPlan(plan);
            StatusText = plan.HasChanges ? "预览完成，尚未修改任何文件。" : "预览完成：没有需要更新的文件。";
        }
        catch (DeployException ex)
        {
            ClearPlan("无法生成更新计划。");
            StatusText = "无法生成更新计划。";
            ShowMessage(ex.Message, "预览失败", MessageBoxImage.Warning);
        }
        catch (Exception ex)
        {
            ClearPlan("无法生成更新计划。");
            StatusText = "无法生成更新计划。";
            ShowMessage(ex.Message, "预览失败", MessageBoxImage.Error);
        }
        finally
        {
            SetBusy(false);
        }
    }

    private async Task DeployAsync()
    {
        if (!TryGetInputs(out var site, out var source))
        {
            return;
        }

        SetBusy(true);
        try
        {
            var progress = CreateProgress();
            PlanRows.Clear();
            PlanSummary = "正在分析变更…";
            StatusText = "正在分析变更…";
            ProgressValue = 0;

            var plan = await Task.Run(() => _deploy.PlanAsync(site.Name, source, progress));
            ApplyPlan(plan);
            if (!plan.HasChanges)
            {
                StatusText = "没有需要更新的文件，未创建备份。";
                ShowMessage("更新源中的文件与站点当前内容完全一致，没有需要更新的文件，也未创建备份。", "无需更新", MessageBoxImage.Information);
                return;
            }

            var confirm = BuildDeployConfirm(site, plan);
            if (MessageBox.Show(Application.Current.MainWindow, confirm, "确认更新", MessageBoxButton.OKCancel, MessageBoxImage.Question) != MessageBoxResult.OK)
            {
                StatusText = "已取消更新，尚未修改任何文件。";
                return;
            }

            _cts = new CancellationTokenSource();
            RaiseCommands();
            StatusText = "正在更新…";
            ProgressValue = 0;

            var result = await Task.Run(() => _deploy.DeployAsync(site.Name, source, progress, _cts.Token));
            ClearPlan("更新完成，可回滚最近一次更新。");
            StatusText = $"更新完成，备份 ID：{result.BackupId}";
            ShowMessage(
                $"更新完成。\n\n新增 {result.Plan.AddedCount} 个文件，覆盖 {result.Plan.OverwrittenCount} 个文件，跳过（内容相同）{result.Plan.SkippedCount} 个。\n\n备份 ID：{result.BackupId}\n备份目录：{result.BackupDirectory}",
                "更新完成", MessageBoxImage.Information);
        }
        catch (OperationCanceledException)
        {
            ClearPlan("更新已取消，站点未被修改。");
            StatusText = "已取消更新，站点未被修改。";
        }
        catch (DeployException ex)
        {
            ClearPlan("更新未成功。");
            StatusText = "更新失败。";
            ShowMessage(ex.Message, "更新失败", MessageBoxImage.Error);
        }
        catch (Exception ex)
        {
            ClearPlan("更新未成功。");
            StatusText = "更新失败。";
            ShowMessage(ex.Message, "更新失败", MessageBoxImage.Error);
        }
        finally
        {
            _cts?.Dispose();
            _cts = null;
            SetBusy(false);
            await RefreshLatestAsync();
        }
    }

    private async Task RollbackAsync()
    {
        if (SelectedSite is null || _latestBackupId is null || !CanRollback)
        {
            return;
        }

        var site = SelectedSite;
        var backupId = _latestBackupId;
        var offlineNote = site.AspNetCore
            ? $"\n\nASP.NET Core 站点：回滚覆盖/删除文件前会放置 app_offline.htm，完成后自动移除；站点原有的同名文件会原样还原。"
            : string.Empty;
        var confirm = $"即将把站点“{site.Name}”回滚到最近一次更新之前（备份 {backupId}）。\n\n" +
                      "被覆盖的文件会从备份还原，更新时新增的文件会被删除；其他文件不受影响。" + offlineNote +
                      "\n\n是否继续？";
        if (MessageBox.Show(Application.Current.MainWindow, confirm, "确认回滚", MessageBoxButton.OKCancel, MessageBoxImage.Question) != MessageBoxResult.OK)
        {
            StatusText = "已取消回滚。";
            return;
        }

        SetBusy(true);
        _cts = new CancellationTokenSource();
        RaiseCommands();
        try
        {
            var progress = CreateProgress();
            StatusText = "正在回滚…";
            ProgressValue = 0;
            RollbackResult result;
            try
            {
                result = await Task.Run(() => _rollback.RollbackAsync(site.Name, force: false, progress, _cts.Token));
            }
            catch (RollbackConflictException ex)
            {
                var forceConfirm = MessageBox.Show(
                    Application.Current.MainWindow,
                    $"{ex.Message}\n\n是否强制回滚？这些文件在更新后所做的修改将被覆盖，且无法恢复。",
                    "回滚冲突", MessageBoxButton.YesNo, MessageBoxImage.Warning);
                if (forceConfirm != MessageBoxResult.Yes)
                {
                    StatusText = "已取消回滚，目标文件保持不变。";
                    return;
                }

                result = await Task.Run(() => _rollback.RollbackAsync(site.Name, force: true, progress, _cts.Token));
            }

            ClearPlan("回滚完成，可重新预览并再次更新。");
            StatusText = $"回滚完成，备份 {result.BackupId} 已标记为“已回滚”。";
            ShowMessage(
                $"回滚完成。\n\n已从备份还原 {result.RestoredCount} 个文件，删除更新新增文件 {result.DeletedCount} 个。\n备份 {result.BackupId} 已标记为“已回滚”。",
                "回滚完成", MessageBoxImage.Information);
        }
        catch (OperationCanceledException)
        {
            StatusText = "已取消回滚。";
        }
        catch (RollbackConflictException ex)
        {
            StatusText = "回滚被拒绝：目标文件在更新后被修改。";
            ShowMessage(ex.Message, "回滚被拒绝", MessageBoxImage.Warning);
        }
        catch (BackupIntegrityException ex)
        {
            StatusText = "回滚失败：备份校验未通过。";
            ShowMessage(ex.Message, "备份校验失败", MessageBoxImage.Error);
        }
        catch (DeployException ex)
        {
            StatusText = "回滚失败。";
            ShowMessage(ex.Message, "回滚失败", MessageBoxImage.Error);
        }
        catch (Exception ex)
        {
            StatusText = "回滚失败。";
            ShowMessage(ex.Message, "回滚失败", MessageBoxImage.Error);
        }
        finally
        {
            _cts?.Dispose();
            _cts = null;
            SetBusy(false);
            await RefreshLatestAsync();
        }
    }

    private void Cancel()
    {
        if (_cts is null || _cts.IsCancellationRequested)
        {
            return;
        }

        _cts.Cancel();
        StatusText = "正在取消…（若已开始替换文件，会在本次操作结束后停止，以保证站点文件一致）";
        RaiseCommands();
    }

    private void OpenBackupFolder()
    {
        if (SelectedSite is null)
        {
            return;
        }

        var directory = Path.Combine(_paths.BackupsRoot, SelectedSite.Name);
        if (!Directory.Exists(directory))
        {
            ShowMessage("该站点还没有备份目录。", "打开备份目录", MessageBoxImage.Information);
            return;
        }

        try
        {
            Process.Start(new ProcessStartInfo { FileName = directory, UseShellExecute = true });
        }
        catch (Exception ex)
        {
            ShowMessage($"无法打开目录：{ex.Message}", "打开备份目录", MessageBoxImage.Warning);
        }
    }

    // ---------- 内部辅助 ----------

    private bool CanOperate() => SelectedSite is not null && !IsBusy && !string.IsNullOrWhiteSpace(SourcePath);

    private bool TryGetInputs(out SiteItem site, out string source)
    {
        site = SelectedSite!;
        source = string.Empty;
        if (site is null)
        {
            ShowMessage("请先选择站点。", "缺少站点", MessageBoxImage.Warning);
            return false;
        }

        var raw = SourcePath.Trim();
        if (raw.Length == 0)
        {
            ShowMessage("请先选择或填写更新源（目录或 zip 文件）。", "缺少更新源", MessageBoxImage.Warning);
            return false;
        }

        try
        {
            source = PathGuard.NormalizeFullPath(raw);
        }
        catch (DeployException ex)
        {
            ShowMessage(ex.Message, "更新源无效", MessageBoxImage.Warning);
            return false;
        }

        if (!Directory.Exists(source) && !File.Exists(source))
        {
            ShowMessage($"更新源不存在：{source}", "更新源无效", MessageBoxImage.Warning);
            return false;
        }

        return true;
    }

    private void LoadSites(string? selectName = null)
    {
        var targetName = selectName ?? SelectedSite?.Name;
        Sites.Clear();
        foreach (var config in _sites.GetAll())
        {
            Sites.Add(new SiteItem(config));
        }

        var next = Sites.FirstOrDefault(s => string.Equals(s.Name, targetName, StringComparison.OrdinalIgnoreCase)) ?? Sites.FirstOrDefault();
        SelectedSite = next;
    }

    private void ApplyPlan(DeployPlan plan)
    {
        PlanRows.Clear();
        foreach (var entry in plan.Entries)
        {
            var row = entry.Change == FileChange.Overwritten
                ? new PlanRow(
                    entry.Path,
                    "覆盖",
                    $"原 {FormatSize(entry.Original?.Size ?? 0)} → 新 {FormatSize(entry.Deployed?.Size ?? 0)}（先备份原文件）")
                : new PlanRow(
                    entry.Path,
                    "新增",
                    $"新文件 {FormatSize(entry.Deployed?.Size ?? 0)}");
            PlanRows.Add(row);
        }

        PlanSummary = $"新增 {plan.AddedCount} 个，覆盖 {plan.OverwrittenCount} 个（将备份 {plan.BackupFileCount} 个文件），跳过（内容相同）{plan.SkippedCount} 个。";
    }

    private void ClearPlan(string? summary = null)
    {
        PlanRows.Clear();
        PlanSummary = summary ?? "选择站点并填写更新源（目录或 zip 文件）后，点击“预览变更”查看将要新增和覆盖的文件。";
        ProgressValue = 0;
    }

    private string BuildDeployConfirm(SiteItem site, DeployPlan plan)
    {
        var text = $"即将更新站点“{site.Name}”\n\n" +
                   $"更新源：{plan.SourcePath}\n" +
                   $"站点目录：{plan.TargetPath}\n\n" +
                   $"新增 {plan.AddedCount} 个文件，覆盖 {plan.OverwrittenCount} 个文件（先备份 {plan.BackupFileCount} 个原文件），跳过（内容相同）{plan.SkippedCount} 个。";
        if (plan.BackupFileCount > 0)
        {
            text += $"\n备份位置：{Path.Combine(_paths.BackupsRoot, site.Name)}";
        }

        if (site.AspNetCore)
        {
            text += "\n\nASP.NET Core 站点：覆盖文件前会在站点根目录放置 app_offline.htm 停止站点，完成后自动移除；站点原有同名文件会原样还原。";
        }

        return text + "\n\n确认执行更新？";
    }

    private async Task RefreshLatestAsync()
    {
        var site = SelectedSite;
        if (site is null)
        {
            _latestBackupId = null;
            LatestBackupText = "尚未选择站点。";
            CanRollback = false;
            RaiseCommands();
            return;
        }

        LatestBackupText = "正在读取最近一次备份…";
        try
        {
            var current = await Task.Run(() => _rollback.GetCurrentAsync(site.Name));
            if (!ReferenceEquals(SelectedSite, site))
            {
                return;
            }

            if (current is null)
            {
                _latestBackupId = null;
                LatestBackupText = "该站点还没有更新备份。";
                CanRollback = false;
            }
            else
            {
                _latestBackupId = current.Id;
                var manifest = current.Manifest;
                var time = manifest.CreatedAt.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss");
                var counts = $"覆盖 {manifest.Entries.Count(e => e.Change == FileChange.Overwritten)} 个，新增 {manifest.Entries.Count(e => e.Change == FileChange.Added)} 个";
                LatestBackupText = manifest.Status switch
                {
                    BackupStatus.Completed => $"最近更新：{current.Id}（{time}），{counts}。可回滚到更新前。",
                    BackupStatus.Failed => $"最近更新：{current.Id}（{time}），更新失败并已自动恢复。仍可再次回滚确认。",
                    BackupStatus.RolledBack => $"最近更新：{current.Id}（{time}）已于 {manifest.RolledBackAt?.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss")} 回滚，没有可回滚的内容。",
                    _ => $"最近更新：{current.Id}",
                };
                CanRollback = manifest.Status != BackupStatus.RolledBack;
            }
        }
        catch (Exception ex)
        {
            if (!ReferenceEquals(SelectedSite, site))
            {
                return;
            }

            _latestBackupId = null;
            CanRollback = false;
            LatestBackupText = "无法读取最近一次备份：" + ex.Message;
        }

        RaiseCommands();
    }

    private IProgress<OperationProgress> CreateProgress() => new Progress<OperationProgress>(OnProgress);

    private void OnProgress(OperationProgress progress)
    {
        var label = progress.Stage switch
        {
            OperationStage.Planning => "正在分析变更",
            OperationStage.BackingUp => "正在备份将被覆盖的文件",
            OperationStage.Applying => "正在应用更新",
            OperationStage.Verifying => "正在校验备份",
            OperationStage.Restoring => "正在回滚",
            _ => "处理中",
        };

        ProgressValue = progress.Total == 0 ? 0 : Math.Clamp(progress.Completed * 100.0 / progress.Total, 0, 100);
        StatusText = progress.CurrentFile is null
            ? $"{label}（{progress.Completed}/{progress.Total}）"
            : $"{label}（{progress.Completed}/{progress.Total}）：{progress.CurrentFile}";
    }

    private void SetBusy(bool busy)
    {
        IsBusy = busy;
        if (!busy)
        {
            ProgressValue = 0;
            RaiseCommands();
        }
    }

    private void RaiseCommands()
    {
        AddSiteCommand.RaiseCanExecuteChanged();
        EditSiteCommand.RaiseCanExecuteChanged();
        RemoveSiteCommand.RaiseCanExecuteChanged();
        BrowseSourceCommand.RaiseCanExecuteChanged();
        BrowseSourceZipCommand.RaiseCanExecuteChanged();
        PreviewCommand.RaiseCanExecuteChanged();
        DeployCommand.RaiseCanExecuteChanged();
        CancelCommand.RaiseCanExecuteChanged();
        RollbackCommand.RaiseCanExecuteChanged();
        OpenBackupFolderCommand.RaiseCanExecuteChanged();
    }

    private static void ShowMessage(string message, string title, MessageBoxImage icon) =>
        MessageBox.Show(Application.Current.MainWindow, message, title, MessageBoxButton.OK, icon);

    private static string FormatSize(long bytes)
    {
        if (bytes < 1024)
        {
            return $"{bytes} B";
        }

        if (bytes < 1024 * 1024)
        {
            return $"{bytes / 1024.0:0.#} KB";
        }

        if (bytes < 1024L * 1024 * 1024)
        {
            return $"{bytes / (1024.0 * 1024):0.##} MB";
        }

        return $"{bytes / (1024.0 * 1024 * 1024):0.##} GB";
    }
}
