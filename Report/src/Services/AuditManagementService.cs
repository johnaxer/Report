using System.Security.Claims;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Components.Authorization;

namespace Report.Web.Services;

public sealed class AuditManagementService(AuditLogService audit, TimeDisplayService time,
    AuthenticationStateProvider authentication, IAuthorizationService authorization)
{
    private async Task<(string ActorUserId, bool CanViewAll)> QueryAccessAsync()
    {
        var user = (await authentication.GetAuthenticationStateAsync()).User;
        if (!(await authorization.AuthorizeAsync(user, null, "AuditRecords")).Succeeded)
            throw new UnauthorizedAccessException();
        var actorUserId = user.FindFirstValue(ClaimTypes.NameIdentifier);
        if (string.IsNullOrWhiteSpace(actorUserId)) throw new UnauthorizedAccessException();
        var canViewAll = (await authorization.AuthorizeAsync(user, null, "AuditRecordsAdministration")).Succeeded;
        return (actorUserId, canViewAll);
    }

    private async Task<string> AdministrationActorAsync()
    {
        var user = (await authentication.GetAuthenticationStateAsync()).User;
        if (!(await authorization.AuthorizeAsync(user, null, "AuditRecordsAdministration")).Succeeded)
            throw new UnauthorizedAccessException();
        return user.FindFirstValue(ClaimTypes.NameIdentifier) ?? throw new UnauthorizedAccessException();
    }

    public async Task<AuditPage> QueryAsync(DateOnly date, int page, int pageSize)
    {
        var access = await QueryAccessAsync();
        return await audit.QueryAsync(date, time.CurrentTimeZone, page, pageSize,
            access.CanViewAll ? null : item => IsVisibleTo(item, access.ActorUserId));
    }

    public async Task<AuditCleanupPreview> PreviewCleanupAsync()
    {
        await AdministrationActorAsync();
        return await audit.PreviewCleanupAsync(DateTime.UtcNow);
    }

    public async Task<AuditCleanupResult> CleanupAsync()
    {
        var actor = await AdministrationActorAsync();
        return await audit.CleanupAsync(DateTime.UtcNow, actor, null);
    }

    public async Task<string> DetailAsync(AuditEvent item)
    {
        var access = await QueryAccessAsync();
        if (!access.CanViewAll && !IsVisibleTo(item, access.ActorUserId))
            throw new UnauthorizedAccessException();
        return AuditLogService.FormatJson(item);
    }

    private static bool IsVisibleTo(AuditEvent item, string actorUserId) =>
        string.Equals(item.ActorUserId, actorUserId, StringComparison.OrdinalIgnoreCase)
        || (string.Equals(item.EventType, "Authentication", StringComparison.OrdinalIgnoreCase)
            && string.Equals(item.Operation, "Login", StringComparison.OrdinalIgnoreCase)
            && !string.Equals(item.Result, "Success", StringComparison.OrdinalIgnoreCase)
            && string.Equals(item.Target, actorUserId, StringComparison.OrdinalIgnoreCase));
}
