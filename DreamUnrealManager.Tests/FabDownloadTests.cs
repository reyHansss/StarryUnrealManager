using System.Diagnostics;
using System.Formats.Tar;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.RegularExpressions;
using System.Web;
using DreamUnrealManager.Services;
using DreamUnrealManager.ViewModels;
using FabManifestFixture;

namespace DreamUnrealManager.Tests;

public sealed class FabDownloadTests(FabHttpsFixture fixture) : IClassFixture<FabHttpsFixture>, IDisposable
{
    private readonly string _folder = Directory.CreateTempSubdirectory("fab-test-").FullName;

    [Fact]
    public async Task PkceLoginLibraryAndSelectedVersionProduceVerifiedTar()
    {
        var session = new FabSession();
        var (token, expires) = await fixture.SignInAsync();
        session.SignIn(token, expires);
        var assets = await fixture.Download.GetLibraryAsync(session.AccessToken!, default);
        Assert.Equal(7, assets.Length);
        var cards = assets.Select(asset => new FabLibraryCard(asset)).ToArray();
        Assert.Single(cards.Where(card => card.Matches("MESH")));
        Assert.Single(cards.Where(card => card.Matches("合成纹理")));
        Assert.Empty(cards.Where(card => card.Matches("missing asset")));
        var asset = Assert.Single(assets.Where(asset => asset.Id == FixtureServer.Sample));
        Assert.Equal(new[] { "5.4", "5.5" }, await fixture.Download.GetVersionsAsync(asset.Id, session.AccessToken!, default));
        var result = await fixture.Download.DownloadAsync(asset.Id, "5.5", session.AccessToken!, _folder, null, default);
        Assert.True(result.CleanupSucceeded);
        Assert.Equal(Path.Combine(_folder, "Fab-sample-asset-UE-5.5.tar"), result.Path);
        Assert.Equal(result.Path, Assert.Single(Directory.EnumerateFileSystemEntries(_folder)));

        using var tar = new TarReader(File.OpenRead(result.Path));
        var first = tar.GetNextEntry();
        Assert.NotNull(first);
        Assert.Equal(TarEntryType.RegularFile, first.EntryType);
        Assert.Equal("Content/Sample.txt", first.Name);
        using (var reader = new StreamReader(first.DataStream!, Encoding.UTF8, leaveOpen: true))
            Assert.Equal(Encoding.UTF8.GetString(FixtureServer.Payload("5.5")), await reader.ReadToEndAsync());
        var second = tar.GetNextEntry();
        Assert.NotNull(second);
        Assert.Equal("Content/Empty.txt", second.Name);
        Assert.Equal(0, second.Length);
        Assert.Null(tar.GetNextEntry());
        Assert.Equal(0, fixture.Server.LeakedHeaders);

        session.SignOut();
        Assert.Null(session.AccessToken);
        session.SignIn(token, DateTimeOffset.UtcNow.AddSeconds(-1));
        Assert.Null(session.AccessToken);
    }

    [Theory]
    [InlineData("bad-state", "state")]
    [InlineData("deny", "未获得授权")]
    public async Task RejectedBrowserCallbackDoesNotExchangeToken(string decision, string message)
    {
        var baseline = fixture.Server.TokenRequests;
        var error = await Assert.ThrowsAsync<FabFailure>(() => fixture.SignInAsync(decision));
        Assert.Contains(message, error.Message);
        Assert.Equal(baseline, fixture.Server.TokenRequests);
    }

    [Fact]
    public async Task CancellingBrowserLoginClosesLoopbackListener()
    {
        using var cancel = new CancellationTokenSource();
        Uri? callback = null;
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => fixture.OAuth.SignInAsync(fixture.Settings, uri =>
        {
            callback = new Uri(HttpUtility.ParseQueryString(uri.Query)["redirect_uri"]!);
            cancel.Cancel();
            return Task.CompletedTask;
        }, cancel.Token));
        Assert.NotNull(callback);
        Assert.Equal("127.0.0.1", callback.Host);
        using var socket = new System.Net.Sockets.TcpClient();
        await Assert.ThrowsAsync<System.Net.Sockets.SocketException>(() => socket.ConnectAsync(callback.Host, callback.Port));
    }

    [Fact]
    public async Task AuthorityErrorsRemainVisibleWithoutServerBodyOrRedirect()
    {
        var expired = await Assert.ThrowsAsync<FabFailure>(() => fixture.Download.GetLibraryAsync("expired-fixture", default));
        Assert.True(expired.Expired);
        Assert.Contains("过期", expired.Message);
        Assert.DoesNotContain("test-internal-signature", expired.Message);
        var (token, _) = await fixture.SignInAsync();
        var denied = await Assert.ThrowsAsync<FabFailure>(() => fixture.Download.GetVersionsAsync("denied", token, default));
        Assert.False(denied.Expired);
        Assert.Contains("无权", denied.Message);
        var redirected = await Assert.ThrowsAsync<FabFailure>(() => fixture.Download.GetVersionsAsync("redirect", token, default));
        Assert.Contains("重定向", redirected.Message);
        Assert.Equal(0, fixture.Server.RedirectFollows);
    }

    [Theory]
    [InlineData("traversal", "不安全", false)]
    [InlineData("device", "不安全", false)]
    [InlineData("collision", "大小写", false)]
    [InlineData("bad-hash", "SHA-256", true)]
    [InlineData("bad-length", "长度", true)]
    [InlineData("file-expired", "过期", true)]
    [InlineData("file-redirect", "重定向", true)]
    public async Task InvalidDownloadsLeaveNoOutputOrStaging(string assetId, string message, bool requestedFile)
    {
        var (token, _) = await fixture.SignInAsync();
        var count = fixture.Server.FileRequests;
        var error = await Assert.ThrowsAsync<FabFailure>(() => fixture.Download.DownloadAsync(assetId, "5.5", token, _folder, null, default));
        Assert.Contains(message, error.Message);
        Assert.DoesNotContain("signature=synthetic", error.Message);
        Assert.Equal(requestedFile ? count + 1 : count, fixture.Server.FileRequests);
        Assert.Equal(0, fixture.Server.RedirectFollows);
        Assert.Empty(Directory.EnumerateFileSystemEntries(_folder));
    }

    [Fact]
    public async Task ExistingOutputAndReparseAncestorArePreserved()
    {
        var (token, _) = await fixture.SignInAsync();
        var output = Path.Combine(_folder, "FAB-SAMPLE-ASSET-UE-5.5.TAR");
        await File.WriteAllTextAsync(output, "existing");
        var error = await Assert.ThrowsAsync<FabFailure>(() => fixture.Download.DownloadAsync(FixtureServer.Sample, "5.5", token, _folder, null, default));
        Assert.Contains("同名", error.Message);
        Assert.Equal("existing", await File.ReadAllTextAsync(output));
        Assert.Single(Directory.EnumerateFileSystemEntries(_folder));

        var target = Directory.CreateTempSubdirectory("fab-junction-target-").FullName;
        var link = Path.Combine(_folder, "junction");
        try
        {
            using var process = Process.Start(new ProcessStartInfo("cmd.exe", $"/d /c mklink /J \"{link}\" \"{target}\"")
            {
                UseShellExecute = false, CreateNoWindow = true
            });
            await process!.WaitForExitAsync();
            Assert.Equal(0, process.ExitCode);
            error = await Assert.ThrowsAsync<FabFailure>(() => fixture.Download.DownloadAsync(FixtureServer.Sample, "5.4", token, link, null, default));
            Assert.Contains("重解析点", error.Message);
            Assert.Empty(Directory.EnumerateFileSystemEntries(target));
        }
        finally
        {
            if (Directory.Exists(link))
                Directory.Delete(link);
            Directory.Delete(target);
        }
    }

    [Fact]
    public async Task CancellationDuringTransferCleansOnlyThisJob()
    {
        var (token, _) = await fixture.SignInAsync();
        var keep = Path.Combine(_folder, "existing.txt");
        await File.WriteAllTextAsync(keep, "existing");
        using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var download = fixture.Download.DownloadAsync("slow", "5.5", token, _folder, null, cancellation.Token);
        await fixture.Server.SlowTransfer.Task.WaitAsync(cancellation.Token);
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => download);
        Assert.Equal(keep, Assert.Single(Directory.EnumerateFileSystemEntries(_folder)));
        Assert.Equal("existing", await File.ReadAllTextAsync(keep));
    }

    [Theory]
    [InlineData("http://localhost:5716/", false)]
    [InlineData("https://user:password@localhost:5716/", false)]
    [InlineData("https://@localhost:5716/", false)]
    [InlineData("https://localhost:5716/#fragment", false)]
    [InlineData("https://localhost:5716/?signature=sample", false)]
    [InlineData("https://localhost:5716/", true)]
    public void FixedEndpointsAcceptOnlyCleanHttps(string url, bool valid) =>
        Assert.Equal(valid, FabConnection.HttpsUri(url, allowQuery: false) is not null);

    public void Dispose()
    {
        foreach (var file in Directory.EnumerateFiles(_folder))
            File.Delete(file);
        if (!Directory.EnumerateFileSystemEntries(_folder).Any())
            Directory.Delete(_folder);
    }
}

public sealed class FabHttpsFixture : IAsyncLifetime
{
    private X509Certificate2 _certificate = null!;
    private HttpClient _http = null!;
    public FixtureServer Server { get; private set; } = null!;
    internal FabOAuthSettings Settings { get; } = new(FixtureServer.ClientId, FixtureServer.Scope);
    internal FabOAuth OAuth { get; private set; } = null!;
    internal FabDownloadService Download { get; private set; } = null!;

    public async Task InitializeAsync()
    {
        _certificate = FixtureServer.CreateCertificate();
        Server = await FixtureServer.StartAsync(_certificate);
        _http = new HttpClient(FabConnection.CreateHandler(_certificate)) { Timeout = TimeSpan.FromSeconds(15) };
        var endpoints = new FabEndpoints(Server.BaseUri, new Uri(Server.BaseUri, "oauth/authorize"), new Uri(Server.BaseUri, "oauth/token"));
        OAuth = new FabOAuth(endpoints, _http);
        Download = new FabDownloadService(endpoints.Manifest, _http);
    }

    internal async Task<(string Token, DateTimeOffset Expires)> SignInAsync(string decision = "allow")
    {
        Task<HttpResponseMessage>? callback = null;
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        try
        {
            return await OAuth.SignInAsync(Settings, async url =>
            {
                var page = await _http.GetStringAsync(url, deadline.Token);
                var id = Regex.Match(page, "name=\"request\" value=\"([A-F0-9]+)\"").Groups[1].Value;
                using var form = new FormUrlEncodedContent(new Dictionary<string, string> { ["request"] = id, ["decision"] = decision });
                using var response = await _http.PostAsync(new Uri(Server.BaseUri, "oauth/approve"), form, deadline.Token);
                Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
                callback = _http.GetAsync(response.Headers.Location!, deadline.Token);
            }, deadline.Token);
        }
        finally
        {
            if (callback is not null)
            {
                using var received = await callback;
                Assert.Equal(decision == "allow" ? HttpStatusCode.OK : HttpStatusCode.BadRequest, received.StatusCode);
            }
        }
    }

    public async Task DisposeAsync()
    {
        _http.Dispose();
        await Server.DisposeAsync();
        _certificate.Dispose();
    }
}
