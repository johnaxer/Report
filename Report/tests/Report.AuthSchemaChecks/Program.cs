using System.Data.OleDb;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.FileProviders;
using Report.Web.Services;

var inputDatabase = Path.GetFullPath(args[0]);
var fixture = Path.Combine(Path.GetFullPath(args[1]), "output", "auth-schema-tests", Guid.NewGuid().ToString("N"));
Directory.CreateDirectory(Path.Combine(fixture, "App_Data"));
var database = Path.Combine(fixture, "App_Data", "users.accdb");
File.Copy(inputDatabase, database);
var passwordHasher = new PasswordHasher<string>();
var store = new AdministratorStore(new TestEnvironment(fixture), passwordHasher);
var first = await store.AddAsync(new("schema_test_a", "Test A", AdministratorRoles.Administrator, ""));
var second = await store.AddAsync(new("schema_test_b", "Test B", AdministratorRoles.Administrator, ""));
using var connection = new OleDbConnection($"Provider=Microsoft.ACE.OLEDB.12.0;Data Source={database}");
connection.Open();
var checks = 0;
void Check(bool value, string description) { if (!value) throw new Exception(description); checks++; Console.WriteLine("PASS " + description); }
string Value(int id, string column)
{
    // Match the application's short-lived connections; an open ACE session can cache other sessions' writes.
    connection.Close();
    connection.Open();
    using var command = new OleDbCommand($"SELECT [{column}] FROM Users WHERE Id = ?", connection);
    command.Parameters.AddWithValue("id", id);
    return (string)command.ExecuteScalar()!;
}
var hashA = Value(first.Id, "UserPassword");
var hashB = Value(second.Id, "UserPassword");
Check(IsPasswordHasherFormat(hashA), "new account stores ASP.NET Core PasswordHasher format");
Check(IsPasswordHasherFormat(hashB) && hashA != hashB, "different accounts receive independently salted hashes");
Check(Value(first.Id, "UserAuthType") == "pop3", "new account preserves POP3 default");
await store.UpdateAsync(first.Id, new(first.UserId, "Updated", first.UserRole, ""), first.UpdatedAtUtc);
Check(Value(first.Id, "UserPassword") == hashA && Value(first.Id, "UserAuthType") == "pop3", "ordinary administrator update preserves authentication fields");
foreach (var assignment in new[] { "UserAuthType='other'", "UserAuthType=Null", "UserPassword='plaintext'", "UserPassword=Null" })
{
    using var transaction = connection.BeginTransaction();
    using var command = new OleDbCommand($"UPDATE Users SET {assignment} WHERE Id = ?", connection, transaction);
    command.Parameters.AddWithValue("id", first.Id);
    var rejected = false;
    try { command.ExecuteNonQuery(); } catch (OleDbException) { rejected = true; }
    finally { transaction.Rollback(); }
    Check(rejected, "OLE DB rejects invalid authentication field assignment");
}
Check(store.Search("schema_test_", "", 1).Total == 2, "administrator search still works");
var localInput = new AdministratorInput("local_test", "Local", AdministratorRoles.Administrator, "", "local", " 本機Test123 ", " 本機Test123 ");
var local = await store.AddAsync(localInput);
var expectedHash = Value(local.Id, "UserPassword");
Check(Value(local.Id, "UserAuthType") == "local" &&
      passwordHasher.VerifyHashedPassword(local.UserId, expectedHash, localInput.Password!) != PasswordVerificationResult.Failed,
    "local account saves selected type and verifies the exact password with PasswordHasher");
Check(store.VerifyLocalPassword(local.UserId, localInput.Password!), "local password verifies against the stored digest");
Check(!store.VerifyLocalPassword(local.UserId, "wrong password"), "incorrect local password is rejected");
Check(!localInput.ToString().Contains(localInput.Password!), "input diagnostics exclude plaintext password");
local = await store.UpdateAsync(local.Id, new(local.UserId, "Renamed Local", local.UserRole, "", "local"), local.UpdatedAtUtc);
Check(Value(local.Id, "UserAuthType") == "local" && Value(local.Id, "UserPassword") == expectedHash,
    "editing local account profile preserves type and password");
var resetPassword = "新的本機密碼 456";
async Task RejectChange(string userId, string oldPassword, string newPassword, string confirmation, string label)
{
    var rejected = false;
    try { await store.ChangeLocalPasswordAsync(userId, oldPassword, newPassword, confirmation); }
    catch (Exception ex) when (ex is InvalidDataException or UnauthorizedAccessException) { rejected = true; }
    Check(rejected, label);
}
await RejectChange(local.UserId, "wrong", "NewPass1!", "NewPass1!", "self-service rejects incorrect current password");
await RejectChange(local.UserId, localInput.Password!, "short1!", "short1!", "self-service rejects short password");
await RejectChange(local.UserId, localInput.Password!, "abcdefgh", "abcdefgh", "self-service rejects insufficient password categories");
await RejectChange(local.UserId, localInput.Password!, "NewPass1!", "Different1!", "self-service rejects confirmation mismatch");
Check(Value(local.Id, "UserPassword") == expectedHash, "failed self-service changes preserve stored password");
var selfPassword = " NewPass1! ";
await store.ChangeLocalPasswordAsync(local.UserId, localInput.Password!, selfPassword, selfPassword);
var changedRecord = store.FindById(local.Id)!;
Check(store.VerifyLocalPassword(local.UserId, selfPassword) && !store.VerifyLocalPassword(local.UserId, localInput.Password!),
    "self-service stores exact new password and invalidates old password");
Check(Value(local.Id, "UserPassword") != selfPassword && Value(local.Id, "UserPassword") != expectedHash
    && changedRecord.UserRole == local.UserRole && changedRecord.UserName == local.UserName && changedRecord.UserAuthType == "local",
    "self-service writes salted hash and preserves account profile and role");
local = changedRecord;
local = await store.UpdateAsync(local.Id,
    new(local.UserId, local.UserName, local.UserRole, "", "local", resetPassword, resetPassword), local.UpdatedAtUtc);
var resetHash = Value(local.Id, "UserPassword");
Check(Value(local.Id, "UserPassword") == resetHash && resetHash != expectedHash,
    "editing local account can replace password with a newly salted hash after confirmation");
Check(store.VerifyLocalPassword(local.UserId, resetPassword) && !store.VerifyLocalPassword(local.UserId, localInput.Password!),
    "local password verification follows a password reset");
local = await store.UpdateAsync(local.Id,
    new(local.UserId, local.UserName, local.UserRole, "", "pop3"), local.UpdatedAtUtc);
Check(Value(local.Id, "UserAuthType") == "pop3" && Value(local.Id, "UserPassword") == resetHash,
    "switching local account to POP3 preserves the inactive password hash");
Check(!store.VerifyLocalPassword(local.UserId, resetPassword), "inactive local hash cannot authenticate a POP3 account");
await RejectChange(local.UserId, resetPassword, "NewPass1!", "NewPass1!", "self-service rejects account switched to POP3");
Check(Value(local.Id, "UserPassword") == resetHash, "denied self-service change preserves POP3 account hash");
var switchWithoutPasswordRejected = false;
try { await store.UpdateAsync(local.Id, new(local.UserId, local.UserName, local.UserRole, "", "local"), local.UpdatedAtUtc); }
catch (InvalidDataException) { switchWithoutPasswordRejected = true; }
Check(switchWithoutPasswordRejected && Value(local.Id, "UserAuthType") == "pop3",
    "switching POP3 account to local requires a password");
var switchedPassword = "切換密碼789";
local = await store.UpdateAsync(local.Id,
    new(local.UserId, local.UserName, local.UserRole, "", "local", switchedPassword, switchedPassword), local.UpdatedAtUtc);
Check(Value(local.Id, "UserAuthType") == "local" && store.VerifyLocalPassword(local.UserId, switchedPassword),
    "switching POP3 account to local stores a PasswordHasher hash for the confirmed password");
foreach (var invalid in new[] {
    new AdministratorInput("invalid_local", "", AdministratorRoles.Administrator, "", "local", ""),
    new AdministratorInput("invalid_type", "", AdministratorRoles.Administrator, "", "other", "test"),
    new AdministratorInput("invalid_long", "", AdministratorRoles.Administrator, "", "local", new string('a',256), new string('a',256)),
    new AdministratorInput("invalid_control", "", AdministratorRoles.Administrator, "", "local", "test\n", "test\n"),
    new AdministratorInput("invalid_confirmation", "", AdministratorRoles.Administrator, "", "local", "test", "different") })
{
    var rejected = false;
    try { await store.AddAsync(invalid); } catch (InvalidDataException) { rejected = true; }
    Check(rejected && store.FindByUserId(invalid.UserId) is null, "invalid authentication input creates no account");
}
var pop3 = await store.AddAsync(new("pop3_supplied", "", AdministratorRoles.Administrator, "", "pop3", localInput.Password));
Check(Value(pop3.Id, "UserAuthType") == "pop3" && Value(pop3.Id, "UserPassword") != expectedHash,
    "POP3 ignores supplied password and generates independent random hash");
Console.WriteLine($"Completed {checks} authentication schema checks. Isolated database: {database}");

static bool IsPasswordHasherFormat(string value)
{
    try { var bytes = Convert.FromBase64String(value); return bytes.Length > 1 && bytes[0] == 0x01; }
    catch (FormatException) { return false; }
}

sealed class TestEnvironment(string path) : IWebHostEnvironment
{
    public string ApplicationName { get; set; } = "SchemaChecks";
    public string EnvironmentName { get; set; } = "Development";
    public string ContentRootPath { get; set; } = path;
    public string WebRootPath { get; set; } = Path.Combine(path, "wwwroot");
    public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
    public IFileProvider WebRootFileProvider { get; set; } = new NullFileProvider();
}
