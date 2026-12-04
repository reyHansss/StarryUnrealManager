using System.Net;
using System.Text;
using System.Text.Json;
using StarryUnrealManager.Services;

namespace StarryUnrealManager.Tests;

public sealed class FabOAuthTests
{
    [Theory]
    [InlineData(4097)]
    [InlineData(8192)]
    [InlineData(16384)]
    public async Task ExchangesLongTokensWithinTheExtensionsExistingLimit(int length)
    {
        var access = "eg1~" + new string('a', length - 4);
        var refresh = "eg1~" + new string('r', length - 4);
        using var client = new HttpClient(new TokenHandler(request =>
        {
            Assert.Equal(FabOAuthClient.TokenEndpoint, request.RequestUri!.AbsoluteUri);
            Assert.Equal(HttpMethod.Post, request.Method);
            Assert.Equal("Basic", request.Headers.Authorization!.Scheme);
            Assert.Equal("grant_type=authorization_code&code=synthetic-code&token_type=eg1",
                request.Content!.ReadAsStringAsync().GetAwaiter().GetResult());
            return JsonSerializer.Serialize(new { access_token = access, refresh_token = refresh, account_id = "account", expires_in = 3600 });
        }));
        var tokens = await new FabOAuthClient(client).ExchangeAsync("synthetic-code", default);
        Assert.Equal(access, tokens.AccessToken);
        Assert.Equal(refresh, tokens.RefreshToken);
        Assert.Equal("account", tokens.AccountId);
    }

    [Fact]
    public void StillRejectsOversizedAndHeaderUnsafeTokens()
    {
        Assert.False(FabTokenRules.IsAccessToken(new string('a', 16385)));
        Assert.False(FabTokenRules.IsRefreshToken(new string('r', 16385)));
        Assert.False(FabTokenRules.IsAccessToken("token\r\nInjected: value"));
        Assert.False(FabTokenRules.IsRefreshToken("token\r\nInjected: value"));
        Assert.False(FabTokenRules.IsAccessToken("contains space"));
        Assert.False(FabTokenRules.IsAccessToken(""));
        Assert.False(FabTokenRules.IsRefreshToken(null));
    }

    [Fact]
    public void MissingFieldsAreDistinguishedFromTokenFormatErrorsWithoutLeakingCredentials()
    {
        using var missing = JsonDocument.Parse("""{"access_token":"sensitive-access","account_id":"account"}""");
        var error = Assert.Throws<FabFailure>(() => FabOAuthClient.ParseTokens(missing.RootElement));
        Assert.Contains("refresh_token", error.Message);
        Assert.DoesNotContain("sensitive-access", error.Message);

        using var malformed = JsonDocument.Parse("""{"access_token":"sensitive:invalid","refresh_token":"sensitive-refresh","account_id":"account"}""");
        error = Assert.Throws<FabFailure>(() => FabOAuthClient.ParseTokens(malformed.RootElement));
        Assert.Contains("access_token", error.Message);
        Assert.Contains("长度 17", error.Message);
        Assert.DoesNotContain("sensitive:invalid", error.Message);
        Assert.DoesNotContain("sensitive-refresh", error.Message);
    }

    [Fact]
    public void NullAuthorizationCodeMeansTheWebSessionIsSignedOut()
    {
        using var json = JsonDocument.Parse("""{"authorizationCode":null,"exchangeCode":null,"sid":null}""");
        Assert.Null(FabOAuthClient.ParseAuthorizationCode(json.RootElement));
        using var success = JsonDocument.Parse("""{"authorizationCode":"synthetic-code"}""");
        Assert.Equal("synthetic-code", FabOAuthClient.ParseAuthorizationCode(success.RootElement));
        using var malformed = JsonDocument.Parse("""{"authorizationCode":"short"}""");
        Assert.Throws<FabFailure>(() => FabOAuthClient.ParseAuthorizationCode(malformed.RootElement));
    }

    [Theory]
    [InlineData("https://www.epicgames.com/id/api/redirect?clientId=test", true)]
    [InlineData("https://www.epicgames.com:444/id/api/redirect", false)]
    [InlineData("https://user@www.epicgames.com/id/api/redirect", false)]
    [InlineData("https://www.epicgames.com/id/api/redirect#fragment", false)]
    [InlineData("https://www.epicgames.com.evil.invalid/id/api/redirect", false)]
    public void OnlyTheExistingEpicRedirectCanSupplyAnAuthorizationCode(string address, bool expected) =>
        Assert.Equal(expected, FabOAuthClient.IsRedirectDocument(new Uri(address)));

    private sealed class TokenHandler(Func<HttpRequestMessage, string> body) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body(request), Encoding.UTF8, "application/json") });
    }
}
