namespace Report.Web.Options;

public sealed class ReportOptions
{
    public const string SectionName = "Report";

    public string DocumentRoot { get; set; } = @"E:\Project-2026\Content";
    public string DocumentRootVersion { get; set; } = "initial";
    public string PublicBaseUrl { get; set; } = "https://localhost";
    public BrandingOptions Branding { get; set; } = new();
    public LoginSecurityOptions LoginSecurity { get; set; } = new();
    public DisplayTimeOptions DisplayTime { get; set; } = new();
    public Pop3Options Pop3 { get; set; } = new();
    public GoogleAuthOptions GoogleAuth { get; set; } = new();
    public StudentAuthOptions StudentAuth { get; set; } = new();
    public UploadOptions Upload { get; set; } = new();
}

public sealed class BrandingOptions
{
    public string WebsiteName { get; set; } = "校內文件服務";
    public string EnglishAbbreviation { get; set; } = "Report";
}

public sealed class LoginSecurityOptions
{
    public string Passphrase { get; set; } = string.Empty;
}

public sealed class DisplayTimeOptions
{
    public string TimeZone { get; set; } = "Asia/Taipei";
    public string Format { get; set; } = "yyyy/MM/dd HH:mm";
}

public sealed class Pop3Options
{
    public string Server { get; set; } = string.Empty;
    public int Port { get; set; } = 995;
    public string CommunicationMode { get; set; } = "POP3S";
    public int ConnectTimeoutSeconds { get; set; } = 10;
    public int ReadTimeoutSeconds { get; set; } = 10;
}

public sealed class GoogleAuthOptions
{
    public bool Enabled { get; set; }
    public string Domain { get; set; } = string.Empty;
    public string Group { get; set; } = string.Empty;
    public string ClientId { get; set; } = string.Empty;
    public string ClientSecret { get; set; } = string.Empty;
    public string CallbackPath { get; set; } = "/signin-google";
    public string RedirectUri { get; set; } = string.Empty;
    public string ServiceAccountCredentialsPath { get; set; } = string.Empty;
    public string DelegatedAdminEmail { get; set; } = string.Empty;
}

public sealed class StudentAuthOptions
{
    public bool Enabled { get; set; }
    public string ClassNameField { get; set; } = "DB_Classname";
    public string DefaultPasswordHint { get; set; } = string.Empty;
    public string DatabasePath { get; set; } = string.Empty;

    // SQL identifiers must come from this fixed mapping, never from arbitrary settings text.
    public string GetClassNameColumn() => ClassNameField switch
    {
        "DB_Classname" => "DB_Classname",
        "DB_Classname_S" => "DB_Classname_S",
        _ => throw new InvalidDataException("請選擇有效的班級代碼欄位。")
    };

    public string GetClassNamePlaceholder() => GetClassNameColumn() == "DB_Classname_S"
        ? "班級範例：101、207、314"
        : "班級範例：高一01班、高二07班、高三14班";
}

public sealed class UploadOptions
{
    public int MaxFileSizeMb { get; set; } = 50;
    public string AllowedFileTypesFile { get; set; } = "App_Data/FileType.txt";
    public string TemporaryDirectory { get; set; } = string.Empty;
}
