using System.Collections.Concurrent;

namespace Report.Web.Services;

public sealed class UploadBatchRegistry
{
    private readonly ConcurrentDictionary<Guid, (string UserId, DateTime ExpiresUtc)> batches = new();

    public Guid Create(string userId)
    {
        var now = DateTime.UtcNow;
        foreach (var item in batches.Where(pair => pair.Value.ExpiresUtc < now)) batches.TryRemove(item.Key, out _);
        var id = Guid.CreateVersion7();
        batches[id] = (userId, now.AddHours(1));
        return id;
    }

    public Guid Resolve(string? value, string userId)
    {
        if (!Guid.TryParse(value, out var id) || !batches.TryGetValue(id, out var entry)
            || entry.ExpiresUtc < DateTime.UtcNow || !string.Equals(entry.UserId, userId, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("上傳批次已失效，請重新選取檔案。");
        return id;
    }
}
