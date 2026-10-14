using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Options;
using Report.Web.Options;

namespace Report.Web.Authentication;

public interface IGoogleWorkspaceGroupAuthorizer
{
    Task<bool> IsMemberAsync(string memberEmail, CancellationToken cancellationToken = default);
    Task ValidateConfigurationAsync(CancellationToken cancellationToken = default);
}

public sealed class GoogleWorkspaceGroupAuthorizer(
    IHttpClientFactory httpClientFactory,
    IOptionsMonitor<ReportOptions> settings,
    TimeProvider timeProvider,
    ILogger<GoogleWorkspaceGroupAuthorizer> logger) : IGoogleWorkspaceGroupAuthorizer
{
    public const string HttpClientName = "GoogleWorkspace";
    public const string DirectoryScope = "https://www.googleapis.com/auth/admin.directory.group.member.readonly";
    private const string TokenEndpoint = "https://oauth2.googleapis.com/token";
    private readonly SemaphoreSlim tokenGate = new(1, 1);
    private AccessToken? cachedToken;

    public Task<bool> IsMemberAsync(string memberEmail, CancellationToken cancellationToken = default) =>
        HasMemberAsync(memberEmail, cancellationToken);

    public async Task ValidateConfigurationAsync(CancellationToken cancellationToken = default)
    {
        var options = settings.CurrentValue.GoogleAuth;
        GoogleWorkspaceConfiguration.Validate(options);
        _ = await HasMemberAsync(options.DelegatedAdminEmail, cancellationToken);
    }

    private async Task<bool> HasMemberAsync(string memberEmail, CancellationToken cancellationToken)
    {
        var options = settings.CurrentValue.GoogleAuth;
        GoogleWorkspaceConfiguration.Validate(options);
        var normalizedMember = GoogleWorkspaceConfiguration.NormalizeEmail(memberEmail, "Google 登入 Email");
        var group = GoogleWorkspaceConfiguration.NormalizeEmail(options.Group, "Google 授權群組");

        for (var attempt = 0; attempt < 2; attempt++)
        {
            var token = await GetAccessTokenAsync(options, forceRefresh: attempt > 0, cancellationToken);
            using var request = new HttpRequestMessage(HttpMethod.Get,
                $"https://admin.googleapis.com/admin/directory/v1/groups/{Uri.EscapeDataString(group)}/hasMember/{Uri.EscapeDataString(normalizedMember)}");
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            using var response = await httpClientFactory.CreateClient(HttpClientName)
                .SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);

            if (response.StatusCode == HttpStatusCode.Unauthorized && attempt == 0)
            {
                InvalidateToken();
                continue;
            }
            if ((response.StatusCode == HttpStatusCode.TooManyRequests || (int)response.StatusCode >= 500) && attempt == 0)
            {
                await Task.Delay(TimeSpan.FromMilliseconds(200), timeProvider, cancellationToken);
                continue;
            }

            if (!response.IsSuccessStatusCode)
            {
                logger.LogWarning("Google Directory group membership query failed with status {StatusCode}.", (int)response.StatusCode);
                throw new GoogleWorkspaceUnavailableException("無法確認 Google 群組資格。");
            }

            await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
            using var document = await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken);
            if (!document.RootElement.TryGetProperty("isMember", out var isMember)
                || isMember.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                throw new GoogleWorkspaceUnavailableException("Google 群組查詢回應格式無效。");
            return isMember.GetBoolean();
        }

        throw new GoogleWorkspaceUnavailableException("無法確認 Google 群組資格。");
    }

    private async Task<string> GetAccessTokenAsync(GoogleAuthOptions options, bool forceRefresh, CancellationToken cancellationToken)
    {
        var now = timeProvider.GetUtcNow();
        var cacheKey = $"{Path.GetFullPath(options.ServiceAccountCredentialsPath)}|{options.DelegatedAdminEmail.Trim().ToLowerInvariant()}";
        var current = Volatile.Read(ref cachedToken);
        if (!forceRefresh && current is not null && current.CacheKey == cacheKey && current.ExpiresAtUtc > now.AddMinutes(5))
            return current.Value;

        await tokenGate.WaitAsync(cancellationToken);
        try
        {
            now = timeProvider.GetUtcNow();
            current = cachedToken;
            if (!forceRefresh && current is not null && current.CacheKey == cacheKey && current.ExpiresAtUtc > now.AddMinutes(5))
                return current.Value;

            var credential = ReadCredential(options.ServiceAccountCredentialsPath);
            var issuedAt = now.ToUnixTimeSeconds();
            var header = Base64Url(JsonSerializer.SerializeToUtf8Bytes(new { alg = "RS256", typ = "JWT" }));
            var payload = Base64Url(JsonSerializer.SerializeToUtf8Bytes(new
            {
                iss = credential.ClientEmail,
                scope = DirectoryScope,
                aud = TokenEndpoint,
                iat = issuedAt,
                exp = issuedAt + 3600,
                sub = options.DelegatedAdminEmail.Trim().ToLowerInvariant()
            }));
            var unsignedAssertion = $"{header}.{payload}";
            using var rsa = RSA.Create();
            rsa.ImportFromPem(credential.PrivateKey);
            var signature = rsa.SignData(Encoding.ASCII.GetBytes(unsignedAssertion), HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
            var assertion = $"{unsignedAssertion}.{Base64Url(signature)}";

            using var request = new HttpRequestMessage(HttpMethod.Post, TokenEndpoint)
            {
                Content = new FormUrlEncodedContent(new Dictionary<string, string>
                {
                    ["grant_type"] = "urn:ietf:params:oauth:grant-type:jwt-bearer",
                    ["assertion"] = assertion
                })
            };
            using var response = await httpClientFactory.CreateClient(HttpClientName)
                .SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
            if (!response.IsSuccessStatusCode)
            {
                logger.LogWarning("Google service-account token request failed with status {StatusCode}.", (int)response.StatusCode);
                throw new GoogleWorkspaceUnavailableException("無法取得 Google Directory API 授權。");
            }

            await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
            using var document = await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken);
            if (!document.RootElement.TryGetProperty("access_token", out var tokenElement)
                || string.IsNullOrWhiteSpace(tokenElement.GetString()))
                throw new GoogleWorkspaceUnavailableException("Google 授權回應格式無效。");
            var expiresIn = document.RootElement.TryGetProperty("expires_in", out var expiresElement)
                && expiresElement.TryGetInt32(out var seconds) ? seconds : 3600;
            current = new AccessToken(tokenElement.GetString()!, now.AddSeconds(Math.Clamp(expiresIn, 60, 3600)), cacheKey);
            Volatile.Write(ref cachedToken, current);
            return current.Value;
        }
        catch (GoogleWorkspaceUnavailableException)
        {
            throw;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException
            or CryptographicException or FormatException or InvalidOperationException or InvalidDataException)
        {
            logger.LogWarning(ex, "Google service-account credentials could not be used.");
            throw new GoogleWorkspaceUnavailableException("Google 服務帳戶憑證無法使用。", ex);
        }
        finally
        {
            tokenGate.Release();
        }
    }

    private void InvalidateToken() => Volatile.Write(ref cachedToken, null);

    private static ServiceAccountCredential ReadCredential(string path)
    {
        using var document = JsonDocument.Parse(File.ReadAllText(path));
        var root = document.RootElement;
        var type = root.TryGetProperty("type", out var typeElement) ? typeElement.GetString() : null;
        var clientEmail = root.TryGetProperty("client_email", out var emailElement) ? emailElement.GetString() : null;
        var privateKey = root.TryGetProperty("private_key", out var keyElement) ? keyElement.GetString() : null;
        var tokenUri = root.TryGetProperty("token_uri", out var tokenElement) ? tokenElement.GetString() : null;
        if (type != "service_account" || string.IsNullOrWhiteSpace(clientEmail) || string.IsNullOrWhiteSpace(privateKey)
            || !string.Equals(tokenUri, TokenEndpoint, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("服務帳戶 JSON 格式無效。");
        return new(clientEmail, privateKey);
    }

    private static string Base64Url(byte[] value) => Convert.ToBase64String(value).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    private sealed record ServiceAccountCredential(string ClientEmail, string PrivateKey);
    private sealed record AccessToken(string Value, DateTimeOffset ExpiresAtUtc, string CacheKey);
}

public sealed class GoogleWorkspaceUnavailableException(string message, Exception? innerException = null)
    : Exception(message, innerException);

public static class GoogleWorkspaceConfiguration
{
    public static void Validate(GoogleAuthOptions options, string? publicBaseUrl = null, PathString? requestPathBase = null)
    {
        var domain = options.Domain.Trim().ToLowerInvariant();
        if (domain.Length == 0 || domain.Contains('@') || Uri.CheckHostName(domain) != UriHostNameType.Dns)
            throw new InvalidDataException("Google Workspace 網域設定無效。");
        var group = NormalizeEmail(options.Group, "Google 授權群組");
        var delegated = NormalizeEmail(options.DelegatedAdminEmail, "Google 委派帳號");
        if (!HasDomain(group, domain) || !HasDomain(delegated, domain))
            throw new InvalidDataException("Google 群組與委派帳號必須屬於設定的 Workspace 網域。");
        if (string.IsNullOrWhiteSpace(options.ClientId) || string.IsNullOrWhiteSpace(options.ClientSecret))
            throw new InvalidDataException("Google OAuth Client 設定不完整。");
        if (string.IsNullOrWhiteSpace(options.CallbackPath) || !options.CallbackPath.StartsWith('/')
            || options.CallbackPath.Contains('?') || options.CallbackPath.Contains('#'))
            throw new InvalidDataException("Google OAuth CallbackPath 設定無效。");
        if (!Uri.TryCreate(options.RedirectUri, UriKind.Absolute, out var redirect)
            || (redirect.Scheme != Uri.UriSchemeHttps && !(redirect.Scheme == Uri.UriSchemeHttp && redirect.IsLoopback))
            || !redirect.AbsolutePath.EndsWith(options.CallbackPath, StringComparison.Ordinal)
            || !string.IsNullOrEmpty(redirect.Query) || !string.IsNullOrEmpty(redirect.Fragment))
            throw new InvalidDataException("Google OAuth RedirectUri 必須是符合 CallbackPath 的 HTTPS 網址；本機測試可使用 HTTP localhost。");
        if (publicBaseUrl is not null)
        {
            if (!Uri.TryCreate(publicBaseUrl, UriKind.Absolute, out var publicBase)
                || !string.Equals(redirect.GetLeftPart(UriPartial.Authority), publicBase.GetLeftPart(UriPartial.Authority), StringComparison.OrdinalIgnoreCase)
                || redirect.AbsolutePath != publicBase.AbsolutePath.TrimEnd('/') + options.CallbackPath)
                throw new InvalidDataException("Google 回呼網址必須包含公開站台的完整基底路徑。");
        }
        if (requestPathBase is { } pathBase && !string.Equals(redirect.AbsolutePath, Services.ApplicationPath.Url(pathBase, options.CallbackPath), StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Google 回呼網址與目前 IIS 應用程式路徑不符。");
        if (string.IsNullOrWhiteSpace(options.ServiceAccountCredentialsPath)
            || !Path.IsPathFullyQualified(options.ServiceAccountCredentialsPath)
            || !File.Exists(options.ServiceAccountCredentialsPath))
            throw new InvalidDataException("Google 服務帳戶 JSON 路徑不存在或不是完整路徑。");
    }

    public static string NormalizeEmail(string? value, string fieldName)
    {
        var email = value?.Trim().ToLowerInvariant() ?? string.Empty;
        var at = email.IndexOf('@');
        if (at <= 0 || at != email.LastIndexOf('@') || at == email.Length - 1 || email.Any(char.IsWhiteSpace))
            throw new InvalidDataException($"{fieldName}格式無效。");
        return email;
    }

    public static bool HasDomain(string email, string domain) =>
        email.EndsWith("@" + domain, StringComparison.OrdinalIgnoreCase);
}
