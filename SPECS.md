# Fab 资产下载技术规格

Fab 页提供网页入口和基于授权清单的下载。用户先在设置保存下载目录，再在系统浏览器授权并选择账号可下载的资产和 UE 版本。下载开始时固定本次的本地目录。应用逐文件校验并生成 `Fab-<asset-id>-UE-<version>.tar`。本机样例使用合成资产。接入实际资源需要提供获准的 OAuth 公共客户端、授权服务和清单服务。

## 生产配置

1. 在获准的 OAuth 服务注册桌面公开客户端，开启 Authorization Code 和 PKCE S256。注册 `http://127.0.0.1/fab/oauth/callback`，允许应用按 RFC 8252 在每次登录时使用操作系统分配的任意端口。回调路径和主机固定。
2. 在 [`DreamUnrealManager/Services/FabOAuthOptions.cs`](./DreamUnrealManager/Services/FabOAuthOptions.cs) 填写公开的 `ClientId` 和 `Scope` 常量。多个 scope 用单个空格分隔。公开桌面客户端使用 `token_endpoint_auth_method=none`。机密客户端的 secret 由所属服务持有。
3. 在 Visual Studio Developer PowerShell 中以 `MSBuild.exe` 重新构建。`FabManifestServiceUrl` 是清单 HTTPS 基地址，`FabOAuthAuthorizeUrl` 和 `FabOAuthTokenUrl` 是同一经批准发行者的完整 HTTPS 端点。地址不能带查询、片段或用户信息。构建值写入程序集。

```powershell
msbuild .\DreamUnrealManager\DreamUnrealManager.csproj -restore -t:Build `
  "-p:Configuration=Debug;Platform=x64;RuntimeIdentifier=win-x64" `
  "-p:FabManifestServiceUrl=$manifestBase" "-p:FabOAuthAuthorizeUrl=$authorizeEndpoint" "-p:FabOAuthTokenUrl=$tokenEndpoint"
```

缺少任一配置时，下载页显示接入未完成并禁用请求。用户主动点击登录后，应用生成独立的一次性 state 和 PKCE S256 challenge，打开系统浏览器，仅在本机 IPv4 回环接受注册路径的回调。客户端校验 state，再向固定 token 端点 POST `grant_type=authorization_code`、`client_id`、`code`、`redirect_uri` 和 `code_verifier`。令牌响应为 UTF-8 JSON，包含 `access_token`、`token_type`（`Bearer`）和1–2,592,000 秒的整数 `expires_in`，可带 `scope`。返回的 scope 须包含请求值。访问令牌仅保存在进程会话中。退出登录清除应用会话并取消任务。

## 清单服务 v1

服务应验证令牌的签发者、此清单服务的受众、有效期和 scope，并在每个请求上检查账号的资源及版本权限。接口返回 HTTP 200 和 UTF-8 `application/json`。对象成员区分大小写，字段固定且不能重复。客户端发送 `Authorization: Bearer <access_token>` 的请求仅限以下固定清单源的 GET，文件 GET 匿名，所有 HTTP 接口拒绝重定向。

```http
GET /v1/assets
Authorization: Bearer <access_token>
```

```json
{"assets":[{"id":"sample-asset","name":"合成资产"}]}
```

```http
GET /v1/assets/sample-asset/versions
Authorization: Bearer <access_token>
```

```json
{"assetId":"sample-asset","versions":["5.4","5.5"]}
```

```http
GET /v1/assets/sample-asset/versions/5.5/manifest
Authorization: Bearer <access_token>
```

```json
{"assetId":"sample-asset","version":"5.5","files":[{"path":"Content/Sample.txt","url":"https://files.example.invalid/assets/sample?signature=example","length":3,"sha256":"ba7816bf8f01cfea414140de5dae2223b00361a396177a9cb410ff61f20015ad"}]}
```

示例文件内容为三个 UTF-8 字节 `abc`。文件 URL 必须是 HTTPS，允许签名查询，拒绝用户信息和片段。服务提供完整的未压缩 HTTP 200 文件响应。`length` 是字节数，`sha256` 是 64 位十六进制摘要。资产 ID 为 1–64 个 ASCII 字母、数字、下划线或连字符，首字符是字母或数字。版本格式为 `主版本.次版本[.补丁]`，各部分最多两位数字。资产库和版本列表可为空。401 表示会话失效，403 表示无权限，404 表示资源或版本不可用。错误响应不回显服务正文。

清单最多 1 MiB、1,024 项资产、128 个版本、1,024 个文件。单个文件最多 20 GiB，合计最多 100 GiB。响应头最多 32 KiB，连接超时 15 秒，JSON 请求及文件等待各限 30 秒，单文件传输最长 30 分钟，完整下载限 2 小时。

## 保存行为

服务文件路径用 `/` 分隔，最多 512 个字符和 16 段。客户端拒绝绝对路径、空段、Windows 保留名、非法字符、尾随点或空格、重名及大小写冲突。所选本地目录及其上级须为普通目录，重解析点会被拒绝。下载和 TAR 都在目标目录下新建暂存。每个文件写入独占暂存句柄，核对长度及 SHA-256 后添加为 TAR 普通文件，保持目录层级。所有文件验证完成后，按不替换已有文件的方式原子重命名 TAR。取消或失败通过本次创建的句柄清理暂存，保留目标目录内的已有文件。

## 当期限免

WebView2 从 Fab 的促销区域读取商品链接和期限。核对预览并开始后，以同一个 Fab 网页会话打开各商品的官方详情。如果 Fab 显示 **Saved in My Library**，当场核验并跳过已拥有项。看到可领取状态后再看到入库标记的商品计为成功。暂停后可继续核验当前项。关闭应用后重新读取当期名单。

折扣价格由 Fab 商品页展示，最终交易信息由 Epic 官方结算页面展示。匿名测试无法验证登录后的结算结构和最终应付。此版本自动操作仅限商品已明确标为 **Free**、无需选择许可且有 **Add to My Library** 的情形，折扣商品在官方网页手动单件结算。参见 [Epic 的领取、许可与结算说明](https://dev.epicgames.com/documentation/fab/purchasing-and-downloading-assets-in-fab)和 [Fab Tools 的流程说明](https://github.com/basarersek/fab-tools#limited-time-free)。

## 本机复现

本机样例服务需要 .NET 8 ASP.NET Core Runtime。已交付样例中，运行同目录下的 `fixture\FabManifestFixture.exe`，然后打开 `DreamUnrealManager.exe`。在 **设置 → Fab 下载目录** 选择本次验证用的目录，再到 **Fab → 下载 → 浏览器登录** 点允许。选择 **合成资产 · Download sample → 5.5** 并下载 TAR。输出包含 `Content/Sample.txt` 和 `Content/Empty.txt`。用 `tar -tf <路径>` 查看归档。样例 OAuth Client ID 为 `dream-fab-sample`，scope 为 `assets:read`，构建时已设置。

样例服务仅监听回环的 5716 端口。样例版本内嵌此服务的公开测试证书，Windows 信任库保持原样。实际浏览器若提示证书未受信任，只为这次 `https://localhost:5716` 的本地样例在浏览器确认。该页面无需任何个人账号信息。

如需隔离样例验证，从 PowerShell 启动样例应用前可设置以下进程环境变量。连续两次启动使用同一路径即可验证重启后的持久性。仅内嵌本机样例证书的构建识别应用数据变量。

```powershell
$qa = Join-Path $env:TEMP ("DreamFabQA-" + [guid]::NewGuid())
$env:DREAMUNREALMANAGER_FIXTURE_PROFILE = Join-Path $qa "appdata"
$env:WEBVIEW2_USER_DATA_FOLDER = Join-Path $qa "webview"
Start-Process .\DreamUnrealManager.exe
```

下载回归测试使用实际的本机 HTTPS 服务，专用证书和服务端口即时生成。限免状态和 DOM 测试使用合成数据。DOM 测试需要 Node.js 22 或更新版本和 Microsoft Edge。

```powershell
dotnet test .\DreamUnrealManager.Tests\DreamUnrealManager.Tests.csproj -p:Platform=x64 -r win-x64 --filter "FullyQualifiedName~FabDownloadTests|FullyQualifiedName~FabPromotionTests"
node --test .\DreamUnrealManager.Tests\FabPromotionDom.test.mjs
```

重新制作样例 Debug x64 包时，在 **Visual Studio Developer PowerShell** 中运行以下命令。输出目录应是新目录。保留证书配对文件，服务和客户端使用同一份样例证书。

```powershell
$out = Join-Path $env:TEMP "FabFixture-$(Get-Date -Format yyyyMMdd-HHmmss)"
dotnet publish .\tools\FabManifestFixture\FabManifestFixture.csproj -c Debug -r win-x64 --self-contained false -o "$out/fixture"
& "$out/fixture/FabManifestFixture.exe" --prepare
msbuild .\DreamUnrealManager\DreamUnrealManager.csproj -restore -t:Publish `
  "-p:Configuration=Debug;Platform=x64;RuntimeIdentifier=win-x64" "-p:PublishDir=$out/" `
  "-p:FabFixtureCertificate=$out/fixture/localhost.cer" `
  "-p:FabManifestServiceUrl=https://localhost:5716/" `
  "-p:FabOAuthAuthorizeUrl=https://localhost:5716/oauth/authorize" `
  "-p:FabOAuthTokenUrl=https://localhost:5716/oauth/token"
```

### 本机验证记录

- 在隔离的 WinUI 应用配置中，验证了缺省目录入口、保存后返回 Fab、取消选择保留原值、重启后恢复。通过本机 HTTPS 样例授权并实际将 TAR 写到所选目录，归档内含 `Content/Sample.txt` 与 `Content/Empty.txt`。
- 2026-12-02（北京时间），应用内的匿名 WebView2 读到 3 件当期限免，显示 2026-12-15 09:59 ET 截止。开始、继续及跳过均停在对应商品的官方登录交接，成功数为 0。合成网页测试覆盖促销区限定、已拥有、用户确认及零元、付费、价格不明等结算保护。
- 真实账号的许可、官方结算与回库链路需由用户在自己的会话中核对。

## 风险提示

> Use at your own risk.
>
> 只下载你有权访问的内容。账号、数据、许可证、平台条款和本地文件风险由使用者自行判断和承担。

OAuth 参考 [RFC 8252](https://www.rfc-editor.org/rfc/rfc8252.html) 和 [RFC 7636](https://www.rfc-editor.org/rfc/rfc7636.html)。操作顺序参考 [Fab Content Downloader 的 README](https://github.com/SilenceNoob/fab-chrome-extension)。
