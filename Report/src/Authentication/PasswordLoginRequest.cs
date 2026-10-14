namespace Report.Web.Authentication;

public sealed class PasswordLoginRequest
{
    public string UserId { get; set; } = string.Empty;
    public string Password { get; set; } = string.Empty;
    public string Passphrase { get; set; } = string.Empty;
    public string VerificationCode { get; set; } = string.Empty;
    public string? ReturnUrl { get; set; }
}
