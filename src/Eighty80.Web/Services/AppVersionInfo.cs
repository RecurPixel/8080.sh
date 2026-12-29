using System.Reflection;
using System.Text.RegularExpressions;

namespace Eighty80.Web.Services;

public sealed record AppVersionDetails(string DisplayVersion, bool IsTaggedRelease, string ReleaseUrl);

public static partial class AppVersionInfo
{
    public const string ReleasesUrl = "https://github.com/RecurPixel/8080.sh/releases";

    private static readonly AppVersionDetails Current = Parse(
        typeof(AppVersionInfo).Assembly
            .GetCustomAttribute<AssemblyInformationalVersionAttribute>()
            ?.InformationalVersion);

    public static string DisplayVersion => Current.DisplayVersion;
    public static bool IsTaggedRelease => Current.IsTaggedRelease;
    public static string ReleaseUrl => Current.ReleaseUrl;

    public static AppVersionDetails Parse(string? raw)
    {
        var cleaned = string.IsNullOrWhiteSpace(raw) ? string.Empty : raw.Trim();
        var plusIdx = cleaned.IndexOf('+');
        if (plusIdx >= 0)
        {
            cleaned = cleaned[..plusIdx].Trim();
        }

        if (cleaned.Length == 0 ||
            cleaned.Equals("dev", StringComparison.OrdinalIgnoreCase) ||
            cleaned.Equals("1.0.0", StringComparison.Ordinal))
        {
            return new AppVersionDetails("dev", false, ReleasesUrl);
        }

        if (BareSemVer().IsMatch(cleaned))
        {
            cleaned = "v" + cleaned;
        }

        if (TaggedSemVer().IsMatch(cleaned))
        {
            return new AppVersionDetails(cleaned, true, $"{ReleasesUrl}/tag/{cleaned}");
        }

        return new AppVersionDetails(cleaned, false, ReleasesUrl);
    }

    [GeneratedRegex(@"^\d+\.\d+\.\d+(-[0-9A-Za-z.-]+)?$")]
    private static partial Regex BareSemVer();

    [GeneratedRegex(@"^v\d+\.\d+\.\d+(-[0-9A-Za-z.-]+)?$")]
    private static partial Regex TaggedSemVer();
}
