using System.Security.Cryptography;
using Eighty80.Application.Options;
using Eighty80.Infrastructure.Security;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Testcontainers.PostgreSql;

namespace Eighty80.IntegrationTests;

public sealed class PostgresFixture : IAsyncLifetime
{
    public PostgreSqlContainer Container { get; } = new PostgreSqlBuilder("postgres:17-alpine")
        .WithDatabase("eighty80_test")
        .WithUsername("eighty80")
        .WithPassword("eighty80_test_pw")
        .Build();

    public string ConnectionString => Container.GetConnectionString();

    public string MasterKeyBase64 { get; } = GenerateMasterKey();

    public WebApplicationFactory<Program> Factory { get; private set; } = null!;

    public async Task InitializeAsync()
    {
        await Container.StartAsync();

        Factory = new WebApplicationFactory<Program>()
            .WithWebHostBuilder(builder =>
            {
                builder.UseEnvironment("Production");
                builder.UseSetting("ConnectionStrings:Default", ConnectionString);
                builder.UseSetting(EditionOptions.EnvironmentVariable, "Cloud");
                builder.UseSetting(SecretProtectorOptions.MasterKeyEnvVar, MasterKeyBase64);
                builder.UseSetting("EIGHTY80_AUTO_MIGRATE", "true");
                builder.UseSetting("EIGHTY80_PAYLOAD_RETENTION_DAYS", "2");
            });
    }

    public async Task DisposeAsync()
    {
        await Factory.DisposeAsync();
        await Container.DisposeAsync();
    }

    private static string GenerateMasterKey()
    {
        var key = new byte[32];
        RandomNumberGenerator.Fill(key);
        return Convert.ToBase64String(key);
    }
}

[CollectionDefinition(Name)]
public sealed class PostgresCollection : ICollectionFixture<PostgresFixture>
{
    public const string Name = "postgres";
}
