namespace Eighty80.Web.Services;

public static class VagueRuleDetector
{
    private static readonly HashSet<string> VaguePhrases = new(StringComparer.OrdinalIgnoreCase)
    {
        "errors",
        "error",
        "urgent",
        "important",
        "anything important",
        "something important",
        "critical",
        "problems",
        "problem",
        "issues",
        "alerts",
        "bad",
        "stuff",
        "failures",
        "notify me",
        "alert me",
        "send everything"
    };

    private static readonly string[] NegationPrefixes =
    [
        "do not ",
        "don't ",
        "never ",
        "ignore "
    ];

    public static string? Check(string? ruleText)
    {
        if (string.IsNullOrWhiteSpace(ruleText))
        {
            return "Rule is empty. Write a specific yes/no condition up to 200 characters.";
        }

        var trimmed = ruleText.Trim();
        if (trimmed.Length > 200)
        {
            return "Rule exceeds the 200 character limit.";
        }

        if (VaguePhrases.Contains(trimmed) || trimmed.Length < 12)
        {
            return "Rule looks vague. Name a field, threshold, or event condition (e.g. amount_due >= 5000).";
        }

        foreach (var prefix in NegationPrefixes)
        {
            if (trimmed.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            {
                return "Tip: Rules phrased as a positive yes/no question (e.g. 'Did a live payment fail?') score more reliably than negated rules.";
            }
        }

        return null;
    }
}
