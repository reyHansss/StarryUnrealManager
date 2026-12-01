using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace DreamUnrealManager.Services;

internal enum FabPromotionPage { Unknown, Blocked, SignedOut, Owned, DirectFree, ChooseLicense, Discount, Paid, Submitted }
internal enum FabPromotionResult { Pending, AlreadyOwned, Added, Failed }

internal sealed class FabPromotionItem(Guid id, string name)
{
    private bool _wasAvailable;
    internal Guid Id { get; } = id;
    internal string Name { get; } = name;
    internal string Path => $"/listings/{Id:D}";
    internal FabPromotionResult Result { get; private set; }
    internal bool Done => Result is FabPromotionResult.AlreadyOwned or FabPromotionResult.Added;

    internal bool Observe(FabPromotionPage page, bool confirmed, HashSet<Guid> attempted)
    {
        if (Done)
            return false;

        _wasAvailable |= page is FabPromotionPage.DirectFree or FabPromotionPage.Discount or FabPromotionPage.ChooseLicense;
        Result = page switch
        {
            FabPromotionPage.Owned => _wasAvailable ? FabPromotionResult.Added : FabPromotionResult.AlreadyOwned,
            FabPromotionPage.Unknown or FabPromotionPage.Paid => FabPromotionResult.Failed,
            _ => FabPromotionResult.Pending
        };
        return confirmed && page == FabPromotionPage.DirectFree && attempted.Add(Id);
    }
}

internal sealed record FabPromotion(DateTimeOffset Ends, FabPromotionItem[] Items)
{
    private const int MaximumItems = 32;
    private const string Origin = "https://www.fab.com";
    private const string Language = "?lang=en";
    internal const string Path = "/limited-time-free";
    private static readonly Lazy<string> DomScript = new(() =>
    {
        using var script = typeof(FabPromotion).Assembly.GetManifestResourceStream("FabPromotionDom.js")!;
        using var reader = new StreamReader(script);
        return reader.ReadToEnd();
    });

    internal static string Url(string path) => Origin + path + Language;

    internal static bool Matches(string? url, string path) =>
        string.Equals(url, Url(path), StringComparison.Ordinal);

    internal static string Script(string path, string? name = null, DateTimeOffset? clickUntil = null) =>
        $"{DomScript.Value.TrimEnd()}({JsonSerializer.Serialize(path)}, {JsonSerializer.Serialize(name)}, " +
        $"{clickUntil?.ToUnixTimeMilliseconds().ToString(CultureInfo.InvariantCulture) ?? "null"})";

    internal static FabPromotionPage ParseListing(string json) => json switch
    {
        "\"Blocked\"" => FabPromotionPage.Blocked,
        "\"SignedOut\"" => FabPromotionPage.SignedOut,
        "\"Owned\"" => FabPromotionPage.Owned,
        "\"DirectFree\"" => FabPromotionPage.DirectFree,
        "\"ChooseLicense\"" => FabPromotionPage.ChooseLicense,
        "\"Discount\"" => FabPromotionPage.Discount,
        "\"Paid\"" => FabPromotionPage.Paid,
        "\"Submitted\"" => FabPromotionPage.Submitted,
        _ => FabPromotionPage.Unknown
    };

    internal static FabPromotion? Parse(string json, DateTimeOffset now)
    {
        if (json.Length > 64 * 1024)
            return null;
        try
        {
            var preview = JsonSerializer.Deserialize<Preview>(json);
            if (preview?.heading is not { Length: > 0 and <= 96 } heading || preview.items is not { Length: > 0 and <= MaximumItems } entries ||
                !TryGetEnd(heading, now, out var end))
                return null;

            var items = new Dictionary<Guid, FabPromotionItem>();
            foreach (var entry in entries)
            {
                if (entry?.path is not { Length: 46 } path || !path.StartsWith("/listings/", StringComparison.Ordinal) ||
                    !Guid.TryParseExact(path.AsSpan(10), "D", out var id) || entry.name is not { Length: > 0 and <= 240 } name ||
                    name.Any(char.IsControl))
                    return null;
                if (items.TryGetValue(id, out var earlier) && earlier.Name != name)
                    return null;
                items.TryAdd(id, new FabPromotionItem(id, name));
            }
            return new FabPromotion(end, items.Values.ToArray());
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static bool TryGetEnd(string heading, DateTimeOffset now, out DateTimeOffset end)
    {
        end = default;
        var parts = Regex.Match(heading, @"\ALimited-Time Free \(Until ([A-Za-z]+ [0-9]{1,2}) at ([0-9]{1,2}:[0-9]{2} [AP]M) ET\)?\z");
        if (!parts.Success)
            return false;
        var eastern = TimeZoneInfo.FindSystemTimeZoneById("Eastern Standard Time");
        var localNow = TimeZoneInfo.ConvertTime(now, eastern);
        var date = $"{localNow.Year:D4} {parts.Groups[1]} {parts.Groups[2]}";
        if (!DateTime.TryParseExact(date, "yyyy MMMM d h:mm tt", CultureInfo.InvariantCulture, DateTimeStyles.None, out var localEnd))
            return false;
        if (localNow.Month == 12 && localEnd.Month == 1)
            localEnd = localEnd.AddYears(1);
        if (eastern.IsAmbiguousTime(localEnd) || eastern.IsInvalidTime(localEnd))
            return false;
        end = new DateTimeOffset(localEnd, eastern.GetUtcOffset(localEnd));
        return end > now && end - now <= TimeSpan.FromDays(31);
    }

    private sealed record Preview(string heading, Entry?[] items);
    private sealed record Entry(string path, string name);
}
