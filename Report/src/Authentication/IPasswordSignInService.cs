namespace Report.Web.Authentication;

public interface IPasswordSignInService
{
    ValueTask<SignInDecision> AuthenticateAsync(
        PasswordLoginRequest request,
        CancellationToken cancellationToken = default);
}

public sealed record SignInDecision(
    bool Succeeded,
    string UserId = "",
    string DisplayName = "",
    string Role = "User",
    string Source = "")
{
    public static SignInDecision Failed { get; } = new(false);
}
