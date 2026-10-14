using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.Components;

namespace Report.Web.Services;

public static class ApplicationPath
{
    public static string Url(PathString pathBase, string route = "/")
    {
        var suffixIndex = route.IndexOfAny(['?', '#']);
        var suffix = suffixIndex < 0 ? "" : route[suffixIndex..];
        var path = suffixIndex < 0 ? route : route[..suffixIndex];
        return pathBase.ToUriComponent().TrimEnd('/') + new PathString("/" + path.TrimStart('/')).ToUriComponent() + suffix;
    }

    public static string Relative(PathString pathBase, string path)
    {
        if (string.IsNullOrEmpty(path)) return path;
        var suffixIndex = path.IndexOfAny(['?', '#']);
        var suffix = suffixIndex < 0 ? "" : path[suffixIndex..];
        path = Uri.UnescapeDataString(suffixIndex < 0 ? path : path[..suffixIndex]);
        var prefix = pathBase.Value?.TrimEnd('/') ?? "";
        if (prefix.Length == 0 || !new PathString(path).StartsWithSegments(prefix, StringComparison.OrdinalIgnoreCase))
            return path + suffix;
        return (path[prefix.Length..] is { Length: > 0 } value ? value : "/") + suffix;
    }

    public static string CookieName(string name, PathString pathBase) =>
        name.TrimEnd('.') + "." + Convert.ToHexString(SHA256.HashData(
            Encoding.UTF8.GetBytes((pathBase.Value ?? "").ToLowerInvariant())))[..16];

    public static bool IsReturnUrl(string? url, PathString pathBase)
    {
        if (string.IsNullOrWhiteSpace(url) || url.Any(char.IsControl) || url.Contains('\\')
            || !url.StartsWith('/') || url.StartsWith("//")) return false;
        var path = url.Split('?', '#')[0];
        for (var i = 0; i < 4; i++)
        {
            var decoded = Uri.UnescapeDataString(path);
            if (decoded == path) break;
            path = decoded;
        }
        if (path.Contains('%') || path.Contains('\\') || path.Contains('?') || path.Contains('#')
            || path.StartsWith("//") || path.Split('/').Any(segment => segment is "." or "..")) return false;
        var prefix = pathBase.Value?.TrimEnd('/') ?? "";
        if (prefix.Length > 0 && !new PathString(path).StartsWithSegments(prefix, StringComparison.OrdinalIgnoreCase))
            return false;
        var relative = Relative(pathBase, path);
        // A root-mounted instance must not accept a sibling application's URL either.
        var first = relative.TrimStart('/').Split('/')[0];
        return first.Length == 0 || new[] { "files", "manage", "admin", "download", "login", "auth", "Error", "not-found", "index.htm" }
            .Contains(first, StringComparer.OrdinalIgnoreCase);
    }
}

public sealed class ApplicationUrls(NavigationManager navigation)
{
    public PathString PathBase => new(Uri.UnescapeDataString(new Uri(navigation.BaseUri).AbsolutePath.TrimEnd('/')));
    public string BasePath => ApplicationPath.Url(PathBase);
    public string Url(string route) => navigation.ToAbsoluteUri(route.TrimStart('/')).PathAndQuery;
    public string CurrentRelativePath => "/" + navigation.ToBaseRelativePath(navigation.Uri).Split('?', '#')[0];
}
