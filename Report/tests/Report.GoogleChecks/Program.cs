using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Report.Web.Authentication;
using Report.Web.Options;

if (args.Length != 1) throw new InvalidOperationException("請提供 Report.Web 專案目錄。");
var webRoot = Path.GetFullPath(args[0]);
var configuration = new ConfigurationBuilder()
    .SetBasePath(webRoot)
    .AddJsonFile("appsettings.json", optional: false)
    .AddJsonFile("appsettings.Development.json", optional: true)
    .AddUserSecrets(typeof(ReportOptions).Assembly, optional: false)
    .Build();
var reportOptions = configuration.GetSection(ReportOptions.SectionName).Get<ReportOptions>()
    ?? throw new InvalidDataException("找不到 Report 設定。");

var services = new ServiceCollection();
services.AddLogging(builder => builder.AddConsole().SetMinimumLevel(LogLevel.Warning));
services.AddSingleton(TimeProvider.System);
services.AddSingleton<IOptionsMonitor<ReportOptions>>(new StaticOptionsMonitor(reportOptions));
services.AddHttpClient(GoogleWorkspaceGroupAuthorizer.HttpClientName, client =>
{
    client.Timeout = TimeSpan.FromSeconds(10);
    client.DefaultRequestHeaders.UserAgent.ParseAdd("Report-GoogleChecks/1.0");
});
services.AddSingleton<IGoogleWorkspaceGroupAuthorizer, GoogleWorkspaceGroupAuthorizer>();
await using var provider = services.BuildServiceProvider();
await provider.GetRequiredService<IGoogleWorkspaceGroupAuthorizer>().ValidateConfigurationAsync();
Console.WriteLine("PASS Google OAuth、服務帳戶 JSON、DWD 與群組唯讀查詢設定可用（未輸出機密值）。");

sealed class StaticOptionsMonitor(ReportOptions value) : IOptionsMonitor<ReportOptions>
{
    public ReportOptions CurrentValue => value;
    public ReportOptions Get(string? name) => value;
    public IDisposable? OnChange(Action<ReportOptions, string?> listener) => null;
}
