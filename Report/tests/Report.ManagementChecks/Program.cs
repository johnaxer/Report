using System.Security.Claims;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Report.Web.Options;
using Report.Web.Services;

var workspace = Path.GetFullPath(args.Single());
var root = Path.Combine(workspace, "output", "management-checks", Guid.NewGuid().ToString("N"));
Directory.CreateDirectory(root);
var options = new Monitor(new ReportOptions { DocumentRoot = root });
var browser = new DocumentBrowserService(options);
var auth = new TestAuthentication();
var uploads = new FileUploadService(browser, options, new EnvironmentStub(Path.Combine(workspace, "Report", "src", "Report.Web")));
var metadataRoot = Path.Combine(workspace, "output", "management-link-checks", Guid.NewGuid().ToString("N"));
var metadataEnvironment = new EnvironmentStub(metadataRoot);
var fileLinks = new FileLinkService(browser, options, new EphemeralDataProtectionProvider(), metadataEnvironment, NullLogger<FileLinkService>.Instance);
var service = new FileManagementService(browser, uploads, auth, new TestAuthorization(), NullLogger<FileManagementService>.Instance,
    new AuditLogService(metadataEnvironment, NullLogger<AuditLogService>.Instance), fileLinks);
var checks = 0;
void Check(bool value, string label) { if (!value) throw new Exception(label); checks++; Console.WriteLine("PASS " + label); }
async Task Reject(Func<Task> action, string label)
{
    try { await action(); } catch (Exception ex) when (ex is InvalidDataException or UnauthorizedAccessException or IOException or InvalidFileLinkException) { Check(true, label); return; }
    throw new Exception("Expected rejection: " + label);
}

for (var index = 1; index <= 25; index++) File.WriteAllText(Path.Combine(root, $"page-{index:00}.txt"), index.ToString());
var firstPage = await browser.ListDirectoryPageAsync(null, 1, 10);
var thirdPage = await browser.ListDirectoryPageAsync(null, 3, 10);
Check(firstPage.Items.Count == 10 && firstPage.Total == 25 && firstPage.PageCount == 3,
    "directory list returns server-side pagination metadata");
Check(thirdPage.Items.Count == 5 && thirdPage.Page == 3 &&
    !firstPage.Items.Select(x => x.Name).Intersect(thirdPage.Items.Select(x => x.Name)).Any(),
    "directory pagination returns distinct pages");
var normalizedPage = await browser.ListDirectoryPageAsync(null, 99, 999);
Check(normalizedPage.PageSize == 20 && normalizedPage.Page == 2,
    "directory pagination restricts page sizes and clamps the page");
foreach (var file in Directory.EnumerateFiles(root, "page-*.txt")) File.Delete(file);

for (var index = 1; index <= 205; index++) File.WriteAllText(Path.Combine(root, $"all-{index:000}.txt"), index.ToString());
var completeList = await browser.ListDirectoryAllAsync(null);
Check(completeList.Count == 205, "management directory list is not truncated or paginated");
foreach (var file in Directory.EnumerateFiles(root, "all-*.txt")) File.Delete(file);

Directory.CreateDirectory(Path.Combine(root, "tree-a", "tree-b"));
Directory.CreateDirectory(Path.Combine(root, "tree-c"));
var folderTree = await browser.ListFolderTreeAsync();
Check(folderTree.Select(node => node.Path).SequenceEqual(["tree-a", "tree-c"])
      && folderTree[0].Children.Single().Path == "tree-a/tree-b",
    "folder tree returns sorted recursive relative paths");
Directory.Delete(Path.Combine(root, "tree-a"), true);
Directory.Delete(Path.Combine(root, "tree-c"), true);

File.WriteAllText(Path.Combine(root, "linked.txt"), "first");
using (var direct = browser.OpenDownload("linked.txt", browser.RootVersion)) Check(direct.Length == 5, "direct download does not require link metadata");
Check(fileLinks.Summary().Count == 0, "direct download does not create a location record");
var issued = await fileLinks.IssueAsync("linked.txt", browser.RootVersion);
var issuedUri = new Uri(issued.Url);
var sharedToken = Uri.UnescapeDataString(issuedUri.Query[3..]);
Check(issuedUri.AbsolutePath == "/download", "share link points to the download preparation page");
Check(fileLinks.Summary().Count == 1 && issued.ExpiresAtUtc > DateTime.UtcNow.AddDays(179), "share link lazily creates one 180-day location record");
var sharedInfo = await fileLinks.InspectSharedAsync(sharedToken);
Check(sharedInfo.FileName == "linked.txt" && sharedInfo.ExpiresAtUtc == issued.ExpiresAtUtc,
    "download preparation validates the link and returns safe file information");
{
    var shared = await fileLinks.OpenSharedAsync(sharedToken); using var stream = shared.Stream;
    Check(new StreamReader(stream).ReadToEnd() == "first", "issued share link streams the file");
}
File.WriteAllText(Path.Combine(root, "linked.txt"), "external replacement");
{
    var shared = await fileLinks.OpenSharedAsync(sharedToken); using var stream = shared.Stream;
    Check(new StreamReader(stream).ReadToEnd() == "external replacement", "external same-path replacement keeps the link valid");
}
await service.RenameAsync("linked.txt", "renamed.txt");
await Reject(async () => { var download = await fileLinks.OpenSharedAsync(sharedToken); await download.Stream.DisposeAsync(); }, "system rename invalidates the old location link");
File.WriteAllText(Path.Combine(root, "linked.txt"), "new same-name file");
await Reject(async () => { var download = await fileLinks.OpenSharedAsync(sharedToken); await download.Stream.DisposeAsync(); }, "same-name file after system rename does not revive the old link");
var restoredLink = await fileLinks.IssueAsync("linked.txt", browser.RootVersion);
var restoredToken = Uri.UnescapeDataString(new Uri(restoredLink.Url).Query[3..]);
File.Delete(Path.Combine(root, "linked.txt"));
await Reject(async () => { var download = await fileLinks.OpenSharedAsync(restoredToken); await download.Stream.DisposeAsync(); }, "missing external file makes the link temporarily invalid");
Check(fileLinks.Summary().Count == 1, "missing shared download does not automatically delete location metadata");
File.WriteAllText(Path.Combine(root, "linked.txt"), "restored externally");
{
    var shared = await fileLinks.OpenSharedAsync(restoredToken); using var stream = shared.Stream;
    Check(stream.Length > 0, "external restoration at the same path revives the link");
}
File.Delete(Path.Combine(root, "linked.txt"));
var cleanupPreview = await fileLinks.PreviewCleanupAsync();
var cleanup = await fileLinks.CleanupAsync(cleanupPreview);
Check(cleanup.Removed == 1 && fileLinks.Summary().Count == 0, "manual cleanup permanently removes missing location records");
File.Delete(Path.Combine(root, "renamed.txt"));

File.WriteAllText(Path.Combine(root, "revocable.txt"), "revocable");
var revocableLink = await fileLinks.IssueAsync("revocable.txt", browser.RootVersion);
var revocableToken = Uri.UnescapeDataString(new Uri(revocableLink.Url).Query[3..]);
var revocableItem = (await fileLinks.QueryAsync("revocable.txt", 1, 20)).Items.Single();
await Reject(() => fileLinks.DeleteAsync(revocableItem.Path, "stale-version"), "stale location version cannot delete a record");
Check(fileLinks.Summary().Count == 1, "failed location deletion preserves the record");
var deletedLocation = await fileLinks.DeleteAsync(revocableItem.Path, revocableItem.Version);
Check(deletedLocation.Remaining == 0 && fileLinks.Summary().Count == 0, "single location deletion removes the entire record");
await Reject(async () => { var download = await fileLinks.OpenSharedAsync(revocableToken); await download.Stream.DisposeAsync(); },
    "single location deletion invalidates every old token for the path");
var replacementLink = await fileLinks.IssueAsync("revocable.txt", browser.RootVersion);
var replacementToken = Uri.UnescapeDataString(new Uri(replacementLink.Url).Query[3..]);
var replacementItem = (await fileLinks.QueryAsync("revocable.txt", 1, 20)).Items.Single();
Check(replacementItem.Version != revocableItem.Version, "copying after deletion creates a new location version");
await Reject(async () => { var download = await fileLinks.OpenSharedAsync(revocableToken); await download.Stream.DisposeAsync(); },
    "a new location version does not revive deleted old tokens");
{
    var replacementDownload = await fileLinks.OpenSharedAsync(replacementToken); using var stream = replacementDownload.Stream;
    Check(stream.Length > 0, "new token works after recreating the location record");
}
await fileLinks.DeleteAsync(replacementItem.Path, replacementItem.Version);
File.Delete(Path.Combine(root, "revocable.txt"));

await service.CreateFolderAsync(null, "資料 & #");
Check(Directory.Exists(Path.Combine(root, "資料 & #")), "create Unicode folder");
await service.RenameAsync("資料 & #", "目標");
Check(Directory.Exists(Path.Combine(root, "目標")), "rename folder");
await Reject(() => service.CreateFolderAsync(null, "目標"), "duplicate folder");
await Reject(() => service.CreateFolderAsync(null, "../outside"), "reject path traversal name");
await Reject(() => service.CreateFolderAsync("..", "outside"), "reject path traversal parent");
await Reject(() => service.CreateFolderAsync(null, "CON.txt"), "reject reserved name");
await Reject(() => service.RenameAsync("", "root-renamed"), "protect root");
File.WriteAllText(Path.Combine(root, "原始.txt"), "complete original content");
await service.RenameAsync("原始.txt", "報告.txt");
Check(File.Exists(Path.Combine(root, "報告.txt")), "rename file");
await service.TransferAsync("報告.txt", "目標", "複本.txt", true);
Check(File.ReadAllText(Path.Combine(root, "目標", "複本.txt")) == "complete original content" && File.Exists(Path.Combine(root, "報告.txt")), "copy preserves original and contents");
await Reject(() => service.TransferAsync("報告.txt", "目標", "複本.txt", true), "copy conflict");
await Reject(() => service.TransferAsync("報告.txt", "目標", "複本.txt", false), "move conflict");
Check(File.Exists(Path.Combine(root, "報告.txt")), "failed move preserves original");
await service.TransferAsync("報告.txt", "目標", "搬移.txt", false);
Check(!File.Exists(Path.Combine(root, "報告.txt")) && File.Exists(Path.Combine(root, "目標", "搬移.txt")), "move file");
await Reject(() => service.RenameAsync("目標/搬移.txt", "blocked.exe"), "rename respects type policy");
await Reject(() => service.TransferAsync("目標/搬移.txt", "..", "escape.txt", true), "copy cannot escape root");
var fileDelete = await service.InspectDeleteAsync("目標/搬移.txt");
Check(File.Exists(Path.Combine(root, "目標", "搬移.txt")), "inspection does not delete");
await service.DeleteAsync(fileDelete);
Check(!File.Exists(Path.Combine(root, "目標", "搬移.txt")), "confirmed file delete");
await Reject(() => service.DeleteAsync(fileDelete), "reject reused confirmation");
await service.CreateFolderAsync("目標", "子資料夾");
File.WriteAllText(Path.Combine(root, "目標", "子資料夾", "nested.txt"), "nested");
var folderDelete = await service.InspectDeleteAsync("目標");
Check(folderDelete.Files == 2 && folderDelete.Folders == 1, "recursive delete counts");
await Reject(() => service.DeleteAsync(folderDelete), "nonempty folder cannot be deleted");
Check(File.Exists(Path.Combine(root, "目標", "複本.txt")) && File.Exists(Path.Combine(root, "目標", "子資料夾", "nested.txt")),
    "rejected nonempty folder deletion preserves all contents");
File.Delete(Path.Combine(root, "目標", "複本.txt"));
File.Delete(Path.Combine(root, "目標", "子資料夾", "nested.txt"));
Directory.Delete(Path.Combine(root, "目標", "子資料夾"));
await service.DeleteAsync(await service.InspectDeleteAsync("目標"));
Check(!Directory.Exists(Path.Combine(root, "目標")), "folder can be deleted after all contents are removed");
await service.CreateFolderAsync(null, "刪除競態");
var becameNonempty = await service.InspectDeleteAsync("刪除競態");
File.WriteAllText(Path.Combine(root, "刪除競態", "later.txt"), "added after confirmation");
await Reject(() => service.DeleteAsync(becameNonempty), "folder becoming nonempty after confirmation cannot be deleted");
Check(File.Exists(Path.Combine(root, "刪除競態", "later.txt")), "late child remains after rejected folder deletion");
File.Delete(Path.Combine(root, "刪除競態", "later.txt"));
await service.DeleteAsync(await service.InspectDeleteAsync("刪除競態"));
await service.CreateFolderAsync(null, "空資料夾");
var empty = await service.InspectDeleteAsync("空資料夾");
Check(empty.Files == 0 && empty.Folders == 0, "empty folder inspection");
await service.DeleteAsync(empty);
Check(!Directory.Exists(Path.Combine(root, "空資料夾")), "empty folder delete");
await service.CreateFolderAsync(null, "受保護");
File.WriteAllText(Path.Combine(root, "受保護", "users.accdb"), "protected");
var protectedFolder = await service.InspectDeleteAsync("受保護");
Check(protectedFolder.Files == 1, "protected child is reported as nonempty without traversal");
await Reject(() => service.DeleteAsync(protectedFolder), "protected child blocks nonempty folder deletion");
File.WriteAllText(Path.Combine(root, "hidden.txt"), "hidden");
File.SetAttributes(Path.Combine(root, "hidden.txt"), FileAttributes.Hidden);
await Reject(() => service.RenameAsync("hidden.txt", "visible.txt"), "hidden source rejected");
auth.Allowed = false;
await Reject(() => service.CreateFolderAsync(null, "unauthorized"), "service enforces authorization");
await Reject(async () => { await service.InspectDeleteAsync("受保護"); }, "inspection enforces authorization");
Console.WriteLine($"Completed {checks} checks. Isolated fixtures: {root}");

sealed class Monitor(ReportOptions value) : IOptionsMonitor<ReportOptions>
{
    public ReportOptions CurrentValue => value;
    public ReportOptions Get(string? name) => value;
    public IDisposable? OnChange(Action<ReportOptions, string?> listener) => null;
}
sealed class TestAuthentication : AuthenticationStateProvider
{
    public bool Allowed = true;
    public override Task<AuthenticationState> GetAuthenticationStateAsync() => Task.FromResult(new AuthenticationState(
        new ClaimsPrincipal(new ClaimsIdentity(Allowed ? new[] { new Claim(ClaimTypes.Role, "Admin") } : [], "test"))));
}
sealed class TestAuthorization : IAuthorizationService
{
    public Task<AuthorizationResult> AuthorizeAsync(ClaimsPrincipal user, object? resource, IEnumerable<IAuthorizationRequirement> requirements) => AuthorizeAsync(user, resource, "FileManagement");
    public Task<AuthorizationResult> AuthorizeAsync(ClaimsPrincipal user, object? resource, string policyName) => Task.FromResult(user.IsInRole("Admin") ? AuthorizationResult.Success() : AuthorizationResult.Failed());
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
