using System.Text;
using WebDeployManager.Core;
using WebDeployManager.Core.Models;
using WebDeployManager.Core.Progress;
using WebDeployManager.Core.Services;

namespace WebDeployManager.Cli;

internal static class Program
{
    private const int ExitOk = 0;
    private const int ExitFailed = 1;
    private const int ExitUsage = 2;
    private const int ExitCancelled = 130;

    private static async Task<int> Main(string[] args)
    {
        Console.OutputEncoding = Encoding.UTF8;
        using var cts = new CancellationTokenSource();
        Console.CancelKeyPress += (_, e) =>
        {
            e.Cancel = true;
            cts.Cancel();
        };

        try
        {
            var (dataDir, rest) = ExtractDataDir(args);
            var paths = new AppPaths(dataDir);
            return await RunAsync(paths, rest, cts.Token).ConfigureAwait(false);
        }
        catch (UsageException ex)
        {
            Console.Error.WriteLine($"参数错误：{ex.Message}");
            Console.Error.WriteLine();
            PrintUsage();
            return ExitUsage;
        }
        catch (DeployValidationException ex)
        {
            Console.Error.WriteLine($"错误：{ex.Message}");
            return ExitUsage;
        }
        catch (OperationCanceledException)
        {
            Console.Error.WriteLine("已取消。");
            return ExitCancelled;
        }
        catch (DeployException ex)
        {
            Console.Error.WriteLine($"失败：{ex.Message}");
            return ExitFailed;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"未预期的错误：{ex}");
            return ExitFailed;
        }
    }

    private static async Task<int> RunAsync(AppPaths paths, IReadOnlyList<string> args, CancellationToken ct)
    {
        if (args.Count == 0 || IsHelp(args[0]))
        {
            PrintUsage();
            return args.Count == 0 ? ExitUsage : ExitOk;
        }

        var command = args[0];
        var rest = args.Skip(1).ToList();

        switch (command)
        {
            case "sites":
                return RunSites(paths, rest);
            case "deploy":
                return await RunDeployAsync(paths, rest, ct).ConfigureAwait(false);
            case "rollback":
                return await RunRollbackAsync(paths, rest, ct).ConfigureAwait(false);
            default:
                throw new UsageException($"未知命令：{command}");
        }
    }

    private static int RunSites(AppPaths paths, List<string> args)
    {
        if (args.Count == 0)
        {
            throw new UsageException("sites 需要子命令：add | list | set | remove");
        }

        var store = new SiteStore(paths);
        var sub = args[0];
        var rest = args.Skip(1).ToList();
        switch (sub)
        {
            case "list":
            {
                EnsureCount(rest, 0, "sites list");
                var sites = store.GetAll();
                if (sites.Count == 0)
                {
                    Console.WriteLine("尚未配置站点。使用 `wdm sites add <名称> <站点目录> [--aspnet]` 添加。");
                    return ExitOk;
                }

                Console.WriteLine($"{"名称",-16} {"类型",-12}  目标目录");
                foreach (var site in sites)
                {
                    Console.WriteLine($"{site.Name,-16} {(site.AspNetCore ? "ASP.NET Core" : "普通"),-12}  {site.TargetPath}");
                }

                return ExitOk;
            }
            case "add":
            {
                var (positionals, options) = ParseOptions(rest, valueOptions: [], flagOptions: ["--aspnet"]);
                EnsureCount(positionals, 2, "sites add <名称> <站点目录> [--aspnet]");
                var site = store.Add(positionals[0], positionals[1], options.ContainsKey("--aspnet"));
                Console.WriteLine($"已添加站点“{site.Name}” → {site.TargetPath}（{(site.AspNetCore ? "ASP.NET Core 站点，更新前会放置 app_offline.htm" : "普通站点")}）");
                return ExitOk;
            }
            case "set":
            {
                var (positionals, options) = ParseOptions(rest, valueOptions: ["--target", "--aspnet"], flagOptions: []);
                EnsureCount(positionals, 1, "sites set <名称> [--target <站点目录>] [--aspnet on|off]");
                if (options.Count == 0)
                {
                    throw new UsageException("sites set 至少需要 --target 或 --aspnet 之一。");
                }

                var current = store.Get(positionals[0]);
                var target = options.TryGetValue("--target", out var targetValue) ? targetValue! : current.TargetPath;
                var aspNet = current.AspNetCore;
                if (options.TryGetValue("--aspnet", out var aspNetValue))
                {
                    aspNet = ParseBool(aspNetValue, "--aspnet");
                }

                var site = store.Update(current.Name, target, aspNet);
                Console.WriteLine($"已更新站点“{site.Name}”：目标目录 {site.TargetPath}，{(site.AspNetCore ? "ASP.NET Core 站点" : "普通站点")}");
                return ExitOk;
            }
            case "remove":
            {
                EnsureCount(rest, 1, "sites remove <名称>");
                if (!store.Remove(rest[0]))
                {
                    throw new DeployValidationException($"未找到站点“{rest[0]}”。");
                }

                Console.WriteLine($"已移除站点“{rest[0]}”（备份目录保留，不会删除）。");
                return ExitOk;
            }
            default:
                throw new UsageException($"未知的 sites 子命令：{sub}");
        }
    }

    private static bool ParseBool(string? value, string optionName) => value?.Trim().ToLowerInvariant() switch
    {
        "on" or "true" or "1" or "yes" => true,
        "off" or "false" or "0" or "no" => false,
        _ => throw new UsageException($"选项 {optionName} 的值应为 on 或 off。"),
    };

    private static async Task<int> RunDeployAsync(AppPaths paths, List<string> args, CancellationToken ct)
    {
        var (positionals, options) = ParseOptions(args, valueOptions: ["--site", "--source"], flagOptions: ["--yes"]);
        EnsureCount(positionals, 0, "deploy --site <名称> --source <更新目录或 zip 文件> [--yes]");
        var (siteName, source) = RequireSiteAndSource(options);
        var yes = options.ContainsKey("--yes");

        var service = new DeployService(paths);
        var plan = await service.PlanAsync(siteName, source, null, ct).ConfigureAwait(false);
        PrintPlan(plan);
        if (!plan.HasChanges)
        {
            Console.WriteLine("没有需要更新的文件，未创建备份。");
            return ExitOk;
        }

        if (plan.BackupFileCount > 0)
        {
            Console.WriteLine($"将被覆盖的 {plan.BackupFileCount} 个文件会先备份到：{Path.Combine(paths.BackupsRoot, siteName)}");
        }

        if (!yes && !Confirm("确认执行更新？[y/N] "))
        {
            Console.WriteLine("已取消。");
            return ExitOk;
        }

        Console.WriteLine();
        var progress = new SynchronousProgress(ReportProgress);
        var result = await service.DeployAsync(siteName, source, progress, ct).ConfigureAwait(false);

        Console.WriteLine();
        Console.WriteLine("更新完成。");
        Console.WriteLine($"  新增 {result.Plan.AddedCount} 个，覆盖 {result.Plan.OverwrittenCount} 个，跳过（内容相同）{result.Plan.SkippedCount} 个");
        Console.WriteLine($"  备份 ID: {result.BackupId}");
        Console.WriteLine($"  备份目录: {result.BackupDirectory}");
        Console.WriteLine("  备份清单: manifest.json（已生成 manifest.sha256，记录每个备份文件的 SHA-256）");
        return ExitOk;
    }

    private static async Task<int> RunRollbackAsync(AppPaths paths, List<string> args, CancellationToken ct)
    {
        var (positionals, options) = ParseOptions(args, valueOptions: ["--site"], flagOptions: ["--force", "--yes"]);
        EnsureCount(positionals, 0, "rollback --site <名称> [--force] [--yes]");
        var siteName = RequireOption(options, "--site");
        var force = options.ContainsKey("--force");
        var yes = options.ContainsKey("--yes");

        var service = new RollbackService(paths);
        var current = await service.GetCurrentAsync(siteName, ct).ConfigureAwait(false)
                      ?? throw new DeployValidationException($"站点“{siteName}”还没有任何更新备份，无法回滚。");
        if (current.Manifest.Status == BackupStatus.RolledBack)
        {
            throw new DeployValidationException($"最近一次更新（{current.Id}）已经回滚过，没有可回滚的内容。");
        }

        var site = new SiteStore(paths).Get(siteName);
        Console.WriteLine($"即将把站点“{site.Name}”（{site.TargetPath}）回滚到最近一次更新之前（备份 {current.Id}）：");
        Console.WriteLine($"  还原被覆盖文件 {current.Manifest.Entries.Count(e => e.Change == FileChange.Overwritten)} 个，删除更新新增文件 {current.Manifest.Entries.Count(e => e.Change == FileChange.Added)} 个");
        if (force)
        {
            Console.WriteLine("  已指定 --force：更新后被修改过的目标文件也会被覆盖。");
        }

        if (!yes && !Confirm("确认执行回滚？[y/N] "))
        {
            Console.WriteLine("已取消。");
            return ExitOk;
        }

        Console.WriteLine();
        try
        {
            var result = await service.RollbackAsync(site.Name, force, new SynchronousProgress(ReportProgress), ct).ConfigureAwait(false);

            Console.WriteLine();
            Console.WriteLine("回滚完成。");
            Console.WriteLine($"  已还原文件 {result.RestoredCount} 个，已删除更新新增文件 {result.DeletedCount} 个");
            Console.WriteLine($"  备份 {result.BackupId} 的状态已更新为“已回滚”");
            return ExitOk;
        }
        catch (RollbackConflictException ex)
        {
            Console.Error.WriteLine($"失败：{ex.Message}");
            Console.Error.WriteLine("如确认要放弃这些文件的改动，请加 --force 重试。");
            return ExitFailed;
        }
    }

    // ---------- 输出 ----------

    private static void PrintPlan(DeployPlan plan)
    {
        Console.WriteLine($"更新计划（站点“{plan.SiteName}”）：");
        Console.WriteLine($"  更新源: {plan.SourcePath}");
        Console.WriteLine($"  站点目录: {plan.TargetPath}");
        Console.WriteLine($"  新增 {plan.AddedCount} 个，覆盖 {plan.OverwrittenCount} 个（将备份 {plan.BackupFileCount} 个文件），跳过（内容相同）{plan.SkippedCount} 个");
        foreach (var entry in plan.Entries)
        {
            var mark = entry.Change == FileChange.Added ? "+" : "~";
            var label = entry.Change == FileChange.Added ? "新增" : "覆盖";
            var size = entry.Deployed?.Size ?? 0;
            var extra = entry.Change == FileChange.Overwritten && entry.Original is not null
                ? $"，备份原文件 {FormatSize(entry.Original.Size)}"
                : string.Empty;
            Console.WriteLine($"  {mark} [{label}] {entry.Path}  ({FormatSize(size)}{extra})");
        }

        foreach (var skipped in plan.SkippedFiles)
        {
            Console.WriteLine($"  = [跳过] {skipped}");
        }
    }

    private static void ReportProgress(OperationProgress p)
    {
        if (p.Stage == OperationStage.Planning || p.Total == 0)
        {
            return;
        }

        var label = p.Stage switch
        {
            OperationStage.BackingUp => "备份",
            OperationStage.Applying => "应用",
            OperationStage.Verifying => "校验",
            OperationStage.Restoring => "恢复",
            OperationStage.Completed => "完成",
            _ => "处理",
        };

        if (Console.IsOutputRedirected)
        {
            if (p.Stage == OperationStage.Completed || p.Completed == 1 || p.Completed == p.Total)
            {
                Console.WriteLine($"  [{label}] {p.Completed}/{p.Total}");
            }

            return;
        }

        var file = p.CurrentFile ?? string.Empty;
        if (file.Length > 48)
        {
            file = "…" + file[^47..];
        }

        Console.Write($"\r  [{label}] {p.Completed}/{p.Total} {file,-48}");
        if (p.Completed >= p.Total)
        {
            Console.WriteLine();
        }
    }

    private static bool Confirm(string prompt)
    {
        Console.Write(prompt);
        var answer = Console.ReadLine();
        return answer is not null &&
               (answer.Trim().Equals("y", StringComparison.OrdinalIgnoreCase) ||
                answer.Trim().Equals("yes", StringComparison.OrdinalIgnoreCase));
    }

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

    private static void PrintUsage()
    {
        Console.WriteLine(
            """
            wdm — Web 站点手动更新工具

            用法:
              wdm sites add <名称> <站点目录> [--aspnet]
              wdm sites list
              wdm sites set <名称> [--target <站点目录>] [--aspnet on|off]
              wdm sites remove <名称>

              wdm deploy   --site <名称> --source <更新目录或 zip 文件> [--yes]
              wdm rollback --site <名称> [--force] [--yes]

            全局选项（可放在任意位置）:
              --data-dir <目录>   指定应用数据目录（站点配置与 Backups 所在位置），默认是可执行文件所在目录

            说明:
              更新源（--source）可以是目录，也可以是 .zip 压缩包；zip 会被解压到系统临时目录后
              按其中的路径（直接对应站点根目录下的相对路径，不会自动去掉外层文件夹）处理。
              更新时只处理更新源中存在的文件：目标没有的会新增；目标已有且 SHA-256 不同的
              会先备份再替换；内容相同的跳过。目标目录中多出的文件不会被删除，需要“全量更新”
              时把全部文件放进更新源即可。
              备份存放在 <数据目录>/Backups/<站点名称>/<备份 ID>/，其中的 manifest.json 与
              manifest.sha256 记录每个备份文件的 SHA-256。更新执行失败会自动立即恢复；
              rollback 只用于回滚最近一次更新，不提供历史记录浏览与回滚到更早版本。
              标记为 ASP.NET Core 的站点（--aspnet）：在覆盖文件前会在站点根目录写入
              app_offline.htm 停止站点，等待约 2 秒后替换文件，结束（或失败恢复）后移除；
              站点原有同名文件会原样还原，更新源中的 app_offline.htm 会被忽略。

            退出码: 0 成功；1 执行失败；2 参数或校验错误；130 已取消
            """);
    }

    // ---------- 参数解析 ----------

    private static (string? DataDir, List<string> Remaining) ExtractDataDir(string[] args)
    {
        string? dataDir = null;
        var rest = new List<string>();
        for (var i = 0; i < args.Length; i++)
        {
            var arg = args[i];
            if (arg == "--data-dir")
            {
                if (i + 1 >= args.Length)
                {
                    throw new UsageException("--data-dir 缺少目录参数。");
                }

                dataDir = args[++i];
            }
            else if (arg.StartsWith("--data-dir=", StringComparison.Ordinal))
            {
                dataDir = arg["--data-dir=".Length..];
            }
            else
            {
                rest.Add(arg);
            }
        }

        return (dataDir, rest);
    }

    private static (List<string> Positionals, Dictionary<string, string?> Options) ParseOptions(
        IEnumerable<string> args, string[] valueOptions, string[] flagOptions)
    {
        var positionals = new List<string>();
        var options = new Dictionary<string, string?>(StringComparer.Ordinal);
        using var enumerator = args.GetEnumerator();
        while (enumerator.MoveNext())
        {
            var arg = enumerator.Current;
            if (!arg.StartsWith("--", StringComparison.Ordinal))
            {
                positionals.Add(arg);
                continue;
            }

            var name = arg;
            string? inline = null;
            var eq = arg.IndexOf('=');
            if (eq > 0)
            {
                name = arg[..eq];
                inline = arg[(eq + 1)..];
            }

            if (valueOptions.Contains(name))
            {
                if (inline is not null)
                {
                    options[name] = inline;
                }
                else
                {
                    if (!enumerator.MoveNext())
                    {
                        throw new UsageException($"选项 {name} 缺少值。");
                    }

                    options[name] = enumerator.Current;
                }
            }
            else if (flagOptions.Contains(name))
            {
                if (inline is not null)
                {
                    throw new UsageException($"选项 {name} 不接受值。");
                }

                options[name] = null;
            }
            else
            {
                throw new UsageException($"未知选项：{name}");
            }
        }

        return (positionals, options);
    }

    private static void EnsureCount(List<string> positionals, int expected, string usage)
    {
        if (positionals.Count != expected)
        {
            throw new UsageException($"参数个数不正确。用法：wdm {usage}");
        }
    }

    private static string RequireOption(Dictionary<string, string?> options, string name)
    {
        if (!options.TryGetValue(name, out var value) || string.IsNullOrWhiteSpace(value))
        {
            throw new UsageException($"缺少必填选项 {name}。");
        }

        return value;
    }

    private static (string Site, string Source) RequireSiteAndSource(Dictionary<string, string?> options) =>
        (RequireOption(options, "--site"), RequireOption(options, "--source"));

    private static bool IsHelp(string arg) => arg is "help" or "--help" or "-h" or "/?";

    private sealed class UsageException : Exception
    {
        public UsageException(string message) : base(message)
        {
        }
    }

    private sealed class SynchronousProgress : IProgress<OperationProgress>
    {
        private readonly Action<OperationProgress> _handler;

        public SynchronousProgress(Action<OperationProgress> handler)
        {
            _handler = handler;
        }

        public void Report(OperationProgress value) => _handler(value);
    }
}
