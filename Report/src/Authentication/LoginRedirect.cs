using Report.Web.Services;

namespace Report.Web.Authentication;

public static class LoginRedirect
{
    public static string SafeReturnUrl(string? returnUrl, string fallback = "/", PathString pathBase = default) =>
        ApplicationPath.IsReturnUrl(returnUrl, pathBase) ? ApplicationPath.Url(pathBase, ApplicationPath.Relative(pathBase, returnUrl!)) :
            string.IsNullOrEmpty(fallback) ? "" : ApplicationPath.Url(pathBase, fallback);

    public static string WithError(string? returnUrl, PathString pathBase = default)
    {
        var safe = SafeReturnUrl(returnUrl, "", pathBase);
        return $"{ApplicationPath.Url(pathBase, "/login")}?error=1&returnUrl={Uri.EscapeDataString(safe)}";
    }

    public static string AfterRoleRefresh(string? returnUrl, string? role, PathString pathBase = default)
    {
        var fallback = role is Services.AdministratorRoles.SuperAdministrator or Services.AdministratorRoles.Administrator
            ? "/manage/files" : "/files";
        var safe = SafeReturnUrl(returnUrl, fallback, pathBase);
        var path = ApplicationPath.Relative(pathBase, safe.Split('?', '#')[0]).TrimEnd('/');
        if (role == Services.AdministratorRoles.Administrator && new PathString(path).StartsWithSegments("/admin"))
            return ApplicationPath.Url(pathBase, "/manage/files");
        if (role is not (Services.AdministratorRoles.SuperAdministrator or Services.AdministratorRoles.Administrator)
            && (new PathString(path).StartsWithSegments("/admin") || new PathString(path).StartsWithSegments("/manage")))
            return ApplicationPath.Url(pathBase, "/files");
        return safe;
    }
}
