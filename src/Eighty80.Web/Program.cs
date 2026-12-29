using System.Diagnostics;
using System.Security.Cryptography.X509Certificates;
using System.Threading.RateLimiting;
using Eighty80.Application.Abstractions;
using Eighty80.Application.Options;
using Eighty80.Domain.Enums;
using Eighty80.Infrastructure.DependencyInjection;
using Eighty80.Infrastructure.Health;
using Eighty80.Infrastructure.Persistence;
using Eighty80.Infrastructure.Security;
using Eighty80.Web.Endpoints;
using Eighty80.Web.Security;
using Eighty80.Web.Services;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.DataProtection.KeyManagement;
using Microsoft.AspNetCore.Diagnostics.HealthChecks;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.AspNetCore.RateLimiting;
using OpenTelemetry.Metrics;
using OpenTelemetry.Trace;
using RecurPixel.Notify;

var builder = WebApplication.CreateBuilder(args);

// 1. Parse and validate EditionOptions (EIGHTY80_EDITION=Cloud|SelfHosted)
var editionMode = EditionOptions.ParseMode(builder.Configuration[EditionOptions.EnvironmentVariable]);
var editionOptions = new EditionOptions
{
    Mode = editionMode,
    PayloadRetentionDays = int.TryParse(builder.Configuration["EIGHTY80_PAYLOAD_RETENTION_DAYS"], out var retDays)
        ? retDays
        : 2,
    EventMetadataRetentionDays = int.TryParse(builder.Configuration["EIGHTY80_RETENTION_DAYS"], out var metaDays)
        ? metaDays
        : 30,
    DataProtectionKeysPath = builder.Configuration["EIGHTY80_KEY_RING_PATH"]
        ?? builder.Configuration["EIGHTY80_DP_KEYS_PATH"],
    AutoMigrateOnBoot = bool.TryParse(builder.Configuration["EIGHTY80_AUTO_MIGRATE"], out var autoMigrate)
        ? autoMigrate
        : editionMode == EditionMode.SelfHosted,
    AllowHttpDestinations = editionMode == EditionMode.SelfHosted &&
        bool.TryParse(builder.Configuration["EIGHTY80_ALLOW_HTTP_DESTINATIONS"], out var allowHttp) &&
        allowHttp,
    PublicBaseUrl = string.IsNullOrWhiteSpace(builder.Configuration["EIGHTY80_PUBLIC_URL"])
        ? null
        : builder.Configuration["EIGHTY80_PUBLIC_URL"]!.Trim().TrimEnd('/')
};
editionOptions.Validate();
builder.Services.Configure<EditionOptions>(opts =>
{
    opts.Mode = editionOptions.Mode;
    opts.PayloadRetentionDays = editionOptions.PayloadRetentionDays;
    opts.EventMetadataRetentionDays = editionOptions.EventMetadataRetentionDays;
    opts.DataProtectionKeysPath = editionOptions.DataProtectionKeysPath;
    opts.AutoMigrateOnBoot = editionOptions.AutoMigrateOnBoot;
    opts.AllowHttpDestinations = editionOptions.AllowHttpDestinations;
    opts.PublicBaseUrl = editionOptions.PublicBaseUrl;
});

var cloudAbuseOptions = new CloudAbuseOptions
{
    MaxDailyEmails = int.TryParse(builder.Configuration["EIGHTY80_MAX_DAILY_EMAILS"], out var maxEmails) && maxEmails >= 0
        ? maxEmails
        : 80,
    EmailCooldownSeconds = int.TryParse(builder.Configuration["EIGHTY80_EMAIL_COOLDOWN_SECONDS"], out var emailCd) && emailCd >= 0
        ? emailCd
        : 120,
    MaxNewAccountsPerDay = int.TryParse(builder.Configuration["EIGHTY80_MAX_NEW_ACCOUNTS_PER_DAY"], out var maxNewAcc) && maxNewAcc >= 0
        ? maxNewAcc
        : 0,
    MaxTotalAccounts = int.TryParse(builder.Configuration["EIGHTY80_MAX_TOTAL_ACCOUNTS"], out var maxTotAcc) && maxTotAcc >= 0
        ? maxTotAcc
        : 0,
    AnonEndpointHourlyLimit = int.TryParse(builder.Configuration["EIGHTY80_ANON_ENDPOINT_HOURLY_LIMIT"], out var anonEpLim) && anonEpLim >= 0
        ? anonEpLim
        : 3,
    AnonEventCap = int.TryParse(builder.Configuration["EIGHTY80_ANON_EVENT_CAP"], out var anonEvCap) && anonEvCap >= 0
        ? anonEvCap
        : 50,
    MaxDailyAiTokens = long.TryParse(builder.Configuration["EIGHTY80_MAX_DAILY_AI_TOKENS"], out var maxTok) && maxTok >= 0
        ? maxTok
        : 5_000_000L,
    NewAccountPlan = string.IsNullOrWhiteSpace(builder.Configuration["EIGHTY80_NEW_ACCOUNT_PLAN"])
        ? "free"
        : builder.Configuration["EIGHTY80_NEW_ACCOUNT_PLAN"]!.Trim(),
    NewAccountQuota = int.TryParse(builder.Configuration["EIGHTY80_NEW_ACCOUNT_QUOTA"], out var newAccQuota) && newAccQuota > 0
        ? newAccQuota
        : 500
};
builder.Services.Configure<CloudAbuseOptions>(opts =>
{
    opts.MaxDailyEmails = cloudAbuseOptions.MaxDailyEmails;
    opts.EmailCooldownSeconds = cloudAbuseOptions.EmailCooldownSeconds;
    opts.MaxNewAccountsPerDay = cloudAbuseOptions.MaxNewAccountsPerDay;
    opts.MaxTotalAccounts = cloudAbuseOptions.MaxTotalAccounts;
    opts.AnonEndpointHourlyLimit = cloudAbuseOptions.AnonEndpointHourlyLimit;
    opts.AnonEventCap = cloudAbuseOptions.AnonEventCap;
    opts.MaxDailyAiTokens = cloudAbuseOptions.MaxDailyAiTokens;
    opts.NewAccountPlan = cloudAbuseOptions.NewAccountPlan;
    opts.NewAccountQuota = cloudAbuseOptions.NewAccountQuota;
});

// 2. Parse and validate master key (fails fast in non-Development if missing or invalid)
var secretProtectorOptions = SecretProtectorOptions.FromConfiguration(
    builder.Configuration,
    builder.Environment.IsDevelopment());

// 3. Infrastructure (EF Core 10, Npgsql 10, AesGcm, Quartz RAMJobStore, RecurPixel.Notify v0.4.0)
builder.Services.AddEighty80Infrastructure(
    builder.Configuration,
    editionOptions,
    secretProtectorOptions);

// 4. Graceful shutdown < Docker stop_grace_period (25s)
builder.Services.Configure<HostOptions>(options =>
{
    options.ShutdownTimeout = TimeSpan.FromSeconds(20);
});

// 5. ForwardedHeaders + RateLimiter (429 Too Many Requests, never default 503)
builder.Services.Configure<ForwardedHeadersOptions>(options =>
{
    ForwardedHeadersConfigurator.Configure(
        options,
        builder.Configuration["EIGHTY80_TRUSTED_PROXY_NETWORKS"]);
});

builder.Services.AddRateLimiter(options =>
{
    options.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
    options.OnRejected = async (ctx, ct) =>
    {
        if (ctx.Lease.TryGetMetadata(MetadataName.RetryAfter, out var retryAfter))
        {
            ctx.HttpContext.Response.Headers.RetryAfter = Math.Max(1, (int)Math.Ceiling(retryAfter.TotalSeconds)).ToString();
        }

        if (ctx.HttpContext.Request.Path.StartsWithSegments("/api/v1/endpoints"))
        {
            await ctx.HttpContext.Response.WriteAsJsonAsync(
                new { error = "Anonymous endpoint creation limit reached. Please wait before creating another endpoint, or sign in for a permanent workspace." },
                cancellationToken: ct);
        }
    };
    options.AddPolicy("playground", httpContext =>
        RateLimitPartition.GetFixedWindowLimiter(
            partitionKey: httpContext.Connection.RemoteIpAddress?.ToString() ?? "unknown",
            factory: _ => new FixedWindowRateLimiterOptions
            {
                PermitLimit = 30,
                Window = TimeSpan.FromMinutes(1),
                QueueLimit = 0
            }));
    options.AddPolicy("anon_endpoint_create", httpContext =>
    {
        if (!editionOptions.IsCloud || cloudAbuseOptions.AnonEndpointHourlyLimit <= 0)
        {
            return RateLimitPartition.GetNoLimiter("unlimited");
        }

        if (CloudMagicLinkService.TryGetAccountId(httpContext.User, out _) ||
            httpContext.User.IsInRole("Admin"))
        {
            return RateLimitPartition.GetNoLimiter("auth");
        }

        return RateLimitPartition.GetFixedWindowLimiter(
            partitionKey: httpContext.Connection.RemoteIpAddress?.ToString() ?? "unknown",
            factory: _ => new FixedWindowRateLimiterOptions
            {
                PermitLimit = cloudAbuseOptions.AnonEndpointHourlyLimit,
                Window = TimeSpan.FromHours(1),
                QueueLimit = 0
            });
    });
    options.AddPolicy("login", httpContext =>
        RateLimitPartition.GetFixedWindowLimiter(
            partitionKey: httpContext.Connection.RemoteIpAddress?.ToString() ?? "unknown",
            factory: _ => new FixedWindowRateLimiterOptions
            {
                PermitLimit = 5,
                Window = TimeSpan.FromMinutes(1),
                QueueLimit = 0
            }));
    options.AddPolicy("signin", httpContext =>
        RateLimitPartition.GetFixedWindowLimiter(
            partitionKey: httpContext.Connection.RemoteIpAddress?.ToString() ?? "unknown",
            factory: _ => new FixedWindowRateLimiterOptions
            {
                PermitLimit = 5,
                Window = TimeSpan.FromMinutes(1),
                QueueLimit = 0
            }));
    options.AddPolicy("ops_login", httpContext =>
        RateLimitPartition.GetFixedWindowLimiter(
            partitionKey: httpContext.Connection.RemoteIpAddress?.ToString() ?? "unknown",
            factory: _ => new FixedWindowRateLimiterOptions
            {
                PermitLimit = 5,
                Window = TimeSpan.FromMinutes(1),
                QueueLimit = 0
            }));
});

// 6. DataProtection key ring persistence + at-rest encryption
var dataProtection = builder.Services
    .AddDataProtection()
    .SetApplicationName("8080sh");

if (editionOptions.IsCloud)
{
    dataProtection.PersistKeysToDbContext<AppDbContext>();
}
else
{
    var keysPath = editionOptions.DataProtectionKeysPath
        ?? (builder.Environment.IsDevelopment()
            ? Path.Combine(builder.Environment.ContentRootPath, "dp-keys")
            : "/app/keys");
    Directory.CreateDirectory(keysPath);
    dataProtection.PersistKeysToFileSystem(new DirectoryInfo(keysPath));
}

var dpCertPath = builder.Configuration["EIGHTY80_DP_CERT_PATH"];
if (!string.IsNullOrWhiteSpace(dpCertPath))
{
    var dpCertPassword = builder.Configuration["EIGHTY80_DP_CERT_PASSWORD"];
    var cert = X509CertificateLoader.LoadPkcs12FromFile(dpCertPath, dpCertPassword);
    dataProtection.ProtectKeysWithCertificate(cert);
}
else
{
    builder.Services.AddOptions<KeyManagementOptions>()
        .Configure<ISecretProtector>((keyOptions, secretProtector) =>
        {
            keyOptions.XmlEncryptor = new MasterKeyXmlEncryptor(secretProtector);
        });
}

// 7. Edition-aware Authentication & Authorization policies
var useHttpsCookies = builder.Configuration["EIGHTY80_PUBLIC_URL"]?.StartsWith("https://", StringComparison.OrdinalIgnoreCase) == true;
builder.Services.AddAuthentication(CookieAuthenticationDefaults.AuthenticationScheme)
    .AddCookie(options =>
    {
        options.Cookie.HttpOnly = true;
        options.Cookie.SameSite = editionOptions.IsCloud ? SameSiteMode.Lax : SameSiteMode.Strict;
        options.Cookie.SecurePolicy = useHttpsCookies ? CookieSecurePolicy.Always : CookieSecurePolicy.SameAsRequest;

        if (editionOptions.IsCloud)
        {
            options.Cookie.Name = useHttpsCookies ? "__Secure-8080_user" : "8080_user";
            options.LoginPath = "/signin";
            options.AccessDeniedPath = "/signin";
            options.ExpireTimeSpan = TimeSpan.FromDays(30);
            options.SlidingExpiration = true;
        }
        else
        {
            options.Cookie.Name = useHttpsCookies ? "__Secure-8080_admin" : "8080_admin";
            options.LoginPath = "/login";
        }

        options.Events.OnRedirectToLogin = ctx =>
        {
            if (ctx.Request.Path.StartsWithSegments("/api"))
            {
                ctx.Response.StatusCode = StatusCodes.Status401Unauthorized;
                return Task.CompletedTask;
            }

            ctx.Response.Redirect(ctx.RedirectUri);
            return Task.CompletedTask;
        };
    })
    .AddCookie(CloudOpsEndpoints.SchemeName, options =>
    {
        options.Cookie.Name = useHttpsCookies ? "__Secure-8080_ops" : "8080_ops";
        options.Cookie.HttpOnly = true;
        options.Cookie.SameSite = SameSiteMode.Strict;
        options.Cookie.SecurePolicy = useHttpsCookies ? CookieSecurePolicy.Always : CookieSecurePolicy.SameAsRequest;
        options.LoginPath = "/ops/login";
        options.AccessDeniedPath = "/ops/login";
        options.ExpireTimeSpan = TimeSpan.FromDays(7);
    });

var localAdminAuth = new LocalAdminAuthService(
    builder.Configuration["EIGHTY80_ADMIN_EMAIL"],
    builder.Configuration["EIGHTY80_ADMIN_PASSWORD_HASH"],
    builder.Configuration["EIGHTY80_ADMIN_PASSWORD"]);
builder.Services.AddSingleton(localAdminAuth);

var smtpOptions = new SmtpOptions
{
    Host = builder.Configuration["EIGHTY80_SMTP_HOST"],
    Port = int.TryParse(builder.Configuration["EIGHTY80_SMTP_PORT"], out var smtpPort) ? smtpPort : 587,
    User = builder.Configuration["EIGHTY80_SMTP_USER"],
    Password = builder.Configuration["EIGHTY80_SMTP_PASS"],
    From = string.IsNullOrWhiteSpace(builder.Configuration["EIGHTY80_SMTP_FROM"])
        ? "noreply@8080.sh"
        : builder.Configuration["EIGHTY80_SMTP_FROM"]!,
    UseSsl = !bool.TryParse(builder.Configuration["EIGHTY80_SMTP_USE_SSL"], out var smtpSsl) || smtpSsl
};
builder.Services.AddSingleton(smtpOptions);
builder.Services.AddSingleton<CloudMagicLinkService>();
builder.Services.AddSingleton<IMagicLinkEmailSender, SmtpMagicLinkEmailSender>();

builder.Services.AddAuthorizationBuilder()
    .AddPolicy("Admin", policy => policy
        .RequireAuthenticatedUser()
        .RequireRole("Admin"))
    .AddPolicy("CloudUser", policy => policy
        .RequireAuthenticatedUser()
        .RequireRole(CloudMagicLinkService.CloudUserRole))
    .AddPolicy("CloudOperator", policy => policy
        .AddAuthenticationSchemes(CloudOpsEndpoints.SchemeName)
        .RequireAuthenticatedUser()
        .RequireRole(CloudOpsEndpoints.RoleName))
    .AddPolicy("NotifyDashboard", policy => policy
        .AddAuthenticationSchemes(CookieAuthenticationDefaults.AuthenticationScheme, CloudOpsEndpoints.SchemeName)
        .RequireAuthenticatedUser()
        .RequireRole("Admin", CloudOpsEndpoints.RoleName));

// 8. Phase 3: Razor Pages, Antiforgery, Session Auth, Feed Cache, Turnstile & Playground Cap
builder.Services.AddRazorPages();
builder.Services.AddAntiforgery(options =>
{
    options.HeaderName = "RequestVerificationToken";
});
builder.Services.AddSingleton<EndpointSessionService>();
builder.Services.AddSingleton<FeedTokenNegativeCache>();

var turnstileOptions = new TurnstileOptions
{
    SiteKey = builder.Configuration["EIGHTY80_TURNSTILE_SITE_KEY"],
    SecretKey = builder.Configuration["EIGHTY80_TURNSTILE_SECRET_KEY"],
    ExpectedHostname = builder.Configuration["EIGHTY80_TURNSTILE_HOSTNAME"],
    ExpectedAction = builder.Configuration["EIGHTY80_TURNSTILE_ACTION"] ?? "playground_run"
};
builder.Services.AddSingleton(turnstileOptions);
builder.Services.AddHttpClient<TurnstileValidator>(client =>
{
    client.Timeout = TimeSpan.FromSeconds(5);
});

var dailyPlaygroundCap = int.TryParse(builder.Configuration["EIGHTY80_PLAYGROUND_DAILY_CAP"], out var capVal)
    ? capVal
    : 2000;
builder.Services.AddSingleton(sp => new PlaygroundSpendCap(sp.GetRequiredService<TimeProvider>(), dailyPlaygroundCap));

// 9. OpenTelemetry (tracing + metrics) with child HTTP span suppression under RecurPixel.Notify
builder.Services.AddOpenTelemetry()
    .WithTracing(tracing => tracing
        .AddAspNetCoreInstrumentation()
        .AddHttpClientInstrumentation(options =>
        {
            options.FilterHttpRequestMessage = _ =>
                Activity.Current?.Source.Name != "RecurPixel.Notify";
        })
        .AddRecurPixelNotifyInstrumentation())
    .WithMetrics(metrics => metrics
        .AddAspNetCoreInstrumentation()
        .AddHttpClientInstrumentation()
        .AddRecurPixelNotifyInstrumentation());

// 10. Health checks (/healthz liveness, /readyz PostgreSQL readiness)
builder.Services.AddHealthChecks()
    .AddCheck<DatabaseReadinessHealthCheck>("postgres", tags: ["ready"]);

var app = builder.Build();

if (secretProtectorOptions.IsEphemeralDevelopmentKey)
{
    app.Logger.LogWarning(
        "EIGHTY80_MASTER_KEY is not set; using an ephemeral Development-only key. Data encrypted in this session will not decrypt after restart.");
}

if ((editionOptions.IsSelfHosted && localAdminAuth.UsedPlaintextPassword) ||
    (editionOptions.IsCloud && localAdminAuth.IsCloudOpsConfigured && localAdminAuth.UsedPlaintextPassword))
{
    app.Logger.LogWarning(
        "EIGHTY80_ADMIN_PASSWORD was supplied in plaintext and hashed at startup. Prefer EIGHTY80_ADMIN_PASSWORD_HASH in production.");
}

// ForwardedHeaders MUST run before RateLimiter
app.UseForwardedHeaders();
app.UseMiddleware<CspNonceMiddleware>();
app.UseStaticFiles();

// Friendly error pages for browser GET HTML routes only (never rewrite API/ingest/feed/health/admin/POSTs)
app.UseWhen(
    ctx => HttpMethods.IsGet(ctx.Request.Method) &&
           !ctx.Request.Path.StartsWithSegments("/in") &&
           !ctx.Request.Path.StartsWithSegments("/api") &&
           !ctx.Request.Path.StartsWithSegments("/feed") &&
           !ctx.Request.Path.StartsWithSegments("/healthz") &&
           !ctx.Request.Path.StartsWithSegments("/readyz") &&
           !ctx.Request.Path.StartsWithSegments("/admin/notify") &&
           !ctx.Request.Path.StartsWithSegments("/e"),
    branch =>
    {
        branch.UseExceptionHandler("/error/500");
        branch.UseStatusCodePagesWithReExecute("/error/{0}");
    });

app.UseRouting();
app.UseRateLimiter();

if (editionOptions.IsCloud)
{
    app.Use(async (ctx, next) =>
    {
        if (ctx.Request.Path.StartsWithSegments("/admin/endpoints"))
        {
            ctx.Response.StatusCode = StatusCodes.Status404NotFound;
            return;
        }

        await next();
    });
}

app.UseAuthentication();
app.UseAuthorization();
app.UseAntiforgery();

// In Cloud edition:
// - /admin/notify returns 404 unless authenticated as CloudOperator (when ops creds are configured).
// In SelfHosted edition: redirect unauthenticated browser GET /admin/notify to /login.
app.Use(async (ctx, next) =>
{
    if (ctx.Request.Path.StartsWithSegments("/admin/notify"))
    {
        if (editionOptions.IsCloud)
        {
            if (!localAdminAuth.IsCloudOpsConfigured)
            {
                ctx.Response.StatusCode = StatusCodes.Status404NotFound;
                return;
            }

            var opsAuth = await ctx.AuthenticateAsync(CloudOpsEndpoints.SchemeName);
            if (!opsAuth.Succeeded || opsAuth.Principal?.IsInRole(CloudOpsEndpoints.RoleName) != true)
            {
                ctx.Response.StatusCode = StatusCodes.Status404NotFound;
                return;
            }

            ctx.User = opsAuth.Principal;
            await next();
            return;
        }

        if (HttpMethods.IsGet(ctx.Request.Method) &&
            !ctx.Request.Path.StartsWithSegments("/admin/notify/api") &&
            !(ctx.User.Identity?.IsAuthenticated == true && ctx.User.IsInRole("Admin")))
        {
            var returnUrl = Uri.EscapeDataString(ctx.Request.Path + ctx.Request.QueryString);
            ctx.Response.Redirect($"/login?ReturnUrl={returnUrl}");
            return;
        }
    }

    await next();
});

// Role-gated RecurPixel.Notify dashboard mounted at /admin/notify
app.UseNotifyDashboard();

app.MapHealthChecks("/healthz", new HealthCheckOptions
{
    Predicate = _ => false
});

app.MapHealthChecks("/readyz", new HealthCheckOptions
{
    Predicate = check => check.Tags.Contains("ready")
});

// Phase 2, 3 & 4 Minimal API endpoints
app.MapIngestEndpoints();
app.MapDestinationTestEndpoints();
app.MapEndpointManagementEndpoints();
app.MapSseEndpoints();
app.MapFeedEndpoints();
app.MapPlaygroundEndpoints();
app.MapPaddleWebhookEndpoints();
app.MapGdprEndpoints();
app.MapLocalAuthEndpoints();
app.MapCloudAuthEndpoints();
app.MapCloudOpsEndpoints();
app.MapSeoEndpoints();

// Phase 3 Razor Pages
app.MapRazorPages();

app.Run();

public partial class Program;
