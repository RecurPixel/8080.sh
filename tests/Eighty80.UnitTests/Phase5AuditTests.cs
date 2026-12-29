using System.Globalization;
using System.Text.RegularExpressions;
using Eighty80.Web.Services;

namespace Eighty80.UnitTests;

public sealed class Phase5AuditTests
{
    private static string FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "Eighty80.sln")))
            {
                return dir.FullName;
            }

            dir = dir.Parent;
        }

        throw new DirectoryNotFoundException("Could not locate Eighty80.sln above test base directory.");
    }

    private static Dictionary<string, string> ParseCssVariables(string css, string selector)
    {
        var pattern = $@"{Regex.Escape(selector)}\s*\{{(?<body>[^}}]+)\}}";
        var match = Regex.Match(css, pattern, RegexOptions.Singleline);
        Assert.True(match.Success, $"Could not find CSS block '{selector}' in Styles/app.css.");

        var vars = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (Match m in Regex.Matches(match.Groups["body"].Value, @"--(?<name>[a-z0-9-]+)\s*:\s*(?<val>#[0-9a-fA-F]{6})\s*;"))
        {
            vars[m.Groups["name"].Value] = m.Groups["val"].Value;
        }

        return vars;
    }

    private static double RelativeLuminance(string hex)
    {
        var clean = hex.TrimStart('#');
        var r = int.Parse(clean[0..2], NumberStyles.HexNumber, CultureInfo.InvariantCulture) / 255.0;
        var g = int.Parse(clean[2..4], NumberStyles.HexNumber, CultureInfo.InvariantCulture) / 255.0;
        var b = int.Parse(clean[4..6], NumberStyles.HexNumber, CultureInfo.InvariantCulture) / 255.0;

        static double Linearize(double c) => c <= 0.03928 ? c / 12.92 : Math.Pow((c + 0.055) / 1.055, 2.4);

        return 0.2126 * Linearize(r) + 0.7152 * Linearize(g) + 0.0722 * Linearize(b);
    }

    private static double ContrastRatio(string fgHex, string bgHex)
    {
        var l1 = RelativeLuminance(fgHex);
        var l2 = RelativeLuminance(bgHex);
        var lighter = Math.Max(l1, l2);
        var darker = Math.Min(l1, l2);
        return (lighter + 0.05) / (darker + 0.05);
    }

    [Fact]
    public void Wcag22Aa_AllDesignTokens_Meet4_5To1_OnBgAndSurface_InLightAndDarkModes()
    {
        var root = FindRepoRoot();
        var cssPath = Path.Combine(root, "src", "Eighty80.Web", "Styles", "app.css");
        var css = File.ReadAllText(cssPath);

        var light = ParseCssVariables(css, ":root");
        var dark = ParseCssVariables(css, ".dark");

        string[] foregrounds = ["text", "text-2", "text-3", "accent", "forwarded", "review", "quarantined", "unscored", "danger"];
        string[] backgrounds = ["bg", "surface"];

        var failures = new List<string>();

        foreach (var (mode, tokens) in new[] { ("light", light), ("dark", dark) })
        {
            foreach (var bgName in backgrounds)
            {
                var bgHex = tokens[bgName];
                foreach (var fgName in foregrounds)
                {
                    var fgHex = tokens[fgName];
                    var ratio = ContrastRatio(fgHex, bgHex);
                    if (ratio < 4.5)
                    {
                        failures.Add($"{mode}: {fgName} ({fgHex}) on {bgName} ({bgHex}) = {ratio:F2}:1 (< 4.5:1)");
                    }
                }
            }
        }

        Assert.True(failures.Count == 0, "WCAG 2.2 AA contrast failures:\n" + string.Join("\n", failures));
    }

    [Fact]
    public void MarkupAudit_ZeroInlineStyles_Landmarks_And_LiveRegions()
    {
        var root = FindRepoRoot();
        var pagesDir = Path.Combine(root, "src", "Eighty80.Web", "Pages");
        var cshtmlFiles = Directory.GetFiles(pagesDir, "*.cshtml", SearchOption.AllDirectories);
        Assert.NotEmpty(cshtmlFiles);

        var inlineStyleHits = new List<string>();
        foreach (var file in cshtmlFiles)
        {
            var content = File.ReadAllText(file);
            if (Regex.IsMatch(content, @"\bstyle\s*=", RegexOptions.IgnoreCase))
            {
                inlineStyleHits.Add(Path.GetRelativePath(root, file));
            }
        }

        Assert.True(inlineStyleHits.Count == 0, "Found inline style= attributes in: " + string.Join(", ", inlineStyleHits));

        var layout = File.ReadAllText(Path.Combine(pagesDir, "Shared", "_Layout.cshtml"));
        Assert.Contains("<header", layout, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("<nav", layout, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("<main", layout, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("<footer", layout, StringComparison.OrdinalIgnoreCase);

        var indexPage = File.ReadAllText(Path.Combine(pagesDir, "Endpoints", "Index.cshtml"));
        Assert.Contains("aria-live=\"polite\"", indexPage, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void ScoreMeterSvg_HasMeterRole_ValueNow_ValueText_AndNoInlineStyles()
    {
        var scored = SvgAnalyticsRenderer.RenderScoreMeterSvg(0.91f, 0.45f, 0.80f);
        Assert.Contains("role=\"meter\"", scored, StringComparison.Ordinal);
        Assert.Contains("aria-valuenow=\"0.91\"", scored, StringComparison.Ordinal);
        Assert.Contains("aria-valuetext=\"Score 0.91 of 1.00 (forwarded)\"", scored, StringComparison.Ordinal);
        Assert.DoesNotContain("style=", scored, StringComparison.OrdinalIgnoreCase);

        var unscored = SvgAnalyticsRenderer.RenderScoreMeterSvg(null, 0.45f, 0.80f);
        Assert.Contains("role=\"meter\"", unscored, StringComparison.Ordinal);
        Assert.Contains("aria-valuenow=\"0\"", unscored, StringComparison.Ordinal);
        Assert.Contains("aria-valuetext=\"Unscored\"", unscored, StringComparison.Ordinal);
        Assert.DoesNotContain("style=", unscored, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void AssetBudget_AppCss_AppJs_Htmx_TotalUnder100Kb()
    {
        var root = FindRepoRoot();
        var wwwroot = Path.Combine(root, "src", "Eighty80.Web", "wwwroot");

        var appCss = new FileInfo(Path.Combine(wwwroot, "css", "app.css"));
        var appJs = new FileInfo(Path.Combine(wwwroot, "js", "app.js"));
        var htmx = new FileInfo(Path.Combine(wwwroot, "vendor", "htmx.min.js"));

        Assert.True(appCss.Exists, "Compiled wwwroot/css/app.css is missing.");
        Assert.True(appJs.Exists, "wwwroot/js/app.js is missing.");
        Assert.True(htmx.Exists, "wwwroot/vendor/htmx.min.js is missing.");

        var totalBytes = appCss.Length + appJs.Length + htmx.Length;
        Assert.True(totalBytes < 102_400, $"Frontend asset bundle exceeded 100 KB budget: {totalBytes} bytes.");
    }

    [Fact]
    public void JsonFeedBuilder_ComputeWeakETag_DiffersByFilterKey()
    {
        var epId = Guid.CreateVersion7();
        var evId = Guid.CreateVersion7();
        var ts = new DateTimeOffset(2026, 12, 28, 8, 0, 0, TimeSpan.Zero);

        var defaultTag = JsonFeedBuilder.ComputeWeakETag(epId, evId, ts, 2, "default|");
        var quarTag = JsonFeedBuilder.ComputeWeakETag(epId, evId, ts, 2, "quarantined|");
        var allTag = JsonFeedBuilder.ComputeWeakETag(epId, evId, ts, 2, "all|");

        Assert.NotEqual(defaultTag, quarTag);
        Assert.NotEqual(defaultTag, allTag);
        Assert.NotEqual(quarTag, allTag);
    }

    [Fact]
    public void AppJs_PlaygroundTurnstile_ReadsToken_ResetsAfterRequest_AndGuardsAutoRun()
    {
        var root = FindRepoRoot();
        var js = File.ReadAllText(Path.Combine(root, "src", "Eighty80.Web", "wwwroot", "js", "app.js"));
        var index = File.ReadAllText(Path.Combine(root, "src", "Eighty80.Web", "Pages", "Index.cshtml"));

        Assert.Contains("id=\"pg-turnstile\"", index, StringComparison.Ordinal);
        Assert.Contains("window.turnstile.getResponse", js, StringComparison.Ordinal);
        Assert.Contains("cf-turnstile-response", js, StringComparison.Ordinal);
        Assert.Contains("window.turnstile.reset", js, StringComparison.Ordinal);
        Assert.Contains("onPgTsOk", js, StringComparison.Ordinal);
        Assert.Contains("onPgTsExp", js, StringComparison.Ordinal);
        Assert.Contains("Verifying", js, StringComparison.Ordinal);
        Assert.Contains("if(!tsWrap)runScore()", js, StringComparison.Ordinal);
    }

    [Fact]
    public void AppVersionInfo_Parse_HandlesTaggedSemVer_Metadata_Dev_AndDefault()
    {
        var tagged = AppVersionInfo.Parse("v1.0.3");
        Assert.Equal("v1.0.3", tagged.DisplayVersion);
        Assert.True(tagged.IsTaggedRelease);
        Assert.Equal("https://github.com/RecurPixel/8080.sh/releases/tag/v1.0.3", tagged.ReleaseUrl);

        var bareWithMeta = AppVersionInfo.Parse("1.0.3+abc1234");
        Assert.Equal("v1.0.3", bareWithMeta.DisplayVersion);
        Assert.True(bareWithMeta.IsTaggedRelease);
        Assert.Equal("https://github.com/RecurPixel/8080.sh/releases/tag/v1.0.3", bareWithMeta.ReleaseUrl);

        var dev = AppVersionInfo.Parse("dev");
        Assert.Equal("dev", dev.DisplayVersion);
        Assert.False(dev.IsTaggedRelease);
        Assert.Equal(AppVersionInfo.ReleasesUrl, dev.ReleaseUrl);

        var defaultUnstamped = AppVersionInfo.Parse("1.0.0+0123456789");
        Assert.Equal("dev", defaultUnstamped.DisplayVersion);
        Assert.False(defaultUnstamped.IsTaggedRelease);
        Assert.Equal(AppVersionInfo.ReleasesUrl, defaultUnstamped.ReleaseUrl);
    }
}
