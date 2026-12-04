using System.Text.Json;
using Microsoft.Web.WebView2.Core;
using Windows.Foundation;

namespace DreamUnrealManager.Services;

// The visible Fab page and the hidden helper views share one WebView2 environment and profile, and with it the Epic
// and Fab sign-in cookies. Hidden views live with the app, so their work does not depend on which page is open.
internal static class FabWebSession
{
    internal const string FabHome = "https://www.fab.com/";
    private static readonly SemaphoreSlim AuthGate = new(1, 1);
    private static Task<CoreWebView2Environment>? _environment;
    private static CoreWebView2Controller? _auth;

    // Epic's own login page; after a successful login it returns to the redirect document that carries the code.
    internal static Uri LoginUri =>
        new("https://www.epicgames.com/id/login?redirectUrl=" + Uri.EscapeDataString(FabOAuthClient.CreateLoginRequest().LoginUri.AbsoluteUri));

    internal static Task<CoreWebView2Environment> EnvironmentAsync()
    {
        if (_environment is not { IsFaulted: false, IsCanceled: false })
            _environment = CoreWebView2Environment.CreateAsync().AsTask();
        return _environment;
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
        if (json.RootElement.TryGetProperty("exceptionDetails", out _))
            throw new FabFailure("Fab 网页里的请求没有完成，请检查网络后重试。");
        return json.RootElement.TryGetProperty("result", out var result) && result.TryGetProperty("value", out var value)
            ? value.Clone() : default;
    }

    private const string SignInScript = """
        (async () => {
            const me = await fetch('/i/users/me', { headers: { accept: 'application/json' } });
            if (me.ok && (await me.json()).isAnonymous === false) return 'signed-in';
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

    internal static async Task<CoreWebView2Controller> CreateHiddenAsync()
    {
        var environment = await EnvironmentAsync();
        var window = WinRT.Interop.WindowNative.GetWindowHandle(App.MainWindow);
        var controller = await environment.CreateCoreWebView2ControllerAsync(CoreWebView2ControllerWindowReference.CreateFromWindowHandle((ulong)window));
        controller.IsVisible = false;
        // A desktop-sized viewport keeps Fab on its normal layout even though nobody sees this view.
        controller.Bounds = new Rect(0, 0, 1280, 900);
        controller.CoreWebView2.Settings.AreDefaultScriptDialogsEnabled = false;
        return controller;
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
