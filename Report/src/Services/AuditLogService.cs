using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Report.Web.Services;

public sealed record AuditEntry(
    string? ActorUserId, string EventType, string Operation, string? Target, string Result,
    string ReasonCode, string? ClientIp = null, string? TargetUserId = null,
    string? Source = null, string? Destination = null, string? RoleBefore = null,
    string? RoleAfter = null, int? HttpStatusCode = null, Guid? OperationId = null);

public sealed record AuditEvent(
    int SchemaVersion, Guid AuditEventId, Guid OperationId, DateTime TimestampUtc,
    string? ActorUserId, string? ClientIp, string EventType, string Operation,
    string? Target, string? TargetUserId, string? Source, string? Destination,
    string? RoleBefore, string? RoleAfter, string Result, string ReasonCode,
    int? HttpStatusCode);

public sealed record AuditPage(IReadOnlyList<AuditEvent> Items, int Total, int Page, int PageSize)
{
    public int PageCount => Math.Max(1, (int)Math.Ceiling((double)Total / PageSize));
}

public sealed record AuditCleanupPreview(int Count, DateOnly? Oldest, DateOnly? Newest);
public sealed record AuditCleanupResult(int Deleted, int Failed, DateOnly? Oldest, DateOnly? Newest);

public sealed class AuditLogService(IWebHostEnvironment environment, ILogger<AuditLogService> logger)
{
    private static readonly Regex DailyName = new(@"^\d{4}-\d{2}-\d{2}\.jsonl$", RegexOptions.Compiled | RegexOptions.CultureInvariant);
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    private readonly SemaphoreSlim gate = new(1, 1);
    private readonly string directory = Path.Combine(environment.ContentRootPath, "App_Data", "Logs");

    public async Task<AuditEvent> WriteAsync(AuditEntry entry)
    {
        var now = DateTime.UtcNow;
        var item = new AuditEvent(1, Guid.CreateVersion7(), entry.OperationId ?? Guid.CreateVersion7(), now,
            Clean(entry.ActorUserId), Clean(entry.ClientIp), Clean(entry.EventType) ?? "Unknown",
            Clean(entry.Operation) ?? "Unknown", Clean(entry.Target), Clean(entry.TargetUserId),
            Clean(entry.Source), Clean(entry.Destination), Clean(entry.RoleBefore), Clean(entry.RoleAfter),
            Clean(entry.Result) ?? "Failed", Clean(entry.ReasonCode) ?? "Unknown", entry.HttpStatusCode);
        var bytes = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(item, JsonOptions) + "\n");
        try
        {
            await gate.WaitAsync();
            try
            {
                Directory.CreateDirectory(directory);
                var path = DailyPath(DateOnly.FromDateTime(now));
                EnsureRegularFile(path);
                await using var stream = new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.Read, 4096, FileOptions.Asynchronous);
                await stream.WriteAsync(bytes);
                await stream.FlushAsync();
            }
            finally { gate.Release(); }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            logger.LogCritical(ex, "Audit log write failed for {EventType}/{Operation}, operation {OperationId}",
                item.EventType, item.Operation, item.OperationId);
        }
        return item;
    }

    public async Task<AuditPage> QueryAsync(DateOnly localDate, TimeZoneInfo zone, int page, int pageSize,
        Func<AuditEvent, bool>? include = null)
    {
        if (pageSize is not (20 or 50 or 100)) throw new ArgumentOutOfRangeException(nameof(pageSize));
        page = Math.Max(page, 1);
        var start = TimeZoneInfo.ConvertTimeToUtc(localDate.ToDateTime(TimeOnly.MinValue), zone);
        var end = TimeZoneInfo.ConvertTimeToUtc(localDate.AddDays(1).ToDateTime(TimeOnly.MinValue), zone);
        var results = new List<AuditEvent>();
        await gate.WaitAsync();
        try
        {
            for (var date = DateOnly.FromDateTime(start); date <= DateOnly.FromDateTime(end.AddTicks(-1)); date = date.AddDays(1))
            {
                var path = DailyPath(date);
                if (!File.Exists(path)) continue;
                EnsureRegularFile(path);
                using var reader = new StreamReader(new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite), new UTF8Encoding(false, true));
                while (await reader.ReadLineAsync() is { } line)
                {
                    try
                    {
                        var item = JsonSerializer.Deserialize<AuditEvent>(line, JsonOptions);
                        if (item is not null && item.TimestampUtc >= start && item.TimestampUtc < end
                            && (include is null || include(item))) results.Add(item);
                    }
                    catch (JsonException ex) { logger.LogError(ex, "Invalid audit line in {File}", path); }
                }
            }
        }
        finally { gate.Release(); }
        var ordered = results.OrderByDescending(item => item.TimestampUtc).ThenByDescending(item => item.AuditEventId).ToArray();
        return new AuditPage(ordered.Skip((int)Math.Min((long)(page - 1) * pageSize, int.MaxValue)).Take(pageSize).ToArray(),
            ordered.Length, page, pageSize);
    }

    public async Task<AuditCleanupPreview> PreviewCleanupAsync(DateTime nowUtc)
    {
        await gate.WaitAsync();
        try { return Preview(ExpiredFiles(nowUtc).Select(x => x.Date).ToArray()); }
        finally { gate.Release(); }
    }

    public async Task<AuditCleanupResult> CleanupAsync(DateTime nowUtc, string actorUserId, string? clientIp)
    {
        var deleted = 0;
        var failed = 0;
        DateOnly? oldest = null, newest = null;
        await gate.WaitAsync();
        try
        {
            foreach (var candidate in ExpiredFiles(nowUtc))
            {
                oldest = oldest is null || candidate.Date < oldest ? candidate.Date : oldest;
                newest = newest is null || candidate.Date > newest ? candidate.Date : newest;
                try { EnsureRegularFile(candidate.Path); File.Delete(candidate.Path); deleted++; }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                { failed++; logger.LogCritical(ex, "Failed to delete expired audit file {File}", candidate.Path); }
            }
        }
        finally { gate.Release(); }
        await WriteAsync(new AuditEntry(actorUserId, "Audit", "Cleanup", oldest is null ? null : $"{oldest:yyyy-MM-dd}..{newest:yyyy-MM-dd}",
            failed == 0 ? "Success" : "Failed", failed == 0 ? "OK" : "DeleteFailed", clientIp));
        return new AuditCleanupResult(deleted, failed, oldest, newest);
    }

    public static string FormatJson(AuditEvent item) => JsonSerializer.Serialize(item, new JsonSerializerOptions(JsonOptions) { WriteIndented = true });

    private string DailyPath(DateOnly date) => Path.Combine(directory, date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) + ".jsonl");

    private IEnumerable<(string Path, DateOnly Date)> ExpiredFiles(DateTime nowUtc)
    {
        if (!Directory.Exists(directory)) yield break;
        foreach (var path in Directory.EnumerateFiles(directory, "*.jsonl", SearchOption.TopDirectoryOnly))
        {
            var name = Path.GetFileName(path);
            if (!DailyName.IsMatch(name) || !DateOnly.TryParseExact(name[..10], "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date)) continue;
            if (date.ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc).AddDays(1).AddDays(365) <= nowUtc)
                yield return (path, date);
        }
    }

    private static AuditCleanupPreview Preview(DateOnly[] dates) => new(dates.Length,
        dates.Length == 0 ? null : dates.Min(), dates.Length == 0 ? null : dates.Max());

    private static void EnsureRegularFile(string path)
    {
        if (File.Exists(path) && (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
            throw new IOException("Audit file link is not allowed.");
    }

    private static string? Clean(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        return new string(value.Where(c => !char.IsControl(c)).Take(1024).ToArray()).Trim();
    }

    public static string Reason(Exception ex) => ex switch
    {
        UnauthorizedAccessException => "AccessDenied",
        InvalidDataException => "InvalidInput",
        FileNotFoundException or DirectoryNotFoundException => "NotFound",
        IOException => "IoError",
        OperationCanceledException => "Cancelled",
        _ => "UnexpectedError"
    };
}
