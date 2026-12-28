using System.Text.Json;

namespace Eighty80.Web.Services;

public sealed record TurnstileValidationResult(bool IsValid, bool Bypassed, string? Error);

public sealed class TurnstileOptions
{
    public string? SiteKey { get; set; }
    public string? SecretKey { get; set; }
    public string? ExpectedHostname { get; set; }
    public string ExpectedAction { get; set; } = "playground_run";
    public string VerifyUrl { get; set; } = "https://challenges.cloudflare.com/turnstile/v0/siteverify";
}

public sealed class TurnstileValidator(HttpClient httpClient, TurnstileOptions options)
{
    public bool IsEnabled => !string.IsNullOrWhiteSpace(options.SecretKey);

    public async Task<TurnstileValidationResult> ValidateAsync(
        string? token,
        string? remoteIp,
        CancellationToken ct = default,
        string? expectedAction = null)
    {
        if (!IsEnabled)
        {
            return new TurnstileValidationResult(true, Bypassed: true, null);
        }

        if (string.IsNullOrWhiteSpace(token))
        {
            return new TurnstileValidationResult(false, Bypassed: false, "Verification challenge is required.");
        }

        var form = new Dictionary<string, string>
        {
            ["secret"] = options.SecretKey!,
            ["response"] = token.Trim()
        };
        if (!string.IsNullOrWhiteSpace(remoteIp))
        {
            form["remoteip"] = remoteIp;
        }

        try
        {
            using var resp = await httpClient.PostAsync(options.VerifyUrl, new FormUrlEncodedContent(form), ct);
            if (!resp.IsSuccessStatusCode)
            {
                return new TurnstileValidationResult(false, false, $"Turnstile verification failed (HTTP {(int)resp.StatusCode}).");
            }

            var json = await resp.Content.ReadAsStringAsync(ct);
            return ValidateSiteVerifyJson(json, expectedAction ?? options.ExpectedAction, options.ExpectedHostname);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or OperationCanceledException)
        {
            return new TurnstileValidationResult(false, false, "Unable to verify Turnstile challenge right now.");
        }
    }

    public static TurnstileValidationResult ValidateSiteVerifyJson(
        string json,
        string? expectedAction,
        string? expectedHostname)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;

            if (!root.TryGetProperty("success", out var successProp) ||
                successProp.ValueKind != JsonValueKind.True)
            {
                return new TurnstileValidationResult(false, false, "Turnstile verification was rejected.");
            }

            if (!string.IsNullOrWhiteSpace(expectedAction))
            {
                var action = root.TryGetProperty("action", out var aProp) && aProp.ValueKind == JsonValueKind.String
                    ? aProp.GetString()
                    : null;
                if (!string.Equals(action, expectedAction, StringComparison.Ordinal))
                {
                    return new TurnstileValidationResult(false, false, "Turnstile action mismatch.");
                }
            }

            if (!string.IsNullOrWhiteSpace(expectedHostname))
            {
                var hostname = root.TryGetProperty("hostname", out var hProp) && hProp.ValueKind == JsonValueKind.String
                    ? hProp.GetString()
                    : null;
                if (!string.Equals(hostname, expectedHostname, StringComparison.OrdinalIgnoreCase))
                {
                    return new TurnstileValidationResult(false, false, "Turnstile hostname mismatch.");
                }
            }

            return new TurnstileValidationResult(true, false, null);
        }
        catch (JsonException)
        {
            return new TurnstileValidationResult(false, false, "Malformed Turnstile response.");
        }
    }
}
