using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.Options;
using Report.Web.Options;
using Report.Web.Services;

namespace Report.Web.Authentication;

public interface IStudentPasswordSignInService
{
    ValueTask<StudentSignInDecision> AuthenticateAsync(
        PasswordLoginRequest request,
        CancellationToken cancellationToken = default);
}

public sealed record StudentSignInDecision(bool Succeeded, string DisplayName = "")
{
    public static StudentSignInDecision Failed { get; } = new(false);
}

public sealed class PasswordSignInService(
    AdministratorStore administrators,
    ICurrentPasswordVerifier pop3,
    IStudentPasswordSignInService students,
    IOptionsMonitor<ReportOptions> options,
    ILogger<PasswordSignInService> logger) : IPasswordSignInService
{
    public async ValueTask<SignInDecision> AuthenticateAsync(
        PasswordLoginRequest request,
        CancellationToken cancellationToken = default)
    {
        var userId = request.UserId.Trim();
        if (!IsValidUserId(userId) || string.IsNullOrEmpty(request.Password)
            || request.Password.Length > 255 || request.Password.Any(char.IsControl))
            return SignInDecision.Failed;

        AdministratorRecord? administrator;
        try
        {
            administrator = administrators.FindByUserId(userId);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogError(ex, "Administrator directory lookup failed during sign-in.");
            return SignInDecision.Failed;
        }

        var currentOptions = options.CurrentValue;
        if (administrator?.UserAuthType == "local")
        {
            try
            {
                return PassphraseMatches(request.Passphrase, currentOptions.LoginSecurity.Passphrase)
                    && administrators.VerifyLocalPassword(userId, request.Password)
                    ? Success(administrator, "local")
                    : SignInDecision.Failed;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogError(ex, "Local password verification failed because the administrator directory is unavailable.");
                return SignInDecision.Failed;
            }
        }

        var studentEnabled = currentOptions.StudentAuth.Enabled;
        var pop3Succeeded = false;
        if (PassphraseMatches(request.Passphrase, currentOptions.LoginSecurity.Passphrase))
        {
            try
            {
                pop3Succeeded = await pop3.VerifyAsync(userId, request.Password, cancellationToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogWarning(ex, "POP3 authentication did not complete for user {UserId}.", userId);
            }
        }

        if (pop3Succeeded)
            return administrator is null
                ? new(true, userId, userId, "User", "pop3")
                : Success(administrator, "pop3");

        if (!studentEnabled)
            return SignInDecision.Failed;

        try
        {
            var studentRequest = new PasswordLoginRequest
            {
                UserId = userId,
                Password = request.Password,
                Passphrase = request.Passphrase
            };
            var student = await students.AuthenticateAsync(studentRequest, cancellationToken);
            return student.Succeeded
                ? new(true, userId, string.IsNullOrWhiteSpace(student.DisplayName) ? userId : student.DisplayName, "User", "student")
                : SignInDecision.Failed;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogError(ex, "Student authentication is unavailable.");
            return SignInDecision.Failed;
        }
    }

    private static SignInDecision Success(AdministratorRecord administrator, string source) =>
        new(true, administrator.UserId,
            string.IsNullOrWhiteSpace(administrator.UserName) ? administrator.UserId : administrator.UserName,
            administrator.UserRole, source);

    private static bool IsValidUserId(string value) =>
        value.Length is > 0 and <= 30 && !value.Contains('@') && !value.Any(char.IsControl);

    private static bool PassphraseMatches(string supplied, string configured)
    {
        if (string.IsNullOrEmpty(configured)) return false;
        Span<byte> suppliedHash = stackalloc byte[32];
        Span<byte> configuredHash = stackalloc byte[32];
        SHA256.HashData(Encoding.UTF8.GetBytes(supplied), suppliedHash);
        SHA256.HashData(Encoding.UTF8.GetBytes(configured), configuredHash);
        return CryptographicOperations.FixedTimeEquals(suppliedHash, configuredHash);
    }
}
