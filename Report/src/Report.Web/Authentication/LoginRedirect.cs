namespace Report.Web.Authentication;

public static class LoginRedirect
{
    public static string SafeReturnUrl(string? returnUrl, string fallback = "/") =>
        IsLocal(returnUrl) ? returnUrl! : fallback;

    public static string WithError(string? returnUrl)
    {
        var safeReturnUrl = SafeReturnUrl(returnUrl, "");
        return $"/login?error=1&returnUrl={Uri.EscapeDataString(safeReturnUrl)}";
    }

    public static string AfterRoleRefresh(string? returnUrl, string? role)
    {
        var fallback = role switch
        {
            Services.AdministratorRoles.SuperAdministrator => "/manage/files",
            Services.AdministratorRoles.Administrator => "/manage/files",
            _ => "/files"
        };
        var safe = SafeReturnUrl(returnUrl, fallback);
        var path = safe.Split('?', '#')[0].TrimEnd('/');

        if (role == Services.AdministratorRoles.Administrator
            && path.StartsWith("/admin", StringComparison.OrdinalIgnoreCase))
            return "/manage/files";
        if (role is not (Services.AdministratorRoles.SuperAdministrator or Services.AdministratorRoles.Administrator)
            && (path.StartsWith("/admin", StringComparison.OrdinalIgnoreCase)
                || path.StartsWith("/manage", StringComparison.OrdinalIgnoreCase)))
            return "/files";
        return safe;
    }

    private static bool IsLocal(string? returnUrl) =>
        !string.IsNullOrWhiteSpace(returnUrl) &&
        returnUrl[0] == '/' &&
        (returnUrl.Length == 1 || (returnUrl[1] != '/' && returnUrl[1] != '\\'));
}
