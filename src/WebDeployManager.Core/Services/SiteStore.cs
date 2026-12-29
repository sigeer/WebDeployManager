using System.Text.Json;
using System.Text.Json.Serialization;
using WebDeployManager.Core.Models;

namespace WebDeployManager.Core.Services;

/// <summary>站点配置 webdeploy.settings.json 的读写。</summary>
public sealed class SiteStore
{
    internal static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() },
    };

    private readonly AppPaths _paths;
    private readonly object _gate = new();

    public SiteStore(AppPaths paths)
    {
        _paths = paths;
    }

    public IReadOnlyList<SiteConfig> GetAll()
    {
        lock (_gate)
        {
            return Load().Sites.Select(Clone).ToList();
        }
    }

    public SiteConfig Get(string name)
    {
        lock (_gate)
        {
            return Clone(Find(Load(), name));
        }
    }

    public SiteConfig Add(string name, string targetPath, bool aspNetCore = false)
    {
        lock (_gate)
        {
            var settings = Load();
            var siteName = PathGuard.ValidateSiteName(name);
            if (settings.Sites.Any(s => string.Equals(s.Name, siteName, StringComparison.OrdinalIgnoreCase)))
            {
                throw new DeployValidationException($"站点“{siteName}”已存在。");
            }

            var target = ValidateTarget(targetPath, settings, ignoreName: null);
            var site = new SiteConfig { Name = siteName, TargetPath = target, AspNetCore = aspNetCore };
            settings.Sites.Add(site);
            Save(settings);
            return Clone(site);
        }
    }

    public SiteConfig Update(string name, string newTargetPath, bool aspNetCore)
    {
        lock (_gate)
        {
            var settings = Load();
            var site = Find(settings, name);
            var target = ValidateTarget(newTargetPath, settings, ignoreName: site.Name);
            site.TargetPath = target;
            site.AspNetCore = aspNetCore;
            Save(settings);
            return Clone(site);
        }
    }

    /// <summary>移除站点配置；已有的备份目录与文件保留，不删除。</summary>
    public bool Remove(string name)
    {
        lock (_gate)
        {
            var settings = Load();
            var removed = settings.Sites.RemoveAll(s => string.Equals(s.Name, name, StringComparison.OrdinalIgnoreCase));
            if (removed > 0)
            {
                Save(settings);
            }

            return removed > 0;
        }
    }

    private string ValidateTarget(string targetPath, AppSettings settings, string? ignoreName)
    {
        var target = PathGuard.NormalizeFullPath(targetPath?.Trim() ?? string.Empty);
        if (!Directory.Exists(target))
        {
            throw new DeployValidationException($"站点目录不存在：{target}");
        }

        PathGuard.EnsureDisjoint(target, _paths.DataDir, "站点目录", "应用数据目录");

        var duplicate = settings.Sites.FirstOrDefault(s =>
            !string.Equals(s.Name, ignoreName, StringComparison.OrdinalIgnoreCase) &&
            string.Equals(Path.TrimEndingDirectorySeparator(Path.GetFullPath(s.TargetPath)), target, PathGuard.PathComparison));
        if (duplicate is not null)
        {
            throw new DeployValidationException($"该目录已被站点“{duplicate.Name}”使用：{target}");
        }

        return target;
    }

    private static SiteConfig Find(AppSettings settings, string name)
    {
        var site = settings.Sites.FirstOrDefault(s => string.Equals(s.Name, name, StringComparison.OrdinalIgnoreCase));
        return site ?? throw new DeployValidationException($"未找到站点“{name}”，请先添加站点。");
    }

    private AppSettings Load()
    {
        if (!File.Exists(_paths.SettingsFile))
        {
            return new AppSettings();
        }

        try
        {
            var json = File.ReadAllText(_paths.SettingsFile);
            var settings = JsonSerializer.Deserialize<AppSettings>(json, JsonOptions) ?? new AppSettings();
            settings.Sites ??= [];
            foreach (var site in settings.Sites)
            {
                PathGuard.ValidateSiteName(site.Name);
                if (string.IsNullOrWhiteSpace(site.TargetPath))
                {
                    throw new DeployValidationException($"站点“{site.Name}”缺少目标目录。");
                }
            }

            return settings;
        }
        catch (JsonException ex)
        {
            throw new DeployValidationException($"站点配置文件格式无效：{_paths.SettingsFile}（{ex.Message}）");
        }
        catch (DeployValidationException ex)
        {
            throw new DeployValidationException($"站点配置文件无效：{_paths.SettingsFile}（{ex.Message}）");
        }
    }

    private void Save(AppSettings settings)
    {
        Directory.CreateDirectory(_paths.DataDir);
        var bytes = JsonSerializer.SerializeToUtf8Bytes(settings, JsonOptions);
        var temp = _paths.SettingsFile + ".tmp-" + Guid.NewGuid().ToString("N");
        try
        {
            File.WriteAllBytes(temp, bytes);
            File.Move(temp, _paths.SettingsFile, overwrite: true);
        }
        finally
        {
            if (File.Exists(temp))
            {
                try { File.Delete(temp); } catch { /* 忽略清理失败 */ }
            }
        }
    }

    private static SiteConfig Clone(SiteConfig site) =>
        new() { Name = site.Name, TargetPath = site.TargetPath, AspNetCore = site.AspNetCore };
}
