using System.IO;
using System.Windows;
using Microsoft.Win32;
using WebDeployManager.Core;
using WebDeployManager.Core.Models;
using WebDeployManager.Core.Services;

namespace WebDeployManager.Desktop.Views;

public partial class SiteEditWindow : Window
{
    private readonly bool _isEdit;

    public SiteEditWindow(SiteConfig? existing = null)
    {
        InitializeComponent();
        _isEdit = existing is not null;
        Title = _isEdit ? $"编辑站点 - {existing!.Name}" : "添加站点";
        if (existing is not null)
        {
            NameBox.Text = existing.Name;
            TargetBox.Text = existing.TargetPath;
            AspNetCoreBox.IsChecked = existing.AspNetCore;
            NameBox.IsEnabled = false; // 站点名即备份目录名，不支持重命名
        }

        Loaded += (_, _) => (NameBox.IsEnabled ? NameBox : TargetBox).Focus();
    }

    public string SiteName => NameBox.Text.Trim();

    public string TargetPath => TargetBox.Text.Trim();

    public bool AspNetCore => AspNetCoreBox.IsChecked == true;

    private void BrowseTarget_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFolderDialog { Title = "选择站点目录", Multiselect = false };
        if (Directory.Exists(TargetBox.Text))
        {
            dialog.InitialDirectory = TargetBox.Text;
        }

        if (dialog.ShowDialog(this) == true)
        {
            TargetBox.Text = dialog.FolderName;
        }
    }

    private void Ok_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            if (!_isEdit)
            {
                PathGuard.ValidateSiteName(SiteName);
            }

            if (string.IsNullOrWhiteSpace(TargetPath))
            {
                throw new DeployValidationException("请填写站点目录。");
            }

            if (!Directory.Exists(TargetPath))
            {
                throw new DeployValidationException($"站点目录不存在：{TargetPath}");
            }

            DialogResult = true;
        }
        catch (DeployException ex)
        {
            MessageBox.Show(this, ex.Message, "输入有误", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }
}
