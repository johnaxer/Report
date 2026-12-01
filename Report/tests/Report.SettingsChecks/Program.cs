using System.Security.Claims;
using System.Data.OleDb;
using Microsoft.AspNetCore.Identity;
using Report.Web.Authentication;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Logging.Abstractions;
using Report.Web.Options;
using Report.Web.Services;

var workspace = Path.GetFullPath(args.Single());
var fixture = Path.Combine(workspace, "output", "settings-checks", Guid.NewGuid().ToString("N"));
var root = Path.Combine(fixture, "documents");
var other = Path.Combine(fixture, "other");
var app = Path.Combine(fixture, "app");
var customUploadTemp = Path.Combine(fixture, "upload-temp");
var alternateUploadTemp = Path.Combine(fixture, "upload-temp-alternate");
Directory.CreateDirectory(root); Directory.CreateDirectory(other); Directory.CreateDirectory(customUploadTemp);
Directory.CreateDirectory(alternateUploadTemp); Directory.CreateDirectory(Path.Combine(app, "App_Data"));
File.WriteAllText(Path.Combine(app, "App_Data", "FileType.txt"), ".txt\n.pdf\n");
File.Copy(Path.Combine(workspace, "Report", "src", "App_Data", "Student.accdb"),
    Path.Combine(app, "App_Data", "Student.accdb"));
var env = new EnvironmentStub(app);
var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> {
    ["Report:DocumentRoot"] = root, ["Report:Pop3:Server"] = "mail.example.edu.tw",
    ["Report:GoogleAuth:Domain"] = "example.edu.tw", ["Report:GoogleAuth:Group"] = "users@example.edu.tw",
    ["Report:GoogleAuth:ClientSecret"] = "deployment-only" }).Build();
var store = new SystemSettingsStore(config, env);
var browser = new DocumentBrowserService(store);
var uploads = new FileUploadService(browser, store, env);
var auth = new TestAuthentication();
var audit = new AuditLogService(env, NullLogger<AuditLogService>.Instance);
var fileLinks = new FileLinkService(browser, store, new EphemeralDataProtectionProvider(), env, NullLogger<FileLinkService>.Instance);
var service = new SystemSettingsService(store, uploads, auth, new TestAuthorization(), env, audit);
var checks = 0;
void Check(bool value, string label) { if (!value) throw new Exception(label); checks++; Console.WriteLine("PASS " + label); }
async Task Reject(Func<Task> action, string label) {
    try { await action(); } catch (Exception ex) when (ex is InvalidDataException or UnauthorizedAccessException or IOException) { Check(true, label); return; }
    throw new Exception("Expected rejection: " + label);
}
File.WriteAllText(Path.Combine(app, "App_Data", "FileType.txt"), ".txt\nTXT\n.pdf\n");
Check(uploads.AllowedExtensions().SequenceEqual(new[] { ".txt", ".pdf" }),
    "startup file type loading applies case-insensitive Distinct");
File.WriteAllText(Path.Combine(app, "App_Data", "FileType.txt"), ".txt\n.pdf\n");
var initial = await service.ReadAsync();
Check(initial.Values.Upload.MaxFileSizeMb == 50 && !initial.Values.GoogleAuth.Enabled, "initial defaults");
Check(initial.Values.Upload.TemporaryDirectory == Path.Combine(app, "App_Data", "UploadTemp"),
    "existing settings receive the legacy upload temporary directory default");
Check(initial.Values.Branding.WebsiteName == "校內文件服務" && initial.Values.Branding.EnglishAbbreviation == "Report",
    "existing settings receive branding defaults");
initial.Values.Branding.WebsiteName = "測試文件服務";
initial.Values.Branding.EnglishAbbreviation = "Test Report";
var brandingRevision = await service.SaveAsync("branding", initial.Values, initial.Revision);
Check((await service.ReadAsync()).Values.Branding.WebsiteName == "測試文件服務"
    && (await service.ReadAsync()).Values.Branding.EnglishAbbreviation == "Test Report",
    "website name and English abbreviation save together");
var brandingJson = File.ReadAllText(Path.Combine(app, "App_Data", "SystemSettings.json"));
Check(brandingJson.Contains("測試文件服務", StringComparison.Ordinal)
    && !brandingJson.Contains(@"\u6E2C", StringComparison.OrdinalIgnoreCase),
    "system settings JSON writes Unicode text directly instead of escaping it");
var invalidBranding = await service.ReadAsync();
invalidBranding.Values.Branding.EnglishAbbreviation = "<script>";
await Reject(() => service.SaveAsync("branding", invalidBranding.Values, brandingRevision),
    "invalid English abbreviation rejected without changing branding");
Check(HomePageRenderer.Render("<title>{{WEBSITE_NAME}}</title>", new BrandingOptions { WebsiteName = "<script>" })
    .Contains("&lt;script&gt;"), "public home branding is HTML encoded");
var newsStore = new NewsStore(env);
var missingNews = await newsStore.ReadAsync();
Check(missingNews.Text == "" && HomePageRenderer.Render("{{NEWS_CONTENT}}", new BrandingOptions(), missingNews.Text)
    .Contains("目前沒有公告"), "missing news retains the existing empty home state");
var newsService = new NewsManagementService(newsStore, audit, auth, new TestAuthorization());
var newsText = "# 公告\n\n- **重要**項目\n1. 第一項\n\n:::warning\n請看 [說明](https://example.edu.tw/?a=1&b=2)\n:::\n";
var savedNews = await newsService.SaveAsync(newsText, missingNews.Revision);
Check((await newsStore.ReadAsync()).Text == newsText && File.ReadAllText(Path.Combine(app, "App_Data", "News.md")) == newsText,
    "news saves as a single UTF-8 file and reads back immediately");
var renderedNews = NewsMarkdownRenderer.Render(newsText);
Check(renderedNews.Contains("<h3>") && renderedNews.Contains("<ul><li><strong>")
    && renderedNews.Contains("</strong>") && renderedNews.Contains("<ol><li>") && renderedNews.Contains("news-callout-warning")
    && renderedNews.Contains("href=\"https://example.edu.tw/?a=1&amp;b=2\""),
    "limited Markdown renders headings, lists, bold, HTTP link and callout");
foreach (var kind in new[] { "info", "success", "warning", "error" })
{
    var calloutHtml = NewsMarkdownRenderer.Render($":::{kind}\n**重點** [參考](http://example.edu.tw)\n:::");
    Check(calloutHtml.Contains($"news-callout-{kind}") && !calloutHtml.Contains("news-callout-title")
        && calloutHtml.Contains("<strong>") && calloutHtml.Contains("href=\"http://example.edu.tw\""),
        $"{kind} callout renders only authored text, bold and link");
}
var unsafeNews = NewsMarkdownRenderer.Render("<script>alert(1)</script> [危險](javascript:alert) [相對](local) [信箱](mailto:x@y.z) [安全](HTTP://example.edu.tw)");
Check(!unsafeNews.Contains("<script>") && !unsafeNews.Contains("href=\"javascript:")
    && !unsafeNews.Contains("href=\"local") && !unsafeNews.Contains("href=\"mailto:")
    && unsafeNews.Contains("&lt;script&gt;") && unsafeNews.Contains("href=\"HTTP://example.edu.tw\""),
    "raw HTML is escaped and only absolute HTTP(S) URLs become links");
await Reject(() => newsService.SaveAsync("stale", missingNews.Revision), "stale news editor cannot overwrite a newer save");
Check((await newsStore.ReadAsync()).Text == newsText, "news conflict preserves current content");
File.WriteAllText(Path.Combine(app, "App_Data", "News.md"), "outside edit");
await Reject(() => newsService.SaveAsync("overwrite", savedNews.Revision), "external news change is detected");
Check((await newsStore.ReadAsync()).Text == "outside edit", "external news change is preserved");
var largeNews = new string('A', 70_000);
var largeSnapshot = await newsService.SaveAsync(largeNews, (await newsStore.ReadAsync()).Revision);
Check((await newsStore.ReadAsync()).Text.Length == 70_000, "news store has no 32 KB application size limit");
var blankNews = await newsService.SaveAsync("  ", largeSnapshot.Revision);
Check(HomePageRenderer.Render("{{NEWS_CONTENT}}", new BrandingOptions(), blankNews.Text).Contains("目前沒有公告"),
    "blank news restores the original home empty state");
Check(Directory.EnumerateFiles(Path.Combine(app, "App_Data", "Logs")).SelectMany(File.ReadAllLines)
    .Any(line => line.Contains("\"eventType\":\"News\"") && line.Contains("\"operation\":\"Save\""))
    && !Directory.EnumerateFiles(Path.Combine(app, "App_Data", "Logs")).SelectMany(File.ReadAllLines)
        .Any(line => line.Contains(newsText)), "news saves are audited without storing full content");
initial = await service.ReadAsync();
initial.Values.LoginSecurity.Passphrase = "settings-test-value";
var revision = await service.SaveAsync("security", initial.Values, initial.Revision);
Check((await service.ReadAsync()).Values.LoginSecurity.Passphrase == "settings-test-value", "plaintext round trip");
Check(store.MatchesPassphrase("settings-test-value") && !store.MatchesPassphrase("wrong-value") && !store.MatchesPassphrase(null),
    "passphrase confirmation accepts only the current exact value");
Check(File.ReadAllText(Path.Combine(app, "App_Data", "SystemSettings.json")).Contains("settings-test-value"), "plaintext persistence");
Check(!File.ReadAllText(Path.Combine(app, "App_Data", "SystemSettings.json")).Contains("deployment-only"), "deployment secrets excluded");
await Reject(() => service.SaveAsync("security", initial.Values, initial.Revision), "stale settings cannot overwrite newer settings");
var next = await service.ReadAsync();
next.Values.Upload.MaxFileSizeMb = 0;
await Reject(() => service.SaveAsync("storage", next.Values, next.Revision), "zero upload limit rejected");
next.Values.Upload.MaxFileSizeMb = 100;
await Reject(() => service.SaveAsync("storage", next.Values, next.Revision), "host overflow rejected");
Check(store.CurrentValue.Upload.MaxFileSizeMb == 50, "invalid save preserves previous limit");
next.Values.Upload.MaxFileSizeMb = 1;
next.Values.Upload.TemporaryDirectory = customUploadTemp;
var versionBeforeTemporaryChange = browser.RootVersion;
await Reject(() => service.SaveAsync("storage", next.Values, next.Revision), "temporary directory change requires confirmation");
revision = await service.SaveAsync("storage", next.Values, next.Revision, true);
Check(store.CurrentValue.Upload.TemporaryDirectory == customUploadTemp && browser.RootVersion == versionBeforeTemporaryChange,
    "temporary directory persists without changing the document root version");
var differentShare = @"\\settings-check.invalid\different-share\temp";
await Reject(() => { SettingsValidation.ValidateStoragePaths(root, differentShare); return Task.CompletedTask; },
    "temporary directory on another volume or UNC share rejected");
await uploads.SaveAsync(null, "exact.txt", new MemoryStream(new byte[1_000_000]), CancellationToken.None);
Check(new FileInfo(Path.Combine(root, "exact.txt")).Length == 1_000_000, "file exactly at limit accepted");
await Reject(() => uploads.SaveAsync(null, "exact.txt", new MemoryStream(new byte[1_000_001]), CancellationToken.None), "file one byte above limit rejected");
Check(new FileInfo(Path.Combine(root, "exact.txt")).Length == 1_000_000, "oversize replacement preserves original");
Check(!Directory.EnumerateFiles(customUploadTemp).Any(), "configured upload temporary directory is used and cleaned");
var types = await service.ReadFileTypesAsync();
var normalized = await service.SaveFileTypesAsync("TXT\n pdf \n", types.Version);
Check(normalized.Text == ".txt" + Environment.NewLine + ".pdf" + Environment.NewLine, "file types normalize and persist");
await Reject(() => service.SaveFileTypesAsync("txt\n.TXT", normalized.Version), "duplicate types rejected");
await Reject(() => service.SaveFileTypesAsync("accdb", normalized.Version), "database extension rejected");
await Reject(() => service.SaveFileTypesAsync("../txt", normalized.Version), "invalid extension rejected");
await Reject(() => service.SaveFileTypesAsync("", normalized.Version), "empty allow list rejected");
await service.SaveFileTypesAsync("txt", normalized.Version);
Check(uploads.AllowedExtensions().SequenceEqual(new[] { ".txt" }), "upload uses new types without restart");
await Reject(() => service.SaveFileTypesAsync("pdf", normalized.Version), "stale file editor rejected");
next = await service.ReadAsync(); next.Values.DisplayTime.TimeZone = "Etc/UTC"; next.Values.DisplayTime.Format = "yyyy-MM-dd HH:mm:ss";
await service.SaveAsync("time", next.Values, next.Revision);
Check(new TimeDisplayService(store).Format(new DateTime(2026, 9, 14, 0, 0, 0)) == "2026-09-14 00:00:00", "time settings apply immediately");
var restart = new SystemSettingsStore(config, env);
Check(restart.CurrentValue.Upload.MaxFileSizeMb == 1 && restart.CurrentValue.DisplayTime.TimeZone == "Etc/UTC" && restart.CurrentValue.LoginSecurity.Passphrase == "settings-test-value", "restart preserves settings");
Check(restart.CurrentValue.Upload.TemporaryDirectory == customUploadTemp, "restart preserves upload temporary directory");
Check(restart.CurrentValue.Branding.WebsiteName == "測試文件服務"
    && restart.CurrentValue.Branding.EnglishAbbreviation == "Test Report", "restart preserves branding");
await Reject(() => service.CheckStorageAsync(app, customUploadTemp), "application directory rejected");
await Reject(() => service.CheckStorageAsync(fixture, customUploadTemp), "protected parent directory rejected");
await Reject(() => service.CheckStorageAsync("relative", customUploadTemp), "relative root rejected");
await service.CheckStorageAsync(other, customUploadTemp);
Check(!Directory.EnumerateFiles(other).Any(), "root check removes only its test file");
var temporarySwitch = await service.ReadAsync(); temporarySwitch.Values.Upload.TemporaryDirectory = alternateUploadTemp;
using (var held = new HoldingStream()) {
    var upload = uploads.SaveAsync(null, "held-temp.txt", held, CancellationToken.None);
    await held.Started.Task;
    await Reject(() => service.SaveAsync("storage", temporarySwitch.Values, temporarySwitch.Revision, true),
        "active upload blocks temporary directory switch");
    held.Release.TrySetResult(); await upload;
}
next = await service.ReadAsync(); next.Values.DocumentRoot = other;
await Reject(() => service.SaveAsync("storage", next.Values, next.Revision), "root change requires confirmation");
using (var held = new HoldingStream()) {
    var upload = uploads.SaveAsync(null, "held.txt", held, CancellationToken.None);
    await held.Started.Task;
    await Reject(() => service.SaveAsync("storage", next.Values, next.Revision, true), "active upload blocks root switch");
    held.Release.TrySetResult(); await upload;
}
var staleManagement = new FileManagementService(browser, uploads, auth, new TestAuthorization(), NullLogger<FileManagementService>.Instance, audit, fileLinks);
var oldVersion = browser.RootVersion;
await service.SaveAsync("storage", next.Values, next.Revision, true);
Check(browser.RootVersion != oldVersion && File.Exists(Path.Combine(root, "exact.txt")), "root switch changes version without moving original");
await Reject(() => uploads.SaveAsync(null, "stale.txt", new MemoryStream(new byte[10]), CancellationToken.None, oldVersion), "old upload queue rejected");
await Reject(() => staleManagement.CreateFolderAsync(null, "stale-folder"), "old management circuit cannot write new root");
await Reject(() => { browser.OpenDownload("exact.txt", oldVersion); return Task.CompletedTask; }, "old download link rejected");
await uploads.SaveAsync(null, "new.txt", new MemoryStream(new byte[10]), CancellationToken.None, browser.RootVersion);
using (var stream = browser.OpenDownload("new.txt", browser.RootVersion)) Check(stream.Length == 10, "new root upload and download work");
next = await service.ReadAsync(); next.Values.GoogleAuth.Enabled = true;
await Reject(() => service.SaveAsync("google", next.Values, next.Revision), "unconfigured Google cannot be enabled");
next.Values.StudentAuth.Enabled = true;
revision = await service.SaveAsync("student", next.Values, next.Revision);
Check(store.CurrentValue.StudentAuth.Enabled, "student database can be enabled after validation");
next = await service.ReadAsync(); next.Values.LoginSecurity.Passphrase = "replacement-value";
await service.SaveAsync("security", next.Values, next.Revision);
Check(store.CurrentValue.LoginSecurity.Passphrase == "replacement-value", "passphrase remains editable while student database is enabled");
next = await service.ReadAsync(); next.Values.StudentAuth.Enabled = false;
await service.SaveAsync("student", next.Values, next.Revision);
Check(!store.CurrentValue.StudentAuth.Enabled && store.CurrentValue.LoginSecurity.Passphrase == "replacement-value",
    "disabling student database preserves the active passphrase");
Check(store.CurrentValue.StudentAuth.ClassNameField == "DB_Classname", "legacy settings default to full class name");

// Replace only the isolated fixture table, so these tests do not depend on real student data.
void StudentSql(string sql, params string[] values)
{
    using var connection = new OleDbConnection($"Provider=Microsoft.ACE.OLEDB.12.0;Data Source={Path.Combine(app, "App_Data", "Student.accdb")}");
    connection.Open();
    using var command = new OleDbCommand(sql, connection);
    foreach (var value in values) command.Parameters.Add(new OleDbParameter { OleDbType = OleDbType.VarWChar, Value = value });
    command.ExecuteNonQuery();
}
StudentSql("DROP TABLE [Student]");
StudentSql("CREATE TABLE [Student] ([DB_Id] TEXT(30), [DB_Name] TEXT(30), [DB_Password] TEXT(255), [DB_Classname] TEXT(30), [DB_Classname_S] TEXT(30))");
var hasher = new PasswordHasher<string>();
StudentSql("INSERT INTO [Student] VALUES (?, ?, ?, ?, ?)", "class_probe", "測試學生", hasher.HashPassword("class_probe", "student-password"), "高二07班", "207");
var studentSignIn = new StudentAccessDbPasswordSignInService(env, store, new StudentPasswordHashVerifier(hasher), NullLogger<StudentAccessDbPasswordSignInService>.Instance);
File.Copy(Path.Combine(workspace, "Report", "src", "App_Data", "Users.accdb"), Path.Combine(app, "App_Data", "Users.accdb"));
var teacherVerifier = new TeacherVerifier();
var passwordSignIn = new PasswordSignInService(new AdministratorStore(env, hasher), teacherVerifier, studentSignIn, store, NullLogger<PasswordSignInService>.Instance);
foreach (var field in new[] { "DB_Classname", "DB_Classname_S" })
{
    next = await service.ReadAsync();
    next.Values.StudentAuth.Enabled = true;
    next.Values.StudentAuth.ClassNameField = field;
    await service.SaveAsync("student", next.Values, next.Revision);
    var savedStudent = new SystemSettingsStore(config, env).CurrentValue.StudentAuth;
    Check(savedStudent.ClassNameField == field, "class name selection survives restart: " + field);
    Check(savedStudent.GetClassNamePlaceholder() == (field == "DB_Classname" ? "班級範例：高一01班、高二07班、高三14班" : "班級範例：101、207、314"), "placeholder follows selected field: " + field);
    var correctClass = field == "DB_Classname" ? "高二07班" : "207";
    var otherClass = field == "DB_Classname" ? "207" : "高二07班";
    var decision = await studentSignIn.AuthenticateAsync(new() { UserId = " class_probe ", Password = "student-password", Passphrase = " " + correctClass + " " });
    Check(decision.Succeeded && decision.DisplayName == "測試學生", "selected class field authenticates with trimmed input: " + field);
    Check(!(await studentSignIn.AuthenticateAsync(new() { UserId = "class_probe", Password = "student-password", Passphrase = otherClass })).Succeeded, "unselected class format is rejected: " + field);
    Check(!(await studentSignIn.AuthenticateAsync(new() { UserId = "class_probe", Password = "wrong", Passphrase = correctClass })).Succeeded, "class selection still requires correct password: " + field);
    var studentDecision = await passwordSignIn.AuthenticateAsync(new() { UserId = "class_probe", Password = "student-password", Passphrase = correctClass });
    Check(studentDecision.Succeeded && studentDecision.Role == "User" && studentDecision.Source == "student", "student fallback retains user role: " + field);
    Check(store.MatchesPassphrase("replacement-value") && !store.MatchesPassphrase(correctClass), "student selection preserves teacher passphrase: " + field);
    var teacherDecision = await passwordSignIn.AuthenticateAsync(new() { UserId = "teacher_probe", Password = "teacher-password", Passphrase = "replacement-value" });
    Check(teacherDecision.Succeeded && teacherDecision.Source == "pop3", "teacher authenticates using original passphrase: " + field);
    Check(!(await passwordSignIn.AuthenticateAsync(new() { UserId = "teacher_probe", Password = "teacher-password", Passphrase = correctClass })).Succeeded, "class name cannot replace teacher passphrase: " + field);
}
next = await service.ReadAsync();
next.Values.StudentAuth.ClassNameField = "DB_Classname]; DROP TABLE Student; --";
await Reject(() => service.SaveAsync("student", next.Values, next.Revision), "arbitrary class column is rejected");
Check(store.CurrentValue.StudentAuth.ClassNameField == "DB_Classname_S", "invalid selection preserves saved field");
StudentSql("ALTER TABLE [Student] DROP COLUMN [DB_Classname_S]");
next = await service.ReadAsync();
var missingFieldRejected = false;
try { await service.SaveAsync("student", next.Values, next.Revision); }
catch (Exception ex) when (ex is OleDbException or InvalidDataException) { missingFieldRejected = true; }
Check(missingFieldRejected && store.Read().Revision == next.Revision, "missing selected column rejects save without changing revision");
next.Values.StudentAuth.ClassNameField = "DB_Classname";
await service.SaveAsync("student", next.Values, next.Revision);
Check(store.CurrentValue.StudentAuth.Enabled, "full names work without an unused short-name column");
StudentSql("ALTER TABLE [Student] ADD COLUMN [DB_Classname_S] INTEGER");
next = await service.ReadAsync(); next.Values.StudentAuth.ClassNameField = "DB_Classname_S";
await Reject(() => service.SaveAsync("student", next.Values, next.Revision), "non-text selected column is rejected");
next.Values.StudentAuth.Enabled = false;
await service.SaveAsync("student", next.Values, next.Revision);
Check(!store.CurrentValue.StudentAuth.Enabled && store.CurrentValue.StudentAuth.ClassNameField == "DB_Classname_S", "disabled student login can save selection without database validation");
var settingsPath = Path.Combine(app, "App_Data", "SystemSettings.json");
var legacySettings = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(settingsPath))!;
legacySettings["StudentAuth"]!.AsObject().Remove("ClassNameField");
File.WriteAllText(settingsPath, legacySettings.ToJsonString());
Check(new SystemSettingsStore(config, env).CurrentValue.StudentAuth.ClassNameField == "DB_Classname", "old snapshot without selection loads full-name default");
// Check the real connection test against local POP3 replies; no external credentials or servers.
async Task ServePop3Async(System.Net.Sockets.TcpListener listener, string greeting, bool expectQuit)
{
    using var client = await listener.AcceptTcpClientAsync();
    using var stream = client.GetStream();
    await stream.WriteAsync(System.Text.Encoding.ASCII.GetBytes(greeting + "\r\n"));
    if (expectQuit)
    {
        using var reader = new StreamReader(stream, leaveOpen: true);
        var command = await reader.ReadLineAsync();
        if (command != "QUIT") throw new Exception("Unexpected credential or command in connection test");
        await stream.WriteAsync("+OK goodbye\r\n"u8.ToArray());
    }
}
var listener = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
listener.Start();
var probe = new Pop3Options { Server = "127.0.0.1", Port = ((System.Net.IPEndPoint)listener.LocalEndpoint).Port, CommunicationMode = "None" };
var serving = ServePop3Async(listener, "+OK test", true);
await service.TestPop3Async(probe); await serving;
Check(true, "POP3 connection test succeeds without transmitting credentials");
serving = ServePop3Async(listener, "-ERR unavailable", false);
await Reject(() => service.TestPop3Async(probe), "POP3 negative service response rejected");
await serving; listener.Stop();
var managedLinkPath = Path.Combine(store.CurrentValue.DocumentRoot, "managed-location.txt");
File.WriteAllText(managedLinkPath, "managed");
await fileLinks.IssueAsync("managed-location.txt", browser.RootVersion);
var managedLinkItem = (await fileLinks.QueryAsync("managed-location.txt", 1, 20)).Items.Single();
var linkManagement = new FileLinkManagementService(fileLinks, audit, auth, new TestAuthorization());
var managedDelete = await linkManagement.DeleteAsync(managedLinkItem.Path, managedLinkItem.Version);
Check(managedDelete.Remaining == 0 && Directory.EnumerateFiles(Path.Combine(app, "App_Data", "Logs"))
    .Any(path => File.ReadAllText(path).Contains("DeleteLocation")),
    "authorized location deletion is audited");
await fileLinks.IssueAsync("managed-location.txt", browser.RootVersion);
managedLinkItem = (await fileLinks.QueryAsync("managed-location.txt", 1, 20)).Items.Single();
auth.Allowed = false;
await Reject(() => linkManagement.DeleteAsync(managedLinkItem.Path, managedLinkItem.Version),
    "location deletion requires super administrator authorization");
Check(fileLinks.Summary().Count == 1, "unauthorized location deletion preserves the record");
await fileLinks.DeleteAsync(managedLinkItem.Path, managedLinkItem.Version);
File.Delete(managedLinkPath);
await Reject(() => newsService.ReadAsync(), "news read requires super administrator authorization");
await Reject(() => newsService.SaveAsync("forbidden", blankNews.Revision), "news write requires super administrator authorization");
await Reject(async () => { await service.ReadAsync(); }, "settings read requires authorization");
await Reject(() => service.SaveAsync("time", next.Values, next.Revision), "settings write requires authorization");
await Reject(() => service.TestPop3Async(next.Values.Pop3), "POP3 test requires authorization");
await Reject(async () => { await service.ReadFileTypesAsync(); }, "file types read requires authorization");
await Reject(() => service.SaveFileTypesAsync("txt", "invalid"), "file types write requires authorization");
Check(Directory.EnumerateFiles(Path.Combine(app, "App_Data", "Logs")).All(p => !File.ReadAllText(p).Contains("settings-test-value")), "passphrase absent from audit logs");
var auditRoot = Path.Combine(fixture, "audit-app");
var auditChecks = new AuditLogService(new EnvironmentStub(auditRoot), NullLogger<AuditLogService>.Instance);
var operationId = Guid.CreateVersion7();
var written = await auditChecks.WriteAsync(new AuditEntry("admin631", "File", "Upload", "report.pdf", "Success", "OK",
    "127.0.0.1", Destination: "report.pdf", OperationId: operationId));
var auditFile = Path.Combine(auditRoot, "App_Data", "Logs", DateTime.UtcNow.ToString("yyyy-MM-dd") + ".jsonl");
var auditText = File.ReadAllText(auditFile);
Check(written.OperationId == operationId && written.AuditEventId.ToString()[14] == '7'
    && auditText.Split('\n', StringSplitOptions.RemoveEmptyEntries).Length == 1
    && !auditText.Contains("traceId") && !auditText.Contains("requestId"), "UTC JSONL with UUID v7 and agreed fields");
using (var json = System.Text.Json.JsonDocument.Parse(auditText))
    Check(json.RootElement.GetProperty("source").ValueKind == System.Text.Json.JsonValueKind.Null
        && json.RootElement.GetProperty("destination").GetString() == "report.pdf"
        && json.RootElement.GetProperty("reasonCode").GetString() == "OK"
        && json.RootElement.GetProperty("clientIp").GetString() == "127.0.0.1",
        "unused locations serialize as null and success uses OK with client IP");
var taipei = TimeZoneInfo.CreateCustomTimeZone("AuditChecksTaipei", TimeSpan.FromHours(8), "Taipei", "Taipei");
var boundaryDate = new DateOnly(2026, 9, 21);
var boundaryEvent = written with { TimestampUtc = new DateTime(2026, 9, 20, 16, 30, 0, DateTimeKind.Utc) };
var otherDayEvent = written with { AuditEventId = Guid.CreateVersion7(), TimestampUtc = new DateTime(2026, 9, 21, 16, 0, 0, DateTimeKind.Utc) };
var logDirectory = Path.GetDirectoryName(auditFile)!;
File.WriteAllText(Path.Combine(logDirectory, "2026-09-20.jsonl"), System.Text.Json.JsonSerializer.Serialize(boundaryEvent, new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web)) + "\n");
File.WriteAllText(Path.Combine(logDirectory, "2026-09-21.jsonl"), System.Text.Json.JsonSerializer.Serialize(otherDayEvent, new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web)) + "\n");
var localDay = await auditChecks.QueryAsync(boundaryDate, taipei, 1, 20);
Check(localDay.Total == 1 && localDay.Items.Single().TimestampUtc == boundaryEvent.TimestampUtc,
    "local date query scans overlapping UTC files and excludes next local day");
var pageEvents = Enumerable.Range(0, 25).Select(index => boundaryEvent with
{
    AuditEventId = Guid.CreateVersion7(), TimestampUtc = boundaryEvent.TimestampUtc.AddMinutes(index)
});
File.WriteAllLines(Path.Combine(logDirectory, "2026-09-20.jsonl"), pageEvents.Select(item =>
    System.Text.Json.JsonSerializer.Serialize(item, new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web))));
var auditPage1 = await auditChecks.QueryAsync(boundaryDate, taipei, 1, 20);
var auditPage2 = await auditChecks.QueryAsync(boundaryDate, taipei, 2, 20);
Check(auditPage1.Total == 25 && auditPage1.PageCount == 2 && auditPage1.Items.Count == 20
    && auditPage2.Items.Count == 5 && auditPage1.Items[0].TimestampUtc > auditPage2.Items[0].TimestampUtc,
    "audit query is paged and newest first");
var ownEvent = boundaryEvent with { AuditEventId = Guid.CreateVersion7(), ActorUserId = "user-a", Target = "own.txt" };
var otherEvent = boundaryEvent with { AuditEventId = Guid.CreateVersion7(), ActorUserId = "user-b", Target = "other.txt" };
var ownFailedLogin = boundaryEvent with
{
    AuditEventId = Guid.CreateVersion7(), ActorUserId = null, EventType = "Authentication",
    Operation = "Login", Target = "USER-A", Result = "Failed", ReasonCode = "InvalidCredentials"
};
var otherFailedLogin = ownFailedLogin with { AuditEventId = Guid.CreateVersion7(), Target = "user-b" };
var ownSuccessfulLogin = ownFailedLogin with { AuditEventId = Guid.CreateVersion7(), Target = "user-a", Result = "Success", ReasonCode = "OK" };
var scopedEvents = new[] { ownEvent, otherEvent, ownFailedLogin, otherFailedLogin, ownSuccessfulLogin };
File.WriteAllLines(Path.Combine(logDirectory, "2026-09-20.jsonl"), scopedEvents.Select(item =>
    System.Text.Json.JsonSerializer.Serialize(item, new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web))));
var scopedDate = new DateOnly(2026, 9, 20);
auth.Allowed = true;
auth.UserId = "user-a";
auth.Role = "User";
var auditManagement = new AuditManagementService(auditChecks, new TimeDisplayService(store), auth, new TestAuthorization());
var userAuditPage = await auditManagement.QueryAsync(scopedDate, 1, 20);
Check(userAuditPage.Total == 2 && userAuditPage.Items.Any(item => item.AuditEventId == ownEvent.AuditEventId)
    && userAuditPage.Items.Any(item => item.AuditEventId == ownFailedLogin.AuditEventId),
    "regular user sees own events and failed login whose target matches the account");
Check(userAuditPage.Items.All(item => item.AuditEventId != otherEvent.AuditEventId
    && item.AuditEventId != otherFailedLogin.AuditEventId && item.AuditEventId != ownSuccessfulLogin.AuditEventId),
    "regular user cannot see other accounts or successful target-only login events");
await Reject(() => auditManagement.DetailAsync(otherEvent), "audit detail enforces the same ownership scope");
await Reject(async () => { await auditManagement.PreviewCleanupAsync(); }, "regular user cannot preview audit cleanup");
auth.Role = "Admin";
var administratorAuditPage = await auditManagement.QueryAsync(scopedDate, 1, 20);
Check(administratorAuditPage.Total == 2, "administrator is limited to the same personal audit scope");
auth.Role = "SuperAdministrator";
var superAuditPage = await auditManagement.QueryAsync(scopedDate, 1, 20);
Check(superAuditPage.Total == scopedEvents.Length, "super administrator can query all audit records");
await auditManagement.PreviewCleanupAsync();
Check(true, "super administrator can preview audit cleanup");
auth.UserId = "admin631";
auth.Role = "Admin";
File.WriteAllText(Path.Combine(logDirectory, "2025-09-20.jsonl"), "{}\n");
File.WriteAllText(Path.Combine(logDirectory, "2025-09-21.jsonl"), "{}\n");
File.WriteAllText(Path.Combine(logDirectory, "2025-09-20.txt"), "legacy\n");
var cleanupTime = new DateTime(2026, 9, 21, 3, 0, 0, DateTimeKind.Utc);
var preview = await auditChecks.PreviewCleanupAsync(cleanupTime);
Check(preview.Count == 1 && preview.Oldest == new DateOnly(2025, 9, 20), "cleanup previews only complete UTC days older than 365 days");
var cleaned = await auditChecks.CleanupAsync(cleanupTime, "admin631", null);
Check(cleaned.Deleted == 1 && cleaned.Failed == 0 && !File.Exists(Path.Combine(logDirectory, "2025-09-20.jsonl"))
    && File.Exists(Path.Combine(logDirectory, "2025-09-21.jsonl")) && File.Exists(Path.Combine(logDirectory, "2025-09-20.txt")),
    "cleanup deletes only expired new-format audit files and leaves legacy logs");
Console.WriteLine($"Completed {checks} settings checks. Fixtures: {fixture}");

sealed class HoldingStream : MemoryStream {
    public TaskCompletionSource Started = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public TaskCompletionSource Release = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) {
        Started.TrySetResult(); await Release.Task.WaitAsync(cancellationToken); return 0;
    }
}
sealed class TeacherVerifier : ICurrentPasswordVerifier
{
    public Task<bool> VerifyAsync(string userId, string password, CancellationToken cancellationToken = default)
        => Task.FromResult(userId == "teacher_probe" && password == "teacher-password");
}
sealed class TestAuthentication : AuthenticationStateProvider
{
    public bool Allowed = true;
    public string UserId = "admin631";
    public string Role = "Admin";
    public override Task<AuthenticationState> GetAuthenticationStateAsync() => Task.FromResult(new AuthenticationState(
        new ClaimsPrincipal(new ClaimsIdentity(Allowed ? new[] { new Claim(ClaimTypes.Role, Role), new Claim(ClaimTypes.NameIdentifier, UserId) } : [], Allowed ? "test" : null))));
}
sealed class TestAuthorization : IAuthorizationService
{
    public Task<AuthorizationResult> AuthorizeAsync(ClaimsPrincipal user, object? resource, IEnumerable<IAuthorizationRequirement> requirements) => AuthorizeAsync(user, resource, "FileManagement");
    public Task<AuthorizationResult> AuthorizeAsync(ClaimsPrincipal user, object? resource, string policyName)
    {
        var allowed = policyName switch
        {
            "AuditRecords" => user.Identity?.IsAuthenticated == true && user.HasClaim(claim => claim.Type == ClaimTypes.NameIdentifier),
            "AuditRecordsAdministration" => user.IsInRole("SuperAdministrator"),
            _ => user.IsInRole("Admin")
        };
        return Task.FromResult(allowed ? AuthorizationResult.Success() : AuthorizationResult.Failed());
    }
}
sealed class EnvironmentStub(string path) : IWebHostEnvironment
{
    public string ApplicationName { get; set; } = "Checks";
    public string EnvironmentName { get; set; } = "Development";
    public string ContentRootPath { get; set; } = path;
    public string WebRootPath { get; set; } = Path.Combine(path, "wwwroot");
    public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
    public IFileProvider WebRootFileProvider { get; set; } = new NullFileProvider();
}
