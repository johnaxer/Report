using System.Globalization;
using Microsoft.AspNetCore.Authentication;

namespace Report.Web.Authentication;

public static class SessionLifetime
{
    public static readonly TimeSpan IdleTimeout = TimeSpan.FromMinutes(30);
    public static readonly TimeSpan AbsoluteTimeout = TimeSpan.FromHours(2);
    public static readonly TimeSpan WarningPeriod = TimeSpan.FromMinutes(5);
    public const string AbsoluteExpiresItem = "report:absolute-expires-utc";

    public static AuthenticationProperties CreateProperties(DateTimeOffset now, string? redirectUri = null)
    {
        var properties = new AuthenticationProperties
        {
            IsPersistent = false,
            AllowRefresh = true,
            IssuedUtc = now,
            ExpiresUtc = now.Add(IdleTimeout),
            RedirectUri = redirectUri
        };
        properties.Items[AbsoluteExpiresItem] = now.Add(AbsoluteTimeout).ToUnixTimeSeconds()
            .ToString(CultureInfo.InvariantCulture);
        return properties;
    }

    public static void Initialize(AuthenticationProperties properties, DateTimeOffset now)
    {
        properties.IsPersistent = false;
        properties.AllowRefresh = true;
        properties.IssuedUtc = now;
        properties.ExpiresUtc = now.Add(IdleTimeout);
        properties.Items[AbsoluteExpiresItem] = now.Add(AbsoluteTimeout).ToUnixTimeSeconds()
            .ToString(CultureInfo.InvariantCulture);
    }

    public static bool TryGetAbsoluteExpiration(AuthenticationProperties properties, out DateTimeOffset expiration)
    {
        expiration = default;
        return properties.Items.TryGetValue(AbsoluteExpiresItem, out var value)
            && long.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var seconds)
            && TryFromUnixTimeSeconds(seconds, out expiration);
    }

    public static DateTimeOffset TicketExpiration(AuthenticationTicket ticket, DateTimeOffset fallback)
    {
        var expiration = ticket.Properties.ExpiresUtc ?? fallback.Add(IdleTimeout);
        return TryGetAbsoluteExpiration(ticket.Properties, out var absolute) && absolute < expiration ? absolute : expiration;
    }

    public static bool IsMeaningfulRequest(PathString path) =>
        path.StartsWithSegments("/files")
        || path.StartsWithSegments("/manage")
        || path.StartsWithSegments("/admin")
        || path.Equals("/download")
        || path.Equals("/auth/activity");

    private static bool TryFromUnixTimeSeconds(long seconds, out DateTimeOffset value)
    {
        try { value = DateTimeOffset.FromUnixTimeSeconds(seconds); return true; }
        catch (ArgumentOutOfRangeException) { value = default; return false; }
    }
}
