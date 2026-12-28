using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Eighty80.Application.Abstractions;

namespace Eighty80.Infrastructure.DecisionAi;

/// <summary>
/// Shared System One noul request/response protocol for Cloudflare Clef-Flash and TypeSafe Jev.
/// </summary>
public static class SystemOneProtocol
{
    public static StringContent BuildRequestContent(string model, DecisionRequest request)
    {
        var payload = new JsonObject
        {
            ["model"] = model,
            ["state"] = request.CleanedJson,
            ["questions"] = new JsonObject
            {
                ["rule_match"] = new JsonObject
                {
                    ["type"] = "noul",
                    ["instructions"] = request.RuleText
                }
            }
        };

        return new StringContent(payload.ToJsonString(), Encoding.UTF8, "application/json");
    }

    public static (float? Score, string ModelId, int TokensIn, string? Error) ParseResponse(
        string json,
        string fallbackModel)
    {
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;

        // Cloudflare Workers AI wraps responses in { "result": { ... } }
        var body = root;
        if (root.TryGetProperty("result", out var cfResult) && cfResult.ValueKind == JsonValueKind.Object)
        {
            body = cfResult;
        }

        var modelId = body.TryGetProperty("model", out var mProp) && mProp.ValueKind == JsonValueKind.String
            ? mProp.GetString() ?? fallbackModel
            : fallbackModel;

        var tokensIn = 0;
        if (body.TryGetProperty("usage", out var usage) &&
            usage.ValueKind == JsonValueKind.Object &&
            usage.TryGetProperty("input_tokens", out var inTok) &&
            inTok.TryGetInt32(out var parsedTok))
        {
            tokensIn = parsedTok;
        }

        if (body.TryGetProperty("answers", out var answers) &&
            answers.ValueKind == JsonValueKind.Object &&
            answers.TryGetProperty("rule_match", out var rm) &&
            rm.ValueKind == JsonValueKind.Object &&
            rm.TryGetProperty("noul", out var noul) &&
            noul.TryGetSingle(out var score))
        {
            if (float.IsNaN(score) || float.IsInfinity(score))
            {
                return (null, modelId, tokensIn, "Invalid non-finite score in System One response.");
            }

            return (Math.Clamp(score, 0f, 1f), modelId, tokensIn, null);
        }

        return (null, modelId, tokensIn, "System One response missing answers.rule_match.noul.");
    }
}
