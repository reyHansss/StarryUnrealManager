# Fab 使用说明

## 资产库

Fab 页有「资产库」和「网页」两个视图，在顶栏右侧切换；窗口窄时只显示图标。可见网页和后台会话共用 `%LOCALAPPDATA%\StarryUnrealManager\WebView2`。

进入 Fab 页时，应用在后台用和网页视图相同的 WebView2 环境与配置文件打开 Epic 的授权跳转页。网页里已登录 Epic 时直接取得授权码，换成下载令牌并显示资产库，不需要点击。没登录时，工具条右端和空的资产库显示 **登录**：网页视图打开 Epic 官方登录页，登录完成后自动回到资产库，并在后台用同一个 Epic 会话登录 Fab 网页。下载令牌只保存在内存；令牌请求沿用 `fab-chrome-extension-main` 的客户端和流程，访问令牌与刷新令牌长度上限为 16 KiB，错误里只显示字段名和长度。

资产库列表缓存在 `%LOCALAPPDATA%\StarryUnrealManager\FabLibraryCache.json`，只存账号 ID、显示名，以及资产的名称、作者、分类、缩略图地址和版本信息，不存令牌。打开页面先显示缓存；没有缓存、缓存超过 24 小时或账号不同时，连上账号后在后台刷新。刷新按钮随时重新读取；遇到 429 或 5xx 时按 `Retry-After`（最多 30 秒）或 0.5 秒起的退避重试 3 次。

工具条是一张卡片，和资产卡片同底色（跟随卡片不透明度设置）、同圆角，左右和卡片网格对齐。从左到右是搜索（名称、发布者）、类型筛选、引擎版本筛选、「x / y 项」计数，右端是一键入库、账号名和刷新；窗口不够宽时筛选换到第二行，仍在同一张卡片里，再窄时一键入库和账号只显示图标，名称留在提示文字里。类型和引擎版本只列出资产库里出现的值。账号名的菜单有 **打开下载目录** 和 **退出登录**：退出登录清除内存令牌、资产库缓存，以及网页配置文件里的 Cookie 和站点数据，下载进行中时不可用。

卡片网格按至少 420 DIP 的卡片宽度自适应列数，按行虚拟化。卡片显示缩略图、标题、彩色分类标签、支持的 UE 版本（一行放不下时折叠成「+N」）和作者。卡片右侧的 **在 Fab 商店查看** 按钮在应用内的 Fab 网页视图打开商品页。缺少商品 ID 时隐藏按钮。点卡片展开下面的操作区：占满一行的版本下拉（工件 — UE 版本 [平台]，没选时写「选择要下载的版本」）和强调色 **下载**；下拉默认选最新的 UE 版本，工具条按引擎版本筛选时默认选支持该版本的那一项，点 **下载** 才开始。展开另一张卡片会收起其他没在下载的卡片。展开的卡片只是自己变高，同一行的其他卡片保持原样、顶端对齐。

## 下载

下载到 **设置 → Fab 下载目录** 下每个资产自己的文件夹，不弹确认框和目录选择框。点 **下载** 时没设下载目录或目录不存在，资产库顶部才提示并给出 **选择下载目录**，选好后保存到设置，这次下载随即开始。没登录时选的版本在登录后开始。

操作区的几种状态在同一位置切换，高度相近。下载中：一行小字写正在下载的版本（UE 版本 · 工件），下面是加粗的圆角进度条、百分比和不抢眼的取消图标按钮，再下面一行「文件 138/165 · 5.2 MB/s · 已下 120 / 230 MB · 剩余约 30 秒」（卡片太窄时从前面省掉文件数）；卡片描强调色边框。完成：对勾、「已下载 UE 5.4 · 122 MB」、**打开文件夹** 和小号的 **下载其他版本**（回到下载前），边框恢复普通。取消或失败：回到下载前，下拉留着刚才的版本，下面一行写「已取消」或失败原因。可以同时下载多个资产；离开 Fab 页下载继续，侧栏 Fab 项显示一个圆点，回到 Fab 页看到当前进度。

下载接口沿用扩展的流程：按 `cursors.next` 读取 `ue/library`，以 `item_id`、`namespace`、`platform: "Windows"` 请求所选工件的 manifest；401 时刷新一次令牌。

下载不设带宽上限。每个资产最多同时下载 24 个分块，多个资产并行时共用 48 个请求名额；Epic 登录、Fab 下载接口和 CDN 共用一个连接池。分块按首次使用顺序领取，在 Fab 给出的最多 4 个 CDN 之间按实测速度分摊。单个分块失败后退避（0.25 秒起，最长 8 秒）并换 CDN 重试，最多 8 次，不会因为一次失败让整个资产失败。分块解压后直接写到目标文件的对应偏移，同一分块被多处复用时只下载一次；压缩和解压缓冲合计不超过 512 MiB，单个超大块可以独立运行。文件的最后一块写完后读回核对尺寸和 SHA-1。

在每连接限速 2 MiB/s、每次请求延迟 100 ms 的本机模拟 CDN 上，同一份清单（240 个分块、164 个文件、240 MiB 解压后、109 MiB 传输）从改前约 13.9 秒降到约 3.7 秒。

下载前检查目标磁盘剩余空间。文件先写入下载目录下本次唯一的 `.fab-*.partial` 临时目录（与结果同盘），全部校验后改名为“资产名 (工件 ID)”，重名时追加序号，不覆盖已有文件夹。取消或失败时先停止并等待全部写入，再删除临时目录；清理失败会显示目录路径。强制结束进程或断电可能留下 `.fab-*.partial` 目录。

执行层支持 JSON 与二进制 BuildPatch 清单、zlib/raw deflate 分块，核对分块尺寸、可用 SHA-1、文件尺寸和 SHA-1。请求限于原有三个 HTTPS CDN，保留 manifest 签名 query 用于分块，不向 CDN 发送账号令牌。支持未加密的二进制 feature level 0–21，JSON level 0–13。

## 一键入库

工具条的 **一键入库** 按钮写着当前来源，如「一键入库 · 当期限免」；右侧下拉只切换来源（**当期限免** 或 **全部免费（UE 和 Quixel）**，当前来源打勾），不开始入库，点主按钮才开始。来源记在设置里（`settings.json` 的 `Fab.ClaimSource`），默认当期限免；窄窗只显示图标时，提示文字写明当前来源。除了点主按钮，只有因登录中断的那一次会在登录完成后自动继续，启动、续扫记录和下拉都不会开始入库。入库在一个隐藏的 fab.com 页面里进行：请求由页面里的 `fetch()` 同源发出，自动带上 Fab 的 Cookie 和 Cloudflare 放行凭据，CSRF 头取自 `fab_csrftoken` Cookie；应用不用独立的 HttpClient 访问这些接口。流程同 [UnrealFabAssistant](https://github.com/RyensX/UnrealFabAssistant)（bb43369）：

1. 当期限免名单沿用促销区解析（`/limited-time-free?lang=en` 上的商品链接）。全部免费读取 `GET /i/listings/search?channels=unreal-engine&is_free=1&sort_by=-createdAt` 和 `GET /i/listings/search?currency=USD&seller=Quixel%20Megascans&is_free=1&sort_by=-createdAt`，按 `cursors.next` 翻页；两个列表都按创建时间排序，用时间游标翻到最后一页不会回环，遇到重复游标停下这个列表。每页 24 条（列表接口不认更大的每页数量）。不扫描 Unity 和 UEFN。
2. `GET /i/users/me/listings-states?listing_ids=…`（带 `x-csrftoken`、`x-requested-with`）批量查询入库状态，`acquired` 为真的计为已拥有并跳过，没有返回状态的计为失败。
3. `GET /i/listings/{uid}` 读取 `licenses`，按专业版（`professional`）→ 个人版（`personal`）→ 其他许可的顺序取第一个当前应付为 0 的许可：`priceTier.price` 为 0，或 `discountedPrice` 正好为 0 且当前时间在 `discountStartDate`–`discountEndDate` 之内（只看折扣比例不算）。靠折扣到 0 的许可在结算前用 `GET /i/listings/{uid}/prices-infos` 的最新价格再选一次。
4. 原价为 0 的许可：`POST /i/listings/{uid}/add-to-library`，表单字段 `offer_id`，返回 204 计为已入库。折扣到 0 的许可（当期限免）走 Fab 自己的 0 元结算：在另一个隐藏页面打开 `/payment/web/purchase?…&offers=1-{命名空间}-{offerId}--`（直接购买这一件，不动购物车），守卫脚本只放行 Epic 预览为这一件、这个许可、小计/合计/应付都正好是 0、没有支付方式、不扣奖励或余额的订单，勾选条款和许可协议，其余不认识的输入项、付款按钮、人机验证或不认识的结算接口一律不提交，列入「需在网页处理」并写明原因。提交后以 `listings-states` 显示已拥有为准计为已入库。

同时最多处理 3 件商品，相邻请求至少间隔 200 毫秒，0 元结算一次一件。遇到 429 时所有请求一起暂停，等待从 30 秒起每次翻倍、最长 5 分钟，`Retry-After` 更长时以它为准。没有当前应付为 0 的许可的商品不会自动购买，只列出来供 **在网页打开**。

**设置 → Fab → 全部免费完整扫描** 决定全部免费读多远：**只扫新上架（默认）** 一个列表连续 3 页没有新入库就停；**完整扫描** 每次扫到最后一页，每页只发列表和批量状态两个请求，未拥有的才读详情。完整扫描每读完一页把各列表的游标存进 `%LOCALAPPDATA%\StarryUnrealManager\FabClaimScan.json`（只有游标、页数和时间），中途停止、限流或关掉应用后下次从那里接着扫，整轮扫完删掉这个文件。进度标题写明这次是「完整扫描」「完整扫描（接着上次的位置）」还是「只扫新上架」，并显示正在读哪个列表的第几页。2026-12-05 按公开列表统计：UE 免费 189 页（4523 件），Quixel Megascans 免费 967 页（23207 件），全部已拥有时一次完整扫描约 2312 个请求。

进度显示「已入库 N · 已拥有 M · 失败 K」，有需要网页处理的商品时加上数量，限流时显示倒计时，可以 **停止**。结束后 **查看结果** 列出入库、需在网页处理和失败的商品，**在网页打开** 在网页视图打开商品页；有需要处理或失败的商品时结果自动展开。入库进度、结果和资产库的出错提示只在资产库视图显示，不占网页视图；入库在后台进行，切页不中断，侧栏 Fab 项显示圆点，在网页视图时顶栏「资产库」右上角也挂一个圆点；有新入库时资产库自动刷新。

出错提示写明具体原因（例如登录过期、Fab 返回 403、返回的不是数据而是网页），应用日志记下失败请求的方法、地址和结果，地址里的账号 ID 和查询串不记，令牌和 Cookie 不进日志。

开始前用 `GET /i/users/me` 确认 Fab 已登录。没登录时先在隐藏页面用网页配置文件里的 Epic 会话提交 Fab 的登录表单；Epic 也没登录时打开和资产库相同的登录入口，登录完成后自动继续入库。

## 引擎卡片和文件夹选择

引擎卡片从引擎根目录下的 UE 编辑器 EXE 读取图标。文件缺失、不可访问或无法提取图标时显示引擎导航图标。

添加引擎、设置中浏览引擎目录、自动搜索项目、选择插件构建输出目录，以及设置页和资产库的 Fab 下载目录，都使用资源管理器式文件夹选择器。

## 项目缩略图和日志

项目页卡片、主页收藏和项目详情的缩略图与 UE 编辑器的项目浏览器取法相同：先取 .uproject 旁边同名的 png（`MyGame.uproject` 对应 `MyGame.png`），没有再取 `Saved\AutoScreenshot.png`，都没有时显示默认图标。图在显示时从项目目录读取，不存进配置。

「日志与崩溃记录」对话框离窗口四边各 24 DIP。文件列表最宽 300 DIP，窗口很窄时和日志区对半分，日志区占满剩下的宽度。列表和日志默认高 420 DIP，拖下沿的分隔条调高矮，本次打开期间保持。最下面一行左边是「打开所在目录」，右边是普通宽度的「关闭」，按 Esc 也能关闭。

## 本机检查

在 Visual Studio Developer PowerShell 中构建并发布自包含 Debug x64 版本。发布目录中运行 `StarryUnrealManager.exe`。

```powershell
msbuild .\StarryUnrealManager\StarryUnrealManager.csproj -restore -t:Publish `
  "-p:Configuration=Debug;Platform=x64;RuntimeIdentifier=win-x64;SelfContained=true;WindowsAppSDKSelfContained=true"
```

界面截图使用自包含 Debug x64 包。在上面的 MSBuild 参数中追加 `StarryFixture=true`，并在启动前把 `STARRYUNREALMANAGER_FIXTURE_PROFILE` 设为专用目录的绝对路径。该变量只在显式启用样例支持的 Debug 构建中生效。应用配置放在专用目录的 `StarryUnrealManager` 子目录，Fab WebView2 使用专用目录下的 `StarryUnrealManager\WebView2`，Horde 从专用目录读取 BuildConfiguration.xml。截图模式跳过自动引擎检测、通知注册、软件更新检查和 Horde 的自动系统查询。Fab 在截图模式下从隔离配置读取资产库缓存，并跳过自动登录。截图使用合成项目与引擎，只浏览界面。

在常用窗口和最窄窗口（500 DIP）核对资产库工具条、卡片网格、下载中的卡片和一键入库进度。下载解析、分块调度和入库流程可以运行下面筛选的 .NET 测试；促销区解析的 DOM 测试使用合成页面，需要 Node.js 22 或更新版本和 Microsoft Edge。

```powershell
dotnet test .\StarryUnrealManager.Tests\StarryUnrealManager.Tests.csproj -p:Platform=x64 -r win-x64 --filter "FullyQualifiedName~FabOAuthTests|FullyQualifiedName~FabDownloadTests|FullyQualifiedName~FabPromotionTests"
node --test .\StarryUnrealManager.Tests\FabPromotionDom.test.mjs
```
