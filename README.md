# WebDeployManager — Web 站点手动更新工具

用于手动把一次发布（更新目录，或 `zip` 压缩包）同步到一个已部署的 Web 站点目录。更新前只备份将被覆盖的文件，备份与清单放在应用根目录下、按站点分目录存放，并用 SHA-256 记录与校验；替换失败会自动恢复到更新前状态；更新后发现问题可回滚**最近一次**更新。对 ASP.NET Core 站点，覆盖文件前会自动放置 `app_offline.htm` 停止站点。

同一套核心逻辑提供两个入口：

- `src/WebDeployManager.Core`：类库（全部业务逻辑）
- `src/WebDeployManager.Cli`：命令行 `wdm`
- `src/WebDeployManager.Desktop`：WPF 桌面程序（Windows）
- `tests/WebDeployManager.Core.Tests`：MSTest 测试

## 更新规则

只处理**更新源中存在的文件**，不区分“全量/增量”模式。更新源可以是一个目录，也可以是一个 `.zip` 压缩包（见下文“更新源：目录或 zip”）：

| 情况 | 处理 |
| --- | --- |
| 站点中没有该文件 | 新增（无需备份；回滚时删除） |
| 站点中有且内容（SHA-256）不同 | 先把站点原文件备份，再原子替换 |
| 站点中有且内容相同 | 跳过，不备份、不写入 |
| 站点中有、更新源中没有 | 不处理 |

因此需要“全量更新”时，把全部文件放进更新源即可：有变化的文件会被备份并替换，未变化的跳过，站点中多出的文件保持不动（不会被删除）。

### 更新源：目录或 zip

- 目录：直接读取该目录下的全部文件（递归）。
- zip：解压到系统临时目录后按目录处理，结束（含失败、回滚、取消）后删除临时目录。
  - zip 内路径**直接对应站点根目录下的相对路径**，不会自动去掉外层文件夹：请直接压缩站点根目录下的内容，而不是把整个发布文件夹包一层再压缩。
  - 防止 zip 路径穿越：包含 `..`、绝对路径、盘符、非法字符、重复路径、符号链接的 zip 会整体拒绝，不做任何修改。
  - 损坏、已加密或不是合法 zip 的文件会报校验错误。
  - 清单 `sourcePath` 记录的是 zip 文件路径；回滚只依赖备份目录，不依赖原始 zip。
  - zip 文件本身不能位于站点目录或应用数据目录内。
- 预览和实际更新都会各自解析一次更新源（zip 会解压两次），预览不会修改站点。

一次更新的执行顺序：

1. **分析**：读取更新源（目录，或解压后的 zip 临时目录），计算它们与站点对应文件的 SHA-256，生成计划（预览与实际执行共用）。
2. **备份**：只把“将被覆盖”的文件按原相对路径复制到站点备份目录下的 `.staging-*` 暂存目录，边复制边算 SHA-256，与计划中的原文件哈希核对。备份阶段任何失败或取消都只删除暂存目录，站点和上一次的备份都不受影响。
3. **提交备份**：备份阶段全部完成后，用新备份替换站点备份目录中上一次的备份（删除旧的 `manifest.json`、`manifest.sha256`、`files/`，把暂存的文件移入 `files/`）。此后不再响应取消。
4. **上线/离线**（仅 ASP.NET Core 站点）：在站点根目录写入 `app_offline.htm`，等待约 2 秒让进行中的请求结束。站点原有的同名文件内容会被保留，结束时原样写回。
5. **应用**：每个文件先复制到目标目录内的临时文件并校验哈希，再原子替换目标文件；新增文件同理。**一旦开始应用就不再响应取消**，以免站点处于半更新状态。
6. **失败自动恢复**：应用阶段任一步失败（文件被占用、权限不足、磁盘错误等），自动按相反顺序撤销本次所有尝试：覆盖过的从当前备份还原、新增的删除，然后移除 `app_offline.htm` 并抛出失败原因。失败记录会保留在备份目录中（状态 `Failed`）。
7. 成功则写入 `manifest.json` 与 `manifest.sha256`，移除 `app_offline.htm`。

## 备份布局

应用根目录默认为可执行文件所在目录（CLI 可用 `--data-dir` 覆盖）。站点配置和备份都在这里：

```
<应用根目录>/
  webdeploy.settings.json                 # 站点配置
  Backups/
    <站点名>/                             # 每个站点一个目录（站点名即目录名）
      .lock                               # 操作锁（同一站点同一时间只允许一个更新/回滚操作）
      manifest.json                       # 当前（最近一次）更新的清单（含每个文件的 SHA-256）
      manifest.sha256                     # 覆盖 manifest.json 字节的 SHA-256，防止清单被改动
      files/...                           # 被覆盖的站点原文件，保持原相对路径
```

- 每个站点只保留**一份**备份（最近一次更新），不再按备份 ID 分子目录；下次更新备份完成时替换它，不保留更早的备份历史。
- 新备份先写入 `.staging-<guid>/` 暂存目录，成功后才替换旧备份；备份阶段取消或失败只清理暂存目录，上一次备份保持不变。
- 只备份**被覆盖**的文件；新增文件没有备份文件，但会记录在清单里，回滚时据此删除。
- 备份文件按原路径存放，可直接浏览或人工取回。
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
      "path": "index.html",
      "change": "Overwritten",           // Overwritten（有备份） | Added（无备份，回滚时删除）
      "original": { "sha256": "…", "size": 1024 },   // 更新前（即备份文件）的指纹；Added 为 null
      "deployed": { "sha256": "…", "size": 1100 }    // 更新后的指纹
    }
  ]
}
```

## 回滚

- **更新失败会自动立即回滚**（见上文第 5 步），一般不需要人工干预。
- 手动回滚只针对站点**最近一次**更新（即站点当前唯一的备份），用于更新完成后立即发现问题的情况；不提供历史列表，也不能回滚到更早的版本（更早的备份已在下次更新时被替换）。
- 回滚前先校验 `manifest.sha256` 与清单一致、全部备份文件的大小与 SHA-256 一致，任何一项不符都拒绝回滚（`--force` 也不能绕过备份损坏）。
- 若目标文件在更新后又被改过（当前哈希既不是更新前也不是更新后的值），默认拒绝并列出冲突文件，确认后可用 `--force` 覆盖；已经被恢复成更新前内容的文件不算冲突。
- 回滚过程：覆盖过的文件从备份还原并校验哈希，新增的文件删除并清理因此变空的目录；ASP.NET Core 站点同样先放 `app_offline.htm`，结束后移除。完成后清单状态改为 `RolledBack` 并更新 `manifest.sha256`，不能重复回滚。
- 回滚中途出错会报告，已恢复的部分保持；排除问题后可以重试回滚（恢复操作是幂等的）。

## ASP.NET Core 站点

添加/编辑站点时标记为 ASP.NET Core 后：

- 覆盖/还原站点文件前，在站点根目录写入 `app_offline.htm`（内容为“站点正在更新，请稍后刷新。”），等待约 2 秒后开始替换；结束（包括失败自动恢复、手动回滚）后删除，让站点重新上线。
- 若站点原本就有 `app_offline.htm`（例如正在维护），更新期间会暂时替换它，结束后把原内容原样写回。
- 更新源中的 `app_offline.htm` 会被忽略（始终作为跳过处理），由程序管理。
- 备份阶段站点仍在线，此时只读取文件，不放置离线标记。
- 若程序在更新过程中被强制终止，`app_offline.htm` 可能残留导致站点保持离线，需要手动删除后再检查站点；目标目录中不会留下半替换的文件（每个文件都是原子替换）。备份阶段被终止时 `Backups/<站点名>/` 下可能残留 `.staging-*` 暂存目录（不影响当前备份，可手动删除）；提交备份后、写入清单前被终止则当前备份没有可用清单。

## 命令行 `wdm`

```text
wdm sites add <名称> <站点目录> [--aspnet]
wdm sites list
wdm sites set <名称> [--target <站点目录>] [--aspnet on|off]
wdm sites remove <名称>

wdm deploy   --site <名称> --source <更新目录或 zip 文件> [--yes]
wdm rollback --site <名称> [--force] [--yes]

全局选项（可放在任意位置）：
  --data-dir <目录>    应用数据目录（站点配置与 Backups 所在位置），默认是可执行文件所在目录
```

- `deploy` 会先打印计划，再确认（`--yes` 跳过确认）；没有需要更新的文件时不创建备份。
- `rollback` 回滚最近一次更新；`--force` 在目标文件被改动过时强制覆盖；`--yes` 跳过确认。
- 退出码：`0` 成功；`1` 执行失败（含备份校验失败、回滚冲突）；`2` 参数或校验错误；`130` 已取消。
- Ctrl+C 在分析/备份阶段可取消（不会修改站点）；开始替换文件后不再中断本次更新。

## WPF 桌面程序

`dotnet run --project src/WebDeployManager.Desktop`（Windows）：

- 左侧管理站点（添加/编辑/移除），可选择是否为 ASP.NET Core 站点。
- 选择站点和更新源（目录或 zip，可点“浏览目录…”/“浏览 zip…”或直接粘贴路径）后“预览变更”查看新增/覆盖/跳过的文件；“开始更新”再次确认后执行，显示进度与结果，可在应用开始前取消。
- 下方显示最近一次更新对应的备份，可“回滚最近一次更新”或“打开备份目录”。
- 界面不提供历史记录列表，也不支持选择更早备份回滚。
- 数据目录为桌面程序可执行文件所在目录；与 CLI 发布到同一目录时共享站点配置与备份库（或把 CLI 的 `--data-dir` 指向桌面程序目录）。

## 构建与测试

```bash
dotnet build WebDeployManager.slnx
dotnet test tests/WebDeployManager.Core.Tests/WebDeployManager.Core.Tests.csproj
dotnet run --project src/WebDeployManager.Cli -- --help
dotnet run --project src/WebDeployManager.Desktop
```

测试基于每个用例独立的临时目录，覆盖：只备份被覆盖文件/跳过相同文件/新增记录、无改动不建备份、只处理更新源内文件、zip 更新源（解压、不剥离顶层目录、路径穿越/重复条目/损坏包拒绝、zip 位于数据目录拒绝）、应用中途失败自动恢复并记录 `Failed`、备份阶段取消保留上一次备份、回滚还原/删除/冲突/`--force`、只回滚最近一次且旧备份被替换、清单与备份文件篡改检测、清单校验和、路径穿越与目录嵌套校验、站点锁、ASP.NET Core 离线标记的放置与恢复（含失败与回滚路径）。

## 发布

桌面程序使用自包含单文件发布（目标机器无需安装 .NET 运行时；WPF 不支持 `PublishTrimmed`，体积主要靠单文件压缩减小）：

```bash
# 桌面程序：win-x86、自包含、单文件压缩，输出一个约 58 MB 的 exe
dotnet publish src/WebDeployManager.Desktop/WebDeployManager.Desktop.csproj -c Release -p:PublishProfile=FolderProfile

# 命令行：win-x64、自包含、单文件压缩，输出约 36 MB 的 wdm.exe
dotnet publish src/WebDeployManager.Cli/WebDeployManager.Cli.csproj -c Release -r win-x64 --self-contained true ^
  -p:PublishSingleFile=true -p:EnableCompressionInSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -p:DebugType=none
```

桌面程序默认输出到 `src/WebDeployManager.Desktop/bin/Release/net10.0-windows/publish/desktop-win-x86/`。

推送 `v*` 标签（如 `git tag v1.0.0 && git push origin v1.0.0`）会触发 `.github/workflows/release.yml`：运行测试、发布桌面程序与 CLI，并把 `WebDeployManager-Desktop-win-x86.zip` 和 `wdm-win-x64.zip` 上传到对应的 GitHub Release。

## 限制与注意事项

- 只同步文件，不跟踪空目录；目标目录中的空目录不会被删除或重建。
- 不处理符号链接/重解析点：源目录或站点目录中存在时直接报错，避免文件越出根目录。
- 更新源（目录或 zip 文件）与站点目录、数据目录必须互不包含；zip 解压产生的临时目录在操作结束后删除，异常中止时可能残留在系统临时目录的 `WebDeployManager/extract` 下，可安全手动清理。
- 备份文件的 SHA-256 在备份时计算并写入清单；回滚前会重新校验，校验失败时拒绝回滚。

## 许可

本项目采用 [MIT License](LICENSE)。
