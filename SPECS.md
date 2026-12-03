# Fab 接入说明

## 官方资产库

在 **Fab → 下载** 点击 **打开 Fab 资产库**，在系统浏览器打开官方 My Library 页面。登录在 Fab 官方网页中完成。支持的文件可以在官方网页下载。UE 格式从 Epic Games Launcher 的 Fab 资产库或 Unreal Editor 的 Fab 集成下载。参见 [Epic 的资产购买与下载说明](https://dev.epicgames.com/documentation/fab/purchasing-and-downloading-assets-in-fab)。

**设置 → Fab 下载目录** 保存本机文件夹。下载页底栏显示该路径，并在目录存在时启用 **打开文件夹**。此快捷入口适用于用户管理的本地文件，Epic 客户端的下载路径由该客户端管理。

## 桌面直连接入条件

应用内读取已购资产、枚举实际下载包及校验下载需要 Epic 明确授权给本应用的接口和客户端凭据。项目目前没有这些入口。现有 Debug 和 Release 使用官方网页入口，无需配置清单端点或启动本地样例服务。

### 本应用的 OAuth 配置

在 [`DreamUnrealManager/Services/FabOAuthOptions.cs`](./DreamUnrealManager/Services/FabOAuthOptions.cs) 填写本应用获准使用的桌面公开客户端 `ClientId`，以及同一发行者的授权端点 `AuthorizeUrl` 和令牌端点 `TokenUrl`。默认均为空。端点须为绝对 HTTPS URL，且没有查询参数、片段或用户信息。`Scope` 可留空，此时授权请求省略 `scope`，由发行者决定默认授权范围。填写多个 scope 时用一个空格隔开。

为本应用注册 `http://127.0.0.1/fab/oauth/callback`，允许由操作系统分配回调端口，并启用授权码和 PKCE S256。客户端认证方式为 `none`。

构建时仍可通过 `FabOAuthAuthorizeUrl` 和 `FabOAuthTokenUrl` 分别覆盖源码中的授权端点和令牌端点。非空构建属性作为程序集元数据写入，并优先于对应源码值。

```powershell
msbuild .\DreamUnrealManager\DreamUnrealManager.csproj -restore -t:Build `
  "-p:Configuration=Debug;Platform=x64;RuntimeIdentifier=win-x64" `
  "-p:FabOAuthAuthorizeUrl=$authorizeEndpoint" "-p:FabOAuthTokenUrl=$tokenEndpoint"
```

`FabOAuth.CreateForBuild()` 在必填配置缺失或无效时返回空。OAuth 辅助代码目前尚未由 Fab 页调用。Fab 页仍通过系统浏览器打开官方资产库。

## 当期限免

WebView2 从 Fab 的促销区域读取商品链接和期限。核对预览并开始后，以同一个 Fab 网页会话打开各商品的官方详情。如果 Fab 显示 **Saved in My Library**，当场核验并跳过已拥有项。看到可领取状态后再看到入库标记的商品计为成功。暂停后可继续核验当前项。关闭应用后重新读取当期名单。

折扣价格由 Fab 商品页展示，最终交易信息由 Epic 官方结算页面展示。匿名测试无法验证登录后的结算结构和最终应付。此版本自动操作仅限商品已明确标为 **Free**、无需选择许可且有 **Add to My Library** 的情形，折扣商品在官方网页手动单件结算。参见 [Epic 的领取、许可与结算说明](https://dev.epicgames.com/documentation/fab/purchasing-and-downloading-assets-in-fab)和 [Fab Tools 的流程说明](https://github.com/basarersek/fab-tools#limited-time-free)。

## 本机检查

在 Visual Studio Developer PowerShell 中构建并发布自包含 Debug x64 版本。发布目录中运行 `DreamUnrealManager.exe`。

```powershell
msbuild .\DreamUnrealManager\DreamUnrealManager.csproj -restore -t:Publish `
  "-p:Configuration=Debug;Platform=x64;RuntimeIdentifier=win-x64;SelfContained=true;WindowsAppSDKSelfContained=true"
```

在宽窗和窄窗确认下载页、官方网页入口和目录底栏。用现有目录核对 **打开文件夹**，在未配置或路径已失效时核对按钮禁用。限免解析可以运行筛选为 `FabPromotionTests` 的 .NET 测试。DOM 测试使用合成页面，需要 Node.js 22 或更新版本和 Microsoft Edge。

```powershell
dotnet test .\DreamUnrealManager.Tests\DreamUnrealManager.Tests.csproj -p:Platform=x64 -r win-x64 --filter "FullyQualifiedName~FabPromotionTests"
node --test .\DreamUnrealManager.Tests\FabPromotionDom.test.mjs
```
