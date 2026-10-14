namespace Report.Web.Services;

public static class LocalPasswordPolicy
{
    public const string Rules = "密碼長度至少 8 碼，且英文大寫、英文小寫、數字、特殊符號至少涵蓋其中 3 類。";

    public static void Validate(string? password, string? confirmation)
    {
        if (string.IsNullOrEmpty(password) || password.Length < 8)
            throw new InvalidDataException(Rules);
        if (password.Length > 255 || password.Any(char.IsControl))
            throw new InvalidDataException("密碼不可超過 255 碼或包含控制字元。");
        var categories = (password.Any(c => c is >= 'A' and <= 'Z') ? 1 : 0)
            + (password.Any(c => c is >= 'a' and <= 'z') ? 1 : 0)
            + (password.Any(c => c is >= '0' and <= '9') ? 1 : 0)
            + (password.Any(c => char.IsPunctuation(c) || char.IsSymbol(c)) ? 1 : 0);
        if (categories < 3) throw new InvalidDataException(Rules);
        if (!string.Equals(password, confirmation, StringComparison.Ordinal))
            throw new InvalidDataException("兩次輸入的新密碼不一致。");
    }
}
