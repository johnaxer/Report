using System.Security.Claims;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Components.Authorization;

namespace Report.Web.Services;

public sealed class FileLinkManagementService(FileLinkService links, AuditLogService audit,
    AuthenticationStateProvider authentication, IAuthorizationService authorization)
{
    private async Task<string> ActorAsync()
    {
        var user = (await authentication.GetAuthenticationStateAsync()).User;
        if (!(await authorization.AuthorizeAsync(user, null, "ManagementPreview")).Succeeded)
            throw new UnauthorizedAccessException();
        return user.FindFirstValue(ClaimTypes.NameIdentifier) ?? "Development";
    }

    public async Task<FileLinkSummary> SummaryAsync()
    {
        await ActorAsync();
        return links.Summary();
    }

    public async Task<FileLinkPage> QueryAsync(string? search, int page, int pageSize)
    {
        await ActorAsync();
        return await links.QueryAsync(search, page, pageSize);
    }

    public async Task<FileLinkCleanupPreview> PreviewCleanupAsync()
    {
        await ActorAsync();
        return await links.PreviewCleanupAsync();
    }

    public async Task<FileLinkCleanupResult> CleanupAsync(FileLinkCleanupPreview preview)
    {
        var actor = await ActorAsync();
        try
        {
            var result = await links.CleanupAsync(preview);
            await audit.WriteAsync(new AuditEntry(actor, "FileLink", "Cleanup", "FileLinkLocations", "Success", "OK",
                Source: $"revision:{preview.Revision}; candidates:{preview.Count}",
                Destination: $"removed:{result.Removed}; remaining:{result.Remaining}"));
            return result;
        }
        catch
        {
            await audit.WriteAsync(new AuditEntry(actor, "FileLink", "Cleanup", "FileLinkLocations", "Failed", "InvalidOrUnavailable"));
            throw;
        }
    }

    public async Task<FileLinkDeleteResult> DeleteAsync(string path, string expectedVersion)
    {
        var actor = await ActorAsync();
        try
        {
            var result = await links.DeleteAsync(path, expectedVersion);
            await audit.WriteAsync(new AuditEntry(actor, "FileLink", "DeleteLocation", path, "Success", "OK",
                Source: path, Destination: $"remaining:{result.Remaining}; revision:{result.Revision}"));
            return result;
        }
        catch
        {
            await audit.WriteAsync(new AuditEntry(actor, "FileLink", "DeleteLocation", path, "Failed", "InvalidOrUnavailable",
                Source: path));
            throw;
        }
    }
}
