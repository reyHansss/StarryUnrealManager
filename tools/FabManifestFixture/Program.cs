using System.Collections.Concurrent;
using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;

namespace FabManifestFixture;

public static class Program
{
    public static async Task Main(string[] args)
    {
        var pfx = Path.Combine(AppContext.BaseDirectory, "localhost.pfx");
        var cer = Path.Combine(AppContext.BaseDirectory, "localhost.cer");
        if (args is ["--prepare"])
        {
            if (!File.Exists(pfx))
            {
                using var generated = FixtureServer.CreateCertificate();
                using var file = new FileStream(pfx, FileMode.CreateNew);
                file.Write(generated.Export(X509ContentType.Pfx));
            }
            using var prepared = new X509Certificate2(pfx, "", X509KeyStorageFlags.UserKeySet | X509KeyStorageFlags.Exportable);
            File.WriteAllBytes(cer, prepared.Export(X509ContentType.Cert));
            Console.WriteLine($"Fixture certificate SHA-256 {prepared.GetCertHashString(HashAlgorithmName.SHA256)}");
            return;
        }
        if (!File.Exists(pfx))
        {
            Console.Error.WriteLine("Run FabManifestFixture --prepare to create the local test certificate first.");
            Environment.ExitCode = 1;
            return;
        }
        using var certificate = new X509Certificate2(pfx, "", X509KeyStorageFlags.UserKeySet | X509KeyStorageFlags.Exportable);
        await using var fixture = await FixtureServer.StartAsync(certificate, 5716);
        Console.WriteLine($"Local HTTPS fixture listening at {fixture.BaseUri}");
        await fixture.App.WaitForShutdownAsync();
    }
}

public sealed class FixtureServer : IAsyncDisposable
{
    public const string ClientId = "dream-fab-sample";
    public const string Scope = "assets:read";
    public const string Sample = "sample-asset";
    public WebApplication App { get; }
    public Uri BaseUri { get; private set; } = null!;
    private string FileOrigin => $"https://127.0.0.1:{BaseUri.Port}";
    public TaskCompletionSource SlowTransfer { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public int TokenRequests => _tokenRequests;
    public int FileRequests => _fileRequests;
    public int LeakedHeaders => _leakedHeaders;
    public int RedirectFollows => _redirectFollows;
    private int _tokenRequests, _fileRequests, _leakedHeaders, _redirectFollows;
    private readonly ConcurrentDictionary<string, Grant> _approvals = new();
    private readonly ConcurrentDictionary<string, Grant> _codes = new();
    private readonly ConcurrentDictionary<string, DateTimeOffset> _tokens = new();

    private FixtureServer(WebApplication app)
    {
        App = app;
        app.MapGet("/oauth/authorize", Authorize);
        app.MapPost("/oauth/approve", (Delegate)ApproveAsync);
        app.MapPost("/oauth/token", (Delegate)ExchangeAsync);
        app.MapGet("/v1/assets", (HttpContext context) => Authorized(context)
            ? Results.Json(new { assets = new[]
            {
                new { id = Sample, name = "合成资产 · Download sample" },
                new { id = "mesh-sample", name = "合成网格 · Mesh sample" },
                new { id = "texture-sample", name = "合成纹理 · Texture sample" },
                new { id = "material-sample", name = "合成材质 · Material sample" },
                new { id = "level-sample", name = "合成场景 · Level sample" },
                new { id = "slow", name = "合成资产 · Slow download" },
                new { id = "bad-hash", name = "合成资产 · Checksum error" }
            } }) : Unauthorized());
        app.MapGet("/v1/assets/{assetId}/versions", (HttpContext context, string assetId) => Authorized(context)
            ? assetId switch
            {
                "denied" => Results.StatusCode(403),
                "redirect" => Results.Redirect(FileOrigin + "/redirect-destination"),
                _ => Results.Json(new { assetId, versions = new[] { "5.4", "5.5" } })
            } : Unauthorized());
        app.MapGet("/v1/assets/{assetId}/versions/{version}/manifest", Manifest);
        app.MapGet("/files/{version}/{name}", SendFileAsync);
        app.MapGet("/redirect-destination", (HttpContext context) =>
        {
            Interlocked.Increment(ref _redirectFollows);
            CancelIfCreds(context);
            return Results.Ok();
        });
    }

    public static X509Certificate2 CreateCertificate()
    {
        using var key = RSA.Create(2048);
        var request = new CertificateRequest("CN=localhost", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        var names = new SubjectAlternativeNameBuilder();
        names.AddDnsName("localhost");
        names.AddIpAddress(IPAddress.Loopback);
        request.CertificateExtensions.Add(names.Build());
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, false, 0, true));
        request.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature | X509KeyUsageFlags.KeyEncipherment
            | X509KeyUsageFlags.KeyCertSign, true));
        using var certificate = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-5), DateTimeOffset.UtcNow.AddDays(365));
        // Windows Schannel needs access to the test key from outside this process.
        return new X509Certificate2(certificate.Export(X509ContentType.Pfx), "", X509KeyStorageFlags.UserKeySet | X509KeyStorageFlags.Exportable);
    }

    public static async Task<FixtureServer> StartAsync(X509Certificate2 certificate, int port = 0)
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(options =>
        {
            options.Listen(IPAddress.Loopback, port, site => site.UseHttps(certificate));
            options.Limits.MaxRequestBodySize = 8192;
            options.Limits.MaxRequestHeadersTotalSize = 16384;
        });
        var app = builder.Build();
        var fixture = new FixtureServer(app);
        try
        {
            await app.StartAsync();
            var address = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single();
            fixture.BaseUri = new UriBuilder(address) { Host = "localhost" }.Uri;
            return fixture;
        }
        catch
        {
            await app.DisposeAsync();
            throw;
        }
    }

    private IResult Authorize(HttpContext context)
    {
        var input = context.Request.Query;
        var redirect = input["redirect_uri"].ToString();
        var state = input["state"].ToString();
        var challenge = input["code_challenge"].ToString();
        if (input["client_id"] != ClientId || input["scope"] != Scope || input["response_type"] != "code"
            || input["code_challenge_method"] != "S256" || input.Any(item => item.Value.Count != 1)
            || state.Length != 43 || challenge.Length != 43
            || !Uri.TryCreate(redirect, UriKind.Absolute, out var callback) || callback.Scheme != "http"
            || callback.Host != "127.0.0.1" || callback.IsDefaultPort || callback.UserInfo.Length != 0
            || callback.PathAndQuery != "/fab/oauth/callback" || callback.Fragment.Length != 0)
            return Results.BadRequest("Use the registered fixture client, scope and loopback callback.");
        var id = RandomId();
        if (_approvals.Count >= 128)
            return Results.StatusCode(429);
        _approvals[id] = new Grant(redirect, state, challenge, DateTimeOffset.UtcNow.AddMinutes(3));
        context.Response.Headers.CacheControl = "no-store";
        return Results.Content($"""
            <!doctype html><html lang="zh-CN"><meta charset="utf-8"><title>本机 Fab 下载样例</title>
            <h1>本机 Fab 下载样例</h1><p>允许 Dream Unreal Manager 读取合成资产库？</p>
            <form method="post" action="/oauth/approve"><input type="hidden" name="request" value="{id}">
            <button name="decision" value="allow">允许</button> <button name="decision" value="deny">拒绝</button></form></html>
            """, "text/html; charset=utf-8");
    }

    private async Task<IResult> ApproveAsync(HttpContext context)
    {
        var form = await context.Request.ReadFormAsync(context.RequestAborted);
        if (!_approvals.TryRemove(form["request"].ToString(), out var grant) || grant.Expires <= DateTimeOffset.UtcNow)
            return Results.BadRequest();
        if (form["decision"] == "deny")
            return Results.Redirect($"{grant.Redirect}?error=access_denied&state={grant.State}");
        var code = RandomId();
        if (_codes.Count >= 128)
            return Results.StatusCode(429);
        _codes[code] = grant;
        var state = form["decision"] == "bad-state" ? "incorrect" : grant.State;
        return Results.Redirect($"{grant.Redirect}?code={code}&state={state}");
    }

    private async Task<IResult> ExchangeAsync(HttpContext context)
    {
        Interlocked.Increment(ref _tokenRequests);
        if (CancelIfCreds(context))
            return Results.BadRequest();
        var form = await context.Request.ReadFormAsync(context.RequestAborted);
        var verifier = form["code_verifier"].ToString();
        if (form["client_id"] != ClientId || form["grant_type"] != "authorization_code" || form.ContainsKey("client_secret")
            || verifier.Length is < 43 or > 128 || !_codes.TryRemove(form["code"].ToString(), out var grant)
            || grant.Expires <= DateTimeOffset.UtcNow || form["redirect_uri"] != grant.Redirect
            || Convert.ToBase64String(SHA256.HashData(Encoding.ASCII.GetBytes(verifier))).TrimEnd('=').Replace('+', '-').Replace('/', '_') != grant.Challenge)
            return Results.BadRequest(new { error = "invalid_grant" });
        var token = RandomId();
        _tokens[token] = DateTimeOffset.UtcNow.AddMinutes(15);
        context.Response.Headers.CacheControl = "no-store";
        return Results.Json(new { access_token = token, token_type = "Bearer", expires_in = 900, scope = Scope });
    }

    private IResult Manifest(HttpContext context, string assetId, string version)
    {
        if (!Authorized(context))
            return Unauthorized();
        if (assetId == "denied")
            return Results.StatusCode(403);
        if (version is not ("5.4" or "5.5"))
            return Results.NotFound();
        var body = Payload(version);
        var hash = Convert.ToHexString(SHA256.HashData(body));
        var filePath = assetId switch
        {
            "traversal" => "../escape.txt",
            "device" => "Content/COM¹.txt",
            _ => "Content/Sample.txt"
        };
        var route = assetId switch
        {
            "slow" => "slow",
            "file-redirect" => "redirect",
            "file-expired" => "expired",
            _ => "asset"
        };
        var files = new[]
        {
            new { path = filePath, url = $"{FileOrigin}/files/{version}/{route}?signature=synthetic", length = assetId == "bad-length" ? body.Length + 1 : body.Length,
                sha256 = assetId == "bad-hash" ? new string('0', 64) : hash },
            new { path = assetId == "collision" ? "content/Other.txt" : "Content/Empty.txt",
                url = new Uri(BaseUri, $"files/{version}/empty").AbsoluteUri, length = 0, sha256 = Convert.ToHexString(SHA256.HashData(Array.Empty<byte>())) }
        };
        return Results.Json(new { assetId, version, files });
    }

    private async Task<IResult> SendFileAsync(HttpContext context, string version, string name)
    {
        Interlocked.Increment(ref _fileRequests);
        if (CancelIfCreds(context))
            return Results.BadRequest();
        if (name == "redirect")
            return Results.Redirect(new Uri(BaseUri, "redirect-destination").AbsoluteUri);
        if (name == "expired")
            return Results.StatusCode(410);
        if (name == "empty")
            return Results.Bytes(Array.Empty<byte>(), "application/octet-stream");
        var bytes = Payload(version);
        if (name != "slow")
            return Results.Bytes(bytes, "application/octet-stream");
        context.Response.ContentLength = bytes.Length;
        await context.Response.Body.WriteAsync(bytes.AsMemory(0, 1), context.RequestAborted);
        await context.Response.Body.FlushAsync(context.RequestAborted);
        SlowTransfer.TrySetResult();
        try { await Task.Delay(TimeSpan.FromSeconds(20), context.RequestAborted); }
        catch (OperationCanceledException) { return Results.Empty; }
        await context.Response.Body.WriteAsync(bytes.AsMemory(1), context.RequestAborted);
        return Results.Empty;
    }

    private bool Authorized(HttpContext context)
    {
        var header = context.Request.Headers.Authorization.ToString();
        context.Response.Headers.SetCookie = "fixture-cookie=synthetic; Secure; HttpOnly; Path=/";
        return header.StartsWith("Bearer ", StringComparison.Ordinal) && !context.Request.Headers.ContainsKey("Cookie")
            && _tokens.TryGetValue(header[7..], out var expires) && expires > DateTimeOffset.UtcNow;
    }

    private bool CancelIfCreds(HttpContext context)
    {
        if (!context.Request.Headers.ContainsKey("Authorization") && !context.Request.Headers.ContainsKey("Cookie"))
            return false;
        Interlocked.Increment(ref _leakedHeaders);
        return true;
    }

    public static byte[] Payload(string version) => Encoding.UTF8.GetBytes($"Synthetic asset for Unreal Engine {version}\n");
    private static string RandomId() => Convert.ToHexString(RandomNumberGenerator.GetBytes(24));
    private static IResult Unauthorized() => Results.Text("test-internal-signature", statusCode: 401);
    public ValueTask DisposeAsync() => App.DisposeAsync();
    private sealed record Grant(string Redirect, string State, string Challenge, DateTimeOffset Expires);
}
