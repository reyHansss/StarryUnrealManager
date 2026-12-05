# Starry Unreal Manager

<p align="center">
  <img src="./StarryUnrealManager/Assets/StarryUnrealManager.png" alt="Starry Unreal Manager Logo" width="120" />
</p>

<p align="center">
  一个基于 <b>WinUI 3</b> 的 Unreal Engine 工具箱，聚焦项目启动、引擎管理、插件构建与 Horde 运维。
</p>

<p align="center">
  <img src="https://img.shields.io/badge/.NET-8.0-512BD4?style=for-the-badge&logo=dotnet&logoColor=white" alt=".NET 8" />
  <img src="https://img.shields.io/badge/WinUI-3-0078D4?style=for-the-badge&logo=windows11&logoColor=white" alt="WinUI 3" />
  <img src="https://img.shields.io/badge/Windows-10%2F11-0078D6?style=for-the-badge&logo=windows&logoColor=white" alt="Windows 10/11" />
  <img src="https://img.shields.io/badge/Version-2.0.1-22C55E?style=for-the-badge" alt="Version 2.0.1" />
</p>

<p align="center">
  <a href="https://github.com/reyHansss/StarryUnrealManager/actions/workflows/ci.yml"><img src="https://github.com/reyHansss/StarryUnrealManager/actions/workflows/ci.yml/badge.svg" alt="CI" /></a>
  <a href="https://github.com/reyHansss/StarryUnrealManager/actions/workflows/release.yml"><img src="https://github.com/reyHansss/StarryUnrealManager/actions/workflows/release.yml/badge.svg" alt="Release" /></a>
  <a href="https://github.com/reyHansss/StarryUnrealManager/releases/latest"><img src="https://img.shields.io/github/v/release/reyHansss/StarryUnrealManager?include_prereleases&label=latest" alt="Latest Release" /></a>
</p>

---

## 目录

- [项目简介](#项目简介)
- [来源](#来源)
- [功能概览](#功能概览)
- [Fab](#fab)
- [Gallery](#gallery)
- [快速开始](#快速开始)
- [发布流程](#发布流程)
- [配置与数据文件](#配置与数据文件)
- [项目结构](#项目结构)

## 项目简介

Starry Unreal Manager 是一个桌面端 Unreal Engine 管理器，当前聚焦以下场景：

- 管理本地 `.uproject` 并快速启动
- 管理多个 Unreal Engine 安装目录
- 可视化执行插件打包和引擎模块构建
- 管理 Unreal Horde 服务、日志与注册表配置
- 统一 IDE、主题、透明度等开发体验设置

## 来源

本项目最初 fork 自 [TypeDreamMoon/DreamUnrealManager](https://github.com/TypeDreamMoon/DreamUnrealManager)。感谢原作者。原项目未声明许可证，原项目代码的权利归原作者所有。[MIT 许可证](LICENSE)仅适用于本仓库在原项目基础上的改动。

## 功能概览

| 模块 | 说明 |
| --- | --- |
| Main | 首页入口、版本检查、收藏项目快捷启动 |
| Launcher | 项目列表管理、搜索筛选、收藏、引擎切换、生成 VS 工程文件、清理生成文件、查看日志与崩溃 |
| Unreal Launcher | 引擎列表管理、自动检测、设置默认引擎、快速启动编辑器，卡片显示 UE 编辑器图标 |
| 构建 | 批量打包插件，或选择引擎、Target 和模块，预览并执行 UBT 构建 |
| Fab Compliance | 依据 Fab《Technical Review Checklist》自动 + 人工检查插件上架合规性，支持一键清理生成目录与导出报告 |
| Unreal Horde | 服务状态控制、事件日志查看、注册表配置管理 |
| Settings | 默认 IDE、IDE 路径自动检测、Fab 下载目录、主题、Acrylic 参数、关闭行为、构建通知、文件关联、配置导入导出、应用内更新 |
| Fab | Epic 账号资产库卡片（搜索、类型和引擎版本筛选）、选版本即下载、多资产并行下载、一键入库（当期限免 / 全部免费）、Fab 网页 |

## Fab

打开 **Fab** 页就是资产库。应用复用 Fab 网页里的 Epic 登录自动取得下载令牌并读取资产库，网页没登录时点 **登录**，在 Epic 官方登录页登录后自动回到资产库。资产库列表在本机缓存 24 小时（只存名称、分类、版本这类元数据，不存令牌），打开页面立即显示，需要时在后台刷新。

顶部一行是搜索（名称、发布者）、类型和引擎版本筛选、资产计数，右端是账号名和刷新；账号名的菜单里有 **打开下载目录** 和 **退出登录**。点资产卡片展开版本列表，选中版本就直接下载到 **设置 → Fab 下载目录** 下的独立文件夹，卡片上显示文件数、速度和已下载大小，可以取消，完成后可 **打开文件夹**。多个资产可以同时下载，切到别的页面也会继续。还没设下载目录时，资产库顶部会提示并可直接选择。

点工具条的 **一键入库** 把当期限免商品加入账号，右侧下拉可改选 **全部免费**（扫描 UE 和 Quixel 的免费商品，连续 3 页没有新增就停）。入库在后台的 Fab 网页里按 [UnrealFabAssistant](https://github.com/RyensX/UnrealFabAssistant) 的方式调用 Fab 接口：跳过已拥有的商品，只添加零价许可；需要结算的折扣商品不会自动购买，只列出来供 **在网页打开**。进度显示已入库、已拥有、失败数量和限流倒计时，可以停止；切到别的页面也会继续，完成后资产库自动刷新。网页没登录时会引导到同一个登录入口，登录后自动继续。

### 风险提示

> Use at your own risk.
>
> 只下载你有权访问的内容。账号、数据、许可证、平台条款和本地文件风险由使用者自行判断和承担。

## Gallery

Starry Unreal Manager v2.0.0 实际运行截图，使用匿名样例配置。

![Starry Unreal Manager 主页](./Images/Main.png)

| 侧栏展开（左上角实拍） | 侧栏收起（左上角实拍） |
| --- | --- |
| ![侧栏展开](./Images/SidebarExpanded.png) | ![侧栏收起](./Images/SidebarCollapsed.png) |

## 快速开始

### 从 v1.x 升级

请从 [GitHub Releases](https://github.com/reyHansss/StarryUnrealManager/releases) 手动下载 v2 的 `StarryUnrealManager-v2.0.1-win-x64-Setup.exe`。已有安装版可以使用原安装目录运行安装包。免安装版请将 `StarryUnrealManager-v2.0.1-win-x64.zip` 解压到新目录，再运行 `StarryUnrealManager.exe`。

v2 从新配置开始。主题和其他设置恢复默认，项目和引擎需重新添加，Fab 需重新登录。Fab 网页数据保存在 `%LOCALAPPDATA%\StarryUnrealManager\WebView2`。旧配置和旧 WebView2 目录仍留在原处。从 v1.x 升级到 v2 使用上述手动步骤。

### 环境要求

- Windows 10/11（建议 Windows 11）
- .NET SDK 8.0+
- Visual Studio 2022（含 WinUI / Windows App SDK 开发组件）

### 构建与运行

在 Visual Studio Developer PowerShell 中编译并生成可运行的 Debug x64 目录。

```powershell
msbuild .\StarryUnrealManager\StarryUnrealManager.csproj -restore -t:Publish `
  "-p:Configuration=Debug;Platform=x64;RuntimeIdentifier=win-x64;SelfContained=true;WindowsAppSDKSelfContained=true;PublishDir=$PWD\publish\debug-x64"
.\publish\debug-x64\StarryUnrealManager.exe
```

### 运行测试

```powershell
dotnet test .\StarryUnrealManager.sln -c Debug -p:Platform=x64
```

### 命令行用法

```powershell
# 在项目列表中定位指定项目
StarryUnrealManager.exe "D:\Games\MyGame\MyGame.uproject"

# 直接启动该项目的编辑器
StarryUnrealManager.exe --launch "D:\Games\MyGame\MyGame.uproject"
```

命令行指定的项目若不在列表中会自动加入。设置页可以把程序注册进
`.uproject` 的「打开方式」列表（不会抢占 UnrealVersionSelector 的默认关联）。

程序为单实例运行：重复启动会把参数转交给已有窗口并将其带到前台。

## 发布流程

构建与发布已全部交给 GitHub Actions，本地不再需要手工打包。

| 工作流 | 触发时机 | 作用 |
| --- | --- | --- |
| [`ci.yml`](.github/workflows/ci.yml) | push 到 `main`、PR、手动 | Release / x64 构建校验 |
| [`release.yml`](.github/workflows/release.yml) | 推送 `v*` 标签、手动 | 发布产物并创建 GitHub Release |

### 发布一个新版本

```powershell
pwsh ./tools/release.ps1 -Version 2.0.1 -Push
```

脚本会更新 `StarryUnrealManager.csproj` 的 `<Version>` 与 README 徽章，提交并打出 `v2.0.1`
标签后推送；也可以省略 `-Push` 先在本地确认，再手动推送。手工发布同样可行：

```powershell
git tag -a v2.0.1 -m "Starry Unreal Manager v2.0.1"
git push origin v2.0.1
```

如果标签推送后没有自动运行，在同一标签上运行以下命令。

```powershell
gh workflow run release.yml --repo reyHansss/StarryUnrealManager --ref v2.0.1 -f version=2.0.1
```

### 标签推送后发生了什么

1. 从标签解析版本号（`v2.0.1` → `2.0.1`），并以 `-p:Version` 注入构建，
   保证程序内的版本检查与 Release 标签一致。
2. `dotnet publish -c Release -r win-x64`，self-contained + ReadyToRun。
3. 产出两份分发物并各自生成 `.sha256` 校验和：
   - `StarryUnrealManager-v2.0.1-win-x64.zip` —— 免安装版，解压即用
   - `StarryUnrealManager-v2.0.1-win-x64-Setup.exe` —— 安装包，由
     [`installer/StarryUnrealManager.iss`](installer/StarryUnrealManager.iss) 编译，
     默认按当前用户安装（无需 UAC），带开始菜单快捷方式与卸载程序，
     向导中可切换为所有用户安装
4. 用自动生成的更新日志创建 Release 并上传产物；带后缀的标签
   （如 `v0.4.0-beta.1`）自动标记为预发布。

> 需要额外架构时，在 `release.yml` 的 `matrix.include` 中取消 `win-arm64` / `win-x86`
> 的注释即可，其余流程无需改动。

### 应用内更新

v2 及以后使用新名称的产物更新。「设置 → 关于 → 软件更新」读取 `releases/latest`（只看正式版）。启动后在后台查一次，有新版本时侧栏「设置」挂一个圆点。
点 **更新** 时先重新取一次最新版本，再按安装方式下载：目录里有 `unins000.exe` 的安装版下 `-Setup.exe`，
解压即用的版本下 `.zip`；下完用 API 返回的 `digest`（没有时读同名 `.sha256`）校验 SHA-256，不符就删掉。
**重启并更新** 时，安装版带 `/VERYSILENT /WAITPID=<进程号> /RELAUNCH` 静默安装，装完重新打开；
zip 版由程序内置的脚本等程序退出后覆盖文件再打开，不删除程序目录里的其他文件（Fab 网页的登录数据在这里）。
构建、Fab 下载或一键入库进行中时会等它们结束再重启。

发布新版本时注意：

- 版本号以 tag 为准（`vX.Y.Z`），流水线把它写进程序，应用按它和最新发布比较。
- 产物文件名保持 `StarryUnrealManager-vX.Y.Z-win-x64-Setup.exe`、`StarryUnrealManager-vX.Y.Z-win-x64.zip` 和各自的 `.sha256`，新版更新器同时检查产物名称前缀、架构和安装类型。
- 更新说明里写一节 `## 更新内容`（列表）。应用里只显示这一节，跨了几个版本时逐版列出；安装说明和完整变更只在网页上显示。
- 安装包的 `AppId` 和 `[Code]` 里的 `/WAITPID`、`/RELAUNCH` 不要改，安装器靠 AppId 识别同一个应用，新版更新器用这两个参数等待退出并在安装后重启。

## 配置与数据文件

程序默认写入以下目录：

```text
%LOCALAPPDATA%\StarryUnrealManager\
```

常见文件：

- `engines.json`：引擎列表与引擎信息
- `projects.json`：项目列表
- `projects_backup.json`：项目列表备份
- `settings.json`：应用设置（主题、IDE 路径、各项开关）
- `FabLibraryCache.json`：Fab 资产库缓存，只有资产名称、分类、版本等元数据，不含令牌
- `Logs/app-yyyyMMdd.log`：运行日志，按天滚动、保留 7 天；反馈问题时请附上
- `Logs/update-setup.log`、`Logs/update-zip.log`：最近一次应用内更新的安装日志
- `Updates/`：应用内更新下载的安装包或解压的新版本，下次启动时清理
- `LastUpdate.json`：重启更新前记下的版本和更新内容，更新后第一次启动读完即删
- `Backup/before-import-*`：导入配置前自动生成的回退备份

设置页「数据与诊断」可以把上述配置打包导出为 zip，或从 zip 导入恢复。

## 项目结构

```text
StarryUnrealManager/
├─ .github/workflows/           # CI 构建与 Release 发布流水线
├─ installer/                   # Inno Setup 安装包脚本
├─ StarryUnrealManager/          # WinUI 主项目（Views / Services / ViewModels）
├─ StarryUnrealManager.Core/     # 核心公共库
├─ StarryUnrealManager.Tests/    # 单元测试（xUnit，随 CI 一起跑）
├─ tools/release.ps1            # 版本号更新 + 打 tag 助手
├─ StarryUnrealManager.sln       # 解决方案
└─ README.md                    # 当前说明文档
```
