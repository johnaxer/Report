using System.Security.Claims;
using Microsoft.Extensions.Options;
using Report.Web.Options;
using Report.Web.Services;

namespace Report.Web.Authentication;

public sealed record GoogleSignInDecision(
    bool Succeeded,
    string? UserId = null,
    string? DisplayName = null,
    string? Role = null,
    string ReasonCode = "InvalidGoogleIdentity")
{
    public static GoogleSignInDecision Failure(string reasonCode, string? userId = null) =>
        new(false, userId, ReasonCode: reasonCode);
}

public sealed class GoogleWorkspaceSignInService(
    IOptionsMonitor<ReportOptions> settings,
    IGoogleWorkspaceGroupAuthorizer groups,
    AdministratorStore administrators,
    ILogger<GoogleWorkspaceSignInService> logger)
{
    public async Task<GoogleSignInDecision> AuthenticateAsync(ClaimsPrincipal googlePrincipal, CancellationToken cancellationToken)
    {
        var options = settings.CurrentValue.GoogleAuth;
        if (!options.Enabled) return GoogleSignInDecision.Failure("GoogleDisabled");

        try
        {
            GoogleWorkspaceConfiguration.Validate(options, settings.CurrentValue.PublicBaseUrl);
        }
        catch (InvalidDataException ex)
        {
            logger.LogWarning(ex, "Google authentication configuration is invalid.");
            return GoogleSignInDecision.Failure("GoogleConfigurationInvalid");
        }

        var email = googlePrincipal.FindFirstValue("email") ?? googlePrincipal.FindFirstValue(ClaimTypes.Email);
        var hostedDomain = googlePrincipal.FindFirstValue("hd");
        var verified = googlePrincipal.FindFirstValue("email_verified");
        if (!bool.TryParse(verified, out var emailVerified) || !emailVerified || string.IsNullOrWhiteSpace(email))
            return GoogleSignInDecision.Failure("GoogleEmailUnverified");

        string normalizedEmail;
        try { normalizedEmail = GoogleWorkspaceConfiguration.NormalizeEmail(email, "Google 登入 Email"); }
        catch (InvalidDataException) { return GoogleSignInDecision.Failure("GoogleEmailInvalid"); }
        var domain = options.Domain.Trim().ToLowerInvariant();
        var separator = normalizedEmail.LastIndexOf('@');
        var userId = normalizedEmail[..separator];
        if (!string.Equals(hostedDomain?.Trim(), domain, StringComparison.OrdinalIgnoreCase)
            || !GoogleWorkspaceConfiguration.HasDomain(normalizedEmail, domain))
            return GoogleSignInDecision.Failure("GoogleDomainMismatch", userId);

        try
        {
            if (!await groups.IsMemberAsync(normalizedEmail, cancellationToken))
                return GoogleSignInDecision.Failure("GoogleGroupMembershipDenied", userId);
        }
        catch (Exception ex) when (ex is GoogleWorkspaceUnavailableException or HttpRequestException or TaskCanceledException)
        {
            logger.LogWarning(ex, "Google Workspace group authorization was unavailable.");
            return GoogleSignInDecision.Failure("GoogleGroupLookupFailed", userId);
        }

        var administrator = administrators.FindByUserId(userId);
        var role = administrator?.UserRole ?? "User";
        var googleName = googlePrincipal.FindFirstValue("name") ?? googlePrincipal.FindFirstValue(ClaimTypes.Name);
        var displayName = !string.IsNullOrWhiteSpace(administrator?.UserName)
            ? administrator.UserName!
            : !string.IsNullOrWhiteSpace(googleName) ? googleName.Trim() : userId;
        return new(true, userId, displayName, role, "OK");
    }
}
