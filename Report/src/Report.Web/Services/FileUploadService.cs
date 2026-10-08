using Microsoft.Extensions.Options;

namespace Report.Web.Services;

public sealed class FileUploadService(DocumentBrowserService browser,
    IOptionsMonitor<Options.ReportOptions> options, IWebHostEnvironment environment)
{
    private int activeUploads;
    public int ActiveUploads => Volatile.Read(ref activeUploads);
    public string RootVersion => options.CurrentValue.DocumentRootVersion;
    public int MaxFileSizeMb => options.CurrentValue.Upload.MaxFileSizeMb;
    public string TemporaryDirectory => ResolveTemporaryDirectory(options.CurrentValue);
    public string FileTypesPath
    {
        get
        {
            var path = Path.GetFullPath(options.CurrentValue.Upload.AllowedFileTypesFile, environment.ContentRootPath);
            var settingsDirectory = Path.GetFullPath(Path.Combine(environment.ContentRootPath, "App_Data")) + Path.DirectorySeparatorChar;
            if (!path.StartsWith(settingsDirectory, StringComparison.OrdinalIgnoreCase)) throw new InvalidDataException("FileType.txt 必須位於受保護的 App_Data 設定目錄。");
            for (var directory = new DirectoryInfo(Path.GetDirectoryName(path)!); directory is not null; directory = directory.Parent)
                if ((directory.Attributes & FileAttributes.ReparsePoint) != 0) throw new InvalidDataException("設定目錄不可使用連結。");
            if (File.Exists(path) && (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0) throw new InvalidDataException("設定檔不可使用連結。");
            return path;
        }
    }
    public string[] AllowedExtensions()
    {
        var path = FileTypesPath;
        var entries = File.ReadAllLines(path, new System.Text.UTF8Encoding(false, true))
            .Select(s => s.Trim().TrimStart('\uFEFF')).Where(s => s.Length > 0)
            .Select(s => "." + s.TrimStart('.').ToLowerInvariant()).ToArray();
        if (entries.Length == 0 || entries.Any(s => !System.Text.RegularExpressions.Regex.IsMatch(s, @"^\.[a-z0-9]+$")
            || new[] { ".accdb", ".mdb", ".laccdb", ".ldb" }.Contains(s, StringComparer.OrdinalIgnoreCase)))
            throw new InvalidDataException("允許的檔案類型清單尚未設定或格式錯誤。");
        return entries.Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
    }

    public async Task<bool> SaveAsync(string? folder, string name, Stream source, CancellationToken cancellationToken, string? rootVersion = null)
    {
        await FileManagementService.WriteGate.WaitAsync(cancellationToken);
        long maximum;
        string temporaryDirectory;
        try
        {
            browser.ValidateRootVersion(rootVersion);
            var current = options.CurrentValue;
            temporaryDirectory = ResolveTemporaryDirectory(current);
            SettingsValidation.ValidateStoragePaths(current.DocumentRoot, temporaryDirectory);
            maximum = checked((long)current.Upload.MaxFileSizeMb * 1_000_000);
            Interlocked.Increment(ref activeUploads);
        }
        finally { FileManagementService.WriteGate.Release(); }
        try { return await SaveCoreAsync(folder, name, source, maximum, temporaryDirectory, cancellationToken); }
        finally { Interlocked.Decrement(ref activeUploads); }
    }
    private async Task<bool> SaveCoreAsync(string? folder, string name, Stream source, long maximum,
        string temporaryDirectory, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(name) || name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0
            || name.Contains('/') || name.Contains('\\') || name.EndsWith('.') || name.EndsWith(' ')
            || System.Text.RegularExpressions.Regex.IsMatch(name, @"^(CON|PRN|AUX|NUL|COM[0-9]|LPT[0-9])(?:\.|$)", System.Text.RegularExpressions.RegexOptions.IgnoreCase))
            throw new InvalidDataException("檔名無效。");
        if (!AllowedExtensions().Contains(Path.GetExtension(name), StringComparer.OrdinalIgnoreCase))
            throw new InvalidDataException("不允許此副檔名，請依允許的檔案類型上傳。");
        var directory = browser.ResolvePath(folder, true);
        var destination = Path.Combine(directory, name);
        ValidateDestination();
        Directory.CreateDirectory(temporaryDirectory);
        var temporary = Path.Combine(temporaryDirectory, Guid.NewGuid().ToString("N") + ".upload");
        var existed = false;
        try
        {
            await using (var output = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None,
                65536, FileOptions.Asynchronous | FileOptions.SequentialScan))
            {
                var buffer = new byte[65536];
                long received = 0;
                int read;
                while ((read = await source.ReadAsync(buffer, cancellationToken)) > 0)
                {
                    received += read;
                    if (received > maximum) throw new InvalidDataException($"檔案超過單檔上限 {maximum / 1_000_000} MB。");
                    await output.WriteAsync(buffer.AsMemory(0, read), cancellationToken);
                }
                await output.FlushAsync(cancellationToken);
            }
            cancellationToken.ThrowIfCancellationRequested();
            await FileManagementService.WriteGate.WaitAsync(cancellationToken);
            try
            {
                if (!string.Equals(directory, browser.ResolvePath(folder, true), StringComparison.OrdinalIgnoreCase))
                    throw new IOException("文件目錄已變更。");
                ValidateDestination();
                existed = File.Exists(destination);
                File.Move(temporary, destination, overwrite: true);
            }
            finally { FileManagementService.WriteGate.Release(); }
        }
        finally
        {
            if (File.Exists(temporary)) File.Delete(temporary);
        }
        return existed;

        void ValidateDestination()
        {
            if (Directory.Exists(destination)) throw new InvalidDataException("此名稱已被資料夾使用。");
            if (File.Exists(destination))
                browser.ResolvePath(string.IsNullOrEmpty(folder) ? name : folder + "/" + name, false);
            if (new[] { ".accdb", ".mdb", ".laccdb", ".ldb" }.Any(ext => name.Contains(ext, StringComparison.OrdinalIgnoreCase)))
                throw new InvalidDataException("不允許上傳資料庫及鎖定檔。");
        }
    }
    private string ResolveTemporaryDirectory(Options.ReportOptions current)
    {
        var configured = string.IsNullOrWhiteSpace(current.Upload.TemporaryDirectory)
            ? Path.Combine(environment.ContentRootPath, "App_Data", "UploadTemp")
            : current.Upload.TemporaryDirectory;
        return Path.TrimEndingDirectorySeparator(Path.GetFullPath(configured));
    }
}
