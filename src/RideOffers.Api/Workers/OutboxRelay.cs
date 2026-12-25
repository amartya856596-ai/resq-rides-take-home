using Dapper;
using Microsoft.Extensions.Logging;
using Npgsql;
using RideOffers.Api.Data;

namespace RideOffers.Api.Workers;

/// <summary>Where a pending outbox event is published. The default writes to the log.</summary>
public interface IOutboxSink
{
    Task PublishAsync(OutboxEvent evt, CancellationToken ct);
}

public sealed record OutboxEvent(long Id, Guid EventId, Guid TenantId, Guid RideId,
    string Type, string Payload, DateTimeOffset OccurredAt);

public sealed class LogOutboxSink(ILogger<LogOutboxSink> log) : IOutboxSink
{
    public Task PublishAsync(OutboxEvent evt, CancellationToken ct)
    {
        log.LogInformation(
            "outbox publish {Type} event={EventId} ride={RideId} tenant={TenantId} payload={Payload}",
            evt.Type, evt.EventId, evt.RideId, evt.TenantId, evt.Payload);
        return Task.CompletedTask;
    }
}

/// <summary>
/// Publishes pending outbox events in id order and marks them sent afterwards.
/// A session-level advisory lock makes sure only one relay runs at a time; if
/// publishing fails the row stays unsent and is retried on the next run.
/// </summary>
public sealed class OutboxRelay : BackgroundService
{
    // Arbitrary constant that identifies "the outbox relay" to pg advisory locks.
    private const long AdvisoryLockKey = 872_411_903;

    private readonly ConnectionFactory _db;
    private readonly IOutboxSink _sink;
    private readonly TimeProvider _time;
    private readonly ILogger<OutboxRelay> _log;
    private readonly bool _enabled;
    private readonly TimeSpan _pollInterval;
    private readonly int _batchSize;

    public OutboxRelay(
        ConnectionFactory db, IOutboxSink sink, TimeProvider time,
        IConfiguration configuration, ILogger<OutboxRelay> log)
    {
        _db = db;
        _sink = sink;
        _time = time;
        _log = log;
        _enabled = configuration.GetValue("Workers:Enabled", true);
        _pollInterval = TimeSpan.FromSeconds(
            configuration.GetValue("Workers:PollIntervalSeconds", 1));
        _batchSize = configuration.GetValue("Workers:BatchSize", 50);
    }

    /// <summary>One sweep. Public so tests can drive it directly.</summary>
    public async Task RunOnceAsync(DateTimeOffset now, CancellationToken ct)
    {
        await using var connection = await _db.Relay.OpenConnectionAsync(ct);

        var locked = await connection.ExecuteScalarAsync<bool>(new CommandDefinition(
            "SELECT pg_try_advisory_lock(@key)", new { key = AdvisoryLockKey },
            cancellationToken: ct));
        if (!locked)
        {
            return; // another relay is running
        }

        try
        {
            var pending = (await connection.QueryAsync<OutboxRow>(new CommandDefinition(
                """
                SELECT id AS "Id", event_id AS "EventId", tenant_id AS "TenantId",
                    ride_id AS "RideId", type AS "Type", payload AS "Payload",
                    occurred_at AS "OccurredAt"
                FROM outbox WHERE sent_at IS NULL ORDER BY id LIMIT @batch
                """,
                new { batch = _batchSize }, cancellationToken: ct))).ToList();

            foreach (var row in pending)
            {
                var evt = new OutboxEvent(row.Id, row.EventId, row.TenantId, row.RideId,
                    row.Type, row.Payload, row.OccurredAt);

                // Publish first; only mark sent after the publish succeeded.
                // If we crash in between, the event is sent again — consumers must
                // deduplicate on event_id.
                await _sink.PublishAsync(evt, ct);

                await connection.ExecuteAsync(new CommandDefinition(
                    "UPDATE outbox SET sent_at = @now WHERE id = @id",
                    new { now, id = row.Id }, cancellationToken: ct));
            }
        }
        finally
        {
            await connection.ExecuteAsync(new CommandDefinition(
                "SELECT pg_advisory_unlock(@key)", new { key = AdvisoryLockKey },
                cancellationToken: ct));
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
            try
            {
                await RunOnceAsync(_time.GetUtcNow(), stoppingToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _log.LogError(ex, "Outbox relay sweep failed; will retry");
            }
        }
    }

    public sealed class OutboxRow
    {
        public long Id { get; set; }
        public Guid EventId { get; set; }
        public Guid TenantId { get; set; }
        public Guid RideId { get; set; }
        public string Type { get; set; } = "";
        public string Payload { get; set; } = "";
        public DateTimeOffset OccurredAt { get; set; }
    }
}
