namespace WebDeployManager.Core.Models;

/// <summary>一个受管理的站点。</summary>
public sealed class SiteConfig
{
    public required string Name { get; set; }
    public required string TargetPath { get; set; }

    /// <summary>
    /// 是否为 ASP.NET Core 站点。为 true 时更新/回滚覆盖文件前会先在站点根目录放置
    /// app_offline.htm 停止站点接收请求，完成（或失败恢复）后再移除。
    /// </summary>
    public bool AspNetCore { get; set; }
}

/// <summary>webdeploy.settings.json 的结构。</summary>
public sealed class AppSettings
{
    public List<SiteConfig> Sites { get; set; } = [];
}
