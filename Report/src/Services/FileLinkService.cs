using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.Options;
using Report.Web.Options;

namespace Report.Web.Services;

public sealed record FileLinkLocationEntry(string Version, DateTime CreatedAtUtc);
public sealed record FileLinkIssueResult(string Url, DateTime ExpiresAtUtc);
public sealed record FileLinkSummary(int Count, long Revision, long FileSize, bool Available, string? Error)
{
    public bool DatabaseRecommended => Count > 20_000;
}
public sealed record FileLinkListItem(string Path, string Version, DateTime CreatedAtUtc, bool IsDownloadable);
public sealed record FileLinkPage(IReadOnlyList<FileLinkListItem> Items, int Total, int Page, int PageSize, long Revision)
{
    public int PageCount => Math.Max(1, (int)Math.Ceiling((double)Total / PageSize));
}
public sealed record FileLinkCleanupPreview(int Count, long Revision, IReadOnlyList<string> Candidates);
public sealed record FileLinkCleanupResult(int Removed, int Skipped, int Remaining);
public sealed record FileLinkDeleteResult(int Remaining, long Revision);
public sealed record SharedFileLinkInfo(string FileName, DateTime ExpiresAtUtc);
public sealed record SharedFileDownload(FileStream Stream, string FileName, string Path);
public sealed record FileLinkRemovalSnapshot(IReadOnlyDictionary<string, FileLinkLocationEntry> Entries);

public sealed class InvalidFileLinkException : Exception
{
    public InvalidFileLinkException() : base("此下載連結已失效") { }
}

public sealed class FileLinkService
{
    public static readonly int[] PageSizes = [20, 50, 100];
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web) { WriteIndented = true };
    private static readonly TimeSpan LinkLifetime = TimeSpan.FromDays(180);
    private readonly DocumentBrowserService browser;
    private readonly IOptionsMonitor<ReportOptions> options;
    private readonly IDataProtector protector;
    private readonly ILogger<FileLinkService> logger;
    private readonly SemaphoreSlim gate = new(1, 1);
    private readonly string path;
    private readonly string backupPath;
    private Dictionary<string, FileLinkLocationEntry> current = new(StringComparer.OrdinalIgnoreCase);
    private long revision;
    private string? loadError;

    public FileLinkService(DocumentBrowserService browser, IOptionsMonitor<ReportOptions> options,
        IDataProtectionProvider protection, IWebHostEnvironment environment, ILogger<FileLinkService> logger)
    {
        this.browser = browser;
        this.options = options;
        this.logger = logger;
        protector = protection.CreateProtector("Report.FileDownloadLink.v1");
        path = Path.Combine(environment.ContentRootPath, "App_Data", "FileLinkLocations.json");
        backupPath = path + ".bak";
        Load();
    }

    public FileLinkSummary Summary()
    {
        var snapshot = Volatile.Read(ref current);
        var size = File.Exists(path) ? new FileInfo(path).Length : 0;
        return new(snapshot.Count, Interlocked.Read(ref revision), size, loadError is null, loadError);
    }

    public async Task<FileLinkIssueResult> IssueAsync(string relativePath, string? rootVersion,
        CancellationToken cancellationToken = default)
    {
        await FileManagementService.WriteGate.WaitAsync(cancellationToken);
        try
        {
            EnsureAvailable();
            browser.ValidateRootVersion(rootVersion);
            var normalized = browser.NormalizeRelativePath(relativePath);
            using var validation = browser.OpenDownloadLocked(normalized, rootVersion);
            FileLinkLocationEntry entry;
            await gate.WaitAsync(cancellationToken);
            try
            {
                var snapshot = Volatile.Read(ref current);
                if (!snapshot.TryGetValue(normalized, out entry!))
                {
                    entry = new(Guid.CreateVersion7().ToString(), DateTime.UtcNow);
                    var candidate = Copy(snapshot);
                    candidate.Add(normalized, entry);
                    await SaveAndPublishAsync(candidate, revision + 1, cancellationToken);
                }
            }
            finally { gate.Release(); }

            var expires = DateTime.UtcNow.Add(LinkLifetime);
            var payload = new FileLinkTokenPayload(1, normalized, browser.RootVersion, entry.Version, expires);
            var token = protector.Protect(JsonSerializer.Serialize(payload));
            var baseUrl = options.CurrentValue.PublicBaseUrl.TrimEnd('/');
            return new($"{baseUrl}/download?t={Uri.EscapeDataString(token)}", expires);
        }
        finally { FileManagementService.WriteGate.Release(); }
    }

    public async Task<SharedFileLinkInfo> InspectSharedAsync(string token,
        CancellationToken cancellationToken = default)
    {
        var payload = ReadToken(token);
        await FileManagementService.WriteGate.WaitAsync(cancellationToken);
        try
        {
            var normalized = ValidateLocationLocked(payload);
            try
            {
                using var stream = browser.OpenDownloadLocked(normalized, payload.RootVersion);
                return new(Path.GetFileName(stream.Name), payload.ExpiresAtUtc);
            }
            catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException or UnauthorizedAccessException)
            { throw new InvalidFileLinkException(); }
        }
        catch (InvalidDataException) { throw new InvalidFileLinkException(); }
        finally { FileManagementService.WriteGate.Release(); }
    }

    public async Task<SharedFileDownload> OpenSharedAsync(string token, CancellationToken cancellationToken = default)
    {
        var payload = ReadToken(token);
        await FileManagementService.WriteGate.WaitAsync(cancellationToken);
        try
        {
            var normalized = ValidateLocationLocked(payload);
            try
            {
                var stream = browser.OpenDownloadLocked(normalized, payload.RootVersion);
                return new(stream, Path.GetFileName(stream.Name), normalized);
            }
            catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException or UnauthorizedAccessException)
            { throw new InvalidFileLinkException(); }
        }
        catch (InvalidDataException) { throw new InvalidFileLinkException(); }
        finally { FileManagementService.WriteGate.Release(); }
    }

    public async Task<FileLinkPage> QueryAsync(string? search, int page, int pageSize,
        CancellationToken cancellationToken = default)
    {
        EnsureAvailable();
        pageSize = PageSizes.Contains(pageSize) ? pageSize : 20;
        page = Math.Max(page, 1);
        var snapshot = Volatile.Read(ref current);
        var filtered = snapshot.Where(item => string.IsNullOrWhiteSpace(search)
                || item.Key.Contains(search.Trim(), StringComparison.OrdinalIgnoreCase))
            .OrderBy(item => item.Key, StringComparer.OrdinalIgnoreCase).ToArray();
        var pageCount = Math.Max(1, (int)Math.Ceiling((double)filtered.Length / pageSize));
        page = Math.Min(page, pageCount);
        var selected = filtered.Skip((page - 1) * pageSize).Take(pageSize).ToArray();
        var items = new List<FileLinkListItem>(selected.Length);
        await FileManagementService.WriteGate.WaitAsync(cancellationToken);
        try
        {
            foreach (var item in selected)
                items.Add(new(item.Key, item.Value.Version, item.Value.CreatedAtUtc, browser.IsDownloadableLocked(item.Key)));
        }
        finally { FileManagementService.WriteGate.Release(); }
        return new(items, filtered.Length, page, pageSize, Interlocked.Read(ref revision));
    }

    public async Task<FileLinkCleanupPreview> PreviewCleanupAsync(CancellationToken cancellationToken = default)
    {
        EnsureAvailable();
        var snapshot = Volatile.Read(ref current);
        var candidates = new List<string>();
        await FileManagementService.WriteGate.WaitAsync(cancellationToken);
        try
        {
            foreach (var item in snapshot)
                if (!browser.IsDownloadableLocked(item.Key)) candidates.Add(item.Key);
        }
        finally { FileManagementService.WriteGate.Release(); }
        return new(candidates.Count, Interlocked.Read(ref revision), candidates);
    }

    public async Task<FileLinkCleanupResult> CleanupAsync(FileLinkCleanupPreview preview,
        CancellationToken cancellationToken = default)
    {
        await FileManagementService.WriteGate.WaitAsync(cancellationToken);
        try
        {
            EnsureAvailable();
            await gate.WaitAsync(cancellationToken);
            try
            {
                if (preview.Revision != revision) throw new InvalidDataException("定位資料已異動，請重新檢查後再清理。");
                var candidate = Copy(Volatile.Read(ref current));
                var removed = 0;
                var skipped = 0;
                foreach (var item in preview.Candidates)
                {
                    if (!candidate.ContainsKey(item)) { skipped++; continue; }
                    if (browser.IsDownloadableLocked(item)) { skipped++; continue; }
                    if (candidate.Remove(item)) removed++;
                }
                if (removed > 0) await SaveAndPublishAsync(candidate, revision + 1, cancellationToken);
                return new(removed, skipped, candidate.Count);
            }
            finally { gate.Release(); }
        }
        finally { FileManagementService.WriteGate.Release(); }
    }

    public async Task<FileLinkDeleteResult> DeleteAsync(string relativePath, string expectedVersion,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(expectedVersion))
            throw new InvalidDataException("定位版本無效，請重新整理後再試。");
        await FileManagementService.WriteGate.WaitAsync(cancellationToken);
        try
        {
            EnsureAvailable();
            var normalized = browser.NormalizeRelativePath(relativePath);
            await gate.WaitAsync(cancellationToken);
            try
            {
                var snapshot = Volatile.Read(ref current);
                if (!snapshot.TryGetValue(normalized, out var entry))
                    throw new InvalidDataException("定位紀錄已不存在，請重新整理後再試。");
                if (!string.Equals(entry.Version, expectedVersion, StringComparison.Ordinal))
                    throw new InvalidDataException("定位紀錄已異動，請重新整理後再試。");
                var candidate = Copy(snapshot);
                candidate.Remove(normalized);
                var nextRevision = revision + 1;
                await SaveAndPublishAsync(candidate, nextRevision, cancellationToken);
                return new(candidate.Count, nextRevision);
            }
            finally { gate.Release(); }
        }
        finally { FileManagementService.WriteGate.Release(); }
    }

    internal async Task<FileLinkRemovalSnapshot> RemoveForMutationAsync(string relativePath, bool includeDescendants,
        CancellationToken cancellationToken = default)
    {
        EnsureAvailable();
        var normalized = browser.NormalizeRelativePath(relativePath);
        await gate.WaitAsync(cancellationToken);
        try
        {
            var snapshot = Volatile.Read(ref current);
            var matches = snapshot.Where(item => string.Equals(item.Key, normalized, StringComparison.OrdinalIgnoreCase)
                    || (includeDescendants && item.Key.StartsWith(normalized + "/", StringComparison.OrdinalIgnoreCase)))
                .ToDictionary(item => item.Key, item => item.Value, StringComparer.OrdinalIgnoreCase);
            if (matches.Count == 0) return new(matches);
            var candidate = Copy(snapshot);
            foreach (var item in matches.Keys) candidate.Remove(item);
            await SaveAndPublishAsync(candidate, revision + 1, cancellationToken);
            return new(matches);
        }
        finally { gate.Release(); }
    }

    internal async Task RestoreAfterFailedMutationAsync(FileLinkRemovalSnapshot removal,
        CancellationToken cancellationToken = default)
    {
        if (removal.Entries.Count == 0) return;
        await gate.WaitAsync(cancellationToken);
        try
        {
            var candidate = Copy(Volatile.Read(ref current));
            foreach (var item in removal.Entries)
                if (!candidate.ContainsKey(item.Key) && browser.IsDownloadableLocked(item.Key)) candidate.Add(item.Key, item.Value);
            await SaveAndPublishAsync(candidate, revision + 1, cancellationToken);
        }
        finally { gate.Release(); }
    }

    private void Load()
    {
        if (!File.Exists(path) && !File.Exists(backupPath)) return;
        try
        {
            var loaded = LoadFile(path);
            current = loaded.Locations;
            revision = loaded.Revision;
        }
        catch (Exception primaryError)
        {
            try
            {
                var loaded = LoadFile(backupPath);
                current = loaded.Locations;
                revision = loaded.Revision;
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                File.Copy(backupPath, path, overwrite: true);
                logger.LogCritical(primaryError, "File link locations were restored from backup");
            }
            catch (Exception backupError)
            {
                loadError = "檔案定位資料及備份均無法讀取。";
                logger.LogCritical(backupError, "File link locations and backup are invalid");
            }
        }
    }

    private FileLinkState LoadFile(string source)
    {
        if (!File.Exists(source)) throw new FileNotFoundException();
        var document = JsonSerializer.Deserialize<PersistedFileLinkState>(File.ReadAllText(source, new UTF8Encoding(false, true)), JsonOptions)
            ?? throw new InvalidDataException("定位資料格式錯誤。");
        if (document.SchemaVersion != 1 || document.Revision < 0 || document.Locations is null)
            throw new InvalidDataException("定位資料格式錯誤。");
        var locations = new Dictionary<string, FileLinkLocationEntry>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in document.Locations)
        {
            var normalized = browser.NormalizeRelativePath(item.Key);
            if (!string.Equals(normalized, item.Key, StringComparison.Ordinal)
                || string.IsNullOrWhiteSpace(item.Value.Version)
                || item.Value.CreatedAtUtc.Kind != DateTimeKind.Utc
                || !locations.TryAdd(normalized, item.Value))
                throw new InvalidDataException("定位資料包含無效或重複路徑。");
        }
        return new(document.Revision, locations);
    }

    private async Task SaveAndPublishAsync(Dictionary<string, FileLinkLocationEntry> candidate, long nextRevision,
        CancellationToken cancellationToken)
    {
        var persisted = new PersistedFileLinkState(1, nextRevision, candidate);
        var json = JsonSerializer.Serialize(persisted, JsonOptions);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            await using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None,
                16 * 1024, FileOptions.Asynchronous | FileOptions.WriteThrough))
            {
                var bytes = new UTF8Encoding(false).GetBytes(json);
                await stream.WriteAsync(bytes, cancellationToken);
                await stream.FlushAsync(cancellationToken);
                stream.Flush(flushToDisk: true);
            }
            if (File.Exists(path)) File.Copy(path, backupPath, overwrite: true);
            File.Move(temporary, path, overwrite: true);
            Volatile.Write(ref current, candidate);
            Interlocked.Exchange(ref revision, nextRevision);
        }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
    }

    private void EnsureAvailable()
    {
        if (loadError is not null) throw new InvalidDataException(loadError);
    }

    private static Dictionary<string, FileLinkLocationEntry> Copy(Dictionary<string, FileLinkLocationEntry> source)
        => new(source, StringComparer.OrdinalIgnoreCase);

    private FileLinkTokenPayload ReadToken(string token)
    {
        try
        {
            var payload = JsonSerializer.Deserialize<FileLinkTokenPayload>(protector.Unprotect(token))
                ?? throw new InvalidFileLinkException();
            if (payload.Version != 1 || payload.ExpiresAtUtc.Kind != DateTimeKind.Utc
                || DateTime.UtcNow >= payload.ExpiresAtUtc) throw new InvalidFileLinkException();
            return payload;
        }
        catch (Exception ex) when (ex is CryptographicException or JsonException or FormatException)
        { throw new InvalidFileLinkException(); }
    }

    private string ValidateLocationLocked(FileLinkTokenPayload payload)
    {
        EnsureAvailable();
        browser.ValidateRootVersion(payload.RootVersion);
        var normalized = browser.NormalizeRelativePath(payload.Path);
        var snapshot = Volatile.Read(ref current);
        if (!snapshot.TryGetValue(normalized, out var entry)
            || !CryptographicOperations.FixedTimeEquals(
                Encoding.UTF8.GetBytes(entry.Version), Encoding.UTF8.GetBytes(payload.LocationVersion)))
            throw new InvalidFileLinkException();
        return normalized;
    }

    private sealed record FileLinkTokenPayload(int Version, string Path, string RootVersion,
        string LocationVersion, DateTime ExpiresAtUtc);
    private sealed record PersistedFileLinkState(int SchemaVersion, long Revision,
        Dictionary<string, FileLinkLocationEntry> Locations);
    private sealed record FileLinkState(long Revision, Dictionary<string, FileLinkLocationEntry> Locations);
}
