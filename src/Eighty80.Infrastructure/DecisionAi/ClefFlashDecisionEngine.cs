using System.Diagnostics;
using System.Net.Http.Headers;
using Eighty80.Application.Abstractions;
using Microsoft.Extensions.Options;

namespace Eighty80.Infrastructure.DecisionAi;

public sealed class ClefFlashDecisionEngine(
    HttpClient httpClient,
    IOptions<DecisionAiOptions> options) : IDecisionEngine
{
    public const string Key = "clef_flash";
    public const string DefaultModel = "clef-flash";
    public static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(2);

    public string ProviderKey => Key;

    public async Task<DecisionResult> ScoreAsync(
        DecisionRequest request,
        ProviderCredentials? byok,
        CancellationToken ct = default)
    {
        var opts = options.Value;
        var sw = Stopwatch.StartNew();

        var apiToken = !string.IsNullOrWhiteSpace(byok?.ApiKey) ? byok.ApiKey : opts.CloudflareApiToken;
        var accountId = opts.CloudflareAccountId;
        var endpointUrl = !string.IsNullOrWhiteSpace(byok?.EndpointUrl)
            ? byok.EndpointUrl
            : string.IsNullOrWhiteSpace(accountId)
                ? null
                : $"{opts.CloudflareBaseUrl.TrimEnd('/')}/client/v4/accounts/{accountId}/ai/run/@cf/cloudflare/clef-flash";

        if (string.IsNullOrWhiteSpace(endpointUrl) || string.IsNullOrWhiteSpace(apiToken))
        {
            sw.Stop();
            return new DecisionResult(null, DefaultModel, (int)sw.ElapsedMilliseconds, 0, true, "Clef-Flash credentials not configured.");
        }

        var model = !string.IsNullOrWhiteSpace(byok?.ModelId) ? byok.ModelId : DefaultModel;

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(DefaultTimeout);

        try
        {
            using var msg = new HttpRequestMessage(HttpMethod.Post, endpointUrl)
            {
                Content = SystemOneProtocol.BuildRequestContent(model, request)
            };
            msg.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiToken);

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
