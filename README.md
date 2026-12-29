# WebDeployManager

手动更新 Web 站点目录的 Windows 工具。核心逻辑为 .NET 10 类库，提供 **WPF 桌面程序** 和 **命令行 `wdm`** 两种入口。

## 功能

- **按内容更新**：更新源可以是目录或 `.zip` 压缩包。只处理更新源中存在的文件：站点没有则新增，内容（SHA-256）不同则覆盖，相同则跳过，站点中多出的文件保持不变。
- **更新前备份**：被覆盖的原文件备份到 `Backups/<站点名>/files/`，清单记录更新前后的 SHA-256，并用 `manifest.sha256` 防止清单被改动。每个站点只保留最近一次备份。
- **失败自动恢复**：替换过程中任一步失败会自动还原已改动的文件；更新后发现问题也可回滚最近一次更新。
- **ASP.NET Core 站点**：覆盖文件前自动放置 `app_offline.htm` 让站点暂时离线，结束后移除。

## 桌面程序

从 [Releases](https://github.com/sigeer/WebDeployManager/releases) 下载对应平台的 `WebDeployManager-Desktop-<平台>.exe` 直接运行（自包含单文件，无需安装 .NET 运行时）。提供 `win-x64`（推荐）、`win-x86`、`win-arm64` 三个版本。

1. 左侧添加站点：填写名称、站点目录；ASP.NET Core 站点勾选对应选项。
2. 右侧选择更新源（目录或 zip），可先“预览变更”，再“开始更新”。
3. 下方可“回滚最近一次更新”或“打开备份目录”。

站点配置与备份保存在 exe 同目录（`webdeploy.settings.json`、`Backups/`）。也可以 `dotnet run --project src/WebDeployManager.Desktop` 运行。

## 命令行

从 Releases 下载对应平台的 `wdm-<平台>.exe`（自包含单文件，提供 `win-x64`、`win-x86`、`win-arm64`），或 `dotnet run --project src/WebDeployManager.Cli -- ...`。

```text
wdm sites add <名称> <站点目录> [--aspnet]
wdm sites list
wdm sites set <名称> [--target <站点目录>] [--aspnet on|off]
wdm sites remove <名称>

wdm deploy   --site <名称> --source <目录或 zip 文件> [--yes]
wdm rollback --site <名称> [--force] [--yes]

全局选项：
  --data-dir <目录>    站点配置与 Backups 所在目录，默认可执行文件所在目录
```

- `deploy` 先显示计划再确认，`--yes` 跳过确认；没有需要更新的文件时不创建备份。
- `rollback` 回滚最近一次更新；`--force` 在目标文件更新后被改动过时强制覆盖。
- 退出码：`0` 成功，`1` 执行失败，`2` 参数或校验错误，`130` 已取消。
- 更新源为 zip 时，压缩包内路径直接对应站点根目录，不会去掉外层文件夹。

## 数据布局

```
<应用目录>/
  webdeploy.settings.json       # 站点配置
  Backups/
    <站点名>/
      manifest.json             # 最近一次更新的清单（含每个文件的 SHA-256）
      manifest.sha256           # 清单自身的 SHA-256
      files/...                 # 被覆盖的原文件，保持原相对路径
```

## 开发与发布

```bash
dotnet build WebDeployManager.slnx
dotnet test tests/WebDeployManager.Core.Tests/WebDeployManager.Core.Tests.csproj
```

发布配置、实现细节与测试说明见 [AGENTS.md](AGENTS.md)。推送 `v*` 标签会触发 GitHub Actions 自动运行测试、发布并创建 Release。

## 许可

[MIT License](LICENSE)
