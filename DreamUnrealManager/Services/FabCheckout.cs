using System.Text.Json;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.Web.WebView2.Core;
using Windows.Foundation;

namespace DreamUnrealManager.Services;

// Fab's own checkout for an offer a promotion takes to zero, run in a hidden page of its own, one order at a time. The
// order is placed with Fab's "buy now" link for that single offer; FabCheckout.js verifies the order and free checkout page.
internal sealed class FabCheckoutPage(CoreWebView2 fabPage) : IFabCheckout
{
    private const string PageUrl = "https://www.fab.com/payment/web/purchase";
    private static readonly SemaphoreSlim Gate = new(1, 1);
    private static readonly Lazy<string> Script = new(() =>
    {
        using var script = typeof(FabCheckoutPage).Assembly.GetManifestResourceStream("FabCheckout.js")!;
        using var reader = new StreamReader(script);
        return reader.ReadToEnd().TrimEnd();
    });

    public async Task<FabCheckoutResult> CheckoutAsync(FabCheckoutOrder order, CancellationToken token)
    {
        if (order.OfferId.Length != 32 || !order.OfferId.All(Uri.IsHexDigit))
            return new FabCheckoutResult(false, "许可的报价编号格式不对");
        if (await ReadStoreAsync() is not { } store)
            return new FabCheckoutResult(false, "没有读到 Fab 结算用的商店信息");
        var address = new Uri($"{PageUrl}?highlightColor=26bbff&lang=en&merchantGroup={store.MerchantGroup}" +
            $"&offers=1-{store.Namespace}-{order.OfferId}--&salesChannel=Windows-Store-FabWeb&showNavigation=true");
        await Gate.WaitAsync(token);
        try
        {
            var window = new Window { Title = "Fab · 请完成 Epic 安全检查，随后自动继续" };
            CoreWebView2Controller? controller = null;
            try
            {
                controller = await FabWebSession.CreateHiddenAsync(window);
                var web = controller.CoreWebView2;
                var expected = JsonSerializer.Serialize(new { offerId = order.OfferId, @namespace = store.Namespace, title = order.Title });
                await web.AddScriptToExecuteOnDocumentCreatedAsync($"{Script.Value}({expected});");
                AppLogService.Info($"开始 0 元结算：{order.Title}（{order.Uid}）", "Fab");
                if (!await FabWebSession.NavigateAsync(web, address, TimeSpan.FromSeconds(45), token))
                    return Logged(order, new FabCheckoutResult(false, "结算页没有打开"));
                if (!IsCheckoutPage(web.Source))
                    return Logged(order, new FabCheckoutResult(false, "结算页跳到了别的页面，可能需要重新登录 Fab"));
                return Logged(order, await DriveAsync(window, controller, token));
            }
            finally
            {
                controller?.Close();
                window.Close();
            }
        }
        finally
        {
            Gate.Release();
        }
    }

    private static async Task<FabCheckoutResult> DriveAsync(Window window, CoreWebView2Controller controller, CancellationToken token)
    {
        var deadline = DateTime.UtcNow.AddSeconds(120);
        var submitted = false;
        var challengeShown = false;
        var closed = false;
        var loggedRequests = new HashSet<string>(StringComparer.Ordinal);
        var web = controller.CoreWebView2;
        var appWindow = window.AppWindow;
        void FitWebView()
        {
            var size = appWindow.ClientSize;
            controller.Bounds = new Rect(0, 0, size.Width, size.Height);
        }
        void WindowChanged(AppWindow sender, AppWindowChangedEventArgs args)
        {
            if (args.DidSizeChange)
                FitWebView();
            if (args.DidPositionChange)
                controller.NotifyParentWindowPositionChanged();
        }
        void WindowClosing(AppWindow sender, AppWindowClosingEventArgs args)
        {
            args.Cancel = true;
            closed = true;
            sender.Hide();
            web.Navigate("about:blank");
        }

        appWindow.Changed += WindowChanged;
        appWindow.Closing += WindowClosing;
        try
        {
            while (DateTime.UtcNow < deadline && !closed)
            {
                await Task.Delay(500, token);
                if (closed)
                    break;
                var reply = await web.ExecuteScriptAsync("window.__starrryCheckout ? window.__starrryCheckout.step() : null");
                using var json = JsonDocument.Parse(reply);
                var root = json.RootElement;
                if (root.ValueKind != JsonValueKind.Object)
                {
                    if (submitted)
                        return new FabCheckoutResult(true, "结算页已离开");
                    if (challengeShown && IsCheckoutPage(web.Source))
                        continue;
                    return new FabCheckoutResult(false, "结算页没有加载完成");
                }
                if (root.TryGetProperty("requests", out var requests) && requests.ValueKind == JsonValueKind.Array)
                    foreach (var request in requests.EnumerateArray())
                        if (request.ValueKind == JsonValueKind.String && loggedRequests.Add(request.GetString()!))
                            AppLogService.Info($"结算页附加请求：{request.GetString()}", "Fab");
                var status = Text(root, "status");
                submitted |= root.TryGetProperty("submitted", out var sent) && sent.ValueKind == JsonValueKind.True;
                if (status == "unsafe")
                    return new FabCheckoutResult(submitted, Text(root, "reason"));
                if (status == "done")
                    return new FabCheckoutResult(true, $"Epic 回复 {Text(root, "confirm")}");
                if (!challengeShown && root.TryGetProperty("challenge", out var challenge) && challenge.ValueKind == JsonValueKind.True)
                {
                    challengeShown = true;
                    deadline = DateTime.UtcNow.AddMinutes(5);
                    appWindow.ResizeClient(new Windows.Graphics.SizeInt32(960, 720));
                    FitWebView();
                    controller.IsVisible = true;
                    window.Activate();
                    controller.MoveFocus(CoreWebView2MoveFocusReason.Programmatic);
                    AppLogService.Info("等待用户在 Fab 结算窗口完成 Epic 安全检查", "Fab");
                }
            }
            if (closed)
                return new FabCheckoutResult(submitted, "已关闭 Epic 安全检查窗口");
            if (submitted)
                return new FabCheckoutResult(true, "提交后没有收到结算结果");
            return new FabCheckoutResult(false, challengeShown ? "Epic 安全检查后的结算未在 5 分钟内完成，请在网页处理"
                : "结算页 120 秒内没有完成，可能需要在网页操作");
        }
        finally
        {
            appWindow.Closing -= WindowClosing;
            appWindow.Changed -= WindowChanged;
        }
    }

    private static bool IsCheckoutPage(string uri) =>
        Uri.TryCreate(uri, UriKind.Absolute, out var source) && source.GetLeftPart(UriPartial.Path) == PageUrl;

    // The store namespace and merchant group come from the configuration every Fab page carries.
    private async Task<(string Namespace, string MerchantGroup)?> ReadStoreAsync()
    {
        var reply = await fabPage.ExecuteScriptAsync(
            "(() => { try { const c = JSON.parse(document.getElementById('js-json-data-sketchfab-runtime')?.textContent ?? 'null');" +
            " return c ? [c.epicFabLiveNamespace, c.epicFabMerchantGroup] : null; } catch { return null; } })()");
        using var json = JsonDocument.Parse(reply);
        if (json.RootElement.ValueKind != JsonValueKind.Array || json.RootElement.GetArrayLength() != 2)
            return null;
        var ns = json.RootElement[0].ValueKind == JsonValueKind.String ? json.RootElement[0].GetString()! : "";
        var group = json.RootElement[1].ValueKind == JsonValueKind.String ? json.RootElement[1].GetString()! : "";
        return ns.Length == 32 && ns.All(Uri.IsHexDigit) && group == "UE_MKT" ? (ns, group) : null;
    }

    private static FabCheckoutResult Logged(FabCheckoutOrder order, FabCheckoutResult result)
    {
        AppLogService.Info($"0 元结算{(result.Submitted ? "已提交" : "没有提交")}：{order.Title}（{order.Uid}），{result.Detail}", "Fab");
        return result;
    }

    private static string Text(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() ?? "" : "";
}
