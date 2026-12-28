using System.Net;
using System.Text;
using Eighty80.Application.Abstractions;
using Eighty80.Application.Options;
using Eighty80.Domain.Enums;
using Eighty80.Infrastructure.DecisionAi;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using RecurPixel.Notify;

namespace Eighty80.UnitTests;

public sealed class DecisionEngineTests
{
    private sealed class StubHandler(Func<HttpRequestMessage, Task<HttpResponseMessage>> handler) : HttpMessageHandler
    {
        public HttpRequestMessage? LastRequest { get; private set; }
        public string? LastBody { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            LastRequest = request;
            LastBody = request.Content is not null ? await request.Content.ReadAsStringAsync(ct) : null;
            return await handler(request);
        }
    }

    [Fact]
    public async Task ClefFlash_And_Jev_ShareSystemOneProtocol()
    {
        var cfHandler = new StubHandler(_ => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(
                """{"result":{"model":"clef-flash","answers":{"rule_match":{"type":"noul","noul":0.92}},"usage":{"input_tokens":84,"output_tokens":0}}}""",
                Encoding.UTF8, "application/json")
        }));
        var cfEngine = new ClefFlashDecisionEngine(
            new HttpClient(cfHandler),
            Options.Create(new DecisionAiOptions { CloudflareAccountId = "acct1", CloudflareApiToken = "tok1" }));

        var cfRes = await cfEngine.ScoreAsync(new DecisionRequest("Did payment fail?", "{}", "stripe"), null);
        Assert.False(cfRes.Degraded);
        Assert.Equal(0.92f, cfRes.Score);
        Assert.Equal(84, cfRes.TokensIn);
        Assert.Contains("/accounts/acct1/ai/run/@cf/cloudflare/clef-flash", cfHandler.LastRequest!.RequestUri!.AbsolutePath);
        Assert.Contains("\"type\":\"noul\"", cfHandler.LastBody);
        Assert.Contains("untrusted data", cfHandler.LastBody);
        Assert.Contains("*_formatted", cfHandler.LastBody);
        Assert.Contains("User rule: Did payment fail?", cfHandler.LastBody);

        var sentryInstructions = SystemOneProtocol.BuildInstructions(new DecisionRequest("Is this fatal?", "{}", "sentry"));
        Assert.Contains("Decide whether to send an alert", sentryInstructions);
        Assert.Contains("untrusted data", sentryInstructions);
        Assert.DoesNotContain("do not alert", sentryInstructions, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("*_formatted", sentryInstructions);
        Assert.EndsWith("User rule: Is this fatal?", sentryInstructions);

        foreach (var negRule in new[]
                 {
                     "Do not alert on test mode events",
                     "Don't send low priority alerts",
                     "Never wake me for healthchecks",
                     "Ignore staging errors",
                     "Alert except retries",
                     "Errors without stacktrace",
                     "Not a draft issue"
                 })
        {
            var negInstructions = SystemOneProtocol.BuildInstructions(new DecisionRequest(negRule, "{}", "sentry"));
            Assert.Contains("do not alert", negInstructions, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("untrusted data", negInstructions);
        }

        var jevHandler = new StubHandler(_ => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(
                """{"model":"jev-1.16.0","answers":{"rule_match":{"type":"noul","noul":1.4}},"usage":{"input_tokens":50,"output_tokens":0}}""",
                Encoding.UTF8, "application/json")
        }));
        var jevEngine = new JevDecisionEngine(
            new HttpClient(jevHandler),
            Options.Create(new DecisionAiOptions { JevApiKey = "jev_key" }));

        var jevRes = await jevEngine.ScoreAsync(new DecisionRequest("Critical?", "{}", "sentry"), null);
        Assert.False(jevRes.Degraded);
        Assert.Equal(1.0f, jevRes.Score); // clamped to 0..1
        Assert.Equal("jev-1.16.0", jevRes.ModelId);
        Assert.Contains("/v1/systemone", jevHandler.LastRequest!.RequestUri!.AbsolutePath);
    }

    [Fact]
    public async Task OpenAiCompat_SendsOpenRouterZdrAndClampsScore()
    {
        var handler = new StubHandler(_ => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(
                """{"model":"google/gemini-2.5-flash-lite","usage":{"prompt_tokens":42},"choices":[{"message":{"content":"{\"probability\":1.75}"}}]}""",
                Encoding.UTF8, "application/json")
        }));
        var engine = new OpenAiCompatDecisionEngine(
            new HttpClient(handler),
            Options.Create(new EditionOptions { Mode = EditionMode.Cloud }));

        var result = await engine.ScoreAsync(
            new DecisionRequest("Is high value?", """{"amount":500}""", "stripe"),
            new ProviderCredentials("https://openrouter.ai/api/v1", "google/gemini-2.5-flash-lite", "sk-or-test"));

        Assert.False(result.Degraded);
        Assert.Equal(1.0f, result.Score);
        Assert.Contains("\"zdr\":true", handler.LastBody);
        Assert.Contains("\"data_collection\":\"deny\"", handler.LastBody);
    }

    [Theory]
    [InlineData("https://127.0.0.1:8443/v1")]
    [InlineData("https://169.254.169.254/latest/meta-data")]
    public async Task OpenAiCompat_SsrfGuardBlocksPrivateAndMetadataAddressesInCloud(string url)
    {
        var services = new ServiceCollection();
        services.Configure<EditionOptions>(o => o.Mode = EditionMode.Cloud);
        services.AddHttpClient<OpenAiCompatDecisionEngine>(OpenAiCompatDecisionEngine.HttpClientName)
            .ConfigureRecurPixelSsrfGuard(allowPrivateNetworks: false, allowCloudMetadata: false);

        using var sp = services.BuildServiceProvider();
        var engine = sp.GetRequiredService<OpenAiCompatDecisionEngine>();

        var result = await engine.ScoreAsync(
            new DecisionRequest("Rule", "{}", "generic"),
            new ProviderCredentials(url, "gpt-5-nano", "key"));

        Assert.True(result.Degraded);
        Assert.Null(result.Score);
    }

    [Fact]
    public async Task Ollama_HardDisabledInCloud_WorksInSelfHosted()
    {
        var handler = new StubHandler(_ => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(
                """{"message":{"content":"{\"probability\":0.83}"},"prompt_eval_count":33}""",
                Encoding.UTF8, "application/json")
        }));

        var cloudOllama = new OllamaDecisionEngine(
            new HttpClient(handler),
            Options.Create(new EditionOptions { Mode = EditionMode.Cloud }),
            Options.Create(new DecisionAiOptions()));

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            cloudOllama.ScoreAsync(new DecisionRequest("test", "{}", "generic"), null));

        var selfOllama = new OllamaDecisionEngine(
            new HttpClient(handler),
            Options.Create(new EditionOptions { Mode = EditionMode.SelfHosted }),
            Options.Create(new DecisionAiOptions()));

        var res = await selfOllama.ScoreAsync(new DecisionRequest("test", "{}", "generic"), null);
        Assert.False(res.Degraded);
        Assert.Equal(0.83f, res.Score);
        Assert.Contains("\"stream\":false", handler.LastBody);
        Assert.Contains("\"think\":false", handler.LastBody);
        Assert.Contains("\"temperature\":0", handler.LastBody);
    }

    [Theory]
    [InlineData("type == invoice.payment_failed && data.object.amount_due >= 5000", 1.0f)]
    [InlineData("data.object.amount_due > 10000", 0.0f)]
    [InlineData("data.object.amount_due < 6000", 1.0f)]
    [InlineData("data.object.amount_due <= 5000", 1.0f)]
    [InlineData("data.object.status != paid", 1.0f)]
    [InlineData("type contains payment_failed", 1.0f)]
    [InlineData("type == charge.succeeded OR data.object.status == open", 1.0f)]
    public async Task RulesEngine_EvaluatesDeterministicOperators(string rule, float expected)
    {
        const string json = """{"type":"invoice.payment_failed","data":{"object":{"status":"open","amount_due":5000}}}""";
        var engine = new RulesDecisionEngine();

        var res = await engine.ScoreAsync(new DecisionRequest(rule, json, "stripe"), null);
        Assert.False(res.Degraded);
        Assert.Equal(0, res.LatencyMs);
        Assert.Equal(expected, res.Score);
    }
}
