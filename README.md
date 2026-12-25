# ResQ Rides — Ride Offer Service

Backend take-home: a fleet operator creates a ride that is offered to ranked
drivers one at a time. Each driver has 30 seconds to accept. A ride is never
accepted twice and no domain event is lost.

Stack: C# / .NET 10, ASP.NET Core minimal APIs, PostgreSQL 16+, Dapper with
plain SQL migrations, xUnit. No MediatR, no RabbitMQ/Redis, no UI.

> The actively developed service lives in `src/RideOffers.Api`. The
> `src/ResQ112Rider.*` projects are an older EF Core scaffold and are not part
> of this service.

## What it does

- `POST /v1/rides { bookingRef, driverIds[1..5] }` — operator only. Creates a
  ride offered to driver 1 with a 30 second deadline. `201` + ride.
- `GET /v1/rides/{id}` — any authenticated caller in the tenant. Returns state,
  current driver, deadline, drivers and history. `404` for missing or another
  tenant's ride.
- `POST /v1/rides/{id}/accept` — the currently offered driver only, before the
  deadline. `200` + ride, or `409`.
- `POST /v1/rides/{id}/decline` — same rules; moves to the next driver or to
  `Unassigned`.

States: `Offered → Accepted` (final) or `Offered → next driver / Unassigned`
(final). `Accepted`/`Unassigned` refuse everything.

## Run it

Requires Docker (for PostgreSQL) or any PostgreSQL 16+ you provide yourself.

```bash
# one-shot local setup: creates resq_rides + all tables, roles and RLS policies
psql -U postgres -d postgres -f database/setup.sql
# (or .\scripts\setup-db.ps1 to only create the empty database)

docker compose up -d postgres     # postgres on localhost:5433
cd src/RideOffers.Api
dotnet run                        # http://localhost:5xxx, Swagger in Development
```

`docker compose up` also builds and starts the API container (port 8080).
The API applies SQL migrations at startup using `ConnectionStrings:Admin`
(a privileged login used **only** for migrations — request traffic never uses
it).

### Configuration

All settings come from configuration (`appsettings.json` + env vars):

| Key | Purpose |
|---|---|
| `ConnectionStrings:Admin` | migration runner (privileged) |
| `ConnectionStrings:App` | request traffic (`resq_app`, RLS-enforced) |
| `ConnectionStrings:Scanner` | expiry worker discovery (`resq_scanner`) |
| `ConnectionStrings:Relay` | outbox relay (`resq_relay`) |
| `ConnectionStrings:Cleaner` | idempotency-key cleanup (`resq_cleaner`) |
| `Auth:Key` / `Issuer` / `Audience` | symmetric JWT settings |
| `Workers:Enabled`, `Workers:PollIntervalSeconds`, `Workers:BatchSize` | background loops |

The dev passwords in `appsettings.json` and migration `002` are local
development defaults only.

## Get a test token

In `Development` only, `POST /dev/token` mints JWTs (see Swagger):

```bash
curl -X POST localhost:5000/dev/token -H 'content-type: application/json' \
  -d '{"kind":"operator","tenantId":"11111111-1111-1111-1111-111111111111"}'
curl -X POST localhost:5000/dev/token -H 'content-type: application/json' \
  -d '{"kind":"driver","tenantId":"11111111-1111-1111-1111-111111111111","driverId":"<guid>"}'
```

Use the token as `Authorization: Bearer <token>`. `tenant_id` and `driver_id`
are read only from claims. Driver tokens on `POST /v1/rides` and operator
tokens on accept/decline get `403`.

## Idempotency

`POST /v1/rides`, `/accept` and `/decline` require an `Idempotency-Key`
header (missing → `400`). The key is unique per tenant; the stored request
hash covers method + path + body + caller. Same key + same request replays the
stored response (even `404`/`409`, never `5xx`) without re-doing the work;
same key + different request → `422`. Keys live for 24h and are deleted by
the `resq_cleaner` role afterwards.

## Tenancy

Every tenant table has `tenant_id` and `ENABLE` + `FORCE ROW LEVEL SECURITY`
with `USING`/`WITH CHECK` policies. Each request runs in a transaction that
first calls `set_config('app.tenant_id', <tenant>, true)` — transaction-local,
so it cannot leak through the connection pool. No tenant set → no rows.
The API connects as `resq_app` (not owner, not superuser, no `BYPASSRLS`).
Migrations run as the admin login. The expiry worker discovers due offers
through `resq_scanner` (sees only id/tenant/status/deadline across tenants)
and then processes each ride as `resq_app` with that tenant set. The relay
uses `resq_relay`, which can only read `outbox` and stamp `sent_at`.

## Tests

```bash
# unit tests (no database needed)
dotnet test tests/RideOffers.UnitTests

# everything, including integration tests against real PostgreSQL
$env:RESQ_TEST_ADMIN_CONNECTION = "Host=localhost;Port=5433;Database=postgres;Username=postgres;Password=postgres"
dotnet test
```

Integration tests create a fresh database per run, run the real migrations,
host the API in-process with a `FakeTimeProvider` and the background workers
disabled (their run-once methods are called directly). Without
`RESQ_TEST_ADMIN_CONNECTION` they return early and pass trivially.

## Assumptions

- JWTs are a stand-in for a real IdP; only the Development token endpoint can
  mint them.
- The outbox "publish" target is the application log (`IOutboxSink`); swap in
  a real broker by replacing that one implementation.
- `bookingRef` uniqueness is per tenant (DB constraint); a duplicate returns
  `409`. That response is not stored under the idempotency key (the failing
  transaction rolls back), so a retry simply fails the same way again.
- Offer deadline is 30s, hard-coded in `RideMachine.OfferLifetime`.

## Not finished / would add later

- Pagination on history; ride listing endpoint.
- Driver-side read model (a driver seeing "their" offers).
- Relay consumer acknowledgements / retries with backoff beyond next poll.
- Cleaner worker that actually runs the `resq_cleaner` delete loop
  (role and grants exist; no hosted service calls it yet).
- Rate limiting, request logging middleware, health checks.
- Contract tests for the outbox payload schema.

## AI tools used

This codebase was generated with Devin (Cognition's AI software engineer),
including the state machine, API, workers, migrations review, tests and these
docs. The `ResQ112Rider.*` EF Core scaffold predates it. Everything here is
intended to be read, explained and changed by hand — it is deliberately small
and boring on purpose.
