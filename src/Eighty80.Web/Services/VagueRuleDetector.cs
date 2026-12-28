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

        return null;
    }
}
