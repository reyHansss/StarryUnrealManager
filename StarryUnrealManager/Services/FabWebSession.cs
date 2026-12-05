using System.Text.Json;
using StarryUnrealManager.Helpers;
using Microsoft.Web.WebView2.Core;
using Windows.Foundation;

namespace StarryUnrealManager.Services;

// The visible Fab page and the hidden helper views share one WebView2 environment and profile, and with it the Epic
// and Fab sign-in cookies. Hidden views live with the app, so their work does not depend on which page is open.
internal static class FabWebSession
{
    internal const string FabHome = "https://www.fab.com/";
    private static readonly SemaphoreSlim AuthGate = new(1, 1);
    private static readonly SemaphoreSlim FabGate = new(1, 1);
    private static Task<CoreWebView2Environment>? _environment;
    private static CoreWebView2Controller? _auth;
    private static CoreWebView2Controller? _fab;

    // Epic's own login page; after a successful login it returns to the redirect document that carries the code.
    internal static Uri LoginUri =>
        new("https://www.epicgames.com/id/login?redirectUrl=" + Uri.EscapeDataString(FabOAuthClient.CreateLoginRequest().LoginUri.AbsoluteUri));

    private static string UserDataFolder => Path.Combine(ConfigBackupService.ConfigDirectory, "WebView2");

    internal static Task<CoreWebView2Environment> EnvironmentAsync()
    {
        if (_environment is not { IsFaulted: false, IsCanceled: false })
            _environment = CreateEnvironmentAsync();
        return _environment;
    }

    private static async Task<CoreWebView2Environment> CreateEnvironmentAsync()
    {
        var folder = Directory.CreateDirectory(UserDataFolder);
        return await CoreWebView2Environment.CreateWithOptionsAsync(null, folder.FullName, null);
    }

    internal static FabFailure InitializationFailure(Exception ex)
    {
        AppLogService.Error($"初始化 Fab WebView2 失败，EXE={Environment.ProcessPath}，用户数据目录={UserDataFolder}，HRESULT=0x{ex.HResult:X8}", ex, "Fab");
        return new FabFailure((ex.HResult switch
        {
            unchecked((int)0x80070005) => "Fab_WebDataAccessDenied", // E_ACCESSDENIED
            unchecked((int)0x80070002) or unchecked((int)0x8007064E) => "Fab_WebRuntimeMissing", // ERROR_FILE_NOT_FOUND / ERROR_PRODUCT_UNINSTALLED
            _ => "Fab_WebInitializationFailed"
        }).GetLocalized());
    }

    // Returns the authorization code Epic gives this profile, or null when the profile is not signed in to Epic.
    internal static async Task<string?> ReadAuthorizationCodeAsync(CancellationToken token)
    {
        await AuthGate.WaitAsync(token);
        try
        {
            var web = (_auth ??= await CreateHiddenAsync()).CoreWebView2;
            if (!await NavigateAsync(web, FabOAuthClient.CreateLoginRequest().LoginUri, TimeSpan.FromSeconds(30), token))
                throw new FabFailure("无法连接 Epic 登录服务，请检查网络。");
            return await ReadCodeAsync(web);
        }
        finally
        {
            AuthGate.Release();
        }
    }

    internal static async Task<string?> ReadCodeAsync(CoreWebView2 web)
    {
        if (!Uri.TryCreate(web.Source, UriKind.Absolute, out var source) || !FabOAuthClient.IsRedirectDocument(source))
            return null;
        var text = JsonSerializer.Deserialize<string>(await web.ExecuteScriptAsync(
            "(() => { const text = document.body?.textContent || ''; return text.length <= 16384 ? text : ''; })()"));
        if (string.IsNullOrEmpty(text))
            return null;
        try
        {
            using var json = JsonDocument.Parse(text);
            return FabOAuthClient.ParseAuthorizationCode(json.RootElement);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    // Runs a script in the page and waits for its promise; ExecuteScriptAsync would return before fetch() finishes.
    internal static async Task<JsonElement> EvaluateAsync(CoreWebView2 web, string expression)
    {
        var reply = await web.CallDevToolsProtocolMethodAsync("Runtime.evaluate",
            JsonSerializer.Serialize(new { expression, awaitPromise = true, returnByValue = true }));
        using var json = JsonDocument.Parse(reply);
        if (json.RootElement.TryGetProperty("exceptionDetails", out var details))
        {
            // fetch() failing inside the page reads like "TypeError: Failed to fetch": the page lost its connection.
            var text = details.TryGetProperty("exception", out var exception) && exception.TryGetProperty("description", out var description)
                && description.ValueKind == JsonValueKind.String ? description.GetString()!
                : details.TryGetProperty("text", out var summary) && summary.ValueKind == JsonValueKind.String ? summary.GetString()! : "";
            text = text.Split('\n')[0].Trim();
            if (text.Length > 160)
                text = text[..160];
            AppLogService.Warn($"Fab 网页脚本出错：{text}（{web.Source}）", "Fab");
            throw new FabFailure(text.Contains("Failed to fetch", StringComparison.Ordinal)
                ? "Fab 网页里的请求没有连上 fab.com（Failed to fetch）。"
                : $"Fab 网页里的脚本出错：{text}");
        }
        return json.RootElement.TryGetProperty("result", out var result) && result.TryGetProperty("value", out var value)
            ? value.Clone() : default;
    }

    private const string SignInScript = """
        (async () => {
            try {
                const me = await fetch('/i/users/me', { headers: { accept: 'application/json' } });
                if (me.ok && (await me.json()).isAnonymous !== true) return 'signed-in';
            } catch { }
            const form = document.querySelector('form[action="/social/login/epic/"]');
            if (!form) return 'unavailable';
            const field = form.querySelector('input[name="csrfmiddlewaretoken"]');
            const token = document.cookie.split('; ').find(item => item.startsWith('fab_csrftoken='))?.slice(14);
            if (field && !field.value && token) field.value = decodeURIComponent(token);
            form.submit();
            return 'submitted';
        })()
        """;

    // Fab keeps its own session next to Epic's. Once Epic is signed in, Fab's sign-in form goes through without asking
    // anything, so the web view and the one-click claim see the same account.
    internal static async Task<string> SignInToFabAsync(CoreWebView2 web)
    {
        if (!Uri.TryCreate(web.Source, UriKind.Absolute, out var source) || source.Host != "www.fab.com")
            return "unavailable";
        var value = await EvaluateAsync(web, SignInScript);
        return value.ValueKind == JsonValueKind.String ? value.GetString()! : "unavailable";
    }

    // After Epic's own login page, a visible Fab sign-in has to land back on Fab; on Epic's login page it needs the user.
    internal static async Task<bool> SignInToFabAndWaitAsync(CoreWebView2 web, CancellationToken token)
    {
        var landed = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        void Completed(CoreWebView2 sender, CoreWebView2NavigationCompletedEventArgs args)
        {
            if (!Uri.TryCreate(sender.Source, UriKind.Absolute, out var source))
                return;
            if (source.Host == "www.fab.com" && !source.AbsolutePath.StartsWith("/social/", StringComparison.Ordinal))
                landed.TrySetResult(true);
            else if (source.Host == "www.epicgames.com" && source.AbsolutePath.StartsWith("/id/login", StringComparison.Ordinal))
                landed.TrySetResult(false);
        }
        // The sign-in form lives in Fab's header; the home page always has one.
        if (await web.ExecuteScriptAsync("!!document.querySelector('form[action=\"/social/login/epic/\"]')") != "true"
            && !await NavigateAsync(web, new Uri(FabHome), TimeSpan.FromSeconds(45), token))
            return false;
        web.NavigationCompleted += Completed;
        try
        {
            return await SignInToFabAsync(web) switch
            {
                "signed-in" => true,
                "submitted" => await landed.Task.WaitAsync(TimeSpan.FromSeconds(30), token),
                _ => false
            };
        }
        catch (TimeoutException)
        {
            return false;
        }
        finally
        {
            web.NavigationCompleted -= Completed;
        }
    }

    // The one-click claim works in its own hidden fab.com page, one run at a time.
    internal static async Task<FabWebPage> OpenFabPageAsync(Uri address, CancellationToken token)
    {
        await FabGate.WaitAsync(token);
        try
        {
            var page = new FabWebPage((_fab ??= await CreateHiddenAsync()).CoreWebView2, FabGate);
            if (!await page.NavigateAsync(address, token))
                throw new FabFailure("无法打开 Fab 网页，请检查网络后重试。");
            return page;
        }
        catch
        {
            FabGate.Release();
            throw;
        }
    }

    // The current limited-time free list, read with the promotion region parser once Fab's page has rendered it.
    internal static async Task<FabPromotion?> ReadPromotionAsync(CoreWebView2 web, CancellationToken token)
    {
        for (var attempt = 0; attempt < 6; attempt++)
        {
            if (FabPromotion.Parse(await web.ExecuteScriptAsync(FabPromotion.Script(FabPromotion.Path)), DateTimeOffset.UtcNow) is { } promotion)
                return promotion;
            await Task.Delay(500, token);
        }
        return null;
    }

    // Signing out of the download account also signs the shared profile out of Epic and Fab; otherwise the next visit
    // would connect again straight away.
    internal static async Task SignOutAsync()
    {
        await AuthGate.WaitAsync();
        try
        {
            var web = (_auth ??= await CreateHiddenAsync()).CoreWebView2;
            await web.Profile.ClearBrowsingDataAsync(CoreWebView2BrowsingDataKinds.Cookies | CoreWebView2BrowsingDataKinds.AllDomStorage);
        }
        finally
        {
            AuthGate.Release();
        }
    }

    internal static async Task<CoreWebView2Controller> CreateHiddenAsync(Microsoft.UI.Xaml.Window? host = null)
    {
        try
        {
            var environment = await EnvironmentAsync();
            var window = WinRT.Interop.WindowNative.GetWindowHandle(host ?? App.MainWindow);
            var controller = await environment.CreateCoreWebView2ControllerAsync(CoreWebView2ControllerWindowReference.CreateFromWindowHandle((ulong)window));
            controller.IsVisible = false;
            // A desktop-sized viewport keeps Fab on its normal layout even though nobody sees this view.
            controller.Bounds = new Rect(0, 0, 1280, 900);
            controller.CoreWebView2.Settings.AreDefaultScriptDialogsEnabled = false;
            return controller;
        }
        catch (Exception ex)
        {
            throw InitializationFailure(ex);
        }
    }

    internal static async Task<bool> NavigateAsync(CoreWebView2 web, Uri uri, TimeSpan timeout, CancellationToken token)
    {
        var completed = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        ulong? navigation = null;
        void Starting(CoreWebView2 sender, CoreWebView2NavigationStartingEventArgs args) => navigation ??= args.NavigationId;
        void Completed(CoreWebView2 sender, CoreWebView2NavigationCompletedEventArgs args)
        {
            if (args.NavigationId == navigation)
                completed.TrySetResult(args.IsSuccess);
        }
        web.NavigationStarting += Starting;
        web.NavigationCompleted += Completed;
        try
        {
            web.Navigate(uri.AbsoluteUri);
            return await completed.Task.WaitAsync(timeout, token);
        }
        catch (TimeoutException)
        {
            web.Stop();
            return false;
        }
        finally
        {
            web.NavigationStarting -= Starting;
            web.NavigationCompleted -= Completed;
        }
    }
}

// A hidden www.fab.com page that sends the claim's requests with fetch() inside the page.
internal sealed class FabWebPage(CoreWebView2 web, SemaphoreSlim gate) : IFabWebApi, IDisposable
{
    private const int MaxBody = 4 * 1024 * 1024;
    private const string FetchScript = """
        (async (method, path, form, csrf) => {
            if (location.origin !== 'https://www.fab.com') return { status: 0 };
            const headers = { accept: 'application/json, text/plain, */*' };
            if (csrf) {
                const token = document.cookie.split('; ').find(item => item.startsWith('fab_csrftoken='))?.slice(14) ?? '';
                headers['x-csrftoken'] = decodeURIComponent(token);
                headers['x-requested-with'] = 'XMLHttpRequest';
            }
            const init = { method, headers, credentials: 'include' };
            if (form) {
                init.body = new FormData();
                for (const [key, value] of Object.entries(form)) init.body.set(key, value);
            }
            const response = await fetch(path, init);
            const body = response.status === 204 ? '' : await response.text();
            return { status: response.status, retryAfter: response.headers.get('Retry-After'), body: body.length > 4194304 ? null : body };
        })
        """;
    private int _disposed;

    internal CoreWebView2 Web => web;

    internal Task<bool> NavigateAsync(Uri address, CancellationToken token) =>
        FabWebSession.NavigateAsync(web, address, TimeSpan.FromSeconds(45), token);

    public async Task<FabWebResponse> SendAsync(string method, string path, IReadOnlyDictionary<string, string>? form, bool csrf,
        CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var call = $"{FetchScript.Trim()}({JsonSerializer.Serialize(method)}, {JsonSerializer.Serialize(path)}, " +
            $"{JsonSerializer.Serialize(form)}, {(csrf ? "true" : "false")})";
        JsonElement value;
        try
        {
            value = await FabWebSession.EvaluateAsync(web, call).WaitAsync(TimeSpan.FromSeconds(60), token);
        }
        catch (TimeoutException)
        {
            throw new FabFailure("Fab 网页请求超时，请检查网络后重试。");
        }
        if (value.ValueKind != JsonValueKind.Object || !value.TryGetProperty("status", out var status) || !status.TryGetInt32(out var code) || code == 0)
            throw new FabFailure("Fab 网页已经离开 fab.com，请重试。");
        // The page drops bodies over the limit instead of passing them back.
        if (!value.TryGetProperty("body", out var text) || text.ValueKind != JsonValueKind.String || text.GetString()!.Length > MaxBody)
            throw new FabFailure("Fab 返回的内容过大或无法识别。");
        var body = text.GetString()!;
        TimeSpan? retryAfter = null;
        if (value.TryGetProperty("retryAfter", out var retry) && retry.ValueKind == JsonValueKind.String)
        {
            var header = retry.GetString()!.Trim();
            if (int.TryParse(header, out var seconds) && seconds >= 0)
                retryAfter = TimeSpan.FromSeconds(seconds);
            else if (DateTimeOffset.TryParse(header, System.Globalization.CultureInfo.InvariantCulture,
                         System.Globalization.DateTimeStyles.AssumeUniversal, out var date))
                retryAfter = date > DateTimeOffset.UtcNow ? date - DateTimeOffset.UtcNow : TimeSpan.Zero;
        }
        return new FabWebResponse(code, body, retryAfter);
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 0)
            gate.Release();
    }
}
