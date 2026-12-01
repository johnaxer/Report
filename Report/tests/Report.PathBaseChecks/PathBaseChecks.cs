using System.Net;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authentication.OpenIdConnect;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.IdentityModel.Protocols;
using Microsoft.IdentityModel.Protocols.OpenIdConnect;
using Report.Web.Services;
using Report.Web.Authentication;

internal static class PathBaseChecks
{
    private static int checks;
    public static async Task Main()
    {
        void Check(bool ok, string label)
        {
            if (!ok) throw new Exception("FAIL " + label);
            checks++;
            Console.WriteLine("PASS " + label);
        }
        var cookieNames = new HashSet<string>();
        foreach (var prefix in new[] { "", "/report", "/exam", "/Report", "/campus/Exam" })
        {
            using var factory = new PathFactory(prefix);
            using var client = factory.CreateClient(new WebApplicationFactoryClientOptions
            {
                BaseAddress = new Uri("https://localhost"), AllowAutoRedirect = false, HandleCookies = true
            });
            var root = prefix + "/";
            if (prefix.Length > 0)
            {
                var noSlash=await client.GetAsync(prefix);
                Check(noSlash.Headers.Location?.OriginalString==root,prefix+" application-root trailing slash");
            }
            var home = await client.GetStringAsync(root);
            Check(home.Contains($"<base href=\"{root}\"") && !home.Contains("{{APPLICATION_BASE}}"), prefix + " home base");
            Check(home.Contains(Uri.EscapeDataString(prefix + "/files")), prefix + " home return URL");
            Check(home.Contains("href=\"css/theme.css\"") && home.Contains("href=\"css/home.css\""), prefix + " home loads editable theme and layout CSS");
            foreach (var asset in new[] { "home.css", "theme.css", "theme-blue.css", "theme-orange.css", "theme-green.css" })
            {
                using var request = new HttpRequestMessage(HttpMethod.Get, prefix + "/css/" + asset);
                request.Headers.TryAddWithoutValidation("Accept-Encoding", "br, gzip");
                var response = await client.SendAsync(request);
                Check(response.IsSuccessStatusCode && response.Content.Headers.ContentType?.MediaType == "text/css"
                    && response.Headers.CacheControl?.NoStore == true && !response.Content.Headers.ContentEncoding.Any(), prefix + " editable stylesheet is uncompressed and not cached: " + asset);
            }
            var themePath = Path.Combine(factory.WebRoot, "css", "theme.css");
            var originalTheme = File.ReadAllText(themePath);
            foreach (var color in new[] { "orange", "green", "blue" })
            {
                File.WriteAllText(themePath, $"@import url(\"./theme-{color}.css\");");
                Check((await client.GetStringAsync(prefix + "/css/theme.css")).Contains($"theme-{color}.css"), prefix + " theme changes after startup without rebuild: " + color);
            }
            File.WriteAllText(themePath, originalTheme);
            File.WriteAllText(Path.Combine(factory.WebRoot, "css", "theme-extra.css"), ":root { --accent: purple; }");
            var newTheme = await client.GetAsync(prefix + "/css/theme-extra.css");
            Check(newTheme.IsSuccessStatusCode && newTheme.Headers.CacheControl?.NoStore == true, prefix + " new theme can be added after startup");
            var loginResponse = await client.GetAsync(prefix + "/login");
            var login = await loginResponse.Content.ReadAsStringAsync();
            foreach (var missing in new[] { "/missing-page", "/Account/Login?ReturnUrl=%2freport", "//Account/Login?ReturnUrl=%2freport", "/not-found" })
            {
                var response = await client.GetAsync("https://localhost" + prefix + missing);
                var body = WebUtility.HtmlDecode(await response.Content.ReadAsStringAsync());
                Check(response.StatusCode == HttpStatusCode.NotFound && response.Headers.Location is null,
                    prefix + " unknown and legacy routes remain 404: " + missing);
                Check(body.Contains("找不到此頁面") && body.Contains("error-shell") && !body.Contains("primary-navigation")
                    && body.Contains("href=\"" + root + "\""), prefix + " standalone 404 with scoped home link: " + missing);
            }
            Check(loginResponse.IsSuccessStatusCode && login.Contains($"<base href=\"{root}\"")
                && login.Contains($"action=\"{prefix}/auth/login\""), prefix + " login form and base");
            Check(login.Contains($"href=\"{prefix}/css/theme.css\"") && Regex.IsMatch(login, "css/app(?:\\.[a-z0-9]+)?\\.css"), prefix + " inner pages load shared theme and relocated app CSS");
            var settings = factory.Services.GetRequiredService<SystemSettingsStore>();
            foreach (var field in new[] { "DB_Classname", "DB_Classname_S" })
            {
                await settings.SaveAsync(settings.Read().Revision, values =>
                {
                    values.StudentAuth.Enabled = true;
                    values.StudentAuth.ClassNameField = field;
                });
                var classLogin = WebUtility.HtmlDecode(await client.GetStringAsync(prefix + "/login"));
                var expected = field == "DB_Classname" ? "班級範例：高一01班、高二07班、高三14班" : "班級範例：101、207、314";
                Check(classLogin.Contains("placeholder=\"" + expected + "\"") && classLogin.Contains("班級(學生)／通關密語(教師)"), prefix + " selected class placeholder and label: " + field);
            }
            await settings.SaveAsync(settings.Read().Revision, values => values.StudentAuth.Enabled = false);
            var teacherLogin = WebUtility.HtmlDecode(await client.GetStringAsync(prefix + "/login"));
            Check(teacherLogin.Contains("placeholder=\"請輸入通關密語\"") && !teacherLogin.Contains("班級範例："), prefix + " disabled students retain teacher placeholder");
            var cookie = loginResponse.Headers.GetValues("Set-Cookie").First(x => x.StartsWith("Report.Antiforgery."));
            var name = cookie.Split('=')[0];
            if (prefix != "/Report") Check(cookieNames.Add(name), prefix + " unique antiforgery name");
            Check(cookie.Contains("path=" + root, StringComparison.OrdinalIgnoreCase), prefix + " antiforgery path");
            var captcha = await client.GetAsync(prefix + "/auth/captcha");
            Check(captcha.Content.Headers.ContentType?.MediaType == "image/png", prefix + " captcha image");
            Check(captcha.Headers.GetValues("Set-Cookie").Any(c => c.Contains("path=" + prefix + "/auth", StringComparison.OrdinalIgnoreCase)
                && c.StartsWith(ApplicationPath.CookieName("Report.Captcha", prefix))), prefix + " captcha scope");
            var token = WebUtility.HtmlDecode(Regex.Match(login, "name=\"__RequestVerificationToken\"[^>]*value=\"([^\"]+)\"").Groups[1].Value);
            Check(token.Length > 0, prefix + " antiforgery token rendered");
            var failedLogin = await client.PostAsync(prefix + "/auth/login", new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["__RequestVerificationToken"]=token, ["UserId"]="test", ["Password"]="test", ["Passphrase"]="test",
                ["VerificationCode"]="invalid", ["ReturnUrl"]="/other/files"
            }));
            Check(failedLogin.StatusCode == HttpStatusCode.Redirect
                && failedLogin.Headers.Location?.OriginalString.StartsWith(prefix + "/login?error=1") == true,
                prefix + " failed login stays inside application");
            var denied = await client.GetAsync(prefix + "/files");
            Check(denied.StatusCode == HttpStatusCode.Redirect
                && denied.Headers.Location?.AbsolutePath == prefix + "/login", prefix + " protected-page challenge");
            var google = await client.GetAsync(prefix + "/auth/google");
            Check(google.StatusCode == HttpStatusCode.Redirect && google.Headers.Location?.Host == "accounts.google.com"
                && Uri.UnescapeDataString(google.Headers.Location.Query).Contains("redirect_uri=https://localhost" + prefix + "/signin-google"),
                prefix + " Google challenge callback");
            Check(google.Headers.GetValues("Set-Cookie").All(c => c.Contains("path=" + root, StringComparison.OrdinalIgnoreCase)),
                prefix + " Google transient-cookie path " + string.Join(",", google.Headers.GetValues("Set-Cookie").Select(c => Regex.Match(c,"path=[^;]+").Value)));
            if(prefix.Length>0)
            {
                var alternate=prefix.ToUpperInvariant();
                var alternateGoogle=await client.GetAsync(alternate+"/auth/google");
                Check(alternateGoogle.Headers.Location?.Host=="accounts.google.com"
                    && alternateGoogle.Headers.GetValues("Set-Cookie").All(c=>c.Contains("path="+root,StringComparison.Ordinal)),
                    prefix+" Google request casing preserves registered callback-cookie path");
                Check(LoginRedirect.SafeReturnUrl(alternate+"/files","/files",prefix)==prefix+"/files",prefix+" return URL casing canonicalized");
            }
            var remoteFailure = await client.GetAsync(prefix + "/signin-google?error=access_denied");
            Check(remoteFailure.Headers.Location?.OriginalString.StartsWith(prefix + "/login?error=1") == true,
                prefix + " Google failure returns locally");
            var signIn = await client.GetAsync(prefix + "/_test/signin");
            var session = signIn.Headers.GetValues("Set-Cookie").Single(c => c.StartsWith("Report.Session."));
            Check(session.StartsWith(ApplicationPath.CookieName("Report.Session", prefix) + "=")
                && session.Contains("path=" + root, StringComparison.OrdinalIgnoreCase), prefix + " session-cookie scope");
            Check(session.Contains("httponly", StringComparison.OrdinalIgnoreCase)
                && !session.Contains("expires=", StringComparison.OrdinalIgnoreCase), prefix + " session cookie remains HttpOnly and nonpersistent");
            foreach (var role in new[] { "User", "管理員", "超級管理員" })
            {
                await client.GetAsync(prefix + "/_test/signin?role=" + Uri.EscapeDataString(role));
                var expected = prefix + (role == "User" ? "/files" : "/manage/files");
                var existingLogin = await client.GetAsync(prefix + "/login");
                Check(existingLogin.StatusCode == HttpStatusCode.Redirect && existingLogin.Headers.Location?.OriginalString == expected,
                    prefix + " authenticated login goes to role feature page: " + role);
                var returnLogin = await client.GetAsync(prefix + "/login?returnUrl=" + Uri.EscapeDataString(prefix + "/download?t=test"));
                Check(returnLogin.Headers.Location?.OriginalString == prefix + "/download?t=test", prefix + " authenticated login preserves safe return: " + role);
                foreach (var target in new[] { "/login", "/auth/logout", "/not-found", "/", "https://outside.invalid" })
                {
                    var url = target.StartsWith("https:") ? target : prefix + target;
                    var loop = await client.GetAsync(prefix + "/login?returnUrl=" + Uri.EscapeDataString(url));
                    Check(loop.Headers.Location?.OriginalString == expected, prefix + " authenticated login rejects loop or invalid return: " + role + target);
                }
                var missing = await client.GetAsync(prefix + "/missing-page");
                Check(missing.StatusCode == HttpStatusCode.NotFound && !(await missing.Content.ReadAsStringAsync()).Contains("primary-navigation"),
                    prefix + " authenticated 404 has no inner menu: " + role);
            }
            await client.GetAsync(prefix + "/_test/signin?expired=1");
            var expiredLogin = await client.GetAsync(prefix + "/login");
            Check(expiredLogin.IsSuccessStatusCode && (await expiredLogin.Content.ReadAsStringAsync()).Contains("id=\"password\""), prefix + " expired session sees login form");
            await client.GetAsync(prefix + "/_test/signin");
            var deniedReturn = await client.GetAsync(prefix + "/login?returnUrl=" + Uri.EscapeDataString(prefix + "/admin/settings"));
            Check(deniedReturn.Headers.Location?.OriginalString == prefix + "/files", prefix + " user login return cannot select administrator page");
            var filesResponse = await client.GetAsync(prefix + "/files");
            var files = await filesResponse.Content.ReadAsStringAsync();
            Check(filesResponse.IsSuccessStatusCode && files.Contains(prefix + "/files/direct-download?returnUrl="),
                prefix + " authenticated files page and download action");
            var fileToken=WebUtility.HtmlDecode(Regex.Match(files,"name=\"__RequestVerificationToken\"[^>]*value=\"([^\"]+)\"").Groups[1].Value);
            var direct=await client.PostAsync(prefix+"/files/direct-download",new FormUrlEncodedContent(new Dictionary<string,string>
            {
                ["__RequestVerificationToken"]=fileToken, ["path"]="sample.txt", ["rootVersion"]="initial"
            }));
            Check(direct.IsSuccessStatusCode && await direct.Content.ReadAsStringAsync()=="sample",prefix+" direct download");
            using var shareRequest=new HttpRequestMessage(HttpMethod.Post,prefix+"/files/share-link")
            {
                Content=JsonContent.Create(new { path="sample.txt", rootVersion="initial" })
            };
            shareRequest.Headers.Add("RequestVerificationToken",fileToken);
            var share=await client.SendAsync(shareRequest);
            var shareJson=JsonNode.Parse(await share.Content.ReadAsStringAsync())!;
            Check(share.IsSuccessStatusCode && shareJson["url"]!.GetValue<string>().StartsWith("https://localhost"+prefix+"/download?t="),prefix+" public share URL");
            var sharedUri=new Uri(shareJson["url"]!.GetValue<string>());
            var landing=await client.GetStringAsync(sharedUri.PathAndQuery);
            Check(landing.Contains("action=\""+prefix+"/files/shared-download\""),prefix+" shared download form");
            using var rangeRequest=new HttpRequestMessage(HttpMethod.Get,prefix+"/files/shared-download"+sharedUri.Query+"&download=1");
            rangeRequest.Headers.Range=new System.Net.Http.Headers.RangeHeaderValue(0,2);
            var range=await client.SendAsync(rangeRequest);
            Check(range.StatusCode==HttpStatusCode.PartialContent && await range.Content.ReadAsStringAsync()=="sam",prefix+" shared range download");
            var negotiate = await client.PostAsync(prefix + "/_blazor/negotiate?negotiateVersion=1", new StringContent(""));
            Check(negotiate.IsSuccessStatusCode && (await negotiate.Content.ReadAsStringAsync()).Contains("connectionToken"),
                prefix + " Blazor negotiate");
            foreach (var asset in new[] { "/js/file-links.js", "/js/uploads.js", "/js/session-timeout.js", "/_framework/blazor.web.js" })
                Check((await client.GetAsync(prefix + asset)).IsSuccessStatusCode, prefix + " asset " + asset);
            Check(LoginRedirect.SafeReturnUrl("/other/files", "/files", prefix) == prefix + "/files",
                prefix + " sibling return rejected");
            Check(LoginRedirect.SafeReturnUrl(prefix + "/files?x=1", "/files", prefix) == prefix + "/files?x=1",
                prefix + " local return preserved");
            foreach (var bad in new[] { prefix + "/../exam/files", prefix + "/%2e%2e/exam/files", "//outside.invalid", prefix + "/%2f%2foutside", prefix + "/%5cexam" })
                Check(LoginRedirect.SafeReturnUrl(bad, "/files", prefix) == prefix + "/files", prefix + " unsafe return rejected");
            Check(LoginRedirect.AfterRoleRefresh(prefix + "/admin/settings", "User", prefix) == prefix + "/files",
                prefix + " role downgrade redirects within scope");
            var logout=await client.PostAsync(prefix+"/auth/logout",new FormUrlEncodedContent(new Dictionary<string,string>{{"__RequestVerificationToken",fileToken}}));
            Check(logout.Headers.Location?.OriginalString==prefix+"/login",prefix+" logout redirect");
            Check((await client.GetAsync(prefix+"/files")).StatusCode==HttpStatusCode.Redirect,prefix+" logout revokes session");
        }
        Check(ApplicationPath.Url("/校內/Exam","/files")=="/%E6%A0%A1%E5%85%A7/Exam/files","Unicode path is URL encoded");
        Check(LoginRedirect.AfterRoleRefresh("/%E6%A0%A1%E5%85%A7/Exam/admin/settings","User","/校內/Exam")=="/%E6%A0%A1%E5%85%A7/Exam/files","Unicode role downgrade remains scoped");
        foreach(var prefix in new[]{"","/report","/exam"})
        {
            using var factory=new PathFactory(prefix,false);
            using var client=factory.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress=new Uri("https://localhost"),AllowAutoRedirect=false });
            var login=await client.GetAsync(prefix+"/login");
            Check(login.IsSuccessStatusCode && !(await login.Content.ReadAsStringAsync()).Contains("class=\"google-button\""),prefix+" production login without Google credentials");
            foreach (var asset in new[] { "theme.css", "home.css" })
            {
                var response = await client.GetAsync(prefix + "/css/" + asset);
                Check(response.IsSuccessStatusCode && response.Headers.CacheControl?.NoStore == true,
                    prefix + " production editable CSS bypasses immutable asset caching: " + asset);
            }
            File.WriteAllText(Path.Combine(factory.WebRoot, "css", "theme.css"), "@import url(\"./theme-green.css\");");
            Check((await client.GetStringAsync(prefix + "/css/theme.css")).Contains("theme-green.css"),
                prefix + " production theme can change after startup");
            Check((await client.GetAsync(prefix+"/auth/google")).StatusCode==HttpStatusCode.NotFound,prefix+" disabled Google entry");
            Check((await client.GetAsync(prefix+"/signin-google?error=access_denied")).StatusCode==HttpStatusCode.NotFound,prefix+" disabled Google callback");
        }
        Console.WriteLine($"Completed {checks} application path checks.");
    }
}

internal sealed class PathFactory : WebApplicationFactory<global::Program>
{
    public string WebRoot => Path.Combine(root, "wwwroot");
    private readonly string prefix;
    private readonly string root;
    private readonly bool googleEnabled;
    public PathFactory(string prefix,bool googleEnabled=true)
    {
        this.prefix=prefix;
        this.googleEnabled=googleEnabled;
        var reportRoot=FindReportRoot();
        root=Path.Combine(Path.GetTempPath(),"ReportPathChecks-"+Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path.Combine(root,"App_Data"));
        CopyDirectory(Path.Combine(reportRoot,"src","wwwroot"),Path.Combine(root,"wwwroot"));
        File.WriteAllText(Path.Combine(root,"App_Data","FileType.txt"),".txt\n.pdf\n");
        Directory.CreateDirectory(Path.Combine(root,"documents"));
        Directory.CreateDirectory(Path.Combine(root,"upload"));
        File.WriteAllText(Path.Combine(root,"documents","sample.txt"),"sample");
        File.WriteAllText(Path.Combine(root,"credential.json"),"{}");
        var config=JsonNode.Parse(File.ReadAllText(Path.Combine(reportRoot,"src","appsettings.json")))!;
        config["Report"]!["DocumentRoot"]=Path.Combine(root,"documents");
        config["Report"]!["Upload"]!["TemporaryDirectory"]=Path.Combine(root,"upload");
        config["Report"]!["PublicBaseUrl"]="https://localhost"+prefix;
        config["Report"]!["LoginSecurity"]!["Passphrase"]="test";
        config["Report"]!["GoogleAuth"]=JsonSerializerNode(new
        {
            Enabled=googleEnabled, Domain="school.edu.tw", Group="users@school.edu.tw", ClientId=googleEnabled?"test-client":"", ClientSecret=googleEnabled?"test-secret":"",
            CallbackPath="/signin-google", RedirectUri="https://localhost"+prefix+"/signin-google",
            ServiceAccountCredentialsPath=Path.Combine(root,"credential.json"), DelegatedAdminEmail="reader@school.edu.tw"
        });
        config["Report"]!["StudentAuth"]!["Enabled"]=false;
        File.WriteAllText(Path.Combine(root,"appsettings.json"),config.ToJsonString());
    }
    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseContentRoot(root).UseEnvironment(googleEnabled?"Development":"Production");
        builder.ConfigureAppConfiguration((_, c) => c.Sources.Clear());
        builder.ConfigureAppConfiguration((_, c) => c.AddJsonFile(Path.Combine(root,"appsettings.json")));
        builder.ConfigureTestServices(services =>
        {
            services.AddSingleton<IStartupFilter>(new PrefixFilter(prefix));
            services.PostConfigure<OpenIdConnectOptions>("GoogleWorkspace", options =>
            {
                if(googleEnabled)
                {
                    options.ClientId="test-client";
                    options.ClientSecret="test-secret";
                }
                options.CallbackPath="/signin-google";
                options.ConfigurationManager=new StaticConfigurationManager<OpenIdConnectConfiguration>(new()
                {
                    Issuer="https://accounts.google.com", AuthorizationEndpoint="https://accounts.google.com/o/oauth2/v2/auth",
                    TokenEndpoint="https://oauth2.googleapis.com/token"
                });
            });
        });
    }
    protected override void Dispose(bool disposing)
    {
        base.Dispose(disposing);
        if (disposing && Directory.Exists(root)) Directory.Delete(root,true);
    }
    private static JsonNode JsonSerializerNode(object value) => System.Text.Json.JsonSerializer.SerializeToNode(value)!;
    private static string FindReportRoot()
    {
        for(var dir=new DirectoryInfo(AppContext.BaseDirectory);dir is not null;dir=dir.Parent)
            if(File.Exists(Path.Combine(dir.FullName,"Report.slnx"))) return dir.FullName;
        throw new Exception("Report root not found");
    }
    private static void CopyDirectory(string source,string target)
    {
        Directory.CreateDirectory(target);
        foreach(var file in Directory.GetFiles(source)) File.Copy(file,Path.Combine(target,Path.GetFileName(file)));
        foreach(var dir in Directory.GetDirectories(source)) CopyDirectory(dir,Path.Combine(target,Path.GetFileName(dir)));
    }
}

internal sealed class PrefixFilter(string prefix) : IStartupFilter
{
    public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) => app =>
    {
        if(prefix.Length>0) app.UsePathBase(prefix);
        app.Use(async (context, after) =>
        {
            if(context.Request.Path == "/_test/signin")
            {
                var role = context.Request.Query["role"].ToString();
                if (role is not ("管理員" or "超級管理員")) role = "User";
                var properties = SessionLifetime.CreateProperties(DateTimeOffset.UtcNow);
                if (context.Request.Query["expired"] == "1")
                    properties.Items[SessionLifetime.AbsoluteExpiresItem] = DateTimeOffset.UtcNow.AddMinutes(-1).ToUnixTimeSeconds().ToString();
                // Test-only identity without a directory account, so no real ACE lookup is performed.
                await context.SignInAsync(CookieAuthenticationDefaults.AuthenticationScheme,
                    new ClaimsPrincipal(new ClaimsIdentity(new[] { new Claim(ClaimTypes.Name,"path-test"), new Claim(ClaimTypes.Role,role) },
                        CookieAuthenticationDefaults.AuthenticationScheme)),
                    properties);
                context.Response.StatusCode=204;
                return;
            }
            await after();
        });
        next(app);
    };
}
