using System.Diagnostics;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Eighty80.Application.Abstractions;
using Eighty80.Application.Options;
using Microsoft.Extensions.Options;

namespace Eighty80.Infrastructure.DecisionAi;

public sealed class OpenAiCompatDecisionEngine(
    HttpClient httpClient,
    IOptions<EditionOptions> editionOptions) : IDecisionEngine
{
    public const string Key = "openai_compat";
    public const string HttpClientName = "decision:openai_compat";
    public const string DefaultModel = "gemini-2.5-flash-lite";
    public static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(5);

    public string ProviderKey => Key;

    public async Task<DecisionResult> ScoreAsync(
        DecisionRequest request,
        ProviderCredentials? byok,
        CancellationToken ct = default)
    {
        var sw = Stopwatch.StartNew();
        var model = !string.IsNullOrWhiteSpace(byok?.ModelId) ? byok.ModelId : DefaultModel;

        if (byok is null || string.IsNullOrWhiteSpace(byok.EndpointUrl))
        {
            sw.Stop();
            return new DecisionResult(null, model, (int)sw.ElapsedMilliseconds, 0, true, "BYOK endpoint URL is required.");
        }

        if (!Uri.TryCreate(byok.EndpointUrl, UriKind.Absolute, out var baseUri))
        {
            sw.Stop();
            return new DecisionResult(null, model, (int)sw.ElapsedMilliseconds, 0, true, "Invalid BYOK endpoint URL.");
        }

        if (editionOptions.Value.IsCloud && !baseUri.Scheme.Equals("https", StringComparison.OrdinalIgnoreCase))
        {
            sw.Stop();
            return new DecisionResult(null, model, (int)sw.ElapsedMilliseconds, 0, true, "Cloud BYOK endpoints must use HTTPS.");
        }

        var url = byok.EndpointUrl.TrimEnd('/');
        if (!url.EndsWith("/chat/completions", StringComparison.OrdinalIgnoreCase))
        {
            url += "/chat/completions";
        }

        var isOpenRouter = baseUri.Host.Equals("openrouter.ai", StringComparison.OrdinalIgnoreCase) ||
                           baseUri.Host.EndsWith(".openrouter.ai", StringComparison.OrdinalIgnoreCase);

        var payload = new JsonObject
        {
            ["model"] = model,
            ["temperature"] = 0,
            ["messages"] = new JsonArray
            {
                new JsonObject
                {
                    ["role"] = "system",
                    ["content"] = "Evaluate the yes/no rule against the webhook JSON. Reply strictly with JSON {\"probability\": <number 0..1>}."
                },
                new JsonObject
                {
                    ["role"] = "user",
                    ["content"] = $"Rule: {request.RuleText}\nSource: {request.SourcePreset}\nPayload: {request.CleanedJson}"
                }
            },
            ["response_format"] = new JsonObject
            {
                ["type"] = "json_schema",
                ["json_schema"] = new JsonObject
                {
                    ["name"] = "rule_probability",
                    ["strict"] = true,
                    ["schema"] = new JsonObject
                    {
                        ["type"] = "object",
                        ["properties"] = new JsonObject
                        {
                            ["probability"] = new JsonObject
                            {
                                ["type"] = "number",
                                ["minimum"] = 0,
                                ["maximum"] = 1
                            }
                        },
                        ["required"] = new JsonArray("probability"),
                        ["additionalProperties"] = false
                    }
                }
            }
        };

        if (isOpenRouter)
        {
            payload["provider"] = new JsonObject
            {
                ["zdr"] = true,
                ["data_collection"] = "deny"
            };
        }

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(DefaultTimeout);

        try
        {
            using var msg = new HttpRequestMessage(HttpMethod.Post, url)
            {
                Content = new StringContent(payload.ToJsonString(), Encoding.UTF8, "application/json")
            };
            if (!string.IsNullOrWhiteSpace(byok.ApiKey))
            {
                msg.Headers.Authorization = new AuthenticationHeaderValue("Bearer", byok.ApiKey);
            }

            using var resp = await httpClient.SendAsync(msg, HttpCompletionOption.ResponseHeadersRead, cts.Token);
            var body = await resp.Content.ReadAsStringAsync(cts.Token);
            sw.Stop();

            if (!resp.IsSuccessStatusCode)
            {
                return new DecisionResult(null, model, (int)sw.ElapsedMilliseconds, 0, true, $"HTTP {(int)resp.StatusCode}");
            }

            return ParseChatCompletionResponse(body, model, (int)sw.ElapsedMilliseconds);
        }
        catch (Exception ex) when (ex is TaskCanceledException or HttpRequestException or OperationCanceledException or InvalidOperationException)
        {
            sw.Stop();
            return new DecisionResult(null, model, (int)sw.ElapsedMilliseconds, 0, true, ex.Message);
        }
    }

    private static DecisionResult ParseChatCompletionResponse(string json, string fallbackModel, int latencyMs)
    {
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;

        var model = root.TryGetProperty("model", out var mProp) && mProp.ValueKind == JsonValueKind.String
            ? mProp.GetString() ?? fallbackModel
            : fallbackModel;

        var tokensIn = 0;
        if (root.TryGetProperty("usage", out var usage) &&
            usage.ValueKind == JsonValueKind.Object &&
            usage.TryGetProperty("prompt_tokens", out var pt) &&
            pt.TryGetInt32(out var parsedPt))
        {
            tokensIn = parsedPt;
        }

        if (root.TryGetProperty("choices", out var choices) &&
            choices.ValueKind == JsonValueKind.Array &&
            choices.GetArrayLength() > 0)
        {
            var content = choices[0].TryGetProperty("message", out var msgObj) &&
                          msgObj.TryGetProperty("content", out var cProp) &&
                          cProp.ValueKind == JsonValueKind.String
                ? cProp.GetString()
                : null;

            if (!string.IsNullOrWhiteSpace(content))
            {
                using var inner = JsonDocument.Parse(content);
                if (inner.RootElement.TryGetProperty("probability", out var pProp) &&
                    pProp.TryGetSingle(out var prob) &&
                    float.IsFinite(prob))
                {
                    return new DecisionResult(Math.Clamp(prob, 0f, 1f), model, latencyMs, tokensIn, false, null);
                }
            }
        }

        return new DecisionResult(null, model, latencyMs, tokensIn, true, "Missing probability in chat completion response.");
    }
}
