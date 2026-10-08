using System.Security.Claims;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Components.Authorization;

namespace Report.Web.Services;

public sealed partial class AdministratorManagementService(
    AdministratorStore store,
    AuthenticationStateProvider authentication,
    IAuthorizationService authorization,
    SystemSettingsStore settings,
    AuditLogService audit,
    RoleChangeNotifier notifier,
    IWebHostEnvironment environment,
    IConfiguration configuration)
{
    public async Task<(AdministratorActor Actor, AdministratorPage Page)> SearchAsync(string? term, string? role, int page)
    {
        var actor = await ActorAsync();
        return (actor, store.Search(term, role, page));
    }

    public async Task<AdministratorRecord> AddAsync(AdministratorInput input, CancellationToken cancellationToken = default)
    {
        var actor = await ActorAsync();
        var operationId = Guid.CreateVersion7();
        try
        {
            var normalized = Validate(input, creating: true);
            var result = await store.AddAsync(normalized, cancellationToken);
            await audit.WriteAsync(new AuditEntry(actor.UserId, "Administrator", "Add", result.UserId, "Success", "OK",
                TargetUserId: result.UserId, RoleAfter: result.UserRole, OperationId: operationId));
            notifier.Notify(result.UserId);
            return result;
        }
        catch (Exception ex)
        {
            await audit.WriteAsync(new AuditEntry(actor.UserId, "Administrator", "Add", input.UserId, "Failed", AuditLogService.Reason(ex),
                TargetUserId: input.UserId, OperationId: operationId));
            throw;
        }
    }

    public async Task<AdministratorRecord> UpdateAsync(int id, AdministratorInput input, DateTime originalUpdatedAtUtc, CancellationToken cancellationToken = default)
    {
        var actor = await ActorAsync();
        var operationId = Guid.CreateVersion7();
        try
        {
        var current = store.FindById(id) ?? throw new InvalidDataException("管理員帳號不存在或已被刪除。");
        var normalized = Validate(input with { UserId = current.UserId }, creating: false, current);
        if (id == 1 && normalized.UserRole != AdministratorRoles.SuperAdministrator)
            throw new InvalidDataException("Id 為 1 的帳號不可降級。");
        if (actor.Id == id && normalized.UserRole != current.UserRole)
            throw new InvalidDataException("不可變更自己的角色。");
        if (current.UserName == normalized.UserName && current.UserRole == normalized.UserRole
            && current.Description == normalized.Description && current.UserAuthType == normalized.UserAuthType
            && normalized.Password is null)
            throw new InvalidDataException("資料沒有變更。");
        var result = await store.UpdateAsync(id, normalized, originalUpdatedAtUtc, cancellationToken);
        await audit.WriteAsync(new AuditEntry(actor.UserId, "Administrator", current.UserRole == result.UserRole ? "Update" : "ChangeRole",
            result.UserId, "Success", "OK", TargetUserId: result.UserId, RoleBefore: current.UserRole, RoleAfter: result.UserRole,
            OperationId: operationId));
        notifier.Notify(result.UserId);
        return result;
        }
        catch (Exception ex)
        {
            await audit.WriteAsync(new AuditEntry(actor.UserId, "Administrator", "Update", input.UserId, "Failed", AuditLogService.Reason(ex),
                TargetUserId: input.UserId, OperationId: operationId));
            throw;
        }
    }

    public async Task DeleteAsync(int id, DateTime originalUpdatedAtUtc, string? passphrase, CancellationToken cancellationToken = default)
    {
        var actor = await ActorAsync();
        var operationId = Guid.CreateVersion7();
        try
        {
        var target = store.FindById(id) ?? throw new InvalidDataException("管理員帳號不存在或已被刪除。");
        if (id == 1) throw new InvalidDataException("Id 為 1 的帳號不可刪除。");
        if (actor.Id == id) throw new InvalidDataException("不可刪除自己的帳號。");
        if (target.UserRole == AdministratorRoles.SuperAdministrator)
        {
            if (string.IsNullOrEmpty(passphrase)) throw new InvalidDataException("請輸入通關密語。");
            if (!settings.MatchesPassphrase(passphrase)) throw new InvalidDataException("通關密語不正確，未刪除帳號。");
        }
        await store.DeleteAsync(id, originalUpdatedAtUtc, cancellationToken);
        await audit.WriteAsync(new AuditEntry(actor.UserId, "Administrator", "Delete", target.UserId, "Success", "OK",
            TargetUserId: target.UserId, RoleBefore: target.UserRole, OperationId: operationId));
        notifier.Notify(target.UserId);
        }
        catch (Exception ex)
        {
            await audit.WriteAsync(new AuditEntry(actor.UserId, "Administrator", "Delete", id.ToString(), "Failed", AuditLogService.Reason(ex),
                OperationId: operationId));
            throw;
        }
    }

    private async Task<AdministratorActor> ActorAsync()
    {
        var user = (await authentication.GetAuthenticationStateAsync()).User;
        if (!(await authorization.AuthorizeAsync(user, null, "ManagementPreview")).Succeeded) throw new UnauthorizedAccessException();
        if (user.Identity?.IsAuthenticated == true)
        {
            var userId = user.FindFirstValue(ClaimTypes.NameIdentifier) ?? throw new UnauthorizedAccessException();
            var record = store.FindByUserId(userId);
            if (record?.UserRole != AdministratorRoles.SuperAdministrator) throw new UnauthorizedAccessException();
            return new(record.Id, record.UserId, record.UserRole);
        }
        if (environment.IsDevelopment() && configuration.GetValue<bool>("Report:Development:AllowAnonymousFileBrowsing"))
        {
            var record = store.FindById(1) ?? throw new UnauthorizedAccessException();
            return new(record.Id, record.UserId, record.UserRole, true);
        }
        throw new UnauthorizedAccessException();
    }

    private static AdministratorInput Validate(AdministratorInput input, bool creating, AdministratorRecord? current = null)
    {
        var userId = input.UserId.Trim();
        var name = input.UserName.Trim();
        var description = input.Description.Trim();
        if (creating && !UserIdPattern().IsMatch(userId)) throw new InvalidDataException("帳號限 1–30 個英文字母、數字、句點、底線或連字號。");
        if (name.Length > 50) throw new InvalidDataException("姓名不可超過 50 個字元。");
        if (!AdministratorRoles.IsValid(input.UserRole)) throw new InvalidDataException("角色必須是管理員或超級管理員。");
        AdministratorAuthentication.Validate(input,
            passwordRequired: input.UserAuthType == "local" && (creating || current?.UserAuthType != "local"));
        return new(userId, name, input.UserRole, description,
            input.UserAuthType,
            input.UserAuthType == "local" && !string.IsNullOrEmpty(input.Password) ? input.Password : null,
            input.UserAuthType == "local" && !string.IsNullOrEmpty(input.Password) ? input.PasswordConfirmation : null);
    }

    [GeneratedRegex("^[A-Za-z0-9._-]{1,30}$", RegexOptions.CultureInvariant)]
    private static partial Regex UserIdPattern();
}
