using Dapper;
using RideOffers.Api.Data;
using RideOffers.Api.Services;

namespace RideOffers.Api.Workers;

/// <summary>
/// Finds offers whose deadline has passed and moves each ride to the next driver
/// (or to Unassigned). Discovery uses the cross-tenant scanner role; each ride is then
/// processed in a normal tenant-scoped transaction, so a restart loses nothing —
/// the deadline lives in the rides table, not in memory.
/// </summary>
public sealed class ExpiryWorker : BackgroundService
{
    private readonly ConnectionFactory _db;
    private readonly RideService _rides;
    private readonly TimeProvider _time;
    private readonly ILogger<ExpiryWorker> _log;
    private readonly bool _enabled;
    private readonly TimeSpan _pollInterval;
    private readonly int _batchSize;

    public ExpiryWorker(
        ConnectionFactory db, RideService rides, TimeProvider time,
        IConfiguration configuration, ILogger<ExpiryWorker> log)
    {
        _db = db;
        _rides = rides;
        _time = time;
        _log = log;
        _enabled = configuration.GetValue("Workers:Enabled", true);
        _pollInterval = TimeSpan.FromSeconds(
            configuration.GetValue("Workers:PollIntervalSeconds", 1));
        _batchSize = configuration.GetValue("Workers:BatchSize", 50);
    }

    /// <summary>One sweep. Public so tests can drive it with a fake clock.</summary>
    public async Task RunOnceAsync(DateTimeOffset now, CancellationToken ct)
    {
        await using var connection = await _db.Scanner.OpenConnectionAsync(ct);
        var due = await connection.QueryAsync<DueOffer>(new CommandDefinition(
            """
            SELECT id AS "Id", tenant_id AS "TenantId" FROM rides
            WHERE status = 'Offered' AND offer_deadline <= @now
            ORDER BY offer_deadline
            LIMIT @batch
            """,
            new { now, batch = _batchSize },
            cancellationToken: ct));

        foreach (var offer in due)
        {
            try
            {
                var moved = await _rides.ExpireOfferAsync(offer.TenantId, offer.Id, now, ct);
                if (moved)
                {
                    _log.LogInformation("Expired offer on ride {RideId} (tenant {TenantId})",
                        offer.Id, offer.TenantId);
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // One bad ride must not stop the sweep; it will be retried next poll.
                _log.LogError(ex, "Failed to expire offer on ride {RideId}", offer.Id);
            }
        }
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!_enabled)
        {
            return;
        }

        using var timer = new PeriodicTimer(_pollInterval);
        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            await RunOnceAsync(_time.GetUtcNow(), stoppingToken);
        }
    }

    public sealed class DueOffer
    {
        public Guid Id { get; set; }
        public Guid TenantId { get; set; }
    }
}
