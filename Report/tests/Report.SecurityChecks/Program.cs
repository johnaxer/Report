using System.Text;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.Caching.Distributed;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Logging.Abstractions;
using System.Security.Claims;
using Report.Web.Services;
using Report.Web.Authentication;
using Report.Web.Options;
using Report.Web.Authorization;

var checks = 0;
void Check(bool condition, string description)
{
    if (!condition) throw new InvalidOperationException(description);
    checks++;
    Console.WriteLine("PASS " + description);
}

using var captcha = new CaptchaService(new FixedCodeGenerator("A2B3C4"));
foreach (var password in new[] { "Abcdef12", "Abcdefg!", "ABCDEF1!", "abcdef1!", "Abcdef1!" })
{
    LocalPasswordPolicy.Validate(password, password);
    Check(true, "password accepts each combination of three or four categories: " + password);
}
foreach (var password in new[] { "Abcd1!", "abcdefgh", "ABCDEFGH", "12345678", "!!!!@@@@", "Abcdefgh",
    "abcdef12", "ABCDEF12", "abcd中文12", "abcd 123", "Abcdef1!\n", new string('A', 254) + "a1" })
    CheckThrows(() => LocalPasswordPolicy.Validate(password, password), "password rejects insufficient length/categories or invalid characters");
CheckThrows(() => LocalPasswordPolicy.Validate(null, null), "missing new password is rejected");
CheckThrows(() => LocalPasswordPolicy.Validate("Abcdef1!", "Different1!"), "password confirmation mismatch is rejected");
LocalPasswordPolicy.Validate(" Abcdef1! ", " Abcdef1! ");
Check(true, "valid passwords preserve leading and trailing spaces");
var passwordUser = new ClaimsPrincipal(new ClaimsIdentity([
    new Claim(ClaimTypes.NameIdentifier, "local-admin"), new Claim("report:source", "local")], "test"));
var localAdmin = new AdministratorRecord(10, "local-admin", "", AdministratorRoles.Administrator, "", DateTime.UtcNow, DateTime.UtcNow, "local");
Check(LocalPasswordChangeHandler.CanChange(passwordUser, localAdmin), "local administrator may change own password");
Check(LocalPasswordChangeHandler.CanChange(passwordUser, localAdmin with { UserRole = AdministratorRoles.SuperAdministrator }),
    "local super administrator may change own password");
Check(!LocalPasswordChangeHandler.CanChange(passwordUser, localAdmin with { UserAuthType = "pop3" })
    && !LocalPasswordChangeHandler.CanChange(passwordUser, localAdmin with { UserRole = "User" })
    && !LocalPasswordChangeHandler.CanChange(passwordUser, localAdmin with { UserId = "another-admin" })
    && !LocalPasswordChangeHandler.CanChange(passwordUser, null)
    && !LocalPasswordChangeHandler.CanChange(new ClaimsPrincipal(new ClaimsIdentity()), localAdmin),
    "POP3, revoked role, different account, deleted account and anonymous preview cannot change password");
foreach (var source in new[] { "pop3", "GoogleWorkspace", "student" })
{
    var otherSource = new ClaimsPrincipal(new ClaimsIdentity([
        new Claim(ClaimTypes.NameIdentifier, "local-admin"), new Claim("report:source", source)], "test"));
    Check(!LocalPasswordChangeHandler.CanChange(otherSource, localAdmin), "non-local session cannot change local password");
}
var first = captcha.CreateChallenge();
Check(first.Token.Length >= 40, "challenge uses an opaque high-entropy token");
Check(first.PngBytes.AsSpan(0, 8).SequenceEqual(new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 }), "challenge is a PNG image");
Check(!Encoding.ASCII.GetString(first.PngBytes).Contains("A2B3C4", StringComparison.Ordinal), "PNG does not contain plaintext answer");
Check(captcha.ValidateAndConsume(first.Token, "a2b3c4"), "answer comparison is case-insensitive");
Check(!captcha.ValidateAndConsume(first.Token, "A2B3C4"), "challenge is single-use");

var second = captcha.CreateChallenge();
Check(!captcha.ValidateAndConsume(second.Token, "WRONG2"), "wrong answer is rejected");
Check(!captcha.ValidateAndConsume(second.Token, "A2B3C4"), "wrong attempt consumes challenge");
Check(!captcha.ValidateAndConsume(null, "A2B3C4"), "missing token is rejected");
Check(!captcha.ValidateAndConsume("invalid", null), "missing answer is rejected");

using var shortCaptcha = new CaptchaService(new FixedCodeGenerator("A2B3"));
var shortChallenge = shortCaptcha.CreateChallenge();
Check(shortCaptcha.ValidateAndConsume(shortChallenge.Token, "a2b3"), "four-character CAPTCHA is accepted case-insensitively");
var generatedLengths = Enumerable.Range(0, 256)
    .Select(_ => new CryptographicCaptchaCodeGenerator().CreateCode().Length)
    .ToArray();
Check(generatedLengths.All(length => length is >= 4 and <= 6), "generated CAPTCHA length stays between four and six");
Check(generatedLengths.Distinct().Order().SequenceEqual(new[] { 4, 5, 6 }), "generator produces four, five, and six character challenges");

Check(LoginRedirect.SafeReturnUrl("/manage/files", "/files") == "/manage/files", "local return URL is preserved");
Check(LoginRedirect.SafeReturnUrl("https://example.invalid", "/files") == "/files", "external return URL is rejected");
Check(LoginRedirect.SafeReturnUrl("//example.invalid", "/manage/files") == "/manage/files", "scheme-relative return URL is rejected");
Check(LoginRedirect.AfterRoleRefresh("/admin/settings?tab=security", AdministratorRoles.Administrator) == "/manage/files",
    "administrator role refresh leaves a super-administrator page");
Check(LoginRedirect.AfterRoleRefresh("/manage/files", "User") == "/files",
    "user role refresh leaves a management page");
Check(LoginRedirect.AfterRoleRefresh("/files?page=2", "User") == "/files?page=2",
    "role refresh preserves an allowed local return URL");
Check(LoginRedirect.AfterRoleRefresh("https://example.invalid", AdministratorRoles.SuperAdministrator) == "/manage/files",
    "role refresh rejects an external return URL");

var sessionNow = new DateTimeOffset(2026, 10, 3, 0, 0, 0, TimeSpan.Zero);
var sessionProperties = SessionLifetime.CreateProperties(sessionNow);
Check(sessionProperties.IsPersistent == false && sessionProperties.AllowRefresh == true,
    "authentication session remains non-persistent and can renew after meaningful activity");
Check(sessionProperties.ExpiresUtc == sessionNow.AddMinutes(30), "session idle expiration is thirty minutes");
Check(SessionLifetime.TryGetAbsoluteExpiration(sessionProperties, out var absoluteExpiration)
    && absoluteExpiration == sessionNow.AddHours(2), "session absolute expiration is two hours");
Check(SessionLifetime.IsMeaningfulRequest("/files") && SessionLifetime.IsMeaningfulRequest("/auth/activity")
    && !SessionLifetime.IsMeaningfulRequest("/_blazor") && !SessionLifetime.IsMeaningfulRequest("/auth/refresh-session"),
    "only meaningful application requests renew idle time");

var credentialPath = Path.GetTempFileName();
try
{
    var googleOptions = new GoogleAuthOptions
    {
        Domain = "school.edu.tw",
        Group = "report-users@school.edu.tw",
        ClientId = "client.apps.googleusercontent.com",
        ClientSecret = "test-only-secret",
        CallbackPath = "/signin-google",
        RedirectUri = "http://localhost:5055/signin-google",
        ServiceAccountCredentialsPath = credentialPath,
        DelegatedAdminEmail = "report-api@school.edu.tw"
    };
    GoogleWorkspaceConfiguration.Validate(googleOptions);
    Check(true, "valid Google Workspace deployment settings are accepted");
    googleOptions.Group = "report-users@other.example";
    CheckThrows(() => GoogleWorkspaceConfiguration.Validate(googleOptions),
        "Google authorization group outside the configured domain is rejected");
    googleOptions.Group = "report-users@school.edu.tw";
    googleOptions.RedirectUri = "http://report.school.edu.tw/signin-google";
    CheckThrows(() => GoogleWorkspaceConfiguration.Validate(googleOptions),
        "non-local Google redirect URI requires HTTPS");
}
finally { File.Delete(credentialPath); }

var roleChanges = new RoleChangeNotifier(NullLogger<RoleChangeNotifier>.Instance);
var delivered = false;
roleChanges.Changed += _ => throw new InvalidOperationException("subscriber failure");
roleChanges.Changed += id => delivered = id == "role-user";
roleChanges.Notify("role-user");
Check(delivered, "one failed role-change subscriber does not block other circuits");

var passwordHasher = new PasswordHasher<string>();
var studentPasswords = new StudentPasswordHashVerifier(passwordHasher);
var studentHash = passwordHasher.HashPassword("student01", "學生測試密碼");
Check(studentPasswords.Verify("student01", studentHash, "學生測試密碼").Succeeded,
    "student password verifies through ASP.NET Core PasswordHasher");
Check(!studentPasswords.Verify("student01", studentHash, "wrong password").Succeeded,
    "incorrect student password is rejected");
Check(!studentPasswords.Verify("student01", "invalid-password-data", "學生測試密碼").Succeeded,
    "student password verifier rejects non-PasswordHasher data");

var ticketStore = new DistributedCacheTicketStore(new MemoryDistributedCache(
    Options.Create(new MemoryDistributedCacheOptions())), new EphemeralDataProtectionProvider());
var principal = new ClaimsPrincipal(new ClaimsIdentity(
    [new Claim(ClaimTypes.NameIdentifier, "session-user")], CookieAuthenticationDefaults.AuthenticationScheme));
var sessionKey = await ticketStore.StoreAsync(new AuthenticationTicket(principal,
    CookieAuthenticationDefaults.AuthenticationScheme));
Check(!sessionKey.Contains("session-user", StringComparison.Ordinal), "authentication cookie key contains no identity data");
Check((await ticketStore.RetrieveAsync(sessionKey))?.Principal.FindFirstValue(ClaimTypes.NameIdentifier) == "session-user",
    "authentication ticket is stored in the server-side session cache");
await ticketStore.RemoveAsync(sessionKey);
Check(await ticketStore.RetrieveAsync(sessionKey) is null, "sign-out can revoke the server-side authentication session");

Console.WriteLine($"Completed {checks} authentication security checks.");

void CheckThrows(Action action, string description)
{
    try { action(); }
    catch (InvalidDataException) { Check(true, description); return; }
    throw new InvalidOperationException(description);
}

sealed class FixedCodeGenerator(string code) : ICaptchaCodeGenerator
{
    public string CreateCode() => code;
}
