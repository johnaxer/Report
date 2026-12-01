using System.Security.Claims;
using System.Threading.RateLimiting;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authentication.OpenIdConnect;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.IdentityModel.Protocols.OpenIdConnect;
using Microsoft.IdentityModel.Tokens;
using Report.Web.Authentication;
using Report.Web.Authorization;
using Report.Web.Components;
using Report.Web.Options;
using Report.Web.Services;

var builder = WebApplication.CreateBuilder(args);

builder.Logging.ClearProviders();
builder.Logging.AddConsole();
builder.Logging.AddDebug();

var dataProtectionKeysPath = Path.Combine(builder.Environment.ContentRootPath, ".keys");
var dataProtection = builder.Services.AddDataProtection()
    .PersistKeysToFileSystem(new DirectoryInfo(dataProtectionKeysPath))
    .SetApplicationName("Report");
if (OperatingSystem.IsWindows())
{
    dataProtection.ProtectKeysWithDpapi(protectToLocalMachine: true);
}

// Add services to the container.
builder.Services.AddRazorComponents()
    .AddInteractiveServerComponents();
builder.Services.AddCascadingAuthenticationState();
builder.Services.AddHttpContextAccessor();
builder.Services.AddScoped<ApplicationUrls>();
builder.Services.AddDistributedMemoryCache();
builder.Services.AddSingleton(TimeProvider.System);
builder.Services.AddSingleton<DistributedCacheTicketStore>();
builder.Services.AddRateLimiter(options =>
{
    options.AddPolicy("login", context => RateLimitPartition.GetFixedWindowLimiter(
        context.Connection.RemoteIpAddress?.ToString() ?? "unknown",
        _ => new FixedWindowRateLimiterOptions
        {
            PermitLimit = 10,
            Window = TimeSpan.FromMinutes(1),
            QueueLimit = 0,
            AutoReplenishment = true
        }));
});
const string googleScheme = "GoogleWorkspace";
var googleDeployment = builder.Configuration.GetSection("Report:GoogleAuth").Get<GoogleAuthOptions>() ?? new();
builder.Services
    .AddAuthentication(CookieAuthenticationDefaults.AuthenticationScheme)
    .AddCookie(options =>
    {
        options.LoginPath = "/login";
        options.AccessDeniedPath = "/login";
        options.Cookie.Name = "Report.Session";
        options.Cookie.HttpOnly = true;
        options.Cookie.SameSite = SameSiteMode.Lax;
        options.Cookie.SecurePolicy = CookieSecurePolicy.SameAsRequest;
        options.ExpireTimeSpan = SessionLifetime.IdleTimeout;
        options.SlidingExpiration = false;
        options.Events.OnSigningIn = context =>
        {
            context.Properties.Items["report:path-base"] = (context.Request.PathBase.Value ?? "").ToLowerInvariant();
            return Task.CompletedTask;
        };
        options.Events.OnValidatePrincipal = async context =>
        {
            if (!context.Properties.Items.TryGetValue("report:path-base", out var scope)
                || scope != (context.Request.PathBase.Value ?? "").ToLowerInvariant())
            {
                context.RejectPrincipal();
                await context.HttpContext.SignOutAsync(CookieAuthenticationDefaults.AuthenticationScheme);
                return;
            }
            var now = context.HttpContext.RequestServices.GetRequiredService<TimeProvider>().GetUtcNow();
            if (!SessionLifetime.TryGetAbsoluteExpiration(context.Properties, out var absoluteExpiration)
                || now >= absoluteExpiration)
            {
                context.RejectPrincipal();
                await context.HttpContext.SignOutAsync(CookieAuthenticationDefaults.AuthenticationScheme);
                return;
            }
            var userId = context.Principal?.FindFirstValue(ClaimTypes.NameIdentifier);
            if (string.IsNullOrWhiteSpace(userId)) return;
            var administrator = context.HttpContext.RequestServices.GetRequiredService<AdministratorStore>().FindByUserId(userId);
            var identity = context.Principal!.Identity as ClaimsIdentity;
            var authenticationSource = context.Principal.FindFirstValue("report:source");
            if ((authenticationSource == "local" && administrator?.UserAuthType != "local")
                || (authenticationSource == "pop3" && administrator is not null && administrator.UserAuthType != "pop3"))
            {
                context.RejectPrincipal();
                await context.HttpContext.SignOutAsync(CookieAuthenticationDefaults.AuthenticationScheme);
                return;
            }
            var oldRole = identity?.FindFirst(ClaimTypes.Role);
            var newRole = administrator?.UserRole ?? "User";
            var roleChanged = false;
            if (identity is not null && oldRole?.Value != newRole)
            {
                if (oldRole is not null) identity.RemoveClaim(oldRole);
                identity.AddClaim(new Claim(ClaimTypes.Role, newRole));
                roleChanged = true;
            }
            var meaningfulActivity = SessionLifetime.IsMeaningfulRequest(context.Request.Path);
            if (roleChanged && !meaningfulActivity)
                context.Properties.IssuedUtc = now; // Persist the role without extending the existing idle deadline.
            context.ShouldRenew = roleChanged || meaningfulActivity;
        };
        options.Events.OnRedirectToLogin = context =>
        {
            if (context.Request.Path.Equals("/auth/activity"))
            {
                context.Response.StatusCode = StatusCodes.Status401Unauthorized;
                return Task.CompletedTask;
            }
            context.Response.Redirect(context.RedirectUri);
            return Task.CompletedTask;
        };
        options.Events.OnRedirectToAccessDenied = context =>
        {
            if (context.Request.Path.Equals("/auth/activity"))
            {
                context.Response.StatusCode = StatusCodes.Status403Forbidden;
                return Task.CompletedTask;
            }
            context.Response.Redirect(context.RedirectUri);
            return Task.CompletedTask;
        };
    })
    .AddOpenIdConnect(googleScheme, options =>
    {
        options.Authority = "https://accounts.google.com";
        // The handler is initialized even when Google login is disabled.
        // Enabled login still requires real credentials via configuration validation.
        options.ClientId = string.IsNullOrWhiteSpace(googleDeployment.ClientId) ? "disabled" : googleDeployment.ClientId;
        options.ClientSecret = googleDeployment.ClientSecret;
        options.CallbackPath = string.IsNullOrWhiteSpace(googleDeployment.CallbackPath) ? "/signin-google" : googleDeployment.CallbackPath;
        options.ResponseType = OpenIdConnectResponseType.Code;
        options.UsePkce = true;
        options.SaveTokens = false;
        options.GetClaimsFromUserInfoEndpoint = false;
        options.MapInboundClaims = false;
        options.Scope.Clear();
        options.Scope.Add("openid");
        options.Scope.Add("email");
        options.Scope.Add("profile");
        options.TokenValidationParameters = new TokenValidationParameters
        {
            NameClaimType = "name",
            RoleClaimType = ClaimTypes.Role,
            ValidateIssuer = true,
            ValidateAudience = true,
            ValidateLifetime = true
        };
        options.Events = new OpenIdConnectEvents
        {
            OnRedirectToIdentityProvider = context =>
            {
                var configured = context.HttpContext.RequestServices
                    .GetRequiredService<Microsoft.Extensions.Options.IOptionsMonitor<ReportOptions>>()
                    .CurrentValue.GoogleAuth;
                context.ProtocolMessage.Prompt = "select_account";
                context.ProtocolMessage.RedirectUri = configured.RedirectUri;
                return Task.CompletedTask;
            },
            OnTokenValidated = async context =>
            {
                var signIn = context.HttpContext.RequestServices.GetRequiredService<GoogleWorkspaceSignInService>();
                var audit = context.HttpContext.RequestServices.GetRequiredService<AuditLogService>();
                var decision = await signIn.AuthenticateAsync(context.Principal!, context.HttpContext.RequestAborted);
                if (!decision.Succeeded)
                {
                    await audit.WriteAsync(new AuditEntry(null, "Authentication", "Login", decision.UserId,
                        "Failed", decision.ReasonCode, context.HttpContext.Connection.RemoteIpAddress?.ToString(),
                        TargetUserId: decision.UserId, HttpStatusCode: 302));
                    context.Properties!.Items["report:audit-written"] = "1";
                    context.Fail("Google authentication was denied.");
                    return;
                }

                var claims = new[]
                {
                    new Claim(ClaimTypes.NameIdentifier, decision.UserId!),
                    new Claim(ClaimTypes.Name, decision.DisplayName!),
                    new Claim(ClaimTypes.Role, decision.Role!),
                    new Claim("report:source", "google")
                };
                context.Principal = new ClaimsPrincipal(new ClaimsIdentity(
                    claims, CookieAuthenticationDefaults.AuthenticationScheme, ClaimTypes.Name, ClaimTypes.Role));
                SessionLifetime.Initialize(context.Properties!, context.HttpContext.RequestServices
                    .GetRequiredService<TimeProvider>().GetUtcNow());
                await audit.WriteAsync(new AuditEntry(decision.UserId, "Authentication", "Login", decision.UserId,
                    "Success", "OK", context.HttpContext.Connection.RemoteIpAddress?.ToString(),
                    TargetUserId: decision.UserId, HttpStatusCode: 302));
            },
            OnAuthorizationCodeReceived = context =>
            {
                var configured = context.HttpContext.RequestServices
                    .GetRequiredService<Microsoft.Extensions.Options.IOptionsMonitor<ReportOptions>>()
                    .CurrentValue.GoogleAuth;
                if (context.TokenEndpointRequest is not null)
                    context.TokenEndpointRequest.RedirectUri = configured.RedirectUri;
                return Task.CompletedTask;
            },
            OnRemoteFailure = async context =>
            {
                if (context.Properties?.Items.ContainsKey("report:audit-written") != true)
                {
                    var audit = context.HttpContext.RequestServices.GetRequiredService<AuditLogService>();
                    await audit.WriteAsync(new AuditEntry(null, "Authentication", "Login", null,
                        "Failed", "GoogleProviderFailure", context.HttpContext.Connection.RemoteIpAddress?.ToString(),
                        HttpStatusCode: 302));
                }
                var returnUrl = context.Properties?.Items.TryGetValue("report:return-url", out var value) == true ? value : null;
                context.Response.Redirect(LoginRedirect.WithError(returnUrl, context.Request.PathBase));
                context.HandleResponse();
            }
        };
    });
builder.Services.AddOptions<CookieAuthenticationOptions>(CookieAuthenticationDefaults.AuthenticationScheme)
    .Configure<DistributedCacheTicketStore, IHttpContextAccessor>((options, sessions, accessor) =>
    {
        options.SessionStore = sessions;
        options.Cookie = new ApplicationCookieBuilder("Report.Session", accessor, options.Cookie);
    });
builder.Services.AddOptions<Microsoft.AspNetCore.Antiforgery.AntiforgeryOptions>()
    .Configure<IHttpContextAccessor>((options, accessor) =>
        options.Cookie = new ApplicationCookieBuilder("Report.Antiforgery", accessor, options.Cookie));
builder.Services.AddOptions<OpenIdConnectOptions>(googleScheme)
    .Configure<IHttpContextAccessor>((options, accessor) =>
    {
        PathString? CallbackBase(HttpContext context)
        {
            var configured = context.RequestServices.GetRequiredService<Microsoft.Extensions.Options.IOptionsMonitor<ReportOptions>>().CurrentValue.GoogleAuth;
            return Uri.TryCreate(configured.RedirectUri, UriKind.Absolute, out var callback)
                && callback.AbsolutePath.EndsWith(configured.CallbackPath, StringComparison.Ordinal)
                ? new PathString(Uri.UnescapeDataString(callback.AbsolutePath[..^configured.CallbackPath.Length])) : null;
        }
        options.NonceCookie = new ApplicationCookieBuilder("Report.Google.Nonce", accessor, options.NonceCookie, CallbackBase);
        options.CorrelationCookie = new ApplicationCookieBuilder("Report.Google.Correlation", accessor, options.CorrelationCookie, CallbackBase);
    });
var allowAnonymousFileBrowsing = builder.Environment.IsDevelopment()
    && builder.Configuration.GetValue<bool>("Report:Development:AllowAnonymousFileBrowsing");
builder.Services.AddAuthorization(options =>
{
    options.AddPolicy("FileBrowsing", policy => policy.RequireAssertion(context =>
        allowAnonymousFileBrowsing || context.User.Identity?.IsAuthenticated == true));
    options.AddPolicy("ManagementPreview", policy => policy.AddRequirements(
        new CurrentRoleRequirement(AdministratorRoles.SuperAdministrator)));
    options.AddPolicy("AuditRecords", policy => policy.RequireAuthenticatedUser());
    options.AddPolicy("LocalPasswordChange", policy => policy.RequireAuthenticatedUser()
        .AddRequirements(new LocalPasswordChangeRequirement()));
    options.AddPolicy("AuditRecordsAdministration", policy => policy.RequireAuthenticatedUser().AddRequirements(
        new CurrentRoleRequirement(AdministratorRoles.SuperAdministrator)));
    options.AddPolicy("NewsManagement", policy => policy.RequireAuthenticatedUser().AddRequirements(
        new CurrentRoleRequirement(AdministratorRoles.SuperAdministrator)));
    options.AddPolicy("FileManagement", policy => policy.AddRequirements(
        new CurrentRoleRequirement(AdministratorRoles.SuperAdministrator, AdministratorRoles.Administrator)));
});
builder.Services.AddSingleton<SystemSettingsStore>();
builder.Services.AddSingleton<Microsoft.Extensions.Options.IOptionsMonitor<ReportOptions>>(services => services.GetRequiredService<SystemSettingsStore>());
builder.Services.AddScoped<SystemSettingsService>();
builder.WebHost.ConfigureKestrel(options => options.Limits.MaxRequestBodySize = 100_000_000);
builder.Services.Configure<IISServerOptions>(options => options.MaxRequestBodySize = 100_000_000);
builder.Services.AddSingleton<DocumentBrowserService>();
builder.Services.AddSingleton<FileLinkService>();
builder.Services.AddSingleton<FileUploadService>();
builder.Services.AddScoped<FileManagementService>();
builder.Services.AddScoped<FileLinkManagementService>();
builder.Services.AddSingleton<TimeDisplayService>();
builder.Services.AddSingleton<IPasswordHasher<string>, PasswordHasher<string>>();
builder.Services.AddSingleton<IStudentPasswordHashVerifier, StudentPasswordHashVerifier>();
builder.Services.AddSingleton<AdministratorStore>();
builder.Services.AddSingleton<AuditLogService>();
builder.Services.AddSingleton<NewsStore>();
builder.Services.AddScoped<NewsManagementService>();
builder.Services.AddSingleton<UploadBatchRegistry>();
builder.Services.AddScoped<AuditManagementService>();
builder.Services.AddSingleton<RoleChangeNotifier>();
builder.Services.AddScoped<AdministratorManagementService>();
builder.Services.AddScoped<Microsoft.AspNetCore.Authorization.IAuthorizationHandler, CurrentRoleHandler>();
builder.Services.AddScoped<Microsoft.AspNetCore.Authorization.IAuthorizationHandler, LocalPasswordChangeHandler>();
builder.Services.AddScoped<ICurrentPasswordVerifier, Pop3CurrentPasswordVerifier>();
builder.Services.AddScoped<IStudentPasswordSignInService, StudentAccessDbPasswordSignInService>();
builder.Services.AddScoped<IPasswordSignInService, PasswordSignInService>();
builder.Services.AddSingleton<ICaptchaCodeGenerator, CryptographicCaptchaCodeGenerator>();
builder.Services.AddSingleton<CaptchaService>();
builder.Services.AddHttpClient(GoogleWorkspaceGroupAuthorizer.HttpClientName, client =>
{
    client.Timeout = TimeSpan.FromSeconds(10);
    client.DefaultRequestHeaders.UserAgent.ParseAdd("Report/1.0");
});
builder.Services.AddSingleton<IGoogleWorkspaceGroupAuthorizer, GoogleWorkspaceGroupAuthorizer>();
builder.Services.AddScoped<GoogleWorkspaceSignInService>();

var app = builder.Build();
_ = app.Services.GetRequiredService<SystemSettingsStore>();
_ = app.Services.GetRequiredService<FileUploadService>().AllowedExtensions();
_ = app.Services.GetRequiredService<FileLinkService>().Summary();

// Configure the HTTP request pipeline.
if (!app.Environment.IsDevelopment())
{
    app.UseExceptionHandler("/Error", createScopeForErrors: true);
    // The default HSTS value is 30 days. You may want to change this for production scenarios, see https://aka.ms/aspnetcore-hsts.
    app.UseHsts();
}
app.UseStatusCodePagesWithReExecute("/not-found", createScopeForStatusCodePages: true);
app.UseHttpsRedirection();

app.Use(async (context, next) =>
{
    if (context.Request.Path.Equals("/download", StringComparison.OrdinalIgnoreCase))
    {
        context.Response.Headers.CacheControl = "no-store, private";
        context.Response.Headers["Referrer-Policy"] = "no-referrer";
        context.Response.Headers["X-Content-Type-Options"] = "nosniff";
    }
    await next();
});

// The public home remains a small HTML page; render its site labels from the live settings snapshot.
app.Use(async (context, next) =>
{
    if (HttpMethods.IsGet(context.Request.Method) || HttpMethods.IsHead(context.Request.Method))
    {
        var path = context.Request.Path.Value;
        if (path is "" && context.Request.PathBase.HasValue)
        {
            context.Response.Redirect(ApplicationPath.Url(context.Request.PathBase) + context.Request.QueryString);
            return;
        }
        if (path is "/" || string.Equals(path, "/index.htm", StringComparison.OrdinalIgnoreCase))
        {
            var template = await File.ReadAllTextAsync(Path.Combine(app.Environment.WebRootPath, "index.htm"));
            var branding = context.RequestServices.GetRequiredService<SystemSettingsStore>().CurrentValue.Branding;
            var news = await context.RequestServices.GetRequiredService<NewsStore>().ReadAsync();
            var html = HomePageRenderer.Render(template, branding, news.Text, context.Request.PathBase);
            context.Response.Headers.CacheControl = "no-store";
            context.Response.ContentType = "text/html; charset=utf-8";
            if (HttpMethods.IsGet(context.Request.Method)) await context.Response.WriteAsync(html);
            return;
        }
    }
    await next();
});

// Serve the public HTML home page before routing to protected Blazor pages.
var defaultFiles = new DefaultFilesOptions();
defaultFiles.DefaultFileNames.Clear();
defaultFiles.DefaultFileNames.Add("index.htm");
app.UseDefaultFiles(defaultFiles);
app.UseStaticFiles(new StaticFileOptions
{
    OnPrepareResponse = context =>
    {
        var path = context.Context.Request.Path.Value ?? "";
        if (path.Equals("/css/home.css", StringComparison.OrdinalIgnoreCase)
            || (path.StartsWith("/css/theme", StringComparison.OrdinalIgnoreCase)
                && path.EndsWith(".css", StringComparison.OrdinalIgnoreCase)))
            context.Context.Response.Headers.CacheControl = "no-store";
    }
});
app.UseRouting();

app.Use(async (context, next) =>
{
    var google = context.RequestServices.GetRequiredService<Microsoft.Extensions.Options.IOptionsMonitor<ReportOptions>>().CurrentValue.GoogleAuth;
    var callback = string.IsNullOrWhiteSpace(google.CallbackPath) ? "/signin-google" : google.CallbackPath;
    if (!google.Enabled && context.Request.Path.Equals(callback, StringComparison.OrdinalIgnoreCase))
    {
        context.Response.StatusCode = StatusCodes.Status404NotFound;
        return;
    }
    await next();
});
app.UseAuthentication();
app.Use(async (context, next) =>
{
    if ((HttpMethods.IsGet(context.Request.Method) || HttpMethods.IsHead(context.Request.Method))
        && string.Equals(context.Request.Path.Value?.TrimEnd('/'), "/login", StringComparison.OrdinalIgnoreCase)
        && context.User.Identity?.IsAuthenticated == true)
    {
        context.Response.Headers.CacheControl = "no-store";
        context.Response.Redirect(LoginRedirect.ForAuthenticatedLogin(context.Request.Query["returnUrl"],
            context.User.FindFirstValue(ClaimTypes.Role), context.Request.PathBase));
        return;
    }
    await next();
});
app.UseAuthorization();
app.UseRateLimiter();
app.UseAntiforgery();

app.MapStaticAssets();
app.MapRazorComponents<App>()
    .AddInteractiveServerRenderMode();

var authentication = app.MapGroup("/auth");
const string captchaCookieName = "Report.Captcha";
authentication.MapGet("/captcha", (HttpContext context, CaptchaService captcha) =>
{
    var challenge = captcha.CreateChallenge();
    context.Response.Headers.CacheControl = "no-store, no-cache, max-age=0";
    context.Response.Headers.Pragma = "no-cache";
    context.Response.Headers["X-Content-Type-Options"] = "nosniff";
    context.Response.Cookies.Append(ApplicationPath.CookieName(captchaCookieName, context.Request.PathBase), challenge.Token, new CookieOptions
    {
        HttpOnly = true,
        IsEssential = true,
        Path = ApplicationPath.Url(context.Request.PathBase, "/auth"),
        SameSite = SameSiteMode.Strict,
        Secure = context.Request.IsHttps
    });
    return Results.File(challenge.PngBytes, "image/png");
}).AllowAnonymous();

app.MapPost("/files/upload", async (HttpContext context, FileUploadService uploads,
    AuditLogService audit, UploadBatchRegistry batches,
    Microsoft.AspNetCore.Antiforgery.IAntiforgery antiforgery) =>
{
    context.Response.Headers.CacheControl = "no-store";
    var target = DisplayPath(context.Request.Query["path"], context.Request.Query["name"]);
    var ip = context.Connection.RemoteIpAddress?.ToString();
    Guid? operationId = null;
    try
    {
        await antiforgery.ValidateRequestAsync(context);
        operationId = batches.Resolve(context.Request.Query["operationId"], CurrentUserId(context));
        var bodySize = context.Features.Get<Microsoft.AspNetCore.Http.Features.IHttpMaxRequestBodySizeFeature>();
        if (bodySize is { IsReadOnly: false }) bodySize.MaxRequestBodySize = 100_000_000;
        var existing = await uploads.SaveAsync(context.Request.Query["path"], context.Request.Query["name"].ToString(),
            context.Request.Body, context.RequestAborted, context.Request.Query["rootVersion"].ToString());
        await audit.WriteAsync(new AuditEntry(CurrentUserId(context), "File", existing ? "Replace" : "Upload", target,
            "Success", "OK", ip, Destination: target, HttpStatusCode: 200, OperationId: operationId));
        return Results.Ok(new { message = "上傳完成" });
    }
    catch (Microsoft.AspNetCore.Antiforgery.AntiforgeryValidationException)
    { await audit.WriteAsync(new AuditEntry(CurrentUserId(context), "File", "Upload", target, "Denied", "InvalidAntiforgery", ip, HttpStatusCode: 400, OperationId: operationId)); return Results.BadRequest(new { message = "頁面驗證已失效，請重新整理後再試。" }); }
    catch (InvalidDataException ex)
    { await audit.WriteAsync(new AuditEntry(CurrentUserId(context), "File", "Upload", target, "Failed", "InvalidInput", ip, HttpStatusCode: 400, OperationId: operationId)); return Results.BadRequest(new { message = ex.Message }); }
    catch (UnauthorizedAccessException)
    { await audit.WriteAsync(new AuditEntry(CurrentUserId(context), "File", "Upload", target, "Denied", "AccessDenied", ip, HttpStatusCode: 403, OperationId: operationId)); return Results.Json(new { message = "無法寫入此資料夾。" }, statusCode: 403); }
    catch (IOException)
    { await audit.WriteAsync(new AuditEntry(CurrentUserId(context), "File", "Upload", target, "Failed", "IoError", ip, HttpStatusCode: 503, OperationId: operationId)); return Results.Json(new { message = "上傳失敗，請確認目錄及可用空間後重試。" }, statusCode: 503); }
}).RequireAuthorization("FileManagement");

app.MapPost("/files/direct-download", async Task<IResult> (HttpContext context, DocumentBrowserService documents,
    AuditLogService audit, Microsoft.AspNetCore.Antiforgery.IAntiforgery antiforgery,
    Microsoft.AspNetCore.Authorization.IAuthorizationService authorization) =>
{
    context.Response.Headers.CacheControl = "no-store, private";
    context.Response.Headers["X-Content-Type-Options"] = "nosniff";
    var returnUrl = LoginRedirect.SafeReturnUrl(context.Request.Query["returnUrl"], "/files", context.Request.PathBase);
    if (!(await authorization.AuthorizeAsync(context.User, null, "FileBrowsing")).Succeeded)
        return Results.LocalRedirect(ApplicationPath.Url(context.Request.PathBase, "/login") + $"?returnUrl={Uri.EscapeDataString(returnUrl)}");
    string path = "";
    try
    {
        await antiforgery.ValidateRequestAsync(context);
        var form = await context.Request.ReadFormAsync(context.RequestAborted);
        path = form["path"].ToString();
        var rootVersion = form["rootVersion"].ToString();
        var stream = documents.OpenDownload(path, rootVersion);
        await audit.WriteAsync(new AuditEntry(CurrentUserId(context), "File", "Download", path, "Success", "OK",
            context.Connection.RemoteIpAddress?.ToString(), Source: path, HttpStatusCode: 200));
        return Results.File(stream, "application/octet-stream", Path.GetFileName(stream.Name),
            enableRangeProcessing: false);
    }
    catch (Microsoft.AspNetCore.Antiforgery.AntiforgeryValidationException)
    {
        await audit.WriteAsync(new AuditEntry(CurrentUserId(context), "File", "Download", path, "Denied", "InvalidAntiforgery",
            context.Connection.RemoteIpAddress?.ToString(), Source: path, HttpStatusCode: 400));
        return Results.Problem("頁面驗證已失效，請重新整理後再試。", statusCode: 400);
    }
    catch (InvalidDataException)
    {
        await audit.WriteAsync(new AuditEntry(CurrentUserId(context), "File", "Download", path, "Failed", "InvalidInput",
            context.Connection.RemoteIpAddress?.ToString(), Source: path, HttpStatusCode: 410));
        return Results.Problem("頁面資料已失效，請重新整理後再試。", statusCode: 410);
    }
    catch (UnauthorizedAccessException)
    {
        await audit.WriteAsync(new AuditEntry(CurrentUserId(context), "File", "Download", path, "Denied", "AccessDenied",
            context.Connection.RemoteIpAddress?.ToString(), Source: path, HttpStatusCode: 403));
        return Results.Problem("無法存取此檔案。", statusCode: 403);
    }
    catch (FileNotFoundException)
    {
        await audit.WriteAsync(new AuditEntry(CurrentUserId(context), "File", "Download", path, "Failed", "NotFound",
            context.Connection.RemoteIpAddress?.ToString(), Source: path, HttpStatusCode: 404));
        return Results.Problem("檔案不存在或已移除。", statusCode: 404);
    }
    catch (DirectoryNotFoundException)
    {
        await audit.WriteAsync(new AuditEntry(CurrentUserId(context), "File", "Download", path, "Failed", "NotFound",
            context.Connection.RemoteIpAddress?.ToString(), Source: path, HttpStatusCode: 404));
        return Results.Problem("檔案不存在或已移除。", statusCode: 404);
    }
    catch (IOException)
    {
        await audit.WriteAsync(new AuditEntry(CurrentUserId(context), "File", "Download", path, "Failed", "IoError",
            context.Connection.RemoteIpAddress?.ToString(), Source: path, HttpStatusCode: 503));
        return Results.Problem("目前無法讀取檔案，請稍後再試。", statusCode: 503);
    }
}).AllowAnonymous();

app.MapPost("/files/share-link", async Task<IResult> ([FromBody] ShareLinkRequest request, FileLinkService links,
    AuditLogService audit, HttpContext context, Microsoft.AspNetCore.Antiforgery.IAntiforgery antiforgery) =>
{
    context.Response.Headers.CacheControl = "no-store, private";
    var ip = context.Connection.RemoteIpAddress?.ToString();
    try
    {
        await antiforgery.ValidateRequestAsync(context);
        var issued = await links.IssueAsync(request.Path, request.RootVersion, context.RequestAborted);
        await audit.WriteAsync(new AuditEntry(CurrentUserId(context), "FileLink", "Issue", request.Path,
            "Success", "OK", ip, Source: request.Path, Destination: issued.ExpiresAtUtc.ToString("O"), HttpStatusCode: 200));
        return Results.Ok(new { url = issued.Url, expiresAtUtc = issued.ExpiresAtUtc });
    }
    catch (Microsoft.AspNetCore.Antiforgery.AntiforgeryValidationException)
    {
        await audit.WriteAsync(new AuditEntry(CurrentUserId(context), "FileLink", "Issue", request.Path,
            "Denied", "InvalidAntiforgery", ip, HttpStatusCode: 400));
        return Results.BadRequest(new { message = "頁面驗證已失效，請重新整理後再試。" });
    }
    catch (Exception ex) when (ex is InvalidDataException or UnauthorizedAccessException
        or FileNotFoundException or DirectoryNotFoundException)
    {
        await audit.WriteAsync(new AuditEntry(CurrentUserId(context), "FileLink", "Issue", request.Path,
            ex is UnauthorizedAccessException ? "Denied" : "Failed", AuditLogService.Reason(ex), ip, HttpStatusCode: 400));
        return Results.BadRequest(new { message = "無法建立下載連結，檔案目前不存在或無法存取。" });
    }
    catch (IOException)
    {
        await audit.WriteAsync(new AuditEntry(CurrentUserId(context), "FileLink", "Issue", request.Path,
            "Failed", "IoError", ip, HttpStatusCode: 503));
        return Results.Json(new { message = "目前無法建立下載連結，請稍後再試。" }, statusCode: 503);
    }
}).RequireAuthorization("FileBrowsing");

app.MapGet("/files/shared-download", async Task<IResult> (string? t, string? download, FileLinkService links, AuditLogService audit,
    HttpContext context, Microsoft.AspNetCore.Authorization.IAuthorizationService authorization) =>
{
    context.Response.Headers.CacheControl = "no-store, private";
    context.Response.Headers["X-Content-Type-Options"] = "nosniff";
    var landingUrl = ApplicationPath.Url(context.Request.PathBase, "/download") + $"?t={Uri.EscapeDataString(t ?? "")}";
    if (download != "1") return Results.LocalRedirect(landingUrl);
    if (context.User.Identity?.IsAuthenticated != true)
        return Results.LocalRedirect(ApplicationPath.Url(context.Request.PathBase, "/login") + $"?returnUrl={Uri.EscapeDataString(landingUrl)}");
    if (!(await authorization.AuthorizeAsync(context.User, null, "FileBrowsing")).Succeeded)
        return Results.Problem("此下載連結已失效", statusCode: 403);
    try
    {
        var fileDownload = await links.OpenSharedAsync(t ?? "", context.RequestAborted);
        await audit.WriteAsync(new AuditEntry(CurrentUserId(context), "File", "SharedDownload", fileDownload.Path,
            "Success", "OK", context.Connection.RemoteIpAddress?.ToString(), Source: fileDownload.Path, HttpStatusCode: 200));
        return Results.File(fileDownload.Stream, "application/octet-stream", fileDownload.FileName, enableRangeProcessing: true);
    }
    catch (InvalidFileLinkException)
    {
        await audit.WriteAsync(new AuditEntry(CurrentUserId(context), "File", "SharedDownload", null,
            "Failed", "InvalidOrExpiredLink", context.Connection.RemoteIpAddress?.ToString(), HttpStatusCode: 410));
        return Results.Problem("此下載連結已失效", statusCode: 410);
    }
    catch (IOException)
    {
        await audit.WriteAsync(new AuditEntry(CurrentUserId(context), "File", "SharedDownload", null,
            "Failed", "IoError", context.Connection.RemoteIpAddress?.ToString(), HttpStatusCode: 503));
        return Results.Problem("目前無法讀取檔案，請稍後再試。", statusCode: 503);
    }
}).AllowAnonymous();

authentication.MapGet("/google", async Task<IResult> (string? returnUrl,
    Microsoft.Extensions.Options.IOptionsMonitor<ReportOptions> settings,
    AuditLogService audit,
    HttpContext context) =>
{
    var google = settings.CurrentValue.GoogleAuth;
    if (!google.Enabled) return Results.NotFound();
    try
    {
        GoogleWorkspaceConfiguration.Validate(google, settings.CurrentValue.PublicBaseUrl, context.Request.PathBase);
    }
    catch (InvalidDataException)
    {
        await audit.WriteAsync(new AuditEntry(null, "Authentication", "Login", null,
            "Failed", "GoogleConfigurationInvalid", context.Connection.RemoteIpAddress?.ToString(), HttpStatusCode: 302));
        return Results.LocalRedirect(LoginRedirect.WithError(returnUrl, context.Request.PathBase));
    }

    var safeReturnUrl = LoginRedirect.SafeReturnUrl(returnUrl, "", context.Request.PathBase);
    var properties = new AuthenticationProperties
    {
        RedirectUri = ApplicationPath.Url(context.Request.PathBase, "/auth/google-complete") + "?returnUrl=" + Uri.EscapeDataString(safeReturnUrl)
    };
    properties.Items["report:return-url"] = safeReturnUrl;
    return Results.Challenge(properties, [googleScheme]);
}).AllowAnonymous().RequireRateLimiting("login");

authentication.MapGet("/google-complete", (string? returnUrl, HttpContext context) =>
{
    context.Response.Headers.CacheControl = "no-store";
    var role = context.User.FindFirstValue(ClaimTypes.Role);
    var defaultDestination = role == "User" ? "/files" : "/manage/files";
    return Results.LocalRedirect(LoginRedirect.SafeReturnUrl(returnUrl, defaultDestination, context.Request.PathBase));
}).RequireAuthorization();

authentication.MapPost("/activity", async Task<IResult> (
    HttpContext context,
    Microsoft.AspNetCore.Antiforgery.IAntiforgery antiforgery,
    TimeProvider timeProvider) =>
{
    context.Response.Headers.CacheControl = "no-store";
    try { await antiforgery.ValidateRequestAsync(context); }
    catch (Microsoft.AspNetCore.Antiforgery.AntiforgeryValidationException)
    { return Results.StatusCode(StatusCodes.Status400BadRequest); }

    var authenticationResult = await context.AuthenticateAsync(CookieAuthenticationDefaults.AuthenticationScheme);
    if (!authenticationResult.Succeeded || authenticationResult.Properties is null
        || !SessionLifetime.TryGetAbsoluteExpiration(authenticationResult.Properties, out var absoluteExpiration))
        return Results.Unauthorized();
    var idleExpiration = timeProvider.GetUtcNow().Add(SessionLifetime.IdleTimeout);
    if (idleExpiration > absoluteExpiration) idleExpiration = absoluteExpiration;
    return Results.Ok(new { idleExpiresUtc = idleExpiration, absoluteExpiresUtc = absoluteExpiration });
}).RequireAuthorization();

authentication.MapGet("/refresh-session", (string? returnUrl, HttpContext context) =>
{
    context.Response.Headers.CacheControl = "no-store";
    var role = context.User.FindFirstValue(ClaimTypes.Role);
    return Results.LocalRedirect(LoginRedirect.AfterRoleRefresh(returnUrl, role, context.Request.PathBase));
}).RequireAuthorization();

authentication.MapPost("/login", async (
    [FromForm] PasswordLoginRequest request,
    IPasswordSignInService signInService,
    CaptchaService captcha,
    AuditLogService audit,
    HttpContext httpContext,
    CancellationToken cancellationToken) =>
{
    var captchaToken = httpContext.Request.Cookies[ApplicationPath.CookieName(captchaCookieName, httpContext.Request.PathBase)];
    httpContext.Response.Cookies.Delete(ApplicationPath.CookieName(captchaCookieName, httpContext.Request.PathBase), new CookieOptions
    {
        Path = ApplicationPath.Url(httpContext.Request.PathBase, "/auth"),
        SameSite = SameSiteMode.Strict,
        Secure = httpContext.Request.IsHttps
    });
    if (!captcha.ValidateAndConsume(captchaToken, request.VerificationCode))
    {
        await audit.WriteAsync(new AuditEntry(null, "Authentication", "Login", request.UserId, "Failed", "InvalidCaptcha",
            httpContext.Connection.RemoteIpAddress?.ToString(), TargetUserId: request.UserId, HttpStatusCode: 302));
        return Results.LocalRedirect(LoginRedirect.WithError(request.ReturnUrl, httpContext.Request.PathBase));
    }

    var decision = await signInService.AuthenticateAsync(request, cancellationToken);
    if (!decision.Succeeded)
    {
        await audit.WriteAsync(new AuditEntry(null, "Authentication", "Login", request.UserId, "Failed", "InvalidCredentials",
            httpContext.Connection.RemoteIpAddress?.ToString(), TargetUserId: request.UserId, HttpStatusCode: 302));
        return Results.LocalRedirect(LoginRedirect.WithError(request.ReturnUrl, httpContext.Request.PathBase));
    }

    var claims = new[]
    {
        new Claim(ClaimTypes.NameIdentifier, decision.UserId),
        new Claim(ClaimTypes.Name, decision.DisplayName),
        new Claim(ClaimTypes.Role, decision.Role),
        new Claim("report:source", decision.Source)
    };
    var identity = new ClaimsIdentity(claims, CookieAuthenticationDefaults.AuthenticationScheme);
    await httpContext.SignInAsync(
        CookieAuthenticationDefaults.AuthenticationScheme,
        new ClaimsPrincipal(identity),
        SessionLifetime.CreateProperties(httpContext.RequestServices.GetRequiredService<TimeProvider>().GetUtcNow()));

    await audit.WriteAsync(new AuditEntry(decision.UserId, "Authentication", "Login", decision.UserId, "Success", "OK",
        httpContext.Connection.RemoteIpAddress?.ToString(), TargetUserId: decision.UserId, HttpStatusCode: 302));

    var defaultDestination = decision.Role == "User" ? "/files" : "/manage/files";
    return Results.LocalRedirect(LoginRedirect.SafeReturnUrl(request.ReturnUrl, defaultDestination, httpContext.Request.PathBase));
}).AllowAnonymous().RequireRateLimiting("login");

authentication.MapPost("/change-password", async Task<IResult> (
    HttpContext context, AdministratorStore administrators, AuditLogService audit,
    Microsoft.AspNetCore.Antiforgery.IAntiforgery antiforgery, CancellationToken cancellationToken) =>
{
    context.Response.Headers.CacheControl = "no-store";
    var userId = context.User.FindFirstValue(ClaimTypes.NameIdentifier)!;
    var operationId = Guid.CreateVersion7();
    var status = "success";
    var reason = "OK";
    try
    {
        await antiforgery.ValidateRequestAsync(context);
        var form = await context.Request.ReadFormAsync(cancellationToken);
        await administrators.ChangeLocalPasswordAsync(userId, form["CurrentPassword"], form["NewPassword"],
            form["Confirmation"], cancellationToken);
    }
    catch (Microsoft.AspNetCore.Antiforgery.AntiforgeryValidationException)
    { status = "expired"; reason = "InvalidAntiforgery"; }
    catch (InvalidDataException ex)
    {
        status = ex.Message == "目前密碼不正確。" ? "current" :
            ex.Message == "兩次輸入的新密碼不一致。" ? "confirmation" : "rules";
        reason = status == "current" ? "InvalidCredentials" : "InvalidInput";
    }
    catch (UnauthorizedAccessException)
    { status = "denied"; reason = "AccessDenied"; }
    catch (AdministratorConflictException)
    { status = "conflict"; reason = "Conflict"; }
    catch (System.Data.OleDb.OleDbException)
    { status = "unavailable"; reason = "DatabaseError"; }
    await audit.WriteAsync(new AuditEntry(userId, "Authentication", "ChangePassword", userId,
        status == "success" ? "Success" : "Failed", reason, context.Connection.RemoteIpAddress?.ToString(),
        TargetUserId: userId, HttpStatusCode: 302, OperationId: operationId));
    return Results.LocalRedirect(ApplicationPath.Url(context.Request.PathBase, "/manage/password") + "?status=" + status);
}).RequireAuthorization("LocalPasswordChange").RequireRateLimiting("login");

authentication.MapPost("/logout", async (HttpContext httpContext, AuditLogService audit) =>
{
    await audit.WriteAsync(new AuditEntry(CurrentUserId(httpContext), "Authentication", "Logout", CurrentUserId(httpContext),
        "Success", "OK", httpContext.Connection.RemoteIpAddress?.ToString(), HttpStatusCode: 302));
    await httpContext.SignOutAsync(CookieAuthenticationDefaults.AuthenticationScheme);
    return Results.LocalRedirect(ApplicationPath.Url(httpContext.Request.PathBase, "/login"));
}).RequireAuthorization();

authentication.MapPost("/timeout", async (
    HttpContext httpContext,
    AuditLogService audit,
    Microsoft.AspNetCore.Antiforgery.IAntiforgery antiforgery) =>
{
    try { await antiforgery.ValidateRequestAsync(httpContext); }
    catch (Microsoft.AspNetCore.Antiforgery.AntiforgeryValidationException)
    { return Results.LocalRedirect(ApplicationPath.Url(httpContext.Request.PathBase, "/login")); }
    var userId = httpContext.User.FindFirstValue(ClaimTypes.NameIdentifier);
    if (!string.IsNullOrWhiteSpace(userId))
        await audit.WriteAsync(new AuditEntry(userId, "Authentication", "Logout", userId,
            "Success", "SessionExpired", httpContext.Connection.RemoteIpAddress?.ToString(), HttpStatusCode: 302));
    await httpContext.SignOutAsync(CookieAuthenticationDefaults.AuthenticationScheme);
    return Results.LocalRedirect(ApplicationPath.Url(httpContext.Request.PathBase, "/login"));
}).AllowAnonymous();

app.Run();

static string CurrentUserId(HttpContext context) =>
    context.User.FindFirstValue(ClaimTypes.NameIdentifier) ?? "Development";

static string DisplayPath(string? folder, string? name) =>
    string.IsNullOrWhiteSpace(folder) ? name ?? "" : $"{folder}/{name}";

public partial class Program { }
