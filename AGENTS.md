# AGENTS.md

面向在本仓库工作的开发者（以及 AI 代理）的技术说明。面向最终用户的简介见 [README.md](README.md)。

## 项目结构

- `src/WebDeployManager.Core`：类库（`net10.0`），全部业务逻辑
- `src/WebDeployManager.Cli`：命令行，程序集名 `wdm`（`net10.0`）
- `src/WebDeployManager.Desktop`：WPF 桌面程序（`net10.0-windows`，手写 MVVM，无第三方包）
- `tests/WebDeployManager.Core.Tests`：MSTest 3.1.1 测试

不要引入新依赖，除非确有必要且已确认可还原（当前环境可能只能从本机离线 NuGet 源还原）。

## 更新规则

只处理**更新源中存在的文件**，不区分“全量/增量”模式：

| 情况 | 处理 |
| --- | --- |
| 站点中没有该文件 | 新增（无需备份；回滚时删除） |
| 站点中有且内容（SHA-256）不同 | 先把站点原文件备份，再原子替换 |
| 站点中有且内容相同 | 跳过，不备份、不写入 |
| 站点中有、更新源中没有 | 不处理 |

需要“全量更新”时，把全部文件放进更新源即可；站点中多出的文件不会被删除。

### 比对方式

- 递归枚举更新源与站点目录中的全部文件，按相对路径配对（Windows 下不区分大小写），不区分文本/二进制/扩展名。
- 对配对成功的源文件与站点文件分别计算完整内容的 SHA-256（流式读取），相同则跳过。不会按文件大小或修改时间提前跳过。
- 例外：ASP.NET Core 站点的 `app_offline.htm` 跳过；符号链接/重解析点直接报错；空目录不参与比对。

### 更新源：目录或 zip

- 目录：直接读取该目录下的全部文件（递归）。
- zip：解压到系统临时目录 `%TEMP%/WebDeployManager/extract/<guid>` 后按目录处理，结束后（含失败、回滚、取消）删除临时目录。
  - zip 内路径**直接对应站点根目录下的相对路径**，不会自动去掉外层文件夹。
  - 防止路径穿越：包含 `..`、绝对路径、盘符、非法字符、重复路径、符号链接的 zip 会整体拒绝，不做任何修改。
  - 损坏、已加密或不是合法 zip 的文件报校验错误。
  - 清单 `sourcePath` 记录的是 zip 文件路径；回滚只依赖备份目录，不依赖原始 zip。
  - zip 文件本身不能位于站点目录或应用数据目录内。
- 预览和实际更新都会各自解析一次更新源（zip 会解压两次），预览不会修改站点。

## 一次更新的执行顺序

1. **分析**：读取更新源，计算与站点对应文件的 SHA-256，生成计划（预览与实际执行共用）。
2. **备份**：只把“将被覆盖”的文件按原相对路径复制到 `Backups/<站点名>/.staging-<guid>/`，边复制边算 SHA-256，与计划中的原文件哈希核对。备份阶段任何失败或取消都只删除暂存目录，站点和上一次备份都不受影响。此时站点仍在线。
3. **提交备份**：备份阶段全部完成后，删除旧备份的 `manifest.json`、`manifest.sha256`、`files/`，把暂存目录中的 `files/` 移入，并删除暂存目录。此后不再响应取消。
4. **离线**（仅 ASP.NET Core 站点）：在站点根目录写入 `app_offline.htm`，等待约 2 秒让进行中的请求结束；站点原有的同名文件内容会被保留，结束时原样写回。
5. **应用**：每个文件先复制到目标目录内的临时文件 `.<name>.wdm-tmp-<guid>` 并校验哈希，再 `File.Move(overwrite: true)` 原子替换；新增文件同理。
6. **失败自动恢复**：应用阶段任一步失败，按相反顺序撤销本次所有尝试（覆盖过的从当前备份还原、新增的删除），移除 `app_offline.htm`，把清单写成 `Failed` 并抛出原因。
7. **成功**：写入 `manifest.json` 与 `manifest.sha256`（原子替换），移除 `app_offline.htm`。

## 备份布局

应用数据目录默认为 `AppContext.BaseDirectory`，CLI 可用 `--data-dir` 覆盖。

```
<数据目录>/
  webdeploy.settings.json                 # { "sites": [ { "name", "targetPath", "aspNetCore" } ] }
  Backups/
    <站点名>/                             # 站点名即目录名（仅允许字母数字 . _ -，大小写不敏感唯一）
      .lock                               # 操作锁（FileShare.None）
      manifest.json                       # 当前（最近一次）更新的清单
      manifest.sha256                     # 覆盖 manifest.json 字节的 SHA-256
      files/...                           # 被覆盖的站点原文件，保持原相对路径
```

- 每个站点只保留**一份**备份（最近一次更新），不按备份 ID 分目录；下次更新提交备份时替换，不保留历史。
- 备份 ID（`yyyyMMdd-HHmmss-fff`）只写在清单里用于标识和显示。
- 只备份**被覆盖**的文件；新增文件只记在清单里，回滚时据此删除。
- 更新源（目录或 zip 文件）与站点目录、数据目录必须互不包含；删除站点配置不会删除已有备份目录。

### manifest.json

```jsonc
{
  "schemaVersion": 1,
  "id": "20261229-111612-133",
  "siteName": "portal",
  "createdAt": "2026-12-29T03:16:12.1442791+00:00",
  "sourcePath": "D:\\build\\portal",
  "targetPath": "D:\\www\\portal",
  "status": "Completed",                  // Completed | Failed | RolledBack
  "rolledBackAt": null,
  "error": null,
  "entries": [
    {
      "path": "index.html",               // 相对路径，统一用 / 分隔
      "change": "Overwritten",            // Overwritten（有备份） | Added（无备份，回滚时删除）
      "original": { "sha256": "…", "size": 1024 },   // 更新前（即备份文件）的指纹；Added 为 null
      "deployed": { "sha256": "…", "size": 1100 }    // 更新后的指纹
    }
  ]
}
```

JSON 序列化使用 camelCase、枚举字符串、`UnsafeRelaxedJsonEscaping`。

## 回滚

- **更新失败会自动立即回滚**，一般不需要人工干预。
- 手动回滚只针对站点**最近一次**更新（当前唯一的备份）；不提供历史列表，也不能回滚到更早版本。
- 回滚前先校验 `manifest.sha256` 与清单一致、全部备份文件的大小与 SHA-256 一致，任何一项不符都拒绝回滚（`--force` 也不能绕过备份损坏）。
- 若目标文件在更新后又被改过（当前哈希既不是更新前也不是更新后的值），默认拒绝并列出冲突文件；`--force` 可覆盖。已经是更新前内容的文件不算冲突。
- 回滚过程：覆盖过的文件从备份还原并校验哈希，新增的文件删除并清理变空的目录；ASP.NET Core 站点同样先放 `app_offline.htm`，结束后移除。完成后清单状态改为 `RolledBack` 并更新 `manifest.sha256`，不能重复回滚。
- 回滚中途出错会报告，已恢复的部分保持；排除问题后可重试（恢复操作是幂等的）。

## ASP.NET Core 站点

- 覆盖/还原站点文件前，在站点根目录写入 `app_offline.htm`（内容为“站点正在更新，请稍后刷新。”），等待约 2 秒后开始替换；结束（含失败自动恢复、手动回滚）后删除。
- 站点原本已有 `app_offline.htm` 时，更新期间暂时替换，结束后原样写回。
- 更新源中的 `app_offline.htm` 会被忽略（始终跳过）。
- 备份阶段站点仍在线，只读取文件，不放置离线标记。
- 若程序在更新过程中被强制终止，`app_offline.htm` 可能残留导致站点保持离线，需要手动删除后再检查；目标目录不会留下半替换的文件。备份阶段被终止时 `Backups/<站点名>/` 下可能残留 `.staging-*` 暂存目录（不影响当前备份，可手动删除）；提交备份后、写入清单前被终止则当前备份没有可用清单。

## 安全与校验

- 所有相对路径经 `PathGuard.NormalizeRelative` 校验（拒绝 `..`、绝对路径、盘符、非法字符、结尾点/空格），拼接后用 `ResolveWithin` 确保仍在根目录内。
- 站点目录、更新源、数据目录互不包含（`EnsureDisjoint`）；站点目录不能是数据目录本身。
- 符号链接/重解析点直接报错。
- 备份文件哈希在备份时写入清单；回滚前重新校验。
- 清单结构校验包括 schemaVersion、Id、SiteName、TargetPath、status、条目路径合法与不重复、指纹格式、Overwritten/Added 的字段组合。

## CLI 细节

- 命令解析为手写；`--data-dir` 可放在任意位置。
- `deploy` 打印计划后确认（`--yes` 跳过）；无改动直接返回成功。
- 进度输出到控制台；Ctrl+C 在分析/备份阶段可取消（不会修改站点），开始替换文件后不再中断本次更新。
- CLI 与 WPF 写同一份配置：发布到同一目录即共享站点配置和备份库。

## WPF 细节

- 左侧站点列表（添加/编辑/移除，含 ASP.NET Core 勾选）；右侧更新源（目录或 zip，可浏览或粘贴路径）、预览变更、开始更新、取消、进度条、状态文本；变更预览 DataGrid；下方最近一次更新备份（回滚、打开备份目录）。
- 所有 Core 调用通过 `Task.Run`/异步执行，`Progress<T>` 回到 UI 线程，`MessageBox` 提示确认/错误。
- `ProgressBar.Value` 绑定只读 `ProgressValue`，必须 `Mode=OneWay`。
- 程序图标为 `Assets/app.ico`（多尺寸 PNG 帧，`ApplicationIcon` + WPF `Resource`），主窗口与站点编辑窗口均设置 `Icon`。
- 界面不提供历史记录列表，也不支持选择更早备份回滚。

## 构建、测试与发布

```bash
dotnet build WebDeployManager.slnx
dotnet test tests/WebDeployManager.Core.Tests/WebDeployManager.Core.Tests.csproj -c Release
```

离线环境还原测试包：`dotnet restore --source "C:/Program Files (x86)/Microsoft SDKs/NuGetPackages"`。

测试基于每个用例独立的临时目录（`TestWorkspace`，离线等待设为 0），覆盖：只备份被覆盖文件/跳过相同文件/新增记录、无改动不建备份、只处理更新源内文件、zip 更新源（解压、不剥离顶层目录、路径穿越/重复条目/损坏包拒绝、zip 位于数据目录拒绝）、应用中途失败自动恢复并记录 `Failed`、备份阶段取消保留上一次备份、回滚还原/删除/冲突/`--force`、只回滚最近一次且旧备份被替换、清单与备份文件篡改检测、清单校验和、路径穿越与目录嵌套校验、站点锁、ASP.NET Core 离线标记的放置与恢复（含失败与回滚路径）。

### 发布

WPF 不支持 `PublishTrimmed`（`error NETSDK1168`），体积靠单文件压缩；两个产物都按 `win-x64`、`win-x86`、`win-arm64` 三个 RID 发布自包含单文件，最终文件名带目标平台：

```bash
# 桌面程序（默认 win-x64）：约 58 MB → WebDeployManager-Desktop-win-x64.exe
# 输出到 src/WebDeployManager.Desktop/bin/Release/net10.0-windows/publish/desktop-win-x64/
dotnet publish src/WebDeployManager.Desktop/WebDeployManager.Desktop.csproj -c Release -p:PublishProfile=FolderProfile

# 命令行（默认 win-x64）：约 36 MB → wdm-win-x64.exe
# 输出到 src/WebDeployManager.Cli/bin/Release/net10.0/publish/wdm-win-x64/
dotnet publish src/WebDeployManager.Cli/WebDeployManager.Cli.csproj -c Release -p:PublishProfile=win

# 其他平台：同样使用 profile，用 -r 覆盖 RuntimeIdentifier
dotnet publish src/WebDeployManager.Desktop/WebDeployManager.Desktop.csproj -c Release -p:PublishProfile=FolderProfile -r win-arm64
dotnet publish src/WebDeployManager.Cli/WebDeployManager.Cli.csproj -c Release -p:PublishProfile=win -r win-x86
```

- 发布设置集中在两个 pubxml 中（Desktop：`FolderProfile.pubxml`，CLI：`win.pubxml`）：自包含、单文件、压缩、`DebugType=none`，以及 `AssemblyName=WebDeployManager-Desktop-$(RuntimeIdentifier)` / `wdm-$(RuntimeIdentifier)`。profile 中默认 `RuntimeIdentifier=win-x64`；命令行 `-r <rid>` 作为全局属性覆盖它，`AssemblyName` 与 `PublishDir` 里的 `$(RuntimeIdentifier)` 随之变化，所以 workflow 对三个平台都只传 `-p:PublishProfile=... -r $rid`，不再重复 `-p:PublishSingleFile=...` 等参数。
- 版本号由根目录 `Directory.Build.props` 设置（默认 `Version=1.0.0`，同时设置 `Product=WebDeployManager`、`Copyright`），对 Core/Desktop/CLI 生效，对应 exe 的 `FileVersion`/`ProductVersion`/`ProductName`。workflow 会从标签名去掉前缀 `v` 作为版本（`v1.2.3` → `-p:Version=1.2.3`）；发新版本时改标签即可，无需改 `Directory.Build.props`，如需调整默认版本则改该文件。
- 不要在命令行用 `-p:AssemblyName=...` 全局传入：该属性会传播到被引用的 Core 项目，导致 `NETSDK1152` 发布输出重名；写在 pubxml 里则只对当前项目生效。
- 推送 `v*` 标签（如 `git tag v1.0.0 && git push origin v1.0.0`）触发 `.github/workflows/release.yml`：运行测试，循环发布 `win-x64`、`win-x86`、`win-arm64` 三个 RID 的桌面程序与 CLI（共 6 个 exe），直接作为 Release 附件上传（不打包 zip）；同名 Release 已存在时更新说明并覆盖上传，不自动删除旧附件（由维护者手动清理）。

## 限制与注意事项

- 只同步文件，不跟踪空目录；目标目录中的空目录不会被删除或重建。
- 不处理符号链接/重解析点：源目录或站点目录中存在时直接报错。
- zip 解压临时目录在操作结束后删除，异常中止时可能残留在系统临时目录的 `WebDeployManager/extract` 下，可安全手动清理。
- 更新过程中被强制终止的后果见上文“ASP.NET Core 站点”。
