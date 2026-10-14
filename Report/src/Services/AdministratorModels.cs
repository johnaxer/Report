namespace Report.Web.Services;

public static class AdministratorRoles
{
    public const string Administrator = "管理員";
    public const string SuperAdministrator = "超級管理員";
    public static readonly string[] All = [SuperAdministrator, Administrator];
    public static bool IsValid(string? value) => All.Contains(value, StringComparer.Ordinal);
}

public sealed record AdministratorRecord(
    int Id, string UserId, string UserName, string UserRole, string Description,
    DateTime CreatedAtUtc, DateTime UpdatedAtUtc, string UserAuthType);

public sealed record AdministratorPage(IReadOnlyList<AdministratorRecord> Items, int Total, int Page, int PageSize)
{
    public int PageCount => Math.Max(1, (int)Math.Ceiling(Total / (double)PageSize));
}

public sealed record AdministratorInput(string UserId, string UserName, string UserRole, string Description,
    string UserAuthType = "pop3", string? Password = null, string? PasswordConfirmation = null)
{
    public override string ToString() => $"AdministratorInput {{ UserId = {UserId}, UserAuthType = {UserAuthType} }}";
}

public static class AdministratorAuthentication
{
    public static void Validate(AdministratorInput input, bool passwordRequired)
    {
        if (input.UserAuthType is not ("local" or "pop3"))
            throw new InvalidDataException("認證方式必須是 local 或 pop3。");

        if (input.UserAuthType == "pop3") return;

        if (string.IsNullOrEmpty(input.Password))
        {
            if (passwordRequired)
                throw new InvalidDataException("請設定本機密碼，長度須為 1–255 個字元且不可含控制字元。");
            if (!string.IsNullOrEmpty(input.PasswordConfirmation))
                throw new InvalidDataException("請先輸入本機密碼。");
            return;
        }

        if (input.Password.Length > 255 || input.Password.Any(char.IsControl))
            throw new InvalidDataException("請設定本機密碼，長度須為 1–255 個字元且不可含控制字元。");
        if (!string.Equals(input.Password, input.PasswordConfirmation, StringComparison.Ordinal))
            throw new InvalidDataException("兩次輸入的本機密碼不一致。");
    }
}

public sealed record AdministratorActor(int Id, string UserId, string UserRole, bool IsDevelopmentPreview = false);

public sealed class AdministratorConflictException(string message) : InvalidOperationException(message);
