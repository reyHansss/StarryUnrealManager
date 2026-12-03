using System.Reflection;
using System.Text.RegularExpressions;

namespace DreamUnrealManager.Services;

internal static class FabOAuthOptions
{
    // Use this application's registered public client. A desktop build contains no client secret.
    internal const string ClientId = "";
    internal const string AuthorizeUrl = "";
    internal const string TokenUrl = "";
    internal const string Scope = "";

    internal static FabOAuthSettings ForBuild { get; } = new(ClientId, Scope);

    internal static FabOAuthEndpoints? ReadBuildEndpoints()
    {
        var metadata = typeof(FabOAuthOptions).Assembly.GetCustomAttributes<AssemblyMetadataAttribute>().ToArray();
        string? Read(string name) => metadata.FirstOrDefault(item => item.Key == name)?.Value;
        return FabOAuthEndpoints.Parse(Read("FabOAuthAuthorizeUrl") ?? AuthorizeUrl,
            Read("FabOAuthTokenUrl") ?? TokenUrl);
    }
}

internal sealed record FabOAuthEndpoints(Uri Authorize, Uri Token)
{
    internal static FabOAuthEndpoints? Parse(string? authorizeUrl, string? tokenUrl)
    {
        var authorize = HttpsEndpoint(authorizeUrl);
        var token = HttpsEndpoint(tokenUrl);
        return authorize is null || token is null ? null : new(authorize, token);
    }

    private static Uri? HttpsEndpoint(string? text)
    {
        const string scheme = "https://";
        if (text is null || text.Length > 4096 || !text.StartsWith(scheme, StringComparison.OrdinalIgnoreCase)
            || text.Any(c => char.IsWhiteSpace(c) || char.IsControl(c) || c is '\\' or '#' or '?')
            || !Uri.TryCreate(text, UriKind.Absolute, out var uri) || !uri.IsWellFormedOriginalString()
            || uri.HostNameType is not (UriHostNameType.Dns or UriHostNameType.IPv4 or UriHostNameType.IPv6)
            || uri.GetLeftPart(UriPartial.Authority).Contains('@') || text[scheme.Length..].Split('/')[0].Contains('@'))
            return null;
        return uri;
    }
}

internal sealed class FabOAuthFailure(string message) : Exception(message);

internal sealed record FabOAuthSettings(string ClientId, string Scope)
{
    public bool IsValid => ClientId is { Length: > 0 and <= 256 }
        && ClientId.All(c => c is >= '!' and <= '~')
        && (Scope is "" || IsValidScope(Scope));

    internal static bool IsValidScope(string scope) => scope is { Length: > 0 and <= 512 }
        && Regex.IsMatch(scope, "\\A[!#-\\[\\]-~]+( [!#-\\[\\]-~]+)*\\z");
}
