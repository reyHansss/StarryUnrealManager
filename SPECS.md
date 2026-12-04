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

## 一键入库

工具条的 **一键入库** 默认领取当期限免，右侧下拉可改选 **全部免费（UE 和 Quixel）**。入库在一个隐藏的 fab.com 页面里进行：请求由页面里的 `fetch()` 同源发出，自动带上 Fab 的 Cookie 和 Cloudflare 放行凭据，CSRF 头取自 `fab_csrftoken` Cookie；应用不用独立的 HttpClient 访问这些接口。流程同 [UnrealFabAssistant](https://github.com/RyensX/UnrealFabAssistant)（bb43369）：

1. 当期限免名单沿用促销区解析（`/limited-time-free?lang=en` 上的商品链接）。全部免费读取 `GET /i/listings/search?channels=unreal-engine&is_free=1&sort_by=-createdAt` 和 `GET /i/listings/search?currency=USD&seller=Quixel&sort_by=listingTypeWeight`，按 `cursors.next` 翻页；一个列表连续 3 页没有新入库就停止（快速模式）。不扫描 Unity 和 UEFN。
2. `GET /i/users/me/listings-states?listing_ids=…`（带 `x-csrftoken`、`x-requested-with`）批量查询入库状态，`acquired` 为真的计为已拥有并跳过，没有返回状态的计为失败。
3. `GET /i/listings/{uid}` 读取 `licenses`，选 `priceTier.price` 为 0 且有 `offerId` 的许可，优先 `professional`。
4. `POST /i/listings/{uid}/add-to-library`，表单字段 `offer_id`，返回 204 计为已入库。

同时最多处理 3 件商品，相邻请求至少间隔 200 毫秒。遇到 429 时所有请求一起暂停，等待从 30 秒起每次翻倍、最长 5 分钟，`Retry-After` 更长时以它为准。没有零价许可的商品（例如需要结算的折扣）不会自动购买，只列出来供 **在网页打开**。

进度显示「已入库 N · 已拥有 M · 失败 K」，有需要网页处理的商品时加上数量，限流时显示倒计时，可以 **停止**。结束后 **查看结果** 列出入库、需在网页处理和失败的商品，**在网页打开** 在网页视图打开商品页；有需要处理或失败的商品时结果自动展开。入库在后台进行，切页不中断，侧栏 Fab 项显示圆点；有新入库时资产库自动刷新。

开始前用 `GET /i/users/me` 确认 Fab 已登录。没登录时先在隐藏页面用网页配置文件里的 Epic 会话提交 Fab 的登录表单；Epic 也没登录时打开和资产库相同的登录入口，登录完成后自动继续入库。

## 本机检查

在 Visual Studio Developer PowerShell 中构建并发布自包含 Debug x64 版本。发布目录中运行 `DreamUnrealManager.exe`。

```powershell
msbuild .\DreamUnrealManager\DreamUnrealManager.csproj -restore -t:Publish `
  "-p:Configuration=Debug;Platform=x64;RuntimeIdentifier=win-x64;SelfContained=true;WindowsAppSDKSelfContained=true"
```

在常用窗口和最窄窗口（500 DIP）核对资产库工具条、卡片网格、下载中的卡片和一键入库进度。下载解析、分块调度和入库流程可以运行下面筛选的 .NET 测试；促销区解析的 DOM 测试使用合成页面，需要 Node.js 22 或更新版本和 Microsoft Edge。

```powershell
dotnet test .\DreamUnrealManager.Tests\DreamUnrealManager.Tests.csproj -p:Platform=x64 -r win-x64 --filter "FullyQualifiedName~FabOAuthTests|FullyQualifiedName~FabDownloadTests|FullyQualifiedName~FabPromotionTests"
node --test .\DreamUnrealManager.Tests\FabPromotionDom.test.mjs
```
