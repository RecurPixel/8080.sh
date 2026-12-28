using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Eighty80.Application.Abstractions;
using Eighty80.Application.Options;
using Microsoft.Extensions.Options;

namespace Eighty80.Infrastructure.DecisionAi;

public sealed class OllamaDecisionEngine(
    HttpClient httpClient,
    IOptions<EditionOptions> editionOptions,
    IOptions<DecisionAiOptions> options) : IDecisionEngine
{
    public const string Key = "ollama";
    public static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(15);

    public string ProviderKey => Key;

    public async Task<DecisionResult> ScoreAsync(
        DecisionRequest request,
        ProviderCredentials? byok,
        CancellationToken ct = default)
    {
        if (editionOptions.Value.IsCloud)
        {
            throw new InvalidOperationException("Ollama decision engine is disabled in Cloud edition.");
        }

        var opts = options.Value;
        var sw = Stopwatch.StartNew();

        var baseUrl = (!string.IsNullOrWhiteSpace(byok?.EndpointUrl) ? byok.EndpointUrl : opts.OllamaBaseUrl).TrimEnd('/');
        var model = !string.IsNullOrWhiteSpace(byok?.ModelId) ? byok.ModelId : opts.OllamaModel;
        var url = baseUrl.EndsWith("/api/chat", StringComparison.OrdinalIgnoreCase)
            ? baseUrl
            : $"{baseUrl}/api/chat";

        var payload = new JsonObject
        {
            ["model"] = model,
            ["stream"] = false,
            ["think"] = false,
            ["options"] = new JsonObject
            {
                ["temperature"] = 0
            },
            ["format"] = new JsonObject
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
                ["required"] = new JsonArray("probability")
            },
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
            }
        };

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(DefaultTimeout);

        try
        {
            using var msg = new HttpRequestMessage(HttpMethod.Post, url)
            {
                Content = new StringContent(payload.ToJsonString(), Encoding.UTF8, "application/json")
            };

            using var resp = await httpClient.SendAsync(msg, HttpCompletionOption.ResponseHeadersRead, cts.Token);
            var body = await resp.Content.ReadAsStringAsync(cts.Token);
            sw.Stop();

            if (!resp.IsSuccessStatusCode)
            {
                return new DecisionResult(null, model, (int)sw.ElapsedMilliseconds, 0, true, $"HTTP {(int)resp.StatusCode}");
            }

            using var doc = JsonDocument.Parse(body);
            var root = doc.RootElement;
            var tokensIn = root.TryGetProperty("prompt_eval_count", out var pec) && pec.TryGetInt32(out var parsedTokens)
                ? parsedTokens
                : 0;

            var content = root.TryGetProperty("message", out var msgObj) &&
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
                    return new DecisionResult(Math.Clamp(prob, 0f, 1f), model, (int)sw.ElapsedMilliseconds, tokensIn, false, null);
                }
            }

            return new DecisionResult(null, model, (int)sw.ElapsedMilliseconds, tokensIn, true, "Missing probability in Ollama response.");
        }
        catch (Exception ex) when (ex is TaskCanceledException or HttpRequestException or OperationCanceledException)
        {
            sw.Stop();
            return new DecisionResult(null, model, (int)sw.ElapsedMilliseconds, 0, true, ex.Message);
        }
    }
}
