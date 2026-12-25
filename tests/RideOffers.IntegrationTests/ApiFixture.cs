using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Dapper;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;
using Npgsql;
using RideOffers.Api.Data;
using RideOffers.Api.Workers;

namespace RideOffers.IntegrationTests;

/// <summary>
/// One real PostgreSQL database per test run. The admin connection string comes from
/// RESQ_TEST_ADMIN_CONNECTION and must point at a maintenance database (e.g. postgres)
/// on a server where the test can create databases. When the variable is not set the
/// fixture reports Available = false and every test returns early, so `dotnet test`
/// still passes on a machine without a database.
/// </summary>
public sealed class ApiFixture : IAsyncLifetime
{
    public const string AdminEnvVar = "RESQ_TEST_ADMIN_CONNECTION";

    public bool Available { get; private set; }
    public string? SkipReason { get; private set; }

    // Starts at real UTC now so JWT nbf/exp lines up with the real validation clock;
    // tests advance it only by seconds, far inside the 8h token lifetime.
    public FakeTimeProvider Time { get; } = new(DateTimeOffset.UtcNow);
    public FakeOutboxSink Sink { get; } = new();

    public WebApplicationFactory<Program>? Factory { get; private set; }
    public HttpClient? Client { get; private set; }

    public string AdminCs { get; private set; } = "";
    public string AppCs { get; private set; } = "";
    public string ScannerCs { get; private set; } = "";
    public string RelayCs { get; private set; } = "";

    private string _databaseName = "";

    public async Task InitializeAsync()
    {
        var adminEnv = Environment.GetEnvironmentVariable(AdminEnvVar);
        if (string.IsNullOrWhiteSpace(adminEnv))
        {
            SkipReason = $"{AdminEnvVar} is not set; integration tests need a real PostgreSQL.";
            return;
        }

        var builder = new NpgsqlConnectionStringBuilder(adminEnv);
        _databaseName = "resq_test_" + Guid.NewGuid().ToString("N")[..12];

        await using (var admin = new NpgsqlConnection(builder.ConnectionString))
        {
            await admin.OpenAsync();
            await admin.ExecuteAsync($"CREATE DATABASE \"{_databaseName}\"");
        }

        builder.Database = _databaseName;
        AdminCs = builder.ConnectionString;
        AppCs = Role(builder, "resq_app", "resq_app_dev");
        ScannerCs = Role(builder, "resq_scanner", "resq_scanner_dev");
        RelayCs = Role(builder, "resq_relay", "resq_relay_dev");

        // Creates tables, roles and RLS policies inside the fresh database.
        await MigrationRunner.ApplyAsync(AdminCs, CancellationToken.None);

        Factory = new WebApplicationFactory<Program>().WithWebHostBuilder(host =>
            host.UseEnvironment("Development")
                .ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(
                    new Dictionary<string, string?>
                    {
                        ["ConnectionStrings:Admin"] = AdminCs,
                        ["ConnectionStrings:App"] = AppCs,
                        ["ConnectionStrings:Scanner"] = ScannerCs,
                        ["ConnectionStrings:Relay"] = RelayCs,
                        ["ConnectionStrings:Cleaner"] = Role(builder, "resq_cleaner", "resq_cleaner_dev"),
                        ["Workers:Enabled"] = "false",
                        ["Workers:BatchSize"] = "1000",
                        ["Auth:Issuer"] = "resq-test",
                        ["Auth:Audience"] = "resq-test",
                        ["Auth:Key"] = "integration-test-signing-key-0123456789abcdef"
                    }))
                .ConfigureServices(services =>
                {
                    services.AddSingleton<TimeProvider>(Time);
                    services.AddSingleton<IOutboxSink>(Sink);
                }));

        Client = Factory.CreateClient();
        Available = true;
    }

    public async Task DisposeAsync()
    {
        if (Factory is not null)
        {
            await Factory.DisposeAsync();
        }
        if (_databaseName.Length > 0)
        {
            var builder = new NpgsqlConnectionStringBuilder(AdminCs);
            builder.Database = "postgres";
            await using var admin = new NpgsqlConnection(builder.ConnectionString);
            await admin.OpenAsync();
            await admin.ExecuteAsync($"DROP DATABASE IF EXISTS \"{_databaseName}\" WITH (FORCE)");
        }
    }

    private static string Role(NpgsqlConnectionStringBuilder template, string user, string password)
    {
        var copy = new NpgsqlConnectionStringBuilder(template.ConnectionString)
        {
            Username = user,
            Password = password
        };
        return copy.ConnectionString;
    }

    public ExpiryWorker Expiry => Factory!.Services.GetRequiredService<ExpiryWorker>();
    public OutboxRelay Relay => Factory!.Services.GetRequiredService<OutboxRelay>();

    public async Task<HttpClient> ClientForAsync(string kind, Guid tenantId, Guid? driverId = null)
    {
        var response = await Client!.PostAsJsonAsync("/dev/token",
            new { kind, tenantId, driverId });
        response.EnsureSuccessStatusCode();
        var doc = await response.Content.ReadFromJsonAsync<JsonElement>();
        var token = doc.GetProperty("accessToken").GetString()!;

        var client = Factory!.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return client;
    }

    public async Task<int> CountAsync(string sql, object? param = null)
    {
        await using var conn = new NpgsqlConnection(AdminCs);
        return await conn.ExecuteScalarAsync<int>(sql, param);
    }
}

/// <summary>Records published events; can be told to fail on the next publish.</summary>
public sealed class FakeOutboxSink : IOutboxSink
{
    public List<OutboxEvent> Published { get; } = [];
    public bool ThrowOnPublish { get; set; }

    public Task PublishAsync(OutboxEvent evt, CancellationToken ct)
    {
        Published.Add(evt);
        if (ThrowOnPublish)
        {
            throw new InvalidOperationException("simulated publish failure");
        }
        return Task.CompletedTask;
    }
}
