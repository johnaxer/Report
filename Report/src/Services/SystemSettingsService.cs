using System.Net.Security;
using System.Net.Sockets;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Components.Authorization;
using Report.Web.Authentication;
using Report.Web.Options;

namespace Report.Web.Services;

public sealed class SystemSettingsService(SystemSettingsStore store, FileUploadService uploads,
    AuthenticationStateProvider authentication, IAuthorizationService authorization,
    IWebHostEnvironment environment, AuditLogService audit,
    IGoogleWorkspaceGroupAuthorizer? google = null)
{
    private static readonly SemaphoreSlim fileTypeGate = new(1, 1);
    private async Task<string> AuthorizeAsync()
    {
        var user = (await authentication.GetAuthenticationStateAsync()).User;
        if (!(await authorization.AuthorizeAsync(user, null, "ManagementPreview")).Succeeded) throw new UnauthorizedAccessException();
        return user.FindFirstValue(ClaimTypes.NameIdentifier) ?? "Development";
    }
    public async Task<(ReportOptions Values, string Revision)> ReadAsync()
    { await AuthorizeAsync(); return store.Read(); }

    public async Task<string> SaveAsync(string section, ReportOptions input, string revision, bool confirmRoot = false)
    {
        var actor = await AuthorizeAsync();
        var rootLock = false;
        try
        {
            if (section == "storage")
            {
                if (!await FileManagementService.WriteGate.WaitAsync(0)) throw new InvalidDataException("檔案異動進行中，請稍後再切換根目錄。");
                rootLock = true;
                var current = store.CurrentValue;
                var rootChanged = !SamePath(input.DocumentRoot, current.DocumentRoot);
                var temporaryChanged = !SamePath(input.Upload.TemporaryDirectory, current.Upload.TemporaryDirectory);
                SettingsValidation.ValidateStoragePaths(input.DocumentRoot, input.Upload.TemporaryDirectory);
                if (rootChanged || temporaryChanged)
                {
                    if (!confirmRoot) throw new InvalidDataException("請先確認儲存目錄切換。");
                    if (uploads.ActiveUploads > 0) throw new InvalidDataException("上傳進行中，無法切換文件根資料夾或上傳暫存資料夾。");
                    CheckStorage(input.DocumentRoot, input.Upload.TemporaryDirectory);
                }
                SettingsValidation.ValidateUpload(input.Upload.MaxFileSizeMb);
            }
            if (section == "google" && input.GoogleAuth.Enabled)
            {
                if (google is null) throw new InvalidDataException("Google 認證服務尚未設定。");
                GoogleWorkspaceConfiguration.Validate(store.CurrentValue.GoogleAuth, store.CurrentValue.PublicBaseUrl);
                try { await google.ValidateConfigurationAsync(); }
                catch (Exception ex) when (ex is GoogleWorkspaceUnavailableException or HttpRequestException or TaskCanceledException)
                { throw new InvalidDataException("無法驗證 Google 群組或服務帳戶查詢權限，Google 登入尚未啟用。", ex); }
            }
            var before = store.CurrentValue;
            var result = await store.SaveAsync(revision, next =>
            {
                switch (section)
                {
                    case "branding":
                        SettingsValidation.ValidateBranding(input.Branding);
                        next.Branding = new() { WebsiteName = input.Branding.WebsiteName.Trim(), EnglishAbbreviation = input.Branding.EnglishAbbreviation.Trim() };
                        break;
                    case "storage":
                        if (!SamePath(next.DocumentRoot, input.DocumentRoot)) next.DocumentRootVersion = Guid.NewGuid().ToString("N");
                        next.DocumentRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(input.DocumentRoot));
                        next.Upload.MaxFileSizeMb = input.Upload.MaxFileSizeMb;
                        next.Upload.TemporaryDirectory = Path.TrimEndingDirectorySeparator(Path.GetFullPath(input.Upload.TemporaryDirectory));
                        break;
                    case "security":
                        if (string.IsNullOrEmpty(input.LoginSecurity.Passphrase) || input.LoginSecurity.Passphrase.Length > 255 || input.LoginSecurity.Passphrase.Any(char.IsControl))
                            throw new InvalidDataException("通關密語須為 1–255 個字元且不可包含控制字元。");
                        next.LoginSecurity.Passphrase = input.LoginSecurity.Passphrase;
                        break;
                    case "time":
                        SettingsValidation.ValidateTime(input.DisplayTime.TimeZone, input.DisplayTime.Format);
                        next.DisplayTime = new() { TimeZone = input.DisplayTime.TimeZone, Format = input.DisplayTime.Format };
                        break;
                    case "pop3":
                        SettingsValidation.ValidatePop3(input.Pop3);
                        next.Pop3 = new() { Server = input.Pop3.Server, Port = input.Pop3.Port, CommunicationMode = input.Pop3.CommunicationMode };
                        break;
                    case "google":
                        next.GoogleAuth.Enabled = input.GoogleAuth.Enabled;
                        break;
                    case "student":
                        SettingsValidation.ValidateStudentPasswordHint(input.StudentAuth.DefaultPasswordHint);
                        var classNameField = input.StudentAuth.GetClassNameColumn();
                        if (string.IsNullOrEmpty(next.LoginSecurity.Passphrase))
                            throw new InvalidDataException("啟用或停用學生資料庫前，請先設定通關密語。");
                        if (input.StudentAuth.Enabled)
                            StudentAccessDbPasswordSignInService.ValidateDatabase(environment, new StudentAuthOptions
                            {
                                DatabasePath = next.StudentAuth.DatabasePath,
                                ClassNameField = classNameField
                            });
                        next.StudentAuth.Enabled = input.StudentAuth.Enabled;
                        next.StudentAuth.ClassNameField = classNameField;
                        next.StudentAuth.DefaultPasswordHint = input.StudentAuth.DefaultPasswordHint?.Trim() ?? string.Empty;
                        break;
                    default: throw new InvalidDataException("未知設定區塊。");
                }
            });
            var after = store.CurrentValue;
            var beforeValue = section switch
            {
                "branding" => $"{before.Branding.WebsiteName}; {before.Branding.EnglishAbbreviation}",
                "storage" => $"文件根目錄：{before.DocumentRoot}; 上傳暫存目錄：{before.Upload.TemporaryDirectory}; {before.Upload.MaxFileSizeMb} MB",
                "time" => $"{before.DisplayTime.TimeZone}; {before.DisplayTime.Format}",
                "pop3" => $"{before.Pop3.Server}:{before.Pop3.Port}; {before.Pop3.CommunicationMode}",
                "google" => before.GoogleAuth.Enabled.ToString(),
                "student" => $"{before.StudentAuth.Enabled}; {before.StudentAuth.ClassNameField}; {before.StudentAuth.DefaultPasswordHint}",
                _ => null
            };
            var afterValue = section switch
            {
                "branding" => $"{after.Branding.WebsiteName}; {after.Branding.EnglishAbbreviation}",
                "storage" => $"文件根目錄：{after.DocumentRoot}; 上傳暫存目錄：{after.Upload.TemporaryDirectory}; {after.Upload.MaxFileSizeMb} MB",
                "time" => $"{after.DisplayTime.TimeZone}; {after.DisplayTime.Format}",
                "pop3" => $"{after.Pop3.Server}:{after.Pop3.Port}; {after.Pop3.CommunicationMode}",
                "google" => after.GoogleAuth.Enabled.ToString(),
                "student" => $"{after.StudentAuth.Enabled}; {after.StudentAuth.ClassNameField}; {after.StudentAuth.DefaultPasswordHint}",
                _ => null
            };
            await audit.WriteAsync(new AuditEntry(actor, "Settings", "Save", section, "Success", "OK",
                Source: beforeValue, Destination: afterValue));
            return result;
        }
        catch
        {
            await audit.WriteAsync(new AuditEntry(actor, "Settings", "Save", section, "Failed", "InvalidOrUnavailable"));
            throw;
        }
        finally { if (rootLock) FileManagementService.WriteGate.Release(); }
    }
    public async Task CheckStorageAsync(string documentRoot, string temporaryDirectory)
    {
        var actor = await AuthorizeAsync();
        var target = $"{documentRoot}; {temporaryDirectory}";
        try { CheckStorage(documentRoot, temporaryDirectory); await audit.WriteAsync(new AuditEntry(actor, "Settings", "CheckStorage", target, "Success", "OK")); }
        catch { await audit.WriteAsync(new AuditEntry(actor, "Settings", "CheckStorage", target, "Failed", "InvalidOrUnavailable")); throw; }
    }
    private void CheckStorage(string documentRoot, string temporaryDirectory)
    {
        SettingsValidation.ValidateStoragePaths(documentRoot, temporaryDirectory);
        CheckDirectory(documentRoot, isDocumentRoot: true);
        CheckDirectory(temporaryDirectory, isDocumentRoot: false);
        if (Within(documentRoot, temporaryDirectory) || Within(temporaryDirectory, documentRoot))
            throw new InvalidDataException("上傳暫存資料夾不可位於文件根資料夾內，兩者也不可互相包含。");
    }
    private void CheckDirectory(string path, bool isDocumentRoot)
    {
        if (string.IsNullOrWhiteSpace(path) || !Path.IsPathFullyQualified(path)) throw new InvalidDataException("請輸入實體完整路徑或 UNC 路徑。");
        var full = Path.GetFullPath(path);
        if (isDocumentRoot)
        {
            var protectedPaths = new[] { environment.ContentRootPath, environment.WebRootPath,
                store.CurrentValue.StudentAuth.DatabasePath, Path.GetDirectoryName(uploads.FileTypesPath)! };
            foreach (var item in protectedPaths.Where(x => !string.IsNullOrWhiteSpace(x)))
                if (Within(full, item) || Within(item, full)) throw new InvalidDataException("根目錄不可包含或位於網站、設定、資料庫及受保護目錄。");
        }
        else
        {
            var defaultTemporary = Path.Combine(environment.ContentRootPath, "App_Data", "UploadTemp");
            if (!SamePath(full, defaultTemporary)
                && (Within(full, environment.ContentRootPath) || Within(environment.ContentRootPath, full)))
                throw new InvalidDataException("上傳暫存資料夾不可包含或位於網站目錄；既有的 App_Data/UploadTemp 預設位置除外。");
            if (Within(full, environment.WebRootPath) || Within(environment.WebRootPath, full))
                throw new InvalidDataException("上傳暫存資料夾不可包含或位於 wwwroot。");
        }
        for (var directory = new DirectoryInfo(full); directory is not null; directory = directory.Parent)
            if ((directory.Attributes & FileAttributes.ReparsePoint) != 0
                || (directory.Parent is not null && (directory.Attributes & (FileAttributes.Hidden | FileAttributes.System)) != 0))
                throw new InvalidDataException("根目錄不可使用隱藏、系統或連結目錄。");
        if (!Directory.Exists(full)) throw new InvalidDataException("目錄不存在，請先建立目錄並配置網站服務帳號權限。");
        _ = Directory.EnumerateFileSystemEntries(full).Take(1).ToArray();
        var test = Path.Combine(full, ".report-permission-" + Guid.NewGuid().ToString("N"));
        try
        {
            using (var stream = new FileStream(test, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None))
            { stream.WriteByte(42); stream.Flush(true); stream.Position = 0; if (stream.ReadByte() != 42) throw new IOException(); }
        }
        finally { if (File.Exists(test)) File.Delete(test); }
    }
    internal static bool SamePath(string a, string b) => string.Equals(Path.TrimEndingDirectorySeparator(Path.GetFullPath(a)), Path.TrimEndingDirectorySeparator(Path.GetFullPath(b)), StringComparison.OrdinalIgnoreCase);
    private static bool Within(string path, string parent) => SamePath(path, parent) || Path.GetFullPath(path).StartsWith(Path.TrimEndingDirectorySeparator(Path.GetFullPath(parent)) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);

    public async Task<(string Text, string Version)> ReadFileTypesAsync()
    {
        await AuthorizeAsync();
        await fileTypeGate.WaitAsync();
        try { var text = await File.ReadAllTextAsync(uploads.FileTypesPath, new UTF8Encoding(false, true)); return (text, Version(text)); }
        finally { fileTypeGate.Release(); }
    }
    public async Task<(string Text, string Version)> SaveFileTypesAsync(string text, string expectedVersion)
    {
        var actor = await AuthorizeAsync();
        await fileTypeGate.WaitAsync();
        try
        {
            var previous = await File.ReadAllTextAsync(uploads.FileTypesPath, new UTF8Encoding(false, true));
            if (Version(previous) != expectedVersion) throw new InvalidDataException("副檔名清單已更新，請重新讀入後再修改。");
            var normalized = SettingsValidation.NormalizeFileTypes(text);
            await SystemSettingsStore.AtomicWriteAsync(uploads.FileTypesPath, normalized);
            await audit.WriteAsync(new AuditEntry(actor, "Settings", "SaveFileTypes", "FileType.txt", "Success", "OK"));
            return (normalized, Version(normalized));
        }
        catch { await audit.WriteAsync(new AuditEntry(actor, "Settings", "SaveFileTypes", "FileType.txt", "Failed", "InvalidOrUnavailable")); throw; }
        finally { fileTypeGate.Release(); }
    }
    private static string Version(string text) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text)));

    public async Task TestPop3Async(Pop3Options input)
    {
        var actor = await AuthorizeAsync();
        SettingsValidation.ValidatePop3(input);
        try
        {
            using var client = new TcpClient();
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            await client.ConnectAsync(input.Server, input.Port, timeout.Token);
            Stream stream = client.GetStream();
            if (input.CommunicationMode == "POP3S") stream = await Secure(stream);
            await ReadOk(stream);
            if (input.CommunicationMode == "STLS")
            {
                await stream.WriteAsync("STLS\r\n"u8.ToArray(), timeout.Token);
                await ReadOk(stream);
                stream = await Secure(stream);
            }
            await stream.WriteAsync("QUIT\r\n"u8.ToArray(), timeout.Token);
            await ReadOk(stream);
            await stream.DisposeAsync();
            await audit.WriteAsync(new AuditEntry(actor, "Settings", "TestPop3", input.Server, "Success", "OK"));
            async Task<Stream> Secure(Stream transport)
            {
                var tls = new SslStream(transport, leaveInnerStreamOpen: false);
                try { await tls.AuthenticateAsClientAsync(new SslClientAuthenticationOptions { TargetHost = input.Server }, timeout.Token); return tls; }
                catch { await tls.DisposeAsync(); throw; }
            }
            async Task ReadOk(Stream transport)
            {
                var response = new List<byte>();
                var buffer = new byte[1];
                while (response.Count < 1024)
                {
                    if (await transport.ReadAsync(buffer, timeout.Token) == 0) throw new IOException();
                    response.Add(buffer[0]);
                    if (buffer[0] == '\n')
                    {
                        var line = Encoding.ASCII.GetString(response.ToArray());
                        if (line == "+OK\r\n" || line.StartsWith("+OK ", StringComparison.Ordinal)) return;
                        throw new IOException();
                    }
                }
                throw new IOException();
            }
        }
        catch
        {
            await audit.WriteAsync(new AuditEntry(actor, "Settings", "TestPop3", input.Server, "Failed", "ConnectionFailed"));
            throw new InvalidDataException("POP3 測試未通過，請確認位址、服務埠、模式、憑證及網路連線；原設定未變更。");
        }
    }
}
