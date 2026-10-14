using System.Security.Claims;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Components.Authorization;

namespace Report.Web.Services;

public sealed class NewsManagementService(NewsStore news, AuditLogService audit,
    AuthenticationStateProvider authentication, IAuthorizationService authorization)
{
    private async Task<string> ActorAsync()
    {
        var user = (await authentication.GetAuthenticationStateAsync()).User;
        if (!(await authorization.AuthorizeAsync(user, null, "NewsManagement")).Succeeded)
            throw new UnauthorizedAccessException();
        return user.FindFirstValue(ClaimTypes.NameIdentifier) ?? throw new UnauthorizedAccessException();
    }

    public async Task<NewsSnapshot> ReadAsync()
    {
        await ActorAsync();
        return await news.ReadAsync();
    }

    public async Task<NewsSnapshot> SaveAsync(string text, string revision)
    {
        var actor = await ActorAsync();
        try
        {
            var saved = await news.SaveAsync(text, revision);
            await audit.WriteAsync(new AuditEntry(actor, "News", "Save", "News.md", "Success", "OK"));
            return saved;
        }
        catch (Exception ex)
        {
            await audit.WriteAsync(new AuditEntry(actor, "News", "Save", "News.md", "Failed", AuditLogService.Reason(ex)));
            throw;
        }
    }
}
