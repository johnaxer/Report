using System.Security.Claims;
using Microsoft.AspNetCore.Authorization;
using Report.Web.Services;

namespace Report.Web.Authorization;

public sealed record CurrentRoleRequirement(params string[] Roles) : IAuthorizationRequirement;

public sealed class CurrentRoleHandler(
    AdministratorStore administrators,
    IWebHostEnvironment environment,
    IConfiguration configuration) : AuthorizationHandler<CurrentRoleRequirement>
{
    protected override Task HandleRequirementAsync(AuthorizationHandlerContext context, CurrentRoleRequirement requirement)
    {
        var preview = environment.IsDevelopment() && configuration.GetValue<bool>("Report:Development:AllowAnonymousFileBrowsing");
        if (preview && context.User.Identity?.IsAuthenticated != true)
        {
            context.Succeed(requirement);
            return Task.CompletedTask;
        }
        var id = context.User.FindFirstValue(ClaimTypes.NameIdentifier);
        var record = string.IsNullOrWhiteSpace(id) ? null : administrators.FindByUserId(id);
        if (record is not null && requirement.Roles.Contains(record.UserRole, StringComparer.Ordinal)) context.Succeed(requirement);
        return Task.CompletedTask;
    }
}

