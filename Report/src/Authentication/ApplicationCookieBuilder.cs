using Report.Web.Services;

namespace Report.Web.Authentication;

// Options remain immutable between requests. AsyncLocal HttpContext supplies the scope.
public sealed class ApplicationCookieBuilder(string prefix, IHttpContextAccessor accessor, CookieBuilder original, Func<HttpContext, PathString?>? canonicalPathBase = null) : CookieBuilder
{
    public override string? Name
    {
        get => ApplicationPath.CookieName(prefix, accessor.HttpContext?.Request.PathBase ?? default);
        set { /* Framework defaults must not replace the application-scoped prefix. */ }
    }
    public override string? Path
    {
        get => ApplicationPath.Url(accessor.HttpContext is { } context
            ? canonicalPathBase?.Invoke(context) ?? context.Request.PathBase : default);
        set { }
    }
    public override CookieOptions Build(HttpContext context, DateTimeOffset expiresFrom)
    {
        var options = original.Build(context, expiresFrom);
        options.Path = ApplicationPath.Url(canonicalPathBase?.Invoke(context) ?? context.Request.PathBase);
        return options;
    }
}
