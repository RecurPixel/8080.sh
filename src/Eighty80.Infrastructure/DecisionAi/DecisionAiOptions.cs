namespace Eighty80.Infrastructure.DecisionAi;

public sealed class DecisionAiOptions
{
    public string DefaultProvider { get; set; } = "rules";

    public string? CloudflareAccountId { get; set; }
    public string? CloudflareApiToken { get; set; }
    public string CloudflareBaseUrl { get; set; } = "https://api.cloudflare.com";

    public string? JevApiKey { get; set; }
    public string JevModel { get; set; } = "jev-1.16.0";
    public string JevBaseUrl { get; set; } = "https://api.typesafe.ai";

    public string? OpenAiApiKey { get; set; }
    public string? OpenAiBaseUrl { get; set; }
    public string? OpenAiModel { get; set; }

    public string OllamaBaseUrl { get; set; } = "http://localhost:11434";
    public string OllamaModel { get; set; } = "qwen2.5:1.5b";
}
