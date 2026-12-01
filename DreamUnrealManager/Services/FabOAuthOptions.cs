using System.Text.RegularExpressions;

namespace DreamUnrealManager.Services;

internal static class FabOAuthOptions
{
    internal const string ClientId = "";
    internal const string Scope = "";

    internal static FabOAuthSettings ForBuild { get; } =
#if FAB_FIXTURE_TLS
        new("dream-fab-sample", "assets:read");
#else
        new(ClientId, Scope);
#endif
}

internal sealed record FabOAuthSettings(string ClientId, string Scope)
{
    public bool IsValid => ClientId is { Length: > 0 and <= 256 }
        && ClientId.All(c => c is >= '!' and <= '~')
        && Scope is { Length: > 0 and <= 512 }
        && Regex.IsMatch(Scope, "\\A[!#-\\[\\]-~]+( [!#-\\[\\]-~]+)*\\z");
}
