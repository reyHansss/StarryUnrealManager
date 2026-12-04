using System.Text.Json;
using Microsoft.Web.WebView2.Core;

namespace DreamUnrealManager.Services;

// Fab's own checkout for an offer a promotion takes to zero, run in a hidden page of its own, one order at a time. The
// order is placed with Fab's "buy now" link for that single offer, so nothing in the cart is touched; FabCheckout.js
// stops the submission unless Epic previews exactly that offer at a zero total, paid with nothing.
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
    private static CoreWebView2Controller? _view;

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
            var web = (_view ??= await FabWebSession.CreateHiddenAsync()).CoreWebView2;
            var expected = JsonSerializer.Serialize(new { offerId = order.OfferId, @namespace = store.Namespace });
            var guard = await web.AddScriptToExecuteOnDocumentCreatedAsync($"{Script.Value}({expected});");
            try
            {
                AppLogService.Info($"开始 0 元结算：{order.Title}（{order.Uid}）", "Fab");
                if (!await FabWebSession.NavigateAsync(web, address, TimeSpan.FromSeconds(45), token))
                    return Logged(order, new FabCheckoutResult(false, "结算页没有打开"));
                if (!Uri.TryCreate(web.Source, UriKind.Absolute, out var source) || source.GetLeftPart(UriPartial.Path) != PageUrl)
                    return Logged(order, new FabCheckoutResult(false, "结算页跳到了别的页面，可能需要重新登录 Fab"));
                return Logged(order, await DriveAsync(web, token));
            }
            finally
            {
                web.RemoveScriptToExecuteOnDocumentCreated(guard);
                web.Navigate("about:blank");
            }
        }
        finally
        {
            Gate.Release();
        }
    }

    // Polls the page script until the order is placed or stopped. After the button is pressed nothing is decided here
    // any more: the run reads Fab's library state to see whether the listing arrived.
    private static async Task<FabCheckoutResult> DriveAsync(CoreWebView2 web, CancellationToken token)
    {
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(120);
        var submitted = false;
        while (DateTime.UtcNow < deadline)
        {
            await Task.Delay(500, token);
            var reply = await web.ExecuteScriptAsync("window.__starrryCheckout ? window.__starrryCheckout.step() : null");
            using var json = JsonDocument.Parse(reply);
            var root = json.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                // The page left the checkout document; after a submission that is how a finished order can look.
                return submitted ? new FabCheckoutResult(true, "结算页已离开") : new FabCheckoutResult(false, "结算页没有加载完成");
            var status = Text(root, "status");
            submitted = root.TryGetProperty("submitted", out var sent) && sent.ValueKind == JsonValueKind.True;
            if (status == "unsafe")
                return new FabCheckoutResult(false, Text(root, "reason"));
            if (status == "done")
                return new FabCheckoutResult(true, $"Epic 回复 {Text(root, "confirm")}");
        }
        return submitted ? new FabCheckoutResult(true, "提交后 120 秒没有收到回复")
            : new FabCheckoutResult(false, "结算页 120 秒内没有完成，可能需要在网页操作");
    }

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
