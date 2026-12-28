using System.Net;
using System.Net.Mail;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.AspNetCore.DataProtection;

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

public sealed class CloudMagicLinkService(IDataProtectionProvider dataProtectionProvider)
{
    public const string Purpose = "8080.cloud.magiclink";
    public const string CloudUserRole = "CloudUser";
    public const string AccountIdClaimType = "account_id";

    public static readonly TimeSpan DefaultLifetime = TimeSpan.FromMinutes(15);

    private readonly ITimeLimitedDataProtector _protector = dataProtectionProvider
        .CreateProtector(Purpose)
        .ToTimeLimitedDataProtector();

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
