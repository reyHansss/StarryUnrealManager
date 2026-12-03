using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Web;
using DreamUnrealManager.Services;

namespace DreamUnrealManager.Tests;

public sealed class FabOAuthTests
{
    private static readonly FabOAuthEndpoints Endpoints = FabOAuthEndpoints.Parse(
        "https://issuer.example/authorize", "https://issuer.example/token")!;
    private static readonly FabOAuthSettings Settings = new("dream-fab-test", "assets:read");

    [Fact]
    public void IncompleteConfigurationDoesNotCreateAClient()
    {
        Assert.Null(FabOAuth.Create(null, Settings));
        Assert.Null(FabOAuth.Create(Endpoints, new("", "")));
    }

    [Theory]
    [InlineData("https://issuer.example/authorize", true)]
    [InlineData("http://issuer.example/authorize", false)]
    [InlineData("https://name@issuer.example/authorize", false)]
    [InlineData("https://issuer.example/authorize?client=x", false)]
    [InlineData("https://issuer.example/authorize#fragment", false)]
    public void EndpointsRequireCleanHttps(string url, bool valid)
    {
        Assert.Equal(valid, FabOAuthEndpoints.Parse(url, Endpoints.Token.AbsoluteUri) is not null);
        Assert.Equal(valid, FabOAuthEndpoints.Parse(Endpoints.Authorize.AbsoluteUri, url) is not null);
    }

    [Theory]
    [InlineData("")]
    [InlineData("assets:read")]
    public Task LoopbackExchangesCodeWithOptionalScope(string scope) =>
        CheckLoopbackAsync(Settings with { Scope = scope }, validState: true);

    [Fact]
    public Task LoopbackRejectsMismatchedState() => CheckLoopbackAsync(Settings, validState: false);

    private static async Task CheckLoopbackAsync(FabOAuthSettings settings, bool validState)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        using var browser = new HttpClient(new SocketsHttpHandler { UseProxy = false, AllowAutoRedirect = false });
        using var exchange = new TokenExchange();
        using var client = new HttpClient(exchange);
        var oauth = FabOAuth.Create(Endpoints, settings, client);
        Assert.NotNull(oauth);
        string? challenge = null;
        string? redirect = null;
        Task<HttpResponseMessage>? callback = null;
        Task OpenAsync(Uri authorization)
        {
            Assert.Equal(Endpoints.Authorize.GetLeftPart(UriPartial.Path), authorization.GetLeftPart(UriPartial.Path));
            var query = HttpUtility.ParseQueryString(authorization.Query);
            Assert.Equal(settings.ClientId, query["client_id"]);
            Assert.Equal(settings.Scope is "" ? null : settings.Scope, query["scope"]);
            Assert.Equal("code", query["response_type"]);
            Assert.Equal("S256", query["code_challenge_method"]);
            challenge = query["code_challenge"];
            redirect = query["redirect_uri"];
            var target = new Uri(redirect!);
            Assert.Equal("127.0.0.1", target.Host);
            Assert.Equal(FabOAuth.CallbackPath, target.AbsolutePath);
            callback = browser.GetAsync($"{redirect}?code=synthetic-code&state={(validState ? query["state"] : "wrong")}", timeout.Token);
            return Task.CompletedTask;
        }

        if (!validState)
        {
            var failure = await Assert.ThrowsAsync<FabOAuthFailure>(() => oauth.SignInAsync(OpenAsync, timeout.Token));
            using var rejected = await callback!;
            Assert.Equal(HttpStatusCode.BadRequest, rejected.StatusCode);
            Assert.Contains("state", failure.Message);
            Assert.Null(exchange.Form);
            return;
        }

        var (token, expires) = await oauth.SignInAsync(OpenAsync, timeout.Token);
        using var accepted = await callback!;
        Assert.Equal(HttpStatusCode.OK, accepted.StatusCode);
        Assert.Equal("synthetic-token", token);
        Assert.True(expires > DateTimeOffset.UtcNow);
        Assert.Equal(Endpoints.Token, exchange.Endpoint);
        var form = HttpUtility.ParseQueryString(exchange.Form!);
        Assert.Equal("authorization_code", form["grant_type"]);
        Assert.Equal(settings.ClientId, form["client_id"]);
        Assert.Equal("synthetic-code", form["code"]);
        Assert.Equal(redirect, form["redirect_uri"]);
        Assert.Null(form["client_secret"]);
        var hash = SHA256.HashData(Encoding.ASCII.GetBytes(form["code_verifier"]!));
        Assert.Equal(challenge, Convert.ToBase64String(hash).TrimEnd('=').Replace('+', '-').Replace('/', '_'));
    }

    private sealed class TokenExchange : HttpMessageHandler
    {
        public Uri? Endpoint { get; private set; }
        public string? Form { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Endpoint = request.RequestUri;
            Form = await request.Content!.ReadAsStringAsync(cancellationToken);
            return new(HttpStatusCode.OK)
            {
                Content = new StringContent("""{"access_token":"synthetic-token","token_type":"Bearer","expires_in":60,"scope":"assets:read"}""",
                    Encoding.UTF8, "application/json")
            };
        }
    }
}
