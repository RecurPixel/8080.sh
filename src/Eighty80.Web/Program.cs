using System.Diagnostics;
using System.Security.Cryptography.X509Certificates;
using Eighty80.Application.Abstractions;
using Eighty80.Application.Options;
using Eighty80.Domain.Enums;
using Eighty80.Infrastructure.DependencyInjection;
using Eighty80.Infrastructure.Health;
using Eighty80.Infrastructure.Persistence;
using Eighty80.Infrastructure.Security;
using Eighty80.Web.Endpoints;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.DataProtection.KeyManagement;
using Microsoft.AspNetCore.Diagnostics.HealthChecks;
using Microsoft.AspNetCore.HttpOverrides;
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
    DataProtectionKeysPath = builder.Configuration["EIGHTY80_DP_KEYS_PATH"],
    AutoMigrateOnBoot = bool.TryParse(builder.Configuration["EIGHTY80_AUTO_MIGRATE"], out var autoMigrate)
        ? autoMigrate
        : editionMode == EditionMode.SelfHosted
};
editionOptions.Validate();
builder.Services.Configure<EditionOptions>(opts =>
{
    opts.Mode = editionOptions.Mode;
    opts.PayloadRetentionDays = editionOptions.PayloadRetentionDays;
    opts.DataProtectionKeysPath = editionOptions.DataProtectionKeysPath;
    opts.AutoMigrateOnBoot = editionOptions.AutoMigrateOnBoot;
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
    options.ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto;
});

builder.Services.AddRateLimiter(options =>
{
    options.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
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
        ?? Path.Combine(builder.Environment.ContentRootPath, "dp-keys");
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

// 7. Authentication & Admin policy for /admin/notify
builder.Services.AddAuthentication(CookieAuthenticationDefaults.AuthenticationScheme)
    .AddCookie();

builder.Services.AddAuthorizationBuilder()
    .AddPolicy("Admin", policy => policy
        .RequireAuthenticatedUser()
        .RequireRole("Admin"));

// 8. OpenTelemetry (tracing + metrics) with child HTTP span suppression under RecurPixel.Notify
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

// 9. Health checks (/healthz liveness, /readyz PostgreSQL readiness)
builder.Services.AddHealthChecks()
    .AddCheck<DatabaseReadinessHealthCheck>("postgres", tags: ["ready"]);

var app = builder.Build();

if (secretProtectorOptions.IsEphemeralDevelopmentKey)
{
    app.Logger.LogWarning(
        "EIGHTY80_MASTER_KEY is not set; using an ephemeral Development-only key. Data encrypted in this session will not decrypt after restart.");
}

// ForwardedHeaders MUST run before RateLimiter
app.UseForwardedHeaders();
app.UseRateLimiter();

app.UseAuthentication();
app.UseAuthorization();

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

// Phase 2 core ingest & synchronous destination test endpoints
app.MapIngestEndpoints();
app.MapDestinationTestEndpoints();

app.Run();

public partial class Program;
