# Fab 使用说明

## 下载目录

在 **设置 → Fab 下载目录** 选择本机文件夹。**Fab → 下载** 底栏显示该路径，目录存在时可直接打开。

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
dotnet test .\DreamUnrealManager.Tests\DreamUnrealManager.Tests.csproj -p:Platform=x64 -r win-x64 --filter "FullyQualifiedName~FabPromotionTests"
node --test .\DreamUnrealManager.Tests\FabPromotionDom.test.mjs
```
