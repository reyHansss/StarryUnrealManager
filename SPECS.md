# Fab 使用说明

## 下载目录

在 **设置 → Fab 下载目录** 选择本机文件夹。**Fab → 下载** 底栏显示该路径，目录存在时可直接打开。

## 资产直连下载

在 **Fab 网页** 完成 Epic 登录后，在 **Fab → 下载** 点击 **连接 Epic 账号**。授权窗口显式复用网页栏的 WebView2 环境、ProfileName 和隐私模式。网页 Cookie 与下载 API 令牌是两种状态；连接成功后刷新账号库，选择资产和 Fab 返回的 UE 版本。版本没有返回时禁用下载并显示原因。一次只执行一个操作；下载完成后显示结果路径并可打开目录。搜索支持资产名称和发布者。

下载信息保持 `fab-chrome-extension-main` 的流程：Epic redirect 页面返回 `authorizationCode`，沿用相同客户端和 token 请求；按 `cursors.next` 读取 `ue/library`；以 `item_id`、`namespace`、`platform: "Windows"` 请求所选 artifact 的 manifest。内存账号支持刷新令牌、401 后刷新一次和退出，不持久化令牌。

访问令牌与刷新令牌长度上限均与原扩展存储对齐为 16 KiB。缺少授权码、令牌字段缺失、令牌格式不符分别提示原因，错误中只显示字段名和长度，不显示令牌或授权码。断开下载账号只清除内存令牌，网页会话保持。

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
