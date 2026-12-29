using System.Text.RegularExpressions;

namespace WebDeployManager.Core.Services;

public sealed record FileEntry(string RelativePath, string FullPath, long Size);

/// <summary>路径安全校验：站点名、相对路径、根目录边界与目录包含关系。</summary>
public static partial class PathGuard
{
    [GeneratedRegex(@"^[A-Za-z0-9][A-Za-z0-9._-]{0,63}$")]
    private static partial Regex SiteNameRegex();

    private static readonly HashSet<string> ReservedDeviceNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "CON", "PRN", "AUX", "NUL",
        "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
        "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9",
    };

    private static readonly char[] InvalidSegmentChars = ['<', '>', ':', '"', '|', '?', '*'];

    public static StringComparison PathComparison =>
        OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

    public static StringComparer PathComparer =>
        OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;

    /// <summary>站点名同时用作备份目录名，限制为字母/数字开头、最长 64 的 [A-Za-z0-9._-]。</summary>
    public static string ValidateSiteName(string? name)
    {
        if (string.IsNullOrWhiteSpace(name) || !SiteNameRegex().IsMatch(name))
        {
            throw new DeployValidationException(
                "站点名只能由字母、数字、点、下划线和连字符组成，必须以字母或数字开头，最长 64 个字符。");
        }

        if (ReservedDeviceNames.Contains(name))
        {
            throw new DeployValidationException($"站点名“{name}”是系统保留名称，请换一个。");
        }

        return name;
    }

    /// <summary>校验并规范化相对路径（统一为 / 分隔），拒绝绝对路径、.. 与非法字符。</summary>
    public static string NormalizeRelative(string? relativePath)
    {
        if (string.IsNullOrWhiteSpace(relativePath))
        {
            throw new DeployValidationException("文件相对路径不能为空。");
        }

        var normalized = relativePath.Replace('\\', '/');
        if (normalized.StartsWith('/') || normalized.Contains(':'))
        {
            throw new DeployValidationException($"文件路径必须是相对路径：{relativePath}");
        }

        foreach (var segment in normalized.Split('/'))
        {
            if (segment.Length == 0 || segment == "." || segment == "..")
            {
                throw new DeployValidationException($"文件路径包含非法片段：{relativePath}");
            }

            if (segment.EndsWith('.') || segment.EndsWith(' ') || segment.Any(c => c < 32 || InvalidSegmentChars.Contains(c)))
            {
                throw new DeployValidationException($"文件路径包含非法字符：{relativePath}");
            }
        }

        return normalized;
    }

    /// <summary>把相对路径解析到 root 下，并确认结果仍在 root 内。</summary>
    public static string ResolveWithin(string root, string relativePath)
    {
        var relative = NormalizeRelative(relativePath);
        var rootFull = Trim(root);
        var full = Path.GetFullPath(Path.Combine(rootFull, relative.Replace('/', Path.DirectorySeparatorChar)));
        if (!IsSameOrUnder(full, rootFull))
        {
            throw new DeployValidationException($"文件路径越出了根目录：{relativePath}");
        }

        return full;
    }

    /// <summary>确认两个目录互不相同、互不包含（例如源目录不能位于目标目录内）。</summary>
    public static void EnsureDisjoint(string pathA, string pathB, string labelA, string labelB)
    {
        var a = Trim(pathA);
        var b = Trim(pathB);
        if (string.Equals(a, b, PathComparison))
        {
            throw new DeployValidationException($"{labelA}与{labelB}不能是同一个目录：{a}");
        }

        if (IsSameOrUnder(a, b))
        {
            throw new DeployValidationException($"{labelA}不能位于{labelB}之内：{a} 位于 {b}");
        }

        if (IsSameOrUnder(b, a))
        {
            throw new DeployValidationException($"{labelB}不能位于{labelA}之内：{b} 位于 {a}");
        }
    }

    /// <summary>递归枚举 root 下全部文件（含隐藏/系统文件）。遇到符号链接或重解析点直接拒绝。</summary>
    public static IReadOnlyList<FileEntry> EnumerateFiles(string root)
    {
        var rootFull = Trim(root);
        var results = new List<FileEntry>();
        var rootInfo = new DirectoryInfo(rootFull);
        if ((rootInfo.Attributes & FileAttributes.ReparsePoint) != 0)
        {
            throw new DeployValidationException($"目录是符号链接或重解析点，无法安全处理：{rootFull}");
        }

        Walk(rootInfo, string.Empty, results);
        results.Sort(static (x, y) => string.CompareOrdinal(x.RelativePath, y.RelativePath));
        return results;
    }

    public static string NormalizeFullPath(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            throw new DeployValidationException("路径不能为空。");
        }

        return Trim(path);
    }

    private static void Walk(DirectoryInfo dir, string prefix, List<FileEntry> results)
    {
        var options = new EnumerationOptions
        {
            AttributesToSkip = 0,
            IgnoreInaccessible = false,
            RecurseSubdirectories = false,
            ReturnSpecialDirectories = false,
        };

        foreach (var info in dir.EnumerateFileSystemInfos("*", options))
        {
            var relative = prefix.Length == 0 ? info.Name : prefix + "/" + info.Name;
            if ((info.Attributes & FileAttributes.ReparsePoint) != 0)
            {
                throw new DeployValidationException($"目录中存在符号链接或重解析点，无法安全处理：{relative}");
            }

            if (info is DirectoryInfo sub)
            {
                Walk(sub, relative, results);
            }
            else
            {
                results.Add(new FileEntry(NormalizeRelative(relative), info.FullName, ((FileInfo)info).Length));
            }
        }
    }

    private static string Trim(string path) => Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));

    private static bool IsSameOrUnder(string path, string root)
    {
        if (string.Equals(path, root, PathComparison))
        {
            return true;
        }

        var prefix = root.EndsWith(Path.DirectorySeparatorChar) ? root : root + Path.DirectorySeparatorChar;
        return path.StartsWith(prefix, PathComparison);
    }
}
