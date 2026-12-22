# v1.1.0 发布与验收

本版保留工位直属结构的父级和候选装配预检流程。安装包内 AddIn、Core、MCP、技能与文档取自同一提交。发布标签的版本号与 Windows 文件版本分别记录。

开发分支换机验收使用每次 GitHub Actions `CI` 生成的 `SolidWorksAssetExporter-package-<运行编号>`。安装和连通性检查见 [Windows 快速安装](../README.md#windows-快速安装)。

## 1. 发布前检查

发布必须从已经合并并通过 CI 的 `main` 创建，不能直接从尚未合并的功能分支打标签：

```powershell
git switch main
git pull --ff-only origin main
git status
```

先在当前 PowerShell 会话设置准备发布的版本。以后升版只需先修改这一项，并同步程序集版本与 README 中的当前版本：

```powershell
$Version = 'v1.1.0'
```

确认工作区干净，并检查仓库中没有遗漏的旧发布版本：

```powershell
rg "v1\.0\.4|1\.0\.4\.0" README.md docs src
```

历史发布说明保留原版本号。当前 AddIn 和 Core 的文件版本均为 1.1.0.6，程序集身份及 COM 标识保持不变。

## 2. 构建和验证

构建默认使用 `third_party\solidworks` 中的官方 Interop DLL，构建机无需安装 SOLIDWORKS：

```powershell
powershell -ExecutionPolicy Bypass -File .\scripts\build-core.ps1 -Configuration Release
powershell -ExecutionPolicy Bypass -File .\scripts\verify-addin-contract.ps1 -Configuration Release
powershell -ExecutionPolicy Bypass -File .\scripts\build-addin.ps1 -Configuration Release
powershell -ExecutionPolicy Bypass -File .\scripts\new-release-package.ps1 -Version $Version
```

契约验证使用内嵌测试桩，并隔离输出到 `src\SolidWorksAssetExporter.AddIn\bin\Contract-Release`；该目录中的 DLL 绝不能安装或发布。生产 `build-addin.ps1` 使用 `third_party\solidworks` 中的真实 Interop。`new-release-package.ps1` 会读取 Add-in 元数据：缺少任一真实 Interop 引用，或 DLL 内定义了测试桩 `ISwAddin` 时立即拒绝打包。

生成的安装包为：

```text
artifacts\SolidWorksAssetExporter-v1.1.0.zip
```

完整解压 ZIP，确认根目录至少包含：

```text
README.md
RELEASING.md
Install.cmd
Uninstall.cmd
Install-Codex.cmd
install-codex.ps1
set-interactive-user-startup.ps1
payload\SolidWorksAssetExporter.AddIn.dll
payload\SolidWorksAssetExporter.Core.dll
payload\SolidWorksAssetExporter.Mcp.exe
skills\solidworks-asset-exporter\SKILL.md
Install-CustomPropertyTemplates.ps1
custom-properties\part.prtprp
custom-properties\asem.asmprp
custom-properties\draw.drwprp
custom-properties\properties.txt
macros\MigrateFixtureAcceptsInterfaces.swb
macros\MigratePlacementToConnectionInterface.swb
```

## 3. 提交 v1.1.0 改动

在发布分支提交并通过 PR 合并到 `main`。不要把 `artifacts/` 构建产物提交进 Git：

```powershell
git add README.md docs skills src tests
git status
git commit -m "release: prepare v1.1.0"
git push
```

PR 标题建议使用 `release: prepare v1.1.0`，正文粘贴 README 中的“v1.1.0 版本说明”，并列出自动测试、生产构建和 SOLIDWORKS 现场验证结果。

## 4. 创建标签并自动发布

PR 合并后重新同步 `main`，确认 `v1.1.0` 标签尚不存在：

```powershell
git switch main
git pull --ff-only origin main
git tag --list v1.1.0
```

没有输出时创建并推送带说明的标签：

```powershell
git tag -a v1.1.0 -m "SolidWorks Asset Exporter v1.1.0"
git push origin v1.1.0
```

推送 `v*` 标签后，GitHub Actions 会自动执行生产构建、制作 ZIP，并创建 GitHub Release。不要在推送标签前手工创建同名 Release。工作流支持安全重跑：如果 Release 已存在，会覆盖上传同名安装包，不会再次创建 Release。

## 5. 发布内容与回退

- 文件迁移采用持久引用、祖先组件 ID 与模型身份核验。验收覆盖迁移前后槽位统计、同源实例和跨配置保护。
- 新建接收机械接口的普通资产需要自身安装接口。历史匹配版本可复用，接口名称保留 UUID 格式。Robot 引用按 [Robot Asset 引用协议](ROBOT_ASSET_REFERENCE_PROTOCOL.md) 验收。
- 安装前记录原插件目录、文件摘要和注册路径，备份当前技能。保留原安装包用于恢复。机器级安装通过原包重新安装回退。已有用户级注册的升级与还原步骤见 [实例绑定协议](INSTANCE_BINDING_PROTOCOL.md#安装与本机升级)。
- 发布物仅包含插件、工具、模板、文档以及仓库内既有协议示例。生产数据、用户凭据和实机工作目录不进入构建产物。

## 6. 发布后验收

1. Release 的 tag 和目标提交必须是 `v1.1.0` 对应的 `main` 提交。
2. Assets 中必须包含 `SolidWorksAssetExporter-v1.1.0.zip`，不能只有 GitHub 自动生成的 Source code。
3. 在干净目录完整解压安装包，关闭 SOLIDWORKS，以管理员身份运行 `Install.cmd`。
4. 启动 SOLIDWORKS，确认 `Asset / assembly_package 混合导出` 已启用并能打开导出窗口。
5. 检查 `%LOCALAPPDATA%\SolidWorksAssetExporter\addin.log`，确认本次启动新增 `ConnectToSW succeeded.`。
6. 使用隔离装配副本和本地注册表快照验证预览、文件清单、工位、承载关系和版本。上传顺序与失败路径使用模拟服务验证。生产联调单独记录。

## 7. 卸载

关闭 SOLIDWORKS，然后右键安装包中的 `Uninstall.cmd`，选择“以管理员身份运行”。用户设置和导出数据不会被删除。
