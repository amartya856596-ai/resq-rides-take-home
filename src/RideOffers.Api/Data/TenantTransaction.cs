using Dapper;
using Npgsql;

namespace RideOffers.Api.Data;

/// <summary>
/// One request's database work. set_config(..., true) is transaction-local, so the tenant
/// cannot leak into the next checkout of this pooled connection.
/// </summary>
public sealed class TenantTransaction : IAsyncDisposable
{
    private readonly NpgsqlConnection _connection;

    private TenantTransaction(
        NpgsqlConnection connection, NpgsqlTransaction transaction, Guid tenantId)
    {
        _connection = connection;
        Transaction = transaction;
        TenantId = tenantId;
    }

    public Guid TenantId { get; }

    public NpgsqlConnection Connection => _connection;

    public NpgsqlTransaction Transaction { get; }

    public static async Task<TenantTransaction> OpenAsync(
        NpgsqlDataSource dataSource,
        Guid tenantId,
        CancellationToken cancellationToken)
    {
        var connection = await dataSource.OpenConnectionAsync(cancellationToken);
        var transaction = await connection.BeginTransactionAsync(
            System.Data.IsolationLevel.ReadCommitted,
            cancellationToken);
        try
        {
            await connection.ExecuteAsync(new CommandDefinition(
                "SELECT set_config('app.tenant_id', @tenantId, true)",
                new { tenantId = tenantId.ToString() },
                transaction,
                cancellationToken: cancellationToken));
            return new TenantTransaction(connection, transaction, tenantId);
        }
        catch
        {
            await transaction.DisposeAsync();
            await connection.DisposeAsync();
            throw;
        }
    }

    public Task CommitAsync(CancellationToken cancellationToken)
        => Transaction.CommitAsync(cancellationToken);

    public async ValueTask DisposeAsync()
    {
        await Transaction.DisposeAsync();
        await _connection.DisposeAsync();
    }
}
