using Microsoft.Extensions.Options;
using Report.Web.Options;

namespace Report.Web.Services;

public sealed class DocumentBrowserService(IOptionsMonitor<ReportOptions> options)
{
    public string RootVersion => options.CurrentValue.DocumentRootVersion;
    public void ValidateRootVersion(string? version)
    {
        if ((string.IsNullOrEmpty(version) ? "initial" : version) != RootVersion)
            throw new InvalidDataException("文件根目錄已切換，舊連結或佇列已失效，請重新整理並選擇位置。");
    }
    public Task<IReadOnlyList<DocumentItem>> ListRootAsync(CancellationToken cancellationToken = default)
        => ListDirectoryAsync(null, cancellationToken);

    public Task<IReadOnlyList<DocumentItem>> ListDirectoryAsync(string? relativePath, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        IReadOnlyList<DocumentItem> items = ReadVisibleItems(relativePath).Take(200).ToArray();
        return Task.FromResult(items);
    }

    public Task<IReadOnlyList<DocumentItem>> ListDirectoryAllAsync(string? relativePath, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        IReadOnlyList<DocumentItem> items = ReadVisibleItems(relativePath);
        return Task.FromResult(items);
    }

    public Task<IReadOnlyList<FolderTreeNode>> ListFolderTreeAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        IReadOnlyList<FolderTreeNode> nodes = ReadFolderNodes(ResolvePath(null, requireDirectory: true), "", cancellationToken);
        return Task.FromResult(nodes);
    }

    public Task<DocumentPage> ListDirectoryPageAsync(string? relativePath, int page, int pageSize,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        pageSize = DocumentPage.NormalizePageSize(pageSize);
        page = Math.Max(1, page);
        var items = ReadVisibleItems(relativePath);

        var total = items.Length;
        var pageCount = Math.Max(1, (int)Math.Ceiling(total / (double)pageSize));
        page = Math.Min(page, pageCount);
        var pageItems = items.Skip((page - 1) * pageSize).Take(pageSize).ToArray();

        return Task.FromResult(new DocumentPage(pageItems, total, page, pageSize));
    }

    private DocumentItem[] ReadVisibleItems(string? relativePath)
    {
        var directoryPath = ResolvePath(relativePath, requireDirectory: true);
        return Directory.EnumerateFileSystemEntries(directoryPath)
            .Select(CreateItem)
            .Where(static item => item is not null)
            .Cast<DocumentItem>()
            .OrderByDescending(static item => item.IsDirectory)
            .ThenBy(static item => item.Name, StringComparer.CurrentCultureIgnoreCase)
            .ToArray();
    }

    private static FolderTreeNode[] ReadFolderNodes(string directoryPath, string relativePath,
        CancellationToken cancellationToken)
    {
        var nodes = new List<FolderTreeNode>();
        foreach (var path in Directory.EnumerateDirectories(directoryPath)
                     .OrderBy(Path.GetFileName, StringComparer.CurrentCultureIgnoreCase))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var attributes = File.GetAttributes(path);
            if ((attributes & (FileAttributes.Hidden | FileAttributes.System | FileAttributes.ReparsePoint)) != 0)
                continue;

            var name = Path.GetFileName(path);
            var childPath = string.IsNullOrEmpty(relativePath) ? name : relativePath + "/" + name;
            IReadOnlyList<FolderTreeNode> children;
            try { children = ReadFolderNodes(path, childPath, cancellationToken); }
            catch (Exception ex) when (ex is UnauthorizedAccessException or IOException)
            {
                // Keep the visible folder in the tree even when its descendants cannot be enumerated.
                children = [];
            }
            nodes.Add(new FolderTreeNode(name, childPath, children));
        }

        return nodes.ToArray();
    }

    public string ResolvePath(string? relativePath, bool requireDirectory)
    {
        var root = Path.GetFullPath(options.CurrentValue.DocumentRoot);
        if (!Directory.Exists(root))
        {
            throw new DirectoryNotFoundException("The configured document root does not exist.");
        }

        var directoryPath = root;
        if (!string.IsNullOrEmpty(relativePath))
        {
            // Validate each segment before touching the filesystem, including Windows aliases.
            var segments = relativePath.Replace('\\', '/').Split('/');
            foreach (var segment in segments)
            {
                if (string.IsNullOrWhiteSpace(segment) || segment is "." or ".."
                    || segment.EndsWith('.') || segment.EndsWith(' ')
                    || segment.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
                {
                    throw new UnauthorizedAccessException("Invalid directory path.");
                }
            }

            for (var index = 0; index < segments.Length; index++)
            {
                var segment = segments[index];
                directoryPath = Path.Combine(directoryPath, segment);
                var attributes = File.GetAttributes(directoryPath);
                if ((attributes & (FileAttributes.Hidden | FileAttributes.System | FileAttributes.ReparsePoint)) != 0
                    || ((index < segments.Length - 1 || requireDirectory) && (attributes & FileAttributes.Directory) == 0))
                {
                    throw new UnauthorizedAccessException("Directory is not available.");
                }
            }
        }

        return directoryPath;
    }

    public string NormalizeRelativePath(string relativePath)
    {
        if (string.IsNullOrWhiteSpace(relativePath)) throw new FileNotFoundException();
        var segments = relativePath.Replace('\\', '/').Split('/');
        foreach (var segment in segments)
        {
            if (string.IsNullOrWhiteSpace(segment) || segment is "." or ".."
                || segment.EndsWith('.') || segment.EndsWith(' ')
                || segment.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
                throw new UnauthorizedAccessException("Invalid file path.");
        }
        return string.Join('/', segments);
    }

    public FileStream OpenDownload(string relativePath, string? rootVersion = null)
    {
        FileManagementService.WriteGate.Wait();
        try
        {
            return OpenDownloadLocked(relativePath, rootVersion);
        }
        finally { FileManagementService.WriteGate.Release(); }
    }

    internal FileStream OpenDownloadLocked(string relativePath, string? rootVersion = null)
    {
        ValidateRootVersion(rootVersion);
        var normalized = NormalizeRelativePath(relativePath);
        var path = ResolvePath(normalized, requireDirectory: false);
        var attributes = File.GetAttributes(path);
        if (IsDatabaseFile(path) || Directory.Exists(path)
            || (attributes & (FileAttributes.Hidden | FileAttributes.System | FileAttributes.ReparsePoint)) != 0)
            throw new UnauthorizedAccessException();
        return new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read,
            64 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan);
    }

    internal bool IsDownloadableLocked(string relativePath)
    {
        try { using var stream = OpenDownloadLocked(relativePath, RootVersion); return true; }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException or UnauthorizedAccessException) { return false; }
    }

    private static bool IsDatabaseFile(string path)
    {
        var name = Path.GetFileName(path);
        return new[] { ".accdb", ".mdb", ".laccdb", ".ldb" }
            .Any(extension => name.EndsWith(extension, StringComparison.OrdinalIgnoreCase)
                || name.Contains(extension + ".", StringComparison.OrdinalIgnoreCase));
    }

    private static DocumentItem? CreateItem(string path)
    {
        var attributes = File.GetAttributes(path);
        if ((attributes & (FileAttributes.Hidden | FileAttributes.System | FileAttributes.ReparsePoint)) != 0)
        {
            return null;
        }

        if ((attributes & FileAttributes.Directory) != 0)
        {
            var directory = new DirectoryInfo(path);
            return new DocumentItem(directory.Name, true, null, directory.LastWriteTimeUtc);
        }

        if (IsDatabaseFile(path)) return null;
        var file = new FileInfo(path);
        return new DocumentItem(file.Name, false, file.Length, file.LastWriteTimeUtc);
    }
}

public sealed record DocumentPage(IReadOnlyList<DocumentItem> Items, int Total, int Page, int PageSize)
{
    public static readonly int[] PageSizes = [10, 20, 50, 100];
    public int PageCount => Math.Max(1, (int)Math.Ceiling(Total / (double)PageSize));
    public static int NormalizePageSize(int value) => PageSizes.Contains(value) ? value : 20;
}

public sealed record DocumentItem(string Name, bool IsDirectory, long? Size, DateTime ModifiedAt)
{
    public string DisplaySize => IsDirectory || Size is null ? "—" : FormatSize(Size.Value);

    private static string FormatSize(long bytes)
    {
        string[] units = ["B", "KB", "MB", "GB", "TB"];
        var value = (double)bytes;
        var unit = 0;
        while (value >= 1000 && unit < units.Length - 1)
        {
            value /= 1000;
            unit++;
        }

        return $"{value:0.#} {units[unit]}";
    }
}

public sealed record FolderTreeNode(string Name, string Path, IReadOnlyList<FolderTreeNode> Children);
