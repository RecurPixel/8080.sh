using System.Net;
using System.Net.Mail;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text.Json;
using Eighty80.Application.Options;
using Eighty80.Infrastructure.Persistence;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Options;

namespace Eighty80.Web.Services;

public sealed record MagicLinkPayload(string Email, Guid? ClaimEndpointId);

public sealed record SmtpOptions
{
    public string? Host { get; init; }
    public int Port { get; init; } = 587;
    public string? User { get; init; }
    public string? Password { get; init; }
    public string From { get; init; } = "noreply@8080.sh";
    public bool UseSsl { get; init; } = true;
}

public interface IMagicLinkEmailSender
{
    Task SendMagicLinkAsync(string recipientEmail, string magicLinkUrl, CancellationToken ct = default);
}

public sealed class SmtpMagicLinkEmailSender(
    SmtpOptions options,
    IHostEnvironment environment,
    ILogger<SmtpMagicLinkEmailSender> logger) : IMagicLinkEmailSender
{
    public async Task SendMagicLinkAsync(string recipientEmail, string magicLinkUrl, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(options.Host))
        {
            if (environment.IsDevelopment() || environment.IsEnvironment("Testing"))
            {
                logger.LogInformation("Cloud magic link for {Email}: {MagicLinkUrl}", recipientEmail, magicLinkUrl);
            }
            else
            {
                logger.LogWarning("EIGHTY80_SMTP_HOST is not configured; magic link email for {Email} was not sent.", recipientEmail);
            }

            return;
        }

        using var message = new MailMessage(options.From, recipientEmail)
        {
            Subject = "Sign in to 8080.sh",
            Body = $"Click the link below to sign in to your 8080.sh account. This link expires in 15 minutes.\n\n{magicLinkUrl}\n\nIf you did not request this link, you can safely ignore this email.",
            IsBodyHtml = false
        };

        using var client = new SmtpClient(options.Host, options.Port)
        {
            EnableSsl = options.UseSsl,
            Timeout = 10_000
        };

        if (!string.IsNullOrWhiteSpace(options.User))
        {
            client.Credentials = new NetworkCredential(options.User, options.Password ?? string.Empty);
        }

        await client.SendMailAsync(message, ct);
    }
}

public enum MagicLinkSendGate
{
    Allowed,
    CooldownActive,
    DailyCapReached
}

public sealed class CloudMagicLinkService : IDisposable
{
    public const string Purpose = "8080.cloud.magiclink";
    public const string CloudUserRole = "CloudUser";
    public const string AccountIdClaimType = "account_id";

    public const string DailyEmailCapMessage =
        "Sign-in emails are temporarily at daily capacity. Try again tomorrow at 00:00 UTC, or self-host free with Docker.";

    public const string BatchFullMessage =
        "Today's early-access registration batch is full. Try again tomorrow at 00:00 UTC, or self-host free with Docker.";

    public static readonly TimeSpan DefaultLifetime = TimeSpan.FromMinutes(15);

    private readonly ITimeLimitedDataProtector _protector;
    private readonly CloudAbuseOptions _abuseOptions;
    private readonly TimeProvider _timeProvider;
    private readonly MemoryCache _cooldownCache = new(new MemoryCacheOptions { SizeLimit = 10_000 });
    private readonly MemoryCache _consumedTokenCache = new(new MemoryCacheOptions { SizeLimit = 50_000 });
    private readonly Lock _sync = new();
    private DateOnly _currentDayUtc;
    private int _dailySent;

    public CloudMagicLinkService(
        IDataProtectionProvider dataProtectionProvider,
        IOptions<CloudAbuseOptions>? abuseOptions = null,
        TimeProvider? timeProvider = null)
    {
        _protector = dataProtectionProvider
            .CreateProtector(Purpose)
            .ToTimeLimitedDataProtector();
        _abuseOptions = abuseOptions?.Value ?? new CloudAbuseOptions();
        _timeProvider = timeProvider ?? TimeProvider.System;
        _currentDayUtc = DateOnly.FromDateTime(_timeProvider.GetUtcNow().UtcDateTime);
    }

    public MagicLinkSendGate TryReserveEmailSend(string email)
    {
        var normalized = email.Trim().ToLowerInvariant();
        var now = _timeProvider.GetUtcNow();

        lock (_sync)
        {
            var today = DateOnly.FromDateTime(now.UtcDateTime);
            if (today != _currentDayUtc)
            {
                _currentDayUtc = today;
                _dailySent = 0;
            }

            if (_cooldownCache.TryGetValue(normalized, out DateTimeOffset expiresAt) && expiresAt > now)
            {
                return MagicLinkSendGate.CooldownActive;
            }

            if (_abuseOptions.MaxDailyEmails > 0 && _dailySent >= _abuseOptions.MaxDailyEmails)
            {
                return MagicLinkSendGate.DailyCapReached;
            }

            _dailySent++;
            if (_abuseOptions.EmailCooldownSeconds > 0)
            {
                var expiry = now.AddSeconds(_abuseOptions.EmailCooldownSeconds);
                _cooldownCache.Set(normalized, expiry, new MemoryCacheEntryOptions
                {
                    Size = 1,
                    AbsoluteExpirationRelativeToNow = TimeSpan.FromSeconds(_abuseOptions.EmailCooldownSeconds)
                });
            }

            return MagicLinkSendGate.Allowed;
        }
    }

    public static async Task<bool> CanRegisterOrSignInAsync(
        AppDbContext db,
        string normalizedEmail,
        CloudAbuseOptions options,
        DateTimeOffset nowUtc,
        CancellationToken ct = default)
    {
        var exists = await db.Accounts.AsNoTracking()
            .AnyAsync(a => a.Email.ToLower() == normalizedEmail, ct);
        if (exists)
        {
            return true;
        }

        if (options.MaxTotalAccounts > 0)
        {
            var total = await db.Accounts.AsNoTracking().CountAsync(ct);
            if (total >= options.MaxTotalAccounts)
            {
                return false;
            }
        }

        if (options.MaxNewAccountsPerDay > 0)
        {
            var dayStart = new DateTimeOffset(nowUtc.UtcDateTime.Date, TimeSpan.Zero);
            var todayCount = await db.Accounts.AsNoTracking()
                .CountAsync(a => a.CreatedAt >= dayStart, ct);
            if (todayCount >= options.MaxNewAccountsPerDay)
            {
                return false;
            }
        }

        return true;
    }

    public void Dispose()
    {
        _cooldownCache.Dispose();
        _consumedTokenCache.Dispose();
    }

    public MagicLinkPayload? TryConsumeToken(string? token)
    {
        var payload = ValidateToken(token);
        if (payload is null)
        {
            return null;
        }

        var hashBytes = SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(token!.Trim()));
        var hashKey = Convert.ToHexStringLower(hashBytes);
        var now = _timeProvider.GetUtcNow();

        lock (_sync)
        {
            if (_consumedTokenCache.TryGetValue(hashKey, out _))
            {
                return null;
            }

            _consumedTokenCache.Set(hashKey, true, new MemoryCacheEntryOptions
            {
                Size = 1,
                AbsoluteExpirationRelativeToNow = DefaultLifetime
            });
        }

        return payload;
    }

    public string CreateToken(string email, Guid? claimEndpointId = null, TimeSpan? lifetime = null)
    {
        var normalized = email.Trim().ToLowerInvariant();
        var json = JsonSerializer.Serialize(new MagicLinkPayload(normalized, claimEndpointId));
        return _protector.Protect(json, lifetime ?? DefaultLifetime);
    }

    public MagicLinkPayload? ValidateToken(string? token)
    {
        if (string.IsNullOrWhiteSpace(token))
        {
            return null;
        }

        try
        {
            var json = _protector.Unprotect(token);
            var payload = JsonSerializer.Deserialize<MagicLinkPayload>(json);
            if (payload is null || string.IsNullOrWhiteSpace(payload.Email))
            {
                return null;
            }

            return payload with { Email = payload.Email.Trim().ToLowerInvariant() };
        }
        catch (CryptographicException)
        {
            return null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    public static string BuildMagicLinkUrl(HttpRequest request, string token, string? configuredPublicUrl)
    {
        var baseUrl = string.IsNullOrWhiteSpace(configuredPublicUrl)
            ? $"{request.Scheme}://{request.Host}"
            : configuredPublicUrl.TrimEnd('/');
        return $"{baseUrl}/auth/magic?token={Uri.EscapeDataString(token)}";
    }

    public static bool TryGetAccountId(ClaimsPrincipal? user, out Guid accountId)
    {
        accountId = Guid.Empty;
        if (user?.Identity?.IsAuthenticated != true || !user.IsInRole(CloudUserRole))
        {
            return false;
        }

        return Guid.TryParse(user.FindFirstValue(AccountIdClaimType), out accountId);
    }
}
