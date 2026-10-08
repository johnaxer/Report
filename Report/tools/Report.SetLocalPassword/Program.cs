using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.FileProviders;
using Report.Web.Services;

if (args.Length != 2)
{
    Console.Error.WriteLine("Usage: Report.SetLocalPassword <Report.Web content root> <user id>");
    return 2;
}

var contentRoot = Path.GetFullPath(args[0]);
var userId = args[1].Trim();
var password = ReadPassword("New local password: ");
var confirmation = ReadPassword("Confirm local password: ");
if (!string.Equals(password, confirmation, StringComparison.Ordinal))
{
    Console.Error.WriteLine("Passwords do not match. No changes were made.");
    return 3;
}

try
{
    var store = new AdministratorStore(new ToolEnvironment(contentRoot), new PasswordHasher<string>());
    var administrator = store.FindByUserId(userId);
    if (administrator is null)
    {
        Console.Error.WriteLine("Administrator account was not found. No changes were made.");
        return 4;
    }

    await store.UpdateAsync(administrator.Id,
        new(administrator.UserId, administrator.UserName, administrator.UserRole,
            administrator.Description, "local", password, confirmation),
        administrator.UpdatedAtUtc);
    Console.WriteLine($"Local password updated for {administrator.UserId} using ASP.NET Core PasswordHasher.");
    return 0;
}
finally
{
    password = string.Empty;
    confirmation = string.Empty;
}

static string ReadPassword(string prompt)
{
    Console.Write(prompt);
    var value = new List<char>();
    while (true)
    {
        var key = Console.ReadKey(intercept: true);
        if (key.Key == ConsoleKey.Enter)
        {
            Console.WriteLine();
            return new string([.. value]);
        }
        if (key.Key == ConsoleKey.Backspace)
        {
            if (value.Count > 0) value.RemoveAt(value.Count - 1);
            continue;
        }
        if (!char.IsControl(key.KeyChar)) value.Add(key.KeyChar);
    }
}

sealed class ToolEnvironment(string contentRoot) : IWebHostEnvironment
{
    public string ApplicationName { get; set; } = "Report.SetLocalPassword";
    public string EnvironmentName { get; set; } = "Maintenance";
    public string ContentRootPath { get; set; } = contentRoot;
    public string WebRootPath { get; set; } = Path.Combine(contentRoot, "wwwroot");
    public IFileProvider ContentRootFileProvider { get; set; } = new PhysicalFileProvider(contentRoot);
    public IFileProvider WebRootFileProvider { get; set; } = new NullFileProvider();
}
