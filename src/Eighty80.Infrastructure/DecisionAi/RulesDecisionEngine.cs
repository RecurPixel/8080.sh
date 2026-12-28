using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using Eighty80.Application.Abstractions;

namespace Eighty80.Infrastructure.DecisionAi;

/// <summary>
/// Deterministic 0 ms dot-path rule evaluator supporting ==, !=, >, >=, <, <=, contains
/// and boolean combinators && / || / AND / OR. Never degrades.
/// </summary>
public sealed partial class RulesDecisionEngine : IDecisionEngine
{
    public const string Key = "rules";

    [GeneratedRegex(
        @"^\s*([A-Za-z0-9_.\-]+)\s*(==|!=|>=|<=|>|<|contains)\s*(.+?)\s*$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled | RegexOptions.NonBacktracking | RegexOptions.CultureInvariant)]
    private static partial Regex PredicateRegex();

    [GeneratedRegex(
        @"\s+(?:&&|AND)\s+",
        RegexOptions.IgnoreCase | RegexOptions.Compiled | RegexOptions.NonBacktracking | RegexOptions.CultureInvariant)]
    private static partial Regex AndSplitRegex();

    [GeneratedRegex(
        @"\s+(?:\|\||OR)\s+",
        RegexOptions.IgnoreCase | RegexOptions.Compiled | RegexOptions.NonBacktracking | RegexOptions.CultureInvariant)]
    private static partial Regex OrSplitRegex();

    public string ProviderKey => Key;

    public Task<DecisionResult> ScoreAsync(
        DecisionRequest request,
        ProviderCredentials? byok,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(request.RuleText))
        {
            return Task.FromResult(new DecisionResult(0f, Key, 0, 0, false, null));
        }

        try
        {
            using var doc = JsonDocument.Parse(request.CleanedJson);
            var matched = EvaluateOrExpression(doc.RootElement, request.RuleText);
            return Task.FromResult(new DecisionResult(matched ? 1.0f : 0.0f, Key, 0, 0, false, null));
        }
        catch (JsonException ex)
        {
            return Task.FromResult(new DecisionResult(0f, Key, 0, 0, false, $"Invalid JSON payload: {ex.Message}"));
        }
    }

    private static bool EvaluateOrExpression(JsonElement root, string expression)
    {
        var orGroups = OrSplitRegex().Split(expression);
        foreach (var group in orGroups)
        {
            if (EvaluateAndExpression(root, group))
            {
                return true;
            }
        }

        return false;
    }

    private static bool EvaluateAndExpression(JsonElement root, string expression)
    {
        var andTerms = AndSplitRegex().Split(expression);
        foreach (var term in andTerms)
        {
            if (!EvaluatePredicate(root, term))
            {
                return false;
            }
        }

        return andTerms.Length > 0;
    }

    private static bool EvaluatePredicate(JsonElement root, string predicate)
    {
        var match = PredicateRegex().Match(predicate);
        if (!match.Success)
        {
            return false;
        }

        var path = match.Groups[1].Value;
        var op = match.Groups[2].Value.ToLowerInvariant();
        var rawTarget = Unquote(match.Groups[3].Value.Trim());

        if (!TryResolveDotPath(root, path, out var actual))
        {
            return op == "!=";
        }

        return op switch
        {
            "==" => EqualsValue(actual, rawTarget),
            "!=" => !EqualsValue(actual, rawTarget),
            ">" => CompareNumeric(actual, rawTarget, out var cmpGt) && cmpGt > 0,
            ">=" => CompareNumeric(actual, rawTarget, out var cmpGte) && cmpGte >= 0,
            "<" => CompareNumeric(actual, rawTarget, out var cmpLt) && cmpLt < 0,
            "<=" => CompareNumeric(actual, rawTarget, out var cmpLte) && cmpLte <= 0,
            "contains" => ElementToString(actual).Contains(rawTarget, StringComparison.OrdinalIgnoreCase),
            _ => false
        };
    }

    private static bool TryResolveDotPath(JsonElement root, string path, out JsonElement element)
    {
        var current = root;
        foreach (var segment in path.TrimStart('.').Split('.', StringSplitOptions.RemoveEmptyEntries))
        {
            if (current.ValueKind != JsonValueKind.Object || !current.TryGetProperty(segment, out var next))
            {
                element = default;
                return false;
            }

            current = next;
        }

        element = current;
        return true;
    }

    private static bool EqualsValue(JsonElement actual, string target)
    {
        if (actual.ValueKind == JsonValueKind.Null)
        {
            return target.Equals("null", StringComparison.OrdinalIgnoreCase);
        }

        if (actual.ValueKind is JsonValueKind.True or JsonValueKind.False &&
            bool.TryParse(target, out var targetBool))
        {
            return actual.GetBoolean() == targetBool;
        }

        if (actual.ValueKind == JsonValueKind.Number &&
            decimal.TryParse(target, NumberStyles.Any, CultureInfo.InvariantCulture, out var targetNum) &&
            actual.TryGetDecimal(out var actualNum))
        {
            return actualNum == targetNum;
        }

        return ElementToString(actual).Equals(target, StringComparison.OrdinalIgnoreCase);
    }

    private static bool CompareNumeric(JsonElement actual, string target, out int comparison)
    {
        comparison = 0;
        if (actual.ValueKind != JsonValueKind.Number ||
            !actual.TryGetDecimal(out var actualNum) ||
            !decimal.TryParse(target, NumberStyles.Any, CultureInfo.InvariantCulture, out var targetNum))
        {
            return false;
        }

        comparison = actualNum.CompareTo(targetNum);
        return true;
    }

    private static string ElementToString(JsonElement element) => element.ValueKind switch
    {
        JsonValueKind.String => element.GetString() ?? string.Empty,
        JsonValueKind.True => "true",
        JsonValueKind.False => "false",
        JsonValueKind.Null => "null",
        _ => element.GetRawText()
    };

    private static string Unquote(string value)
    {
        if (value.Length >= 2 &&
            ((value[0] == '"' && value[^1] == '"') || (value[0] == '\'' && value[^1] == '\'')))
        {
            return value[1..^1];
        }

        return value;
    }
}
