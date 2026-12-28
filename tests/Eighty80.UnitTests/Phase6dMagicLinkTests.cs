using Eighty80.Web.Services;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Eighty80.UnitTests;

public sealed class Phase6dMagicLinkTests
{
    private sealed class FakeHostEnvironment(string environmentName) : IHostEnvironment
    {
        public string EnvironmentName { get; set; } = environmentName;
        public string ApplicationName { get; set; } = "Eighty80.Tests";
        public string ContentRootPath { get; set; } = AppContext.BaseDirectory;
        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
    }

    private sealed class ListLogger<T> : ILogger<T>
    {
        public List<(LogLevel Level, string Message)> Entries { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            Entries.Add((logLevel, formatter(state, exception)));
        }
    }

    [Fact]
    public void MagicLinkToken_RoundTrips_EmailAndClaimEndpointId()
    {
        var dp = DataProtectionProvider.Create("8080-unit-test");
        var service = new CloudMagicLinkService(dp);
        var epId = Guid.CreateVersion7();

        var tokenWithEp = service.CreateToken("  Founder@Example.COM ", epId);
        var parsedWithEp = service.ValidateToken(tokenWithEp);
        Assert.NotNull(parsedWithEp);
        Assert.Equal("founder@example.com", parsedWithEp.Email);
        Assert.Equal(epId, parsedWithEp.ClaimEndpointId);

        var tokenWithoutEp = service.CreateToken("user@example.com");
        var parsedWithoutEp = service.ValidateToken(tokenWithoutEp);
        Assert.NotNull(parsedWithoutEp);
        Assert.Equal("user@example.com", parsedWithoutEp.Email);
        Assert.Null(parsedWithoutEp.ClaimEndpointId);
    }

    [Fact]
    public async Task MagicLinkToken_RejectsExpiredAndTamperedTokens()
    {
        var dp = DataProtectionProvider.Create("8080-unit-test-expiry");
        var service = new CloudMagicLinkService(dp);

        Assert.Null(service.ValidateToken(null));
        Assert.Null(service.ValidateToken("   "));
        Assert.Null(service.ValidateToken("not-a-valid-token"));

        var valid = service.CreateToken("user@example.com");
        Assert.Null(service.ValidateToken(valid + "tamper"));

        var expired = service.CreateToken("user@example.com", null, TimeSpan.FromMilliseconds(20));
        await Task.Delay(80);
        Assert.Null(service.ValidateToken(expired));
    }

    [Fact]
    public void MagicLinkToken_TryConsumeToken_AcceptsOnceAndRejectsReplay()
    {
        var dp = DataProtectionProvider.Create("8080-unit-test-single-use");
        using var service = new CloudMagicLinkService(dp);

        var token = service.CreateToken("once@example.com");
        var first = service.TryConsumeToken(token);
        Assert.NotNull(first);
        Assert.Equal("once@example.com", first.Email);

        // Immediate replay must be rejected
        Assert.Null(service.TryConsumeToken(token));
    }

    [Fact]
    public async Task SmtpEmailSender_LogsLinkInDevAndTesting_SuppressesInProduction()
    {
        const string secretUrl = "https://8080.sh/auth/magic?token=secret_tok_123";
        var options = new SmtpOptions { Host = "" };

        var devLogger = new ListLogger<SmtpMagicLinkEmailSender>();
        var devSender = new SmtpMagicLinkEmailSender(options, new FakeHostEnvironment("Development"), devLogger);
        await devSender.SendMagicLinkAsync("dev@example.com", secretUrl);
        Assert.Contains(devLogger.Entries, e => e.Level == LogLevel.Information && e.Message.Contains(secretUrl, StringComparison.Ordinal));

        var testLogger = new ListLogger<SmtpMagicLinkEmailSender>();
        var testSender = new SmtpMagicLinkEmailSender(options, new FakeHostEnvironment("Testing"), testLogger);
        await testSender.SendMagicLinkAsync("test@example.com", secretUrl);
        Assert.Contains(testLogger.Entries, e => e.Level == LogLevel.Information && e.Message.Contains(secretUrl, StringComparison.Ordinal));

        var prodLogger = new ListLogger<SmtpMagicLinkEmailSender>();
        var prodSender = new SmtpMagicLinkEmailSender(options, new FakeHostEnvironment("Production"), prodLogger);
        await prodSender.SendMagicLinkAsync("prod@example.com", secretUrl);
        Assert.DoesNotContain(prodLogger.Entries, e => e.Message.Contains(secretUrl, StringComparison.Ordinal));
        Assert.Contains(prodLogger.Entries, e => e.Level == LogLevel.Warning);
    }
}
