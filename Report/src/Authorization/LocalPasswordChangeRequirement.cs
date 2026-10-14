using System.Security.Claims;
using Microsoft.AspNetCore.Authorization;
using Report.Web.Services;

namespace Report.Web.Authorization;

public sealed class LocalPasswordChangeRequirement : IAuthorizationRequirement;

public sealed class LocalPasswordChangeHandler(AdministratorStore administrators)
    : AuthorizationHandler<LocalPasswordChangeRequirement>
{
    public static bool CanChange(ClaimsPrincipal user, AdministratorRecord? administrator) =>
        user.Identity?.IsAuthenticated == true
        && user.FindFirstValue("report:source") == "local"
        && administrator is { UserAuthType: "local" }
        && string.Equals(user.FindFirstValue(ClaimTypes.NameIdentifier), administrator.UserId, StringComparison.OrdinalIgnoreCase)
        && AdministratorRoles.IsValid(administrator.UserRole);

    protected override Task HandleRequirementAsync(AuthorizationHandlerContext context, LocalPasswordChangeRequirement requirement)
    {
        var userId = context.User.FindFirstValue(ClaimTypes.NameIdentifier);
        if (!string.IsNullOrWhiteSpace(userId) && CanChange(context.User, administrators.FindByUserId(userId)))
            context.Succeed(requirement);
        return Task.CompletedTask;
    }
}
