using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Unicode;
using Microsoft.Extensions.Options;
using Report.Web.Authentication;
using Report.Web.Options;

namespace Report.Web.Services;

// Deployment credentials are deliberately excluded from the editable settings file.
public sealed class SystemSettingsStore : IOptionsMonitor<ReportOptions>
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.Create(UnicodeRanges.All)
    };
    private readonly string path;
    private readonly SemaphoreSlim gate = new(1, 1);
    private ReportOptions current;
    private string revision = Guid.NewGuid().ToString("N");
    private event Action<ReportOptions, string?>? changed;
    public SystemSettingsStore(IConfiguration configuration, IWebHostEnvironment environment)
    {
        path = Path.Combine(environment.ContentRootPath, "App_Data", "SystemSettings.json");
        current = configuration.GetSection(ReportOptions.SectionName).Get<ReportOptions>() ?? new();
        if (File.Exists(path))
        {
            var saved = JsonNode.Parse(File.ReadAllText(path))?.AsObject()
                ?? throw new InvalidDataException("系統設定檔格式錯誤。");
            var merged = JsonSerializer.SerializeToNode(current)!.AsObject();
            foreach (var field in saved)
            {
                if (field.Key == "Revision") { revision = field.Value!.GetValue<string>(); continue; }
                if (field.Key is "GoogleAuth" or "StudentAuth" or "Upload")
                {
                    foreach (var child in field.Value!.AsObject()) merged[field.Key]![child.Key] = child.Value?.DeepClone();
                }
                else merged[field.Key] = field.Value?.DeepClone();
            }
            current = merged.Deserialize<ReportOptions>() ?? throw new InvalidDataException("系統設定檔格式錯誤。");
        }
        if (string.IsNullOrWhiteSpace(current.Upload.TemporaryDirectory))
            current.Upload.TemporaryDirectory = Path.Combine(environment.ContentRootPath, "App_Data", "UploadTemp");
        SettingsValidation.ValidateLoaded(current);
    }
    public ReportOptions CurrentValue => Clone(Volatile.Read(ref current));
    public bool MatchesPassphrase(string? supplied)
    {
        if (string.IsNullOrEmpty(supplied)) return false;
        var expectedDigest = SHA256.HashData(Encoding.UTF8.GetBytes(CurrentValue.LoginSecurity.Passphrase));
        var suppliedDigest = SHA256.HashData(Encoding.UTF8.GetBytes(supplied));
        return CryptographicOperations.FixedTimeEquals(expectedDigest, suppliedDigest);
    }
    public ReportOptions Get(string? name) => CurrentValue;
    public IDisposable OnChange(Action<ReportOptions, string?> listener)
    { changed += listener; return new Subscription(() => changed -= listener); }
    public (ReportOptions Values, string Revision) Read()
    {
        gate.Wait();
        try { return (CurrentValue, revision); }
        finally { gate.Release(); }
    }
    public async Task<string> SaveAsync(string expectedRevision, Action<ReportOptions> update)
    {
        await gate.WaitAsync();
        try
        {
            if (expectedRevision != revision) throw new InvalidDataException("設定已被其他操作更新，請重新讀取後再修改。");
            var next = CurrentValue;
            update(next);
            SettingsValidation.ValidateLoaded(next);
            var nextRevision = Guid.NewGuid().ToString("N");
            var json = JsonSerializer.Serialize(new
            {
                Revision = nextRevision, next.DocumentRoot, next.DocumentRootVersion, next.Branding,
                next.LoginSecurity, next.DisplayTime, next.Pop3,
                GoogleAuth = new { next.GoogleAuth.Enabled },
                StudentAuth = new { next.StudentAuth.Enabled, next.StudentAuth.ClassNameField, next.StudentAuth.DefaultPasswordHint },
                Upload = new { next.Upload.MaxFileSizeMb, next.Upload.TemporaryDirectory }
            }, JsonOptions);
            await AtomicWriteAsync(path, json);
            Volatile.Write(ref current, next);
            revision = nextRevision;
            changed?.Invoke(CurrentValue, Microsoft.Extensions.Options.Options.DefaultName);
            return revision;
        }
        finally { gate.Release(); }
    }
    internal static async Task AtomicWriteAsync(string path, string text)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            await File.WriteAllTextAsync(temporary, text, new System.Text.UTF8Encoding(false));
            File.Move(temporary, path, overwrite: true);
        }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
    }
    private static ReportOptions Clone(ReportOptions value) => JsonSerializer.Deserialize<ReportOptions>(JsonSerializer.Serialize(value))!;
    private sealed class Subscription(Action dispose) : IDisposable { public void Dispose() => dispose(); }
}

public static class SettingsValidation
{
    public const int MaximumUploadMb = 99; // Leave room below the 100,000,000-byte host request limit.
    public static readonly string[] TimeFormats = ["yyyy/MM/dd HH:mm", "yyyy/MM/dd HH:mm:ss", "yyyy-MM-dd HH:mm", "yyyy-MM-dd HH:mm:ss"];
    public static readonly string[] TimeZones = TimeZoneInfo.GetSystemTimeZones()
        .Select(z => z.HasIanaId ? z.Id : TimeZoneInfo.TryConvertWindowsIdToIanaId(z.Id, out var id) ? id : null)
        .Where(id => id is not null).Cast<string>().Append("Asia/Taipei").Append("Etc/UTC").Distinct().Order().ToArray();
    public static void ValidateLoaded(ReportOptions value)
    {
        if (value.Branding is null || value.LoginSecurity is null || value.DisplayTime is null || value.Pop3 is null || value.Upload is null
            || value.GoogleAuth is null || value.StudentAuth is null || string.IsNullOrWhiteSpace(value.DocumentRootVersion))
            throw new InvalidDataException("系統設定不完整。");
        ValidateStoragePaths(value.DocumentRoot, value.Upload.TemporaryDirectory);
        if (!Uri.TryCreate(value.PublicBaseUrl, UriKind.Absolute, out var publicBase)
            || publicBase.Scheme is not ("http" or "https") || !string.IsNullOrEmpty(publicBase.Query)
            || !string.IsNullOrEmpty(publicBase.Fragment))
            throw new InvalidDataException("公開站台網址設定無效。");
        value.PublicBaseUrl = value.PublicBaseUrl.TrimEnd('/');
        ValidateBranding(value.Branding);
        ValidateTime(value.DisplayTime.TimeZone, value.DisplayTime.Format);
        ValidateUpload(value.Upload.MaxFileSizeMb);
        ValidatePop3(value.Pop3, allowEmpty: true);
        ValidateStudentPasswordHint(value.StudentAuth.DefaultPasswordHint);
        _ = value.StudentAuth.GetClassNameColumn();
        if (value.GoogleAuth.Enabled) GoogleWorkspaceConfiguration.Validate(value.GoogleAuth, value.PublicBaseUrl);
    }
    public static void ValidateStudentPasswordHint(string? hint)
    {
        if (hint is not null && (hint.Length > 80 || hint.Any(char.IsControl)))
            throw new InvalidDataException("學生預設密碼說明最多 80 個字元，且不可包含換行或控制字元。");
    }
    public static void ValidateUpload(int size)
    { if (size < 1 || size > MaximumUploadMb) throw new InvalidDataException($"單檔上限須為 1–{MaximumUploadMb} MB；主機請求硬上限為 100 MB。"); }
    public static void ValidateStoragePaths(string documentRoot, string temporaryDirectory)
    {
        if (string.IsNullOrWhiteSpace(documentRoot) || string.IsNullOrWhiteSpace(temporaryDirectory)
            || !Path.IsPathFullyQualified(documentRoot) || !Path.IsPathFullyQualified(temporaryDirectory))
            throw new InvalidDataException("文件根資料夾與上傳暫存資料夾都必須是本機完整路徑或 UNC 路徑。");
        var documentStorage = Path.TrimEndingDirectorySeparator(Path.GetPathRoot(Path.GetFullPath(documentRoot))!);
        var temporaryStorage = Path.TrimEndingDirectorySeparator(Path.GetPathRoot(Path.GetFullPath(temporaryDirectory))!);
        if (!string.Equals(documentStorage, temporaryStorage, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("文件根資料夾與上傳暫存資料夾必須位於同一磁碟區；使用 UNC 路徑時必須位於同一網路共享。");
    }
    public static void ValidateBranding(BrandingOptions? branding)
    {
        if (branding is null || string.IsNullOrWhiteSpace(branding.WebsiteName) || branding.WebsiteName.Trim().Length > 60
            || branding.WebsiteName.Any(char.IsControl))
            throw new InvalidDataException("網站名稱須為 1–60 個字元，且不可包含控制字元。");
        if (string.IsNullOrWhiteSpace(branding.EnglishAbbreviation)
            || branding.EnglishAbbreviation.Trim().Length > 30
            || !System.Text.RegularExpressions.Regex.IsMatch(branding.EnglishAbbreviation.Trim(), @"^[A-Za-z][A-Za-z0-9 -]*$"))
            throw new InvalidDataException("英文簡稱須為 1–30 個英文字母、數字、空白或連字號，且以字母開頭。");
    }
    public static void ValidateTime(string zone, string format)
    {
        if (!TimeZones.Contains(zone) || !TimeFormats.Contains(format)) throw new InvalidDataException("請選擇有效的時區與時間格式。");
        _ = TimeZoneInfo.FindSystemTimeZoneById(zone);
    }
    public static void ValidatePop3(Pop3Options pop3, bool allowEmpty = false)
    {
        if (!(allowEmpty && pop3.Server == "") && (Uri.CheckHostName(pop3.Server) == UriHostNameType.Unknown || pop3.Server.Contains('/') || pop3.Server.Any(char.IsWhiteSpace)))
            throw new InvalidDataException("請輸入 POP3 主機名稱或 IP，不含協定、路徑或服務埠。");
        if (pop3.Port is < 1 or > 65535 || !new[] { "POP3S", "STLS", "None" }.Contains(pop3.CommunicationMode))
            throw new InvalidDataException("請選擇有效的通訊模式及 1–65535 服務埠。");
        pop3.ConnectTimeoutSeconds = 10;
        pop3.ReadTimeoutSeconds = 10;
    }
    public static string NormalizeFileTypes(string text)
    {
        if (text.Length > 32_768) throw new InvalidDataException("副檔名清單不可超過 32 KB 字元。");
        var lines = text.TrimStart('\uFEFF').Split('\n').Select(x => x.Trim()).Where(x => x.Length > 0)
            .Select(x => "." + x.TrimStart('.').ToLowerInvariant()).ToArray();
        if (lines.Length == 0 || lines.Any(x => !System.Text.RegularExpressions.Regex.IsMatch(x, @"^\.[a-z0-9]+$") || new[] { ".accdb", ".mdb", ".laccdb", ".ldb" }.Contains(x)))
            throw new InvalidDataException("每行請輸入一個有效副檔名，例如 pdf 或 .pdf；不可為空或包含資料庫類型。");
        if (lines.Distinct().Count() != lines.Length) throw new InvalidDataException("清單包含重複副檔名，請移除後再儲存。");
        return string.Join(Environment.NewLine, lines) + Environment.NewLine;
    }
}
