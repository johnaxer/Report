using Microsoft.AspNetCore.Identity;

namespace Report.Web.Authentication;

public interface IStudentPasswordHashVerifier
{
    StudentPasswordHashVerification Verify(string userId, string storedHash, string password);
}

public readonly record struct StudentPasswordHashVerification(bool Succeeded);

public sealed class StudentPasswordHashVerifier(
    IPasswordHasher<string> passwordHasher) : IStudentPasswordHashVerifier
{
    public StudentPasswordHashVerification Verify(string userId, string storedHash, string password)
    {
        if (string.IsNullOrWhiteSpace(userId) || string.IsNullOrWhiteSpace(storedHash)
            || string.IsNullOrEmpty(password))
            return new(false);

        try
        {
            var result = passwordHasher.VerifyHashedPassword(userId, storedHash, password);
            return new(result != PasswordVerificationResult.Failed);
        }
        catch (FormatException)
        {
            return new(false);
        }
    }
}
