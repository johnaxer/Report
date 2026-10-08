using System.Security.Cryptography;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.Caching.Distributed;

namespace Report.Web.Authentication;

/// <summary>
/// Keeps authentication tickets on the server. The browser cookie contains only
/// an opaque session key, so signing out can revoke the server-side session.
/// </summary>
public sealed class DistributedCacheTicketStore(
    IDistributedCache cache,
    IDataProtectionProvider dataProtectionProvider,
    TimeProvider? timeProvider = null) : ITicketStore
{
    private const string KeyPrefix = "report:auth-session:";
    private readonly IDataProtector protector = dataProtectionProvider.CreateProtector(
        "Report.Authentication.DistributedCacheTicketStore.v1");

    public async Task<string> StoreAsync(AuthenticationTicket ticket)
    {
        var key = KeyPrefix + WebEncoders.Base64UrlEncode(RandomNumberGenerator.GetBytes(32));
        await cache.SetAsync(key, protector.Protect(TicketSerializer.Default.Serialize(ticket)), CacheOptions(ticket));
        return key;
    }

    public Task RenewAsync(string key, AuthenticationTicket ticket) =>
        cache.SetAsync(ValidateKey(key), protector.Protect(TicketSerializer.Default.Serialize(ticket)), CacheOptions(ticket));

    public async Task<AuthenticationTicket?> RetrieveAsync(string key)
    {
        var value = await cache.GetAsync(ValidateKey(key));
        if (value is null) return null;
        try { return TicketSerializer.Default.Deserialize(protector.Unprotect(value)); }
        catch (CryptographicException) { return null; }
    }

    public Task RemoveAsync(string key) => cache.RemoveAsync(ValidateKey(key));

    private DistributedCacheEntryOptions CacheOptions(AuthenticationTicket ticket) => new()
    {
        AbsoluteExpiration = SessionLifetime.TicketExpiration(ticket, (timeProvider ?? TimeProvider.System).GetUtcNow())
    };

    private static string ValidateKey(string key)
    {
        if (!key.StartsWith(KeyPrefix, StringComparison.Ordinal) || key.Length > 256)
            throw new InvalidDataException("Invalid authentication session key.");
        return key;
    }
}
