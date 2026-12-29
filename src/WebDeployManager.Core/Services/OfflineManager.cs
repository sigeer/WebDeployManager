using System.Text;

namespace WebDeployManager.Core.Services;

/// <summary>
/// 管理 ASP.NET Core 站点的离线标记文件 app_offline.htm：
/// 覆盖/还原站点文件前写入（保留站点原有的同名文件内容），结束后恢复原状。
/// </summary>
public sealed class OfflineManager : IDisposable
{
    public const string FileName = "app_offline.htm";

    private const string MarkerHtml =
        """
        <!DOCTYPE html>
        <html lang="zh-CN">
        <head>
        <meta charset="utf-8">
        <title>站点正在更新</title>
        </head>
        <body>
        <h1>站点正在更新，请稍后刷新。</h1>
        </body>
        </html>
        """;

    private readonly string _markerPath;
    private readonly TimeSpan _waitTime;
    private byte[]? _previousContent;
    private bool _active;

    public OfflineManager(string targetDirectory, TimeSpan waitTime)
    {
        _markerPath = Path.Combine(PathGuard.NormalizeFullPath(targetDirectory), FileName);
        _waitTime = waitTime;
    }

    public string MarkerPath => _markerPath;

    /// <summary>
    /// 在站点根目录写入 app_offline.htm，并等待一小段时间让正在处理的请求结束。
    /// 站点原有的 app_offline.htm 内容会被记住，并在 <see cref="BringOnlineAsync"/> 时原样写回。
    /// </summary>
    public async Task TakeOfflineAsync()
    {
        if (Directory.Exists(_markerPath))
        {
            throw new DeployValidationException($"站点目录中存在名为 {FileName} 的文件夹，无法放置离线标记文件。");
        }

        if (File.Exists(_markerPath))
        {
            _previousContent = await File.ReadAllBytesAsync(_markerPath).ConfigureAwait(false);
        }

        await WriteAtomicAsync(_markerPath, Encoding.UTF8.GetBytes(MarkerHtml)).ConfigureAwait(false);
        _active = true;

        if (_waitTime > TimeSpan.Zero)
        {
            await Task.Delay(_waitTime).ConfigureAwait(false);
        }
    }

    /// <summary>移除本次放置的 app_offline.htm（或写回原有内容）。失败时抛出异常。</summary>
    public async Task BringOnlineAsync()
    {
        if (!_active)
        {
            return;
        }

        if (_previousContent is not null)
        {
            await WriteAtomicAsync(_markerPath, _previousContent).ConfigureAwait(false);
        }
        else if (File.Exists(_markerPath))
        {
            File.Delete(_markerPath);
        }

        _active = false;
    }

    /// <summary>兜底清理：调用方忘记恢复时尽力移除离线标记；不覆盖调用方已报告的错误。</summary>
    public void Dispose()
    {
        if (!_active)
        {
            return;
        }

        try
        {
            BringOnlineAsync().GetAwaiter().GetResult();
        }
        catch
        {
            // 兜底清理失败只能由调用方通过 BringOnlineAsync 感知，这里忽略。
        }
    }

    private static async Task WriteAtomicAsync(string path, byte[] bytes)
    {
        var temp = path + ".tmp-" + Guid.NewGuid().ToString("N");
        try
        {
            await File.WriteAllBytesAsync(temp, bytes).ConfigureAwait(false);
            File.Move(temp, path, overwrite: true);
        }
        finally
        {
            if (File.Exists(temp))
            {
                try { File.Delete(temp); } catch { /* 忽略清理失败 */ }
            }
        }
    }
}
