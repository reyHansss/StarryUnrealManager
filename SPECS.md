# Fab 使用说明

## 资产库

Fab 页有「资产库」和「网页」两个视图，在顶栏右侧切换；窗口窄时只显示图标。

进入 Fab 页时，应用在后台用和网页视图相同的 WebView2 环境与配置文件打开 Epic 的授权跳转页。网页里已登录 Epic 时直接取得授权码，换成下载令牌并显示资产库，不需要点击。没登录时，工具条右端和空的资产库显示 **登录**：网页视图打开 Epic 官方登录页，登录完成后自动回到资产库，并在后台用同一个 Epic 会话登录 Fab 网页。下载令牌只保存在内存；令牌请求沿用 `fab-chrome-extension-main` 的客户端和流程，访问令牌与刷新令牌长度上限为 16 KiB，错误里只显示字段名和长度。

资产库列表缓存在 `%LOCALAPPDATA%\DreamUnrealManager\FabLibraryCache.json`，只存账号 ID、显示名，以及资产的名称、作者、分类、缩略图地址和版本信息，不存令牌。打开页面先显示缓存；没有缓存、缓存超过 24 小时或账号不同时，连上账号后在后台刷新。刷新按钮随时重新读取；遇到 429 或 5xx 时按 `Retry-After`（最多 30 秒）或 0.5 秒起的退避重试 3 次。

工具条从左到右是搜索（名称、发布者）、类型筛选、引擎版本筛选、「x / y 项」计数，右端是账号名和刷新；窗口窄时筛选换到第二行。类型和引擎版本只列出资产库里出现的值。账号名的菜单有 **打开下载目录** 和 **退出登录**：退出登录清除内存令牌、资产库缓存，以及网页配置文件里的 Cookie 和站点数据，下载进行中时不可用。

卡片网格按至少 420 DIP 的卡片宽度自适应列数，按行虚拟化。卡片显示缩略图、标题、彩色分类标签、支持的 UE 版本（一行放不下时折叠成「+N」）和作者。点卡片展开 **选择要下载的版本**（工件 — UE 版本 [平台]），选中就开始下载；展开另一张卡片会收起其他没在下载的卡片。

## 下载

下载到 **设置 → Fab 下载目录** 下每个资产自己的文件夹，不弹确认框和目录选择框。没设下载目录或目录不存在时，资产库顶部提示并给出 **选择下载目录**，选好后保存到设置；之前选的版本等目录选好后开始。没登录时选的版本在登录后开始。

下载中卡片描强调色边框，显示进度条、「文件 已完成/总数 · 速度 · 已写入大小」和红色 **取消**；完成后显示 **打开文件夹**。可以同时下载多个资产；离开 Fab 页下载继续，侧栏 Fab 项显示一个圆点，回到 Fab 页看到当前进度。

下载接口沿用扩展的流程：按 `cursors.next` 读取 `ue/library`，以 `item_id`、`namespace`、`platform: "Windows"` 请求所选工件的 manifest；401 时刷新一次令牌。

下载不设带宽上限。每个资产最多同时下载 24 个分块，多个资产并行时共用 48 个请求名额；Epic 登录、Fab 下载接口和 CDN 共用一个连接池。分块按首次使用顺序领取，在 Fab 给出的最多 4 个 CDN 之间按实测速度分摊。单个分块失败后退避（0.25 秒起，最长 8 秒）并换 CDN 重试，最多 8 次，不会因为一次失败让整个资产失败。分块解压后直接写到目标文件的对应偏移，同一分块被多处复用时只下载一次；压缩和解压缓冲合计不超过 512 MiB，单个超大块可以独立运行。文件的最后一块写完后读回核对尺寸和 SHA-1。

在每连接限速 2 MiB/s、每次请求延迟 100 ms 的本机模拟 CDN 上，同一份清单（240 个分块、164 个文件、240 MiB 解压后、109 MiB 传输）从改前约 13.9 秒降到约 3.7 秒。

下载前检查目标磁盘剩余空间。文件先写入下载目录下本次唯一的 `.fab-*.partial` 临时目录（与结果同盘），全部校验后改名为“资产名 (工件 ID)”，重名时追加序号，不覆盖已有文件夹。取消或失败时先停止并等待全部写入，再删除临时目录；清理失败会显示目录路径。强制结束进程或断电可能留下 `.fab-*.partial` 目录。

执行层支持 JSON 与二进制 BuildPatch 清单、zlib/raw deflate 分块，核对分块尺寸、可用 SHA-1、文件尺寸和 SHA-1。请求限于原有三个 HTTPS CDN，保留 manifest 签名 query 用于分块，不向 CDN 发送账号令牌。支持未加密的二进制 feature level 0–21，JSON level 0–13。

## 当期限免

WebView2 从 Fab 的促销区域读取商品链接和期限。核对预览并开始后，以同一个 Fab 网页会话打开各商品的官方详情。如果 Fab 显示 **Saved in My Library**，当场核验并跳过已拥有项。看到可领取状态后再看到入库标记的商品计为成功。暂停后可继续核验当前项。关闭应用后重新读取当期名单。

折扣价格由 Fab 商品页展示，最终交易信息由 Epic 官方结算页面展示。匿名测试无法验证登录后的结算结构和最终应付。此版本自动操作仅限商品已明确标为 **Free**、无需选择许可且有 **Add to My Library** 的情形，折扣商品在官方网页手动单件结算。参见 [Epic 的领取、许可与结算说明](https://dev.epicgames.com/documentation/fab/purchasing-and-downloading-assets-in-fab)和 [Fab Tools 的流程说明](https://github.com/basarersek/fab-tools#limited-time-free)。

## 本机检查

在 Visual Studio Developer PowerShell 中构建并发布自包含 Debug x64 版本。发布目录中运行 `DreamUnrealManager.exe`。

```powershell
msbuild .\DreamUnrealManager\DreamUnrealManager.csproj -restore -t:Publish `
  "-p:Configuration=Debug;Platform=x64;RuntimeIdentifier=win-x64;SelfContained=true;WindowsAppSDKSelfContained=true"
```

在宽窗和窄窗确认下载页底栏保持单行。用现有目录核对 **打开文件夹**，在未配置或路径已失效时核对按钮禁用。限免解析可以运行筛选为 `FabPromotionTests` 的 .NET 测试。DOM 测试使用合成页面，需要 Node.js 22 或更新版本和 Microsoft Edge。

```powershell
dotnet test .\DreamUnrealManager.Tests\DreamUnrealManager.Tests.csproj -p:Platform=x64 -r win-x64 --filter "FullyQualifiedName~FabOAuthTests|FullyQualifiedName~FabDownloadTests|FullyQualifiedName~FabPromotionTests"
node --test .\DreamUnrealManager.Tests\FabPromotionDom.test.mjs
```
