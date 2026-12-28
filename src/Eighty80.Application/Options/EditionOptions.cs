using Eighty80.Domain.Enums;

namespace Eighty80.Application.Options;

public sealed class EditionOptions
{
    public const string EnvironmentVariable = "EIGHTY80_EDITION";

    public EditionMode Mode { get; set; } = EditionMode.SelfHosted;
    public int PayloadRetentionDays { get; set; } = 2;
    public int EventMetadataRetentionDays { get; set; } = 30;
    public string? DataProtectionKeysPath { get; set; }
    public bool AutoMigrateOnBoot { get; set; } = true;
    public bool AllowHttpDestinations { get; set; }
    public string? PublicBaseUrl { get; set; }

    public bool IsCloud => Mode == EditionMode.Cloud;
    public bool IsSelfHosted => Mode == EditionMode.SelfHosted;

    // Edition feature gates
    public bool BillingEnabled => IsCloud;
    public bool LocalAdminAuthEnabled => IsSelfHosted;
    public bool OllamaEnabled => IsSelfHosted;
    public bool QuotasEnforced => IsCloud;
    public bool EffectiveAllowHttpDestinations => IsSelfHosted && AllowHttpDestinations;

    public string ResolvePublicBaseUrl(string requestScheme, string requestHost) =>
        !string.IsNullOrWhiteSpace(PublicBaseUrl)
            ? PublicBaseUrl.Trim().TrimEnd('/')
            : $"{requestScheme}://{requestHost}";

    public static EditionMode ParseMode(string? raw, bool requireExplicit = false)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            if (requireExplicit)
            {
                throw new ArgumentException(
                    $"{EnvironmentVariable} is required and must be 'Cloud' or 'SelfHosted'.",
                    nameof(raw));
            }

            return EditionMode.SelfHosted;
        }

        if (raw.Equals("Cloud", StringComparison.OrdinalIgnoreCase))
        {
            return EditionMode.Cloud;
        }

        if (raw.Equals("SelfHosted", StringComparison.OrdinalIgnoreCase))
        {
            return EditionMode.SelfHosted;
        }

        throw new ArgumentException(
            $"Invalid {EnvironmentVariable} value '{raw}'. Expected 'Cloud' or 'SelfHosted'.",
            nameof(raw));
    }

    public void Validate()
    {
        if (!Enum.IsDefined(Mode))
        {
            throw new InvalidOperationException($"Unsupported EditionMode: {Mode}.");
        }

        if (PayloadRetentionDays is < 1 or > 365)
        {
            throw new InvalidOperationException(
                $"PayloadRetentionDays must be between 1 and 365 (got {PayloadRetentionDays}).");
        }

        if (EventMetadataRetentionDays is < 1 or > 3650)
        {
            throw new InvalidOperationException(
                $"EventMetadataRetentionDays must be between 1 and 3650 (got {EventMetadataRetentionDays}).");
        }

        if (DataProtectionKeysPath is not null && string.IsNullOrWhiteSpace(DataProtectionKeysPath))
        {
            throw new InvalidOperationException(
                "DataProtectionKeysPath must not be empty or whitespace when specified.");
        }
    }
}
