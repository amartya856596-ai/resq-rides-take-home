using Npgsql;

namespace RideOffers.Api.Data;

public sealed class ConnectionFactory : IAsyncDisposable
{
    public NpgsqlDataSource App { get; }
    public NpgsqlDataSource Scanner { get; }
    public NpgsqlDataSource Relay { get; }
    public NpgsqlDataSource Cleaner { get; }

    public ConnectionFactory(IConfiguration configuration)
    {
        App = Open(configuration, "App");
        Scanner = Open(configuration, "Scanner");
        Relay = Open(configuration, "Relay");
        Cleaner = Open(configuration, "Cleaner");
    }

    public async ValueTask DisposeAsync()
    {
        await App.DisposeAsync();
        await Scanner.DisposeAsync();
        await Relay.DisposeAsync();
        await Cleaner.DisposeAsync();
    }

    private static NpgsqlDataSource Open(IConfiguration configuration, string name)
    {
        var connectionString = configuration.GetConnectionString(name);
        if (string.IsNullOrWhiteSpace(connectionString))
        {
            throw new InvalidOperationException(
                $"ConnectionStrings:{name} is required. The API does not connect as the database superuser.");
        }

        return NpgsqlDataSource.Create(connectionString);
    }
}
