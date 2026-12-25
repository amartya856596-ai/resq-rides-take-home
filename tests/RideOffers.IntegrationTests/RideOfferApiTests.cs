using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Dapper;
using Npgsql;
using RideOffers.Api.Domain;
using RideOffers.Api.Workers;

namespace RideOffers.IntegrationTests;

/// <summary>
/// End-to-end tests against a real PostgreSQL database (see ApiFixture). Background
/// workers are disabled in the test host; tests call their run-once methods directly.
/// </summary>
public class RideOfferApiTests(ApiFixture fixture) : IClassFixture<ApiFixture>
{
    private static readonly Guid TenantA = Guid.Parse("10000000-0000-0000-0000-00000000000a");
    private static readonly Guid TenantB = Guid.Parse("20000000-0000-0000-0000-00000000000b");
    private static readonly Guid Driver1 = Guid.Parse("aaaaaaaa-0000-0000-0000-000000000001");
    private static readonly Guid Driver2 = Guid.Parse("aaaaaaaa-0000-0000-0000-000000000002");
    private static readonly Guid Driver3 = Guid.Parse("aaaaaaaa-0000-0000-0000-000000000003");

    // 1. Idempotent retry -------------------------------------------------

    [Fact]
    public async Task Retry_with_same_key_returns_saved_response_and_changes_nothing()
    {
        if (!await HasDatabase()) return;
        var (op, d1) = await ClientsAsync(TenantA, Driver1);

        var created = await CreateRideAsync(op, "BK-R1", [Driver1, Driver2], "k-create-1");
        Assert.Equal(HttpStatusCode.Created, created.Status);
        var rideId = created.Body.GetProperty("id").GetGuid();

        // Same key, same request -> identical response, no second ride.
        var replay = await CreateRideAsync(op, "BK-R1", [Driver1, Driver2], "k-create-1");
        Assert.Equal(HttpStatusCode.Created, replay.Status);
        Assert.Equal(rideId, replay.Body.GetProperty("id").GetGuid());
        Assert.Equal(1, await fixture.CountAsync(
            "SELECT count(*) FROM rides WHERE booking_ref = 'BK-R1'"));
        Assert.Equal(1, await fixture.CountAsync(
            "SELECT count(*) FROM ride_history WHERE ride_id = @id", new { id = rideId }));
        Assert.Equal(1, await fixture.CountAsync(
            "SELECT count(*) FROM outbox WHERE ride_id = @id", new { id = rideId }));

        // Same key, different request -> 422.
        var conflict = await CreateRideAsync(op, "BK-OTHER", [Driver1], "k-create-1");
        Assert.Equal((HttpStatusCode)422, conflict.Status);

        // Accept once, then replay the same key.
        var accept = await PostOfferAsync(d1, rideId, "accept", "k-accept-1");
        Assert.Equal(HttpStatusCode.OK, accept.Status);
        Assert.Equal("Accepted", accept.Body.GetProperty("status").GetString());

        var acceptReplay = await PostOfferAsync(d1, rideId, "accept", "k-accept-1");
        Assert.Equal(HttpStatusCode.OK, acceptReplay.Status);
        Assert.Equal(accept.Body.GetRawText(), acceptReplay.Body.GetRawText());

        Assert.Equal(2, await fixture.CountAsync(
            "SELECT count(*) FROM ride_history WHERE ride_id = @id", new { id = rideId }));
        Assert.Equal(2, await fixture.CountAsync(
            "SELECT count(*) FROM outbox WHERE ride_id = @id", new { id = rideId }));

        // Same key with a different body -> 422.
        var acceptConflict = await PostOfferAsync(d1, rideId, "accept", "k-accept-1",
            body: """{"note":"different"}""");
        Assert.Equal((HttpStatusCode)422, acceptConflict.Status);

        // A different key after the ride is final -> 409, still stored.
        var late = await PostOfferAsync(d1, rideId, "accept", "k-accept-2");
        Assert.Equal(HttpStatusCode.Conflict, late.Status);
    }

    // 2. One winner --------------------------------------------------------

    [Fact]
    public async Task Two_parallel_accepts_produce_exactly_one_winner()
    {
        if (!await HasDatabase()) return;
        var (op, d1) = await ClientsAsync(TenantA, Driver1);

        for (var i = 0; i < 20; i++)
        {
            var created = await CreateRideAsync(op, $"BK-RACE-{i}", [Driver1, Driver2],
                $"k-race-create-{i}");
            var rideId = created.Body.GetProperty("id").GetGuid();

            var first = PostOfferAsync(d1, rideId, "accept", $"k-race-a-{i}");
            var second = PostOfferAsync(d1, rideId, "accept", $"k-race-b-{i}");
            var results = await Task.WhenAll(first, second);

            var statuses = results.Select(r => r.Status).OrderBy(s => s).ToList();
            Assert.Equal([HttpStatusCode.OK, HttpStatusCode.Conflict], statuses);
            Assert.Equal("Accepted", (await GetRideAsync(op, rideId)).GetProperty("status").GetString());
        }
    }

    [Fact]
    public async Task Accept_racing_expiry_produces_exactly_one_winner()
    {
        if (!await HasDatabase()) return;
        var (op, d1) = await ClientsAsync(TenantA, Driver1);

        for (var i = 0; i < 10; i++)
        {
            var created = await CreateRideAsync(op, $"BK-RACEEXP-{i}", [Driver1, Driver2],
                $"k-raceexp-create-{i}");
            var rideId = created.Body.GetProperty("id").GetGuid();

            // The API still sees the offer as open (fake clock before the deadline),
            // while the worker is asked to expire anything due at deadline + 1s.
            var accept = PostOfferAsync(d1, rideId, "accept", $"k-raceexp-accept-{i}");
            var expire = fixture.Expiry.RunOnceAsync(
                fixture.Time.GetUtcNow().AddSeconds(31), CancellationToken.None);
            await Task.WhenAll(accept, expire);
            var acceptResult = await accept;

            var ride = await GetRideAsync(op, rideId);
            var status = ride.GetProperty("status").GetString();
            if (acceptResult.Status == HttpStatusCode.OK)
            {
                // Accept won: the ride is final and the worker found nothing to do.
                Assert.Equal("Accepted", status);
            }
            else
            {
                // Expiry won: the offer moved on and the accept was refused.
                Assert.Equal(HttpStatusCode.Conflict, acceptResult.Status);
                Assert.Equal("Offered", status);
                Assert.Equal(Driver2, ride.GetProperty("currentDriverId").GetGuid());
            }
        }
    }

    // 3. Expiry -------------------------------------------------------------

    [Fact]
    public async Task Expired_offer_moves_to_next_driver_and_late_accept_is_refused()
    {
        if (!await HasDatabase()) return;
        var (op, d1) = await ClientsAsync(TenantA, Driver1);
        var (_, d2) = await ClientsAsync(TenantA, Driver2);

        var created = await CreateRideAsync(op, "BK-EXP", [Driver1, Driver2, Driver3],
            "k-exp-create");
        var rideId = created.Body.GetProperty("id").GetGuid();

        fixture.Time.Advance(TimeSpan.FromSeconds(31));
        await fixture.Expiry.RunOnceAsync(fixture.Time.GetUtcNow(), CancellationToken.None);

        var ride = await GetRideAsync(op, rideId);
        Assert.Equal("Offered", ride.GetProperty("status").GetString());
        Assert.Equal(Driver2, ride.GetProperty("currentDriverId").GetGuid());
        Assert.Equal(1, ride.GetProperty("currentIndex").GetInt32());

        // Driver 1's offer is gone for good.
        var late = await PostOfferAsync(d1, rideId, "accept", "k-exp-late");
        Assert.Equal(HttpStatusCode.Conflict, late.Status);

        // Driver 2 can still accept inside the new window.
        var accept = await PostOfferAsync(d2, rideId, "accept", "k-exp-accept");
        Assert.Equal(HttpStatusCode.OK, accept.Status);
        Assert.Equal("Accepted", accept.Body.GetProperty("status").GetString());
    }

    // 4. Tenancy ------------------------------------------------------------

    [Fact]
    public async Task Other_tenants_ride_is_invisible_and_the_app_role_sees_nothing_without_a_tenant()
    {
        if (!await HasDatabase()) return;
        var (opA, d1A) = await ClientsAsync(TenantA, Driver1);
        var (opB, _) = await ClientsAsync(TenantB, Driver1);

        var created = await CreateRideAsync(opA, "BK-TENANT", [Driver1], "k-tenant-create");
        Assert.Equal(HttpStatusCode.Created, created.Status);
        var rideId = created.Body.GetProperty("id").GetGuid();

        // Tenant B cannot read it.
        var readB = await opB.GetAsync($"/v1/rides/{rideId}");
        Assert.Equal(HttpStatusCode.NotFound, readB.StatusCode);

        // Tenant B cannot act on it either (also 404, never 403).
        var acceptB = await PostOfferAsync(await DriverClientAsync(TenantB, Driver1),
            rideId, "accept", "k-tenant-accept");
        Assert.Equal(HttpStatusCode.NotFound, acceptB.Status);

        // A direct query on the API's own connection with no tenant set returns
        // none of tenant A's rows (RLS: NULL tenant matches nothing).
        await using var conn = new NpgsqlConnection(fixture.AppCs);
        var visible = await conn.ExecuteScalarAsync<int>("SELECT count(*) FROM rides");
        Assert.Equal(0, visible);

        // Sanity: the admin connection does see the row.
        Assert.Equal(1, await fixture.CountAsync("SELECT count(*) FROM rides WHERE id = @id",
            new { id = rideId }));
    }

    // 5. Outbox -------------------------------------------------------------

    [Fact]
    public async Task Failed_command_writes_no_event_and_relay_retries_until_sent()
    {
        if (!await HasDatabase()) return;
        var (op, _) = await ClientsAsync(TenantA, Driver1);

        var created = await CreateRideAsync(op, "BK-OUTBOX", [Driver1, Driver2], "k-outbox-1");
        var rideId = created.Body.GetProperty("id").GetGuid();

        var before = await fixture.CountAsync("SELECT count(*) FROM outbox WHERE sent_at IS NULL");

        // A command that fails mid-transaction (duplicate booking ref violates the
        // unique constraint) must not leave an outbox event behind.
        var dup = await CreateRideAsync(op, "BK-OUTBOX", [Driver1], "k-outbox-2");
        Assert.Equal(HttpStatusCode.Conflict, dup.Status);
        Assert.Equal(before, await fixture.CountAsync("SELECT count(*) FROM outbox WHERE sent_at IS NULL"));

        // Relay with a failing sink stops at the first pending event and marks
        // nothing sent — our ride's event is still waiting.
        fixture.Sink.ThrowOnPublish = true;
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            fixture.Relay.RunOnceAsync(fixture.Time.GetUtcNow(), CancellationToken.None));
        Assert.Equal(before, await fixture.CountAsync("SELECT count(*) FROM outbox WHERE sent_at IS NULL"));
        Assert.Equal(1, await fixture.CountAsync(
            "SELECT count(*) FROM outbox WHERE ride_id = @id AND sent_at IS NULL",
            new { id = rideId }));

        // Next run publishes in order (our event may be delivered twice overall:
        // once before the crash, once now) and then marks it sent.
        fixture.Sink.ThrowOnPublish = false;
        await fixture.Relay.RunOnceAsync(fixture.Time.GetUtcNow(), CancellationToken.None);
        Assert.Equal(0, await fixture.CountAsync(
            "SELECT count(*) FROM outbox WHERE ride_id = @id AND sent_at IS NULL",
            new { id = rideId }));

        var publishedForRide = fixture.Sink.Published.Count(e => e.RideId == rideId);
        Assert.True(publishedForRide >= 1);
        await fixture.Relay.RunOnceAsync(fixture.Time.GetUtcNow(), CancellationToken.None);
        Assert.Equal(publishedForRide, fixture.Sink.Published.Count(e => e.RideId == rideId));
    }

    // API surface ------------------------------------------------------------

    [Fact]
    public async Task Api_surface_validation_and_auth_rules()
    {
        if (!await HasDatabase()) return;
        var (op, d1) = await ClientsAsync(TenantA, Driver1);
        var (_, d2) = await ClientsAsync(TenantA, Driver2);

        // Missing Idempotency-Key -> 400.
        var noKey = await CreateRideAsync(op, "BK-NOKEY", [Driver1], idemKey: null);
        Assert.Equal(HttpStatusCode.BadRequest, noKey.Status);

        // Bad body -> 400.
        var bad = await SendRawAsync(op, HttpMethod.Post, "/v1/rides", "not-json", "k-bad");
        Assert.Equal(HttpStatusCode.BadRequest, bad.Status);

        // Driver token cannot create -> 403.
        var driverCreate = await CreateRideAsync(d1, "BK-DRV", [Driver1], "k-drv-create");
        Assert.Equal(HttpStatusCode.Forbidden, driverCreate.Status);

        // Operator token cannot accept -> 403.
        var created = await CreateRideAsync(op, "BK-AUTH", [Driver1, Driver2], "k-auth-create");
        var rideId = created.Body.GetProperty("id").GetGuid();
        var opAccept = await PostOfferAsync(op, rideId, "accept", "k-auth-accept");
        Assert.Equal(HttpStatusCode.Forbidden, opAccept.Status);

        // Wrong driver -> 409.
        var wrongDriver = await PostOfferAsync(d2, rideId, "accept", "k-auth-wrong");
        Assert.Equal(HttpStatusCode.Conflict, wrongDriver.Status);

        // Bad token -> 401.
        using var anon = new HttpRequestMessage(HttpMethod.Get, $"/v1/rides/{rideId}");
        anon.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", "garbage");
        var unauth = await fixture.Client!.SendAsync(anon);
        Assert.Equal(HttpStatusCode.Unauthorized, unauth.StatusCode);

        // Missing ride -> 404.
        var missing = await op.GetAsync($"/v1/rides/{Guid.NewGuid()}");
        Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);
    }

    // helpers ---------------------------------------------------------------

    // xUnit 2 cannot skip at runtime; without a database the tests return early
    // and pass trivially. Set RESQ_TEST_ADMIN_CONNECTION to run them for real.
    private Task<bool> HasDatabase() => Task.FromResult(fixture.Available);

    private async Task<(HttpClient Op, HttpClient D1)> ClientsAsync(Guid tenant, Guid driver1)
        => (await fixture.ClientForAsync("operator", tenant),
            await fixture.ClientForAsync("driver", tenant, driver1));

    private Task<HttpClient> DriverClientAsync(Guid tenant, Guid driver)
        => fixture.ClientForAsync("driver", tenant, driver);

    private async Task<(HttpStatusCode Status, JsonElement Body)> CreateRideAsync(
        HttpClient client, string bookingRef, Guid[] driverIds, string? idemKey)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "/v1/rides")
        {
            Content = JsonContent.Create(new { bookingRef, driverIds })
        };
        if (idemKey is not null)
        {
            request.Headers.Add("Idempotency-Key", idemKey);
        }
        var response = await client.SendAsync(request);
        return (response.StatusCode, await ReadJson(response));
    }

    private async Task<(HttpStatusCode Status, JsonElement Body)> PostOfferAsync(
        HttpClient client, Guid rideId, string action, string idemKey, string? body = null)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, $"/v1/rides/{rideId}/{action}");
        request.Headers.Add("Idempotency-Key", idemKey);
        if (body is not null)
        {
            request.Content = new StringContent(body, System.Text.Encoding.UTF8, "application/json");
        }
        var response = await client.SendAsync(request);
        return (response.StatusCode, await ReadJson(response));
    }

    private async Task<(HttpStatusCode Status, JsonElement Body)> SendRawAsync(
        HttpClient client, HttpMethod method, string url, string raw, string idemKey)
    {
        using var request = new HttpRequestMessage(method, url)
        {
            Content = new StringContent(raw, System.Text.Encoding.UTF8, "application/json")
        };
        request.Headers.Add("Idempotency-Key", idemKey);
        var response = await client.SendAsync(request);
        return (response.StatusCode, await ReadJson(response));
    }

    private static async Task<JsonElement> ReadJson(HttpResponseMessage response)
    {
        var text = await response.Content.ReadAsStringAsync();
        if (string.IsNullOrWhiteSpace(text))
        {
            throw new InvalidOperationException(
                $"Empty response body, status {(int)response.StatusCode}");
        }
        try
        {
            return JsonDocument.Parse(text).RootElement.Clone();
        }
        catch (JsonException)
        {
            throw new InvalidOperationException(
                $"Non-JSON response {(int)response.StatusCode}: {text[..Math.Min(300, text.Length)]}");
        }
    }

    private async Task<JsonElement> GetRideAsync(HttpClient client, Guid rideId)
    {
        var response = await client.GetAsync($"/v1/rides/{rideId}");
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadFromJsonAsync<JsonElement>();
    }
}
