using System.Diagnostics;
using System.Net.Http.Headers;
using Eighty80.Application.Abstractions;
using Microsoft.Extensions.Options;

namespace Eighty80.Infrastructure.DecisionAi;

public sealed class JevDecisionEngine(
    HttpClient httpClient,
    IOptions<DecisionAiOptions> options) : IDecisionEngine
{
    public const string Key = "jev";
    public const string DefaultModel = "jev-1.16.0";
    public static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(3);

    public string ProviderKey => Key;

    public async Task<DecisionResult> ScoreAsync(
        DecisionRequest request,
        ProviderCredentials? byok,
        CancellationToken ct = default)
    {
        var opts = options.Value;
        var sw = Stopwatch.StartNew();

        var apiKey = !string.IsNullOrWhiteSpace(byok?.ApiKey) ? byok.ApiKey : opts.JevApiKey;
        var model = !string.IsNullOrWhiteSpace(byok?.ModelId) ? byok.ModelId : opts.JevModel;
        var endpointUrl = !string.IsNullOrWhiteSpace(byok?.EndpointUrl)
            ? byok.EndpointUrl
            : $"{opts.JevBaseUrl.TrimEnd('/')}/v1/systemone";

        if (string.IsNullOrWhiteSpace(apiKey))
        {
            sw.Stop();
            return new DecisionResult(null, model, (int)sw.ElapsedMilliseconds, 0, true, "Jev API key not configured.");
        }

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(DefaultTimeout);

        try
        {
            using var msg = new HttpRequestMessage(HttpMethod.Post, endpointUrl)
            {
                Content = SystemOneProtocol.BuildRequestContent(model, request)
            };
            msg.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);

            using var resp = await httpClient.SendAsync(msg, HttpCompletionOption.ResponseHeadersRead, cts.Token);
            var body = await resp.Content.ReadAsStringAsync(cts.Token);
            sw.Stop();

            if (!resp.IsSuccessStatusCode)
            {
                return new DecisionResult(null, model, (int)sw.ElapsedMilliseconds, 0, true, $"HTTP {(int)resp.StatusCode}");
            }

            var (score, modelId, tokensIn, error) = SystemOneProtocol.ParseResponse(body, model);
            return new DecisionResult(score, modelId, (int)sw.ElapsedMilliseconds, tokensIn, score is null, error);
        }
        catch (Exception ex) when (ex is TaskCanceledException or HttpRequestException or OperationCanceledException)
        {
            sw.Stop();
            return new DecisionResult(null, model, (int)sw.ElapsedMilliseconds, 0, true, ex.Message);
        }
    }
}
