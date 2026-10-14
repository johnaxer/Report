using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Components.Authorization;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace Report.Web.Services;

public sealed class FileManagementService(DocumentBrowserService browser, FileUploadService uploads,
    AuthenticationStateProvider authentication, IAuthorizationService authorization,
    ILogger<FileManagementService> logger, AuditLogService audit, FileLinkService fileLinks)
{
    internal static readonly SemaphoreSlim WriteGate = new(1, 1);
    private DeleteInspection? pendingDelete;
    private string rootVersion = browser.RootVersion;
    public void UseRoot(string version) => rootVersion = version;

    private async Task AuthorizeAsync()
    {
        var user = (await authentication.GetAuthenticationStateAsync()).User;
        if (!(await authorization.AuthorizeAsync(user, null, "FileManagement")).Succeeded)
            throw new UnauthorizedAccessException();
    }

    public async Task CreateFolderAsync(string? folder, string name)
        => await MutateAsync("CreateFolder", folder, () =>
        {
            var target = Destination(folder, name, false);
            Directory.CreateDirectory(target);
        }, Join(folder, name));

    public async Task RenameAsync(string path, string name)
        => await MutateAsync("Rename", path, () =>
        {
            var source = Source(path);
            var directory = Directory.Exists(source);
            var parent = Parent(path);
            var target = Destination(parent, name, !directory);
            if (directory) Directory.Move(source, target);
            else File.Move(source, target);
        }, Join(Parent(path), name), invalidateSource: true);

    public async Task TransferAsync(string path, string? folder, string name, bool copy)
        => await MutateAsync(copy ? "Copy" : "Move", path, () =>
        {
            var source = Source(path);
            if (Directory.Exists(source)) throw new InvalidDataException("請選取檔案進行複製或搬移。");
            var target = Destination(folder, name, true);
            if (copy)
            {
                // Stage completely before publishing; a failed copy leaves no partial destination.
                var temporary = Path.Combine(Path.GetDirectoryName(target)!, ".report-copy-" + Guid.NewGuid().ToString("N"));
                try
                {
                    using (var output = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                    {
                        File.SetAttributes(temporary, FileAttributes.Hidden);
                        using var input = new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.Read);
                        input.CopyTo(output);
                    }
                    File.Move(temporary, target);
                    File.SetAttributes(target, FileAttributes.Normal);
                }
                finally { if (File.Exists(temporary)) File.Delete(temporary); }
            }
            else File.Move(source, target);
        }, Join(folder, name), invalidateSource: !copy);

    public async Task<DeleteInspection> InspectDeleteAsync(string path)
    {
        await AuthorizeAsync();
        await WriteGate.WaitAsync();
        try
        {
            browser.ValidateRootVersion(rootVersion);
            var source = Source(path);
            var isDirectory = Directory.Exists(source);
            try
            {
                var entries = Snapshot(path);
                return pendingDelete = new(path, source, isDirectory,
                    entries.Count(x => !x.Directory), entries.Count(x => x.Directory) - (isDirectory ? 1 : 0), Fingerprint(entries));
            }
            catch (InvalidDataException) when (isDirectory)
            {
                // A protected child still makes the folder nonempty. Report the direct
                // contents without traversing them; deletion will be rejected below.
                var children = Directory.EnumerateFileSystemEntries(source).ToArray();
                if (children.Length == 0) throw;
                return pendingDelete = new(path, source, true,
                    children.Count(child => !Directory.Exists(child)),
                    children.Count(Directory.Exists), "NonEmptyProtectedFolder");
            }
        }
        finally { WriteGate.Release(); }
    }

    public async Task DeleteAsync(DeleteInspection confirmation)
        => await MutateAsync("Delete", confirmation.Path, () =>
        {
            if (pendingDelete != confirmation) throw new InvalidDataException("請重新開啟刪除確認。");
            pendingDelete = null;
            var source = Source(confirmation.Path);
            if (confirmation.IsDirectory && Directory.Exists(source)
                && Directory.EnumerateFileSystemEntries(source).Any())
                throw new NonEmptyDirectoryException();
            var entries = Snapshot(confirmation.Path);
            if (source != confirmation.FullPath || Fingerprint(entries) != confirmation.Fingerprint)
                throw new InvalidDataException("內容已變更，請關閉視窗並重新檢查後確認刪除。");
            // Never use recursive deletion: a directory must still be empty at deletion time.
            if (confirmation.IsDirectory) Directory.Delete(source, recursive: false);
            else File.Delete(source);
        }, invalidateSource: true);

    private async Task MutateAsync(string operation, string? path, Action action, string? destination = null,
        bool invalidateSource = false)
    {
        var operationId = Guid.CreateVersion7();
        var user = (await authentication.GetAuthenticationStateAsync()).User;
        var actor = user.FindFirst(System.Security.Claims.ClaimTypes.NameIdentifier)?.Value;
        var locked = false;
        FileLinkRemovalSnapshot? removedLinks = null;
        try
        {
            await AuthorizeAsync();
            await WriteGate.WaitAsync();
            locked = true;
            await AuthorizeAsync();
            browser.ValidateRootVersion(rootVersion);
            if (invalidateSource && !string.IsNullOrWhiteSpace(path))
            {
                var includeDescendants = Directory.Exists(Source(path));
                removedLinks = await fileLinks.RemoveForMutationAsync(path, includeDescendants);
            }
            await Task.Run(action);
            logger.LogInformation("File operation {Operation} by {User}: {Path} succeeded", operation,
                (await authentication.GetAuthenticationStateAsync()).User.Identity?.Name ?? "Development", path);
            await audit.WriteAsync(new AuditEntry(actor, "File", operation, destination ?? path, "Success", "OK",
                Source: operation == "CreateFolder" ? null : path, Destination: destination, OperationId: operationId));
        }
        catch (Exception ex)
        {
            if (locked && removedLinks is not null)
            {
                try { await fileLinks.RestoreAfterFailedMutationAsync(removedLinks); }
                catch (Exception restoreError)
                { logger.LogCritical(restoreError, "Failed to restore file-link metadata after {Operation} failed for {Path}", operation, path); }
            }
            logger.LogWarning(ex, "File operation {Operation}: {Path} failed", operation, path);
            await audit.WriteAsync(new AuditEntry(actor, "File", operation, destination ?? path,
                ex is UnauthorizedAccessException ? "Denied" : "Failed", AuditLogService.Reason(ex),
                Source: operation == "CreateFolder" ? null : path, Destination: destination, OperationId: operationId));
            throw;
        }
        finally { if (locked) WriteGate.Release(); }
    }

    private string Source(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) throw new InvalidDataException("無法變更根目錄。");
        var source = browser.ResolvePath(path, false);
        if (DatabaseName(Path.GetFileName(source))) throw new UnauthorizedAccessException();
        return source;
    }

    private string Destination(string? folder, string name, bool file)
    {
        if (string.IsNullOrWhiteSpace(name) || name is "." or ".." || name.EndsWith('.') || name.EndsWith(' ')
            || name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 || name.Contains('/') || name.Contains('\\')
            || Regex.IsMatch(name, @"^(CON|PRN|AUX|NUL|COM[0-9¹²³]|LPT[0-9¹²³])(?:\.|$)", RegexOptions.IgnoreCase)
            || DatabaseName(name)) throw new InvalidDataException("名稱無效，請勿使用保留名稱、路徑符號或資料庫檔名。");
        if (file && !uploads.AllowedExtensions().Contains(Path.GetExtension(name), StringComparer.OrdinalIgnoreCase))
            throw new InvalidDataException("此副檔名不在允許的檔案類型中。");
        var target = Path.Combine(browser.ResolvePath(folder, true), name);
        if (Path.Exists(target)) throw new InvalidDataException("目的地已有同名檔案或資料夾，請更改名稱或選擇其他位置。");
        return target;
    }

    private List<Entry> Snapshot(string path)
    {
        var result = new List<Entry>();
        var pending = new Stack<string>();
        pending.Push(path);
        while (pending.TryPop(out var relative))
        {
            string full;
            try { full = Source(relative); }
            catch (UnauthorizedAccessException)
            {
                throw new InvalidDataException("資料夾內含隱藏、系統、連結或資料庫等受保護項目，無法刪除。");
            }
            var isDirectory = Directory.Exists(full);
            var info = new FileInfo(full);
            result.Add(new(relative, isDirectory, isDirectory ? 0 : info.Length, File.GetLastWriteTimeUtc(full).Ticks));
            if (isDirectory)
                foreach (var child in Directory.EnumerateFileSystemEntries(full))
                    pending.Push(relative + "/" + Path.GetFileName(child));
        }
        return result;
    }

    private static string Fingerprint(List<Entry> entries) => Convert.ToHexString(SHA256.HashData(
        Encoding.UTF8.GetBytes(System.Text.Json.JsonSerializer.Serialize(entries.OrderBy(x => x.Path, StringComparer.Ordinal)))));
    private static bool DatabaseName(string name) => new[] { ".accdb", ".mdb", ".laccdb", ".ldb" }.Any(ext => name.Contains(ext, StringComparison.OrdinalIgnoreCase));
    private static string Parent(string path) => string.Join('/', path.Replace('\\', '/').Split('/').SkipLast(1));
    private static string Join(string? folder, string name) => string.IsNullOrEmpty(folder) ? name : folder.TrimEnd('/', '\\') + "/" + name;
    private static string Display(string? path) => string.IsNullOrWhiteSpace(path) ? "根" : path;
    private sealed record Entry(string Path, bool Directory, long Size, long Modified);
}

public sealed record DeleteInspection(string Path, string FullPath, bool IsDirectory, int Files, int Folders, string Fingerprint);

public sealed class NonEmptyDirectoryException() : IOException("資料夾內仍有檔案或子資料夾，無法刪除。請先清空資料夾後再試。");
