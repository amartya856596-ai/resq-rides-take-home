using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Dapper;
using Npgsql;
using RideOffers.Api.Api;
using RideOffers.Api.Data;
using RideOffers.Api.Domain;

namespace RideOffers.Api.Services;

/// <summary>
/// All ride reads and writes. Every command runs in one tenant-scoped transaction:
/// the idempotency key is claimed first, then the state change, history row,
/// outbox event and stored response are written together, and the whole thing
/// commits or rolls back as a unit.
/// </summary>
public sealed class RideService
{
    private static readonly JsonSerializerOptions JsonOpts = new(JsonSerializerDefaults.Web);

    // How long a stored idempotent response can be replayed.
    private static readonly TimeSpan KeyLifetime = TimeSpan.FromHours(24);

    private readonly ConnectionFactory _db;
    private readonly TimeProvider _time;

    public RideService(ConnectionFactory db, TimeProvider time)
    {
        _db = db;
        _time = time;
    }

    public readonly record struct CommandResult(int StatusCode, string ContentType, string Body)
    {
        public static CommandResult Json(int status, object value)
            => new(status, "application/json", JsonSerializer.Serialize(value, JsonOpts));

        public static CommandResult Problem(int status, string title, string? detail = null)
        {
            var problem = new Dictionary<string, object?>
            {
                ["type"] = "about:blank",
                ["title"] = title,
                ["status"] = status
            };
            if (detail is not null)
            {
                problem["detail"] = detail;
            }
            return new CommandResult(status, "application/problem+json",
                JsonSerializer.Serialize(problem, JsonOpts));
        }
    }

    public async Task<CommandResult> CreateRideAsync(
        Guid tenantId, string bookingRef, IReadOnlyList<Guid> driverIds,
        string idemKey, string requestHash, CancellationToken ct)
    {
        await using var tx = await TenantTransaction.OpenAsync(_db.App, tenantId, ct);
        var now = _time.GetUtcNow();

        if (await ClaimKeyAsync(tx, idemKey, requestHash, ct) is { } early)
        {
            return early;
        }

        var rideId = Guid.NewGuid();
        var transition = RideMachine.Create(driverIds, now);
        if (transition is not Transition.Applied applied)
        {
            throw new InvalidOperationException("Create cannot be refused.");
        }

        var state = applied.State;
        await tx.Connection.ExecuteAsync(new CommandDefinition(
            """
            INSERT INTO rides (id, tenant_id, booking_ref, status, current_index,
                current_driver_id, offer_deadline, version, created_at)
            VALUES (@id, @tenant, @bookingRef, @status, @index, @driver, @deadline, 1, @now)
            """,
            new
            {
                id = rideId,
                tenant = tenantId,
                bookingRef,
                status = state.Status,
                index = state.CurrentIndex,
                driver = state.CurrentDriverId,
                deadline = state.OfferDeadline,
                now
            },
            tx.Transaction,
            cancellationToken: ct));

        foreach (var slot in state.Drivers)
        {
            await tx.Connection.ExecuteAsync(new CommandDefinition(
                """
                INSERT INTO ride_drivers (tenant_id, ride_id, position, driver_id)
                VALUES (@tenant, @ride, @position, @driver)
                """,
                new { tenant = tenantId, ride = rideId, position = slot.Position, driver = slot.DriverId },
                tx.Transaction,
                cancellationToken: ct));
        }

        await InsertHistoryAsync(tx, tenantId, rideId, applied.History, ct);
        await InsertOutboxAsync(tx, tenantId, rideId, applied.Event, ct);

        var response = await BuildResponseAsync(tx, tenantId, rideId, state, ct);
        var result = CommandResult.Json(201, response);
        await StoreResponseAsync(tx, idemKey, 201, result, ct);
        await tx.CommitAsync(ct);
        return result;
    }

    public Task<CommandResult> AcceptAsync(
        Guid tenantId, Guid driverId, Guid rideId,
        string idemKey, string requestHash, CancellationToken ct)
        => RespondAsync(tenantId, driverId, rideId, idemKey, requestHash,
            (state, now) => RideMachine.Accept(state, driverId, now), ct);

    public Task<CommandResult> DeclineAsync(
        Guid tenantId, Guid driverId, Guid rideId,
        string idemKey, string requestHash, CancellationToken ct)
        => RespondAsync(tenantId, driverId, rideId, idemKey, requestHash,
            (state, now) => RideMachine.Decline(state, driverId, now), ct);

    private async Task<CommandResult> RespondAsync(
        Guid tenantId, Guid driverId, Guid rideId,
        string idemKey, string requestHash,
        Func<RideState, DateTimeOffset, Transition> transition,
        CancellationToken ct)
    {
        await using var tx = await TenantTransaction.OpenAsync(_db.App, tenantId, ct);
        var now = _time.GetUtcNow();

        if (await ClaimKeyAsync(tx, idemKey, requestHash, ct) is { } early)
        {
            return early;
        }

        var ride = await LoadRideForUpdateAsync(tx, tenantId, rideId, ct);
        if (ride is null)
        {
            var notFound = CommandResult.Problem(404, "Ride not found",
                "No ride with this id exists in your tenant.");
            await StoreResponseAsync(tx, idemKey, 404, notFound, ct);
            await tx.CommitAsync(ct);
            return notFound;
        }

        var slots = await LoadDriversAsync(tx, tenantId, rideId, ct);
        var state = ToState(ride, slots);
        var result = transition(state, now);

        CommandResult response;
        if (result is Transition.Refused refused)
        {
            response = CommandResult.Problem(409, "Ride offer conflict", RefusalDetail(refused.Reason));
        }
        else if (result is Transition.Applied applied
                 && await TryApplyAsync(tx, tenantId, ride, state, applied, now, ct))
        {
            await InsertHistoryAsync(tx, tenantId, rideId, applied.History, ct);
            await InsertOutboxAsync(tx, tenantId, rideId, applied.Event, ct);
            var updated = await BuildResponseAsync(tx, tenantId, rideId, applied.State, ct);
            response = CommandResult.Json(200, updated);
        }
        else
        {
            // The conditional update lost the race: someone else changed the ride
            // between our lock-free read and the write, or the offer is no longer open.
            response = CommandResult.Problem(409, "Ride offer conflict",
                "The offer is no longer open for this driver.");
        }

        await StoreResponseAsync(tx, idemKey, response.StatusCode, response, ct);
        await tx.CommitAsync(ct);
        return response;
    }

    /// <summary>
    /// Moves one due offer to the next driver (or to Unassigned). Called by the expiry
    /// worker for a single (tenant, ride) pair. Locks the row and re-checks the deadline
    /// so it is safe to run while requests are in flight.
    /// </summary>
    public async Task<bool> ExpireOfferAsync(
        Guid tenantId, Guid rideId, DateTimeOffset now, CancellationToken ct)
    {
        await using var tx = await TenantTransaction.OpenAsync(_db.App, tenantId, ct);

        var ride = await LoadRideForUpdateAsync(tx, tenantId, rideId, ct);
        if (ride is null || ride.Status != RideStatus.Offered)
        {
            return false;
        }

        var slots = await LoadDriversAsync(tx, tenantId, rideId, ct);
        var state = ToState(ride, slots);
        if (RideMachine.Expire(state, now) is not Transition.Applied applied)
        {
            return false;
        }

        // For expiry the guard is "deadline has passed", not "> now".
        var updated = await tx.Connection.ExecuteAsync(new CommandDefinition(
            """
            UPDATE rides SET status = @status, current_index = @index,
                current_driver_id = @driver, offer_deadline = @deadline, version = version + 1
            WHERE id = @id AND tenant_id = @tenant AND version = @version
                AND status = 'Offered' AND offer_deadline <= @now
            """,
            new
            {
                id = rideId,
                tenant = tenantId,
                version = ride.Version,
                status = applied.State.Status,
                index = applied.State.CurrentIndex,
                driver = applied.State.CurrentDriverId,
                deadline = applied.State.OfferDeadline,
                now
            },
            tx.Transaction,
            cancellationToken: ct));

        if (updated == 0)
        {
            return false;
        }

        await InsertHistoryAsync(tx, tenantId, rideId, applied.History, ct);
        await InsertOutboxAsync(tx, tenantId, rideId, applied.Event, ct);
        await tx.CommitAsync(ct);
        return true;
    }

    public async Task<RideResponse?> GetRideAsync(Guid tenantId, Guid rideId, CancellationToken ct)
    {
        await using var tx = await TenantTransaction.OpenAsync(_db.App, tenantId, ct);
        var ride = await LoadRideAsync(tx, tenantId, rideId, ct, forUpdate: false);
        if (ride is null)
        {
            return null;
        }

        var slots = await LoadDriversAsync(tx, tenantId, rideId, ct);
        var state = ToState(ride, slots);
        return await BuildResponseAsync(tx, tenantId, rideId, state, ct);
    }

    // ------------------------------------------------------------------

    private async Task<RideRow?> LoadRideAsync(
        TenantTransaction tx, Guid tenantId, Guid rideId, CancellationToken ct, bool forUpdate)
    {
        var sql = """
            SELECT id AS "Id", tenant_id AS "TenantId", booking_ref AS "BookingRef",
                status AS "Status", current_index AS "CurrentIndex",
                current_driver_id AS "CurrentDriverId", offer_deadline AS "OfferDeadline",
                version AS "Version", created_at AS "CreatedAt"
            FROM rides WHERE id = @id AND tenant_id = @tenant
            """ + (forUpdate ? " FOR UPDATE" : "");

        return await tx.Connection.QuerySingleOrDefaultAsync<RideRow>(new CommandDefinition(
            sql, new { id = rideId, tenant = tenantId }, tx.Transaction, cancellationToken: ct));
    }

    private Task<RideRow?> LoadRideForUpdateAsync(TenantTransaction tx, Guid tenantId, Guid rideId, CancellationToken ct)
        => LoadRideAsync(tx, tenantId, rideId, ct, forUpdate: true);

    private static async Task<IReadOnlyList<DriverSlot>> LoadDriversAsync(
        TenantTransaction tx, Guid tenantId, Guid rideId, CancellationToken ct)
    {
        var rows = await tx.Connection.QueryAsync<DriverRow>(new CommandDefinition(
            """
            SELECT position AS "Position", driver_id AS "DriverId" FROM ride_drivers
            WHERE tenant_id = @tenant AND ride_id = @ride ORDER BY position
            """,
            new { tenant = tenantId, ride = rideId }, tx.Transaction, cancellationToken: ct));
        return rows.Select(r => new DriverSlot(r.Position, r.DriverId)).ToList();
    }

    private static RideState ToState(RideRow ride, IReadOnlyList<DriverSlot> slots)
        => new(ride.Status, ride.CurrentIndex, ride.CurrentDriverId, ride.OfferDeadline, slots);

    /// <summary>
    /// The one-winner guard. Even though the row is locked FOR UPDATE, the UPDATE also
    /// re-checks status, the offered driver and the deadline so a stale decision can
    /// never overwrite a newer one.
    /// </summary>
    private async Task<bool> TryApplyAsync(
        TenantTransaction tx, Guid tenantId, RideRow ride, RideState before,
        Transition.Applied applied, DateTimeOffset now, CancellationToken ct)
    {
        var updated = await tx.Connection.ExecuteAsync(new CommandDefinition(
            """
            UPDATE rides SET status = @status, current_index = @index,
                current_driver_id = @driver, offer_deadline = @deadline, version = version + 1
            WHERE id = @id AND tenant_id = @tenant AND version = @version
                AND status = 'Offered' AND current_driver_id = @expectedDriver
                AND offer_deadline > @now
            """,
            new
            {
                id = ride.Id,
                tenant = tenantId,
                version = ride.Version,
                status = applied.State.Status,
                index = applied.State.CurrentIndex,
                driver = applied.State.CurrentDriverId,
                deadline = applied.State.OfferDeadline,
                expectedDriver = before.CurrentDriverId,
                now
            },
            tx.Transaction,
            cancellationToken: ct));
        return updated == 1;
    }

    private async Task InsertHistoryAsync(
        TenantTransaction tx, Guid tenantId, Guid rideId, HistoryDraft draft, CancellationToken ct)
        => await tx.Connection.ExecuteAsync(new CommandDefinition(
            """
            INSERT INTO ride_history (tenant_id, ride_id, action, status,
                previous_driver_id, new_driver_id, occurred_at)
            VALUES (@tenant, @ride, @action, @status, @previous, @next, @at)
            """,
            new
            {
                tenant = tenantId,
                ride = rideId,
                action = draft.Action,
                status = draft.Status,
                previous = draft.PreviousDriverId,
                next = draft.NewDriverId,
                at = draft.OccurredAt
            },
            tx.Transaction,
            cancellationToken: ct));

    private async Task InsertOutboxAsync(
        TenantTransaction tx, Guid tenantId, Guid rideId, EventDraft draft, CancellationToken ct)
    {
        var payload = JsonSerializer.Serialize(new
        {
            rideId,
            type = draft.Type,
            occurredAt = draft.OccurredAt
        }, JsonOpts);
        await tx.Connection.ExecuteAsync(new CommandDefinition(
            """
            INSERT INTO outbox (event_id, tenant_id, ride_id, type, payload, occurred_at)
            VALUES (@eventId, @tenant, @ride, @type, @payload::jsonb, @at)
            """,
            new
            {
                eventId = Guid.NewGuid(),
                tenant = tenantId,
                ride = rideId,
                type = draft.Type,
                payload,
                at = draft.OccurredAt
            },
            tx.Transaction,
            cancellationToken: ct));
    }

    private async Task<RideResponse> BuildResponseAsync(
        TenantTransaction tx, Guid tenantId, Guid rideId, RideState state, CancellationToken ct)
    {
        var history = await tx.Connection.QueryAsync<HistoryRow>(new CommandDefinition(
            """
            SELECT action AS "Action", status AS "Status",
                previous_driver_id AS "PreviousDriverId",
                new_driver_id AS "NewDriverId", occurred_at AS "OccurredAt"
            FROM ride_history WHERE tenant_id = @tenant AND ride_id = @ride ORDER BY id
            """,
            new { tenant = tenantId, ride = rideId }, tx.Transaction, cancellationToken: ct));

        var ride = await LoadRideAsync(tx, tenantId, rideId, ct, forUpdate: false);

        return new RideResponse(
            rideId,
            ride!.BookingRef,
            state.Status,
            state.CurrentIndex,
            state.CurrentDriverId,
            state.OfferDeadline?.ToUniversalTime(),
            ride.CreatedAt.ToUniversalTime(),
            state.Drivers.Select(d => new DriverResponse(d.Position, d.DriverId)).ToList(),
            history.Select(h => new HistoryResponse(
                h.Action, h.Status, h.PreviousDriverId, h.NewDriverId,
                h.OccurredAt.ToUniversalTime())).ToList());
    }

    // ------------------------- idempotency -------------------------

    /// <summary>
    /// Claims the key inside the command transaction. INSERT ... ON CONFLICT DO NOTHING
    /// makes a parallel repeat wait for the first transaction to finish, then the
    /// SELECT below sees its stored response.
    /// </summary>
    private async Task<CommandResult?> ClaimKeyAsync(
        TenantTransaction tx, string key, string requestHash, CancellationToken ct)
    {
        var now = _time.GetUtcNow();
        var inserted = await tx.Connection.ExecuteAsync(new CommandDefinition(
            """
            INSERT INTO idempotency_keys (tenant_id, key, request_hash, created_at, expires_at)
            VALUES (@tenant, @key, @hash, @now, @expires)
            ON CONFLICT (tenant_id, key) DO NOTHING
            """,
            new
            {
                tenant = tx.TenantId,
                key,
                hash = requestHash,
                now,
                expires = now.Add(KeyLifetime)
            },
            tx.Transaction,
            cancellationToken: ct));

        if (inserted == 1)
        {
            return null;
        }

        var existing = await tx.Connection.QuerySingleAsync<IdempotencyRow>(new CommandDefinition(
            """
            SELECT request_hash AS "RequestHash", status_code AS "StatusCode",
                response_body AS "ResponseBody",
                response_content_type AS "ResponseContentType"
            FROM idempotency_keys WHERE tenant_id = @tenant AND key = @key
            """,
            new { tenant = tx.TenantId, key }, tx.Transaction, cancellationToken: ct));

        if (!string.Equals(existing.RequestHash, requestHash, StringComparison.Ordinal))
        {
            return CommandResult.Problem(422, "Idempotency key conflict",
                "This Idempotency-Key was already used with a different request.");
        }

        return new CommandResult(existing.StatusCode ?? 500,
            existing.ResponseContentType ?? "application/json", existing.ResponseBody ?? "");
    }

    private async Task StoreResponseAsync(
        TenantTransaction tx, string key, int statusCode, CommandResult result, CancellationToken ct)
        => await tx.Connection.ExecuteAsync(new CommandDefinition(
            """
            UPDATE idempotency_keys
            SET status_code = @status, response_body = @body, response_content_type = @contentType
            WHERE tenant_id = @tenant AND key = @key
            """,
            new
            {
                tenant = tx.TenantId,
                key,
                status = statusCode,
                body = result.Body,
                contentType = result.ContentType
            },
            tx.Transaction,
            cancellationToken: ct));

    private static string RefusalDetail(RefusalReason reason) => reason switch
    {
        RefusalReason.NotOfferedToYou => "The ride is not currently offered to you.",
        RefusalReason.OfferExpired => "The offer has already expired.",
        RefusalReason.RideFinal => "The ride is already in a final state.",
        _ => "The request cannot be applied to this ride."
    };

    // ------------------------- rows -------------------------

    public sealed class RideRow
    {
        public Guid Id { get; set; }
        public Guid TenantId { get; set; }
        public string BookingRef { get; set; } = "";
        public string Status { get; set; } = "";
        public int CurrentIndex { get; set; }
        public Guid? CurrentDriverId { get; set; }
        public DateTimeOffset? OfferDeadline { get; set; }
        public int Version { get; set; }
        public DateTimeOffset CreatedAt { get; set; }
    }

    public sealed class DriverRow
    {
        public int Position { get; set; }
        public Guid DriverId { get; set; }
    }

    public sealed class HistoryRow
    {
        public string Action { get; set; } = "";
        public string Status { get; set; } = "";
        public Guid? PreviousDriverId { get; set; }
        public Guid? NewDriverId { get; set; }
        public DateTimeOffset OccurredAt { get; set; }
    }

    public sealed class IdempotencyRow
    {
        public string RequestHash { get; set; } = "";
        public int? StatusCode { get; set; }
        public string? ResponseBody { get; set; }
        public string? ResponseContentType { get; set; }
    }
}
