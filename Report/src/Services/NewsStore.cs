using System.Security.Cryptography;
using System.Text;

namespace Report.Web.Services;

public sealed record NewsSnapshot(string Text, string Revision);

public sealed class NewsStore(IWebHostEnvironment environment)
{
    private readonly SemaphoreSlim gate = new(1, 1);
    private readonly string path = Path.Combine(environment.ContentRootPath, "App_Data", "News.md");
    private static readonly UTF8Encoding Utf8 = new(false, true);

    public async Task<NewsSnapshot> ReadAsync()
    {
        await gate.WaitAsync();
        try { return await ReadCoreAsync(); }
        finally { gate.Release(); }
    }

    public async Task<NewsSnapshot> SaveAsync(string text, string expectedRevision)
    {
        ArgumentNullException.ThrowIfNull(text);
        await gate.WaitAsync();
        try
        {
            var current = await ReadCoreAsync();
            if (!string.Equals(current.Revision, expectedRevision, StringComparison.Ordinal))
                throw new InvalidDataException("網站公告已由其他人修改，請重新讀取後再編輯；目前內容未被覆蓋。");
            await SystemSettingsStore.AtomicWriteAsync(path, text);
            return new NewsSnapshot(text, Revision(Utf8.GetBytes(text)));
        }
        finally { gate.Release(); }
    }

    private async Task<NewsSnapshot> ReadCoreAsync()
    {
        if (!File.Exists(path)) return new NewsSnapshot("", "missing");
        if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
            throw new IOException("News.md 不可為連結檔案。");
        var bytes = await File.ReadAllBytesAsync(path);
        var offset = bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF ? 3 : 0;
        var text = Utf8.GetString(bytes.AsSpan(offset));
        return new NewsSnapshot(text, Revision(bytes));
    }

    private static string Revision(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes));
}
