# DESIGN — Ride Offer Service

Short answers to the review questions. Everything below describes what the
code actually does.

## 1. One winner in an accept/expiry race

Two layers, both in `RideService`:

- The ride row is locked first: `SELECT ... FROM rides WHERE id=@id FOR UPDATE`
  inside the tenant transaction, so accept/decline/expire serialize per ride.
- The write is then a conditional update that re-checks everything:

```sql
UPDATE rides SET status=@status, current_index=@index,
    current_driver_id=@driver, offer_deadline=@deadline, version = version + 1
WHERE id=@id AND tenant_id=@tenant AND version=@version
  AND status='Offered' AND current_driver_id=@expectedDriver
  AND offer_deadline > @now            -- expiry uses <= @now instead
```

If 0 rows change, the caller gets `409`. Because `version` bumps on every
transition and the lock is held to commit, two accepts can never both win:
the second sees `status='Accepted'` (or a new `current_driver_id`) and the
machine refuses it. The integration test races 20 accept pairs and 10
accept-vs-expiry pairs.

## 2. Where the deadline lives; restart at second 20

`rides.offer_deadline` (timestamptz, UTC). It is written at create and on
every re-offer. Nothing about the deadline is in memory, so a restart at
second 20 loses nothing: the expiry worker's next sweep reads
`status='Offered' AND offer_deadline <= now` from the table and continues.

## 3. Tenant per request and pooling

`TenantTransaction.OpenAsync` opens a pooled connection, begins a
`READ COMMITTED` transaction, then runs
`set_config('app.tenant_id', @tenant, true)` — the `true` makes it
transaction-local, so when the connection returns to the pool the setting is
gone. RLS policies compare `tenant_id` to
`NULLIF(current_setting('app.tenant_id', true),'')::uuid`; unset or blank
yields NULL and matches no rows. Requests never share a transaction, so
tenants cannot leak into each other through the pool.

## 4. Multi-tenant experience

TODO — fill in your own experience here.

## 5. Where the outbox can still duplicate

Publish-then-mark is not atomic with the broker: if the process dies after
`IOutboxSink.PublishAsync` succeeds but before `UPDATE outbox SET sent_at`,
the event is published again on the next sweep (the integration test proves
this). Consumers must therefore be idempotent and deduplicate on `event_id`
(a stable UUID written with the event). Ordering is by outbox `id`, and only
one relay runs at a time via `pg_try_advisory_lock`.

## 6. Idempotency keys

Kept 24 hours (`KeyLifetime` in `RideService`); the `resq_cleaner` role can
delete expired rows (no hosted cleaner loop yet — noted as unfinished).
Same key + different request hash → `422`, because the hash covers
method + path + body + caller identity. PostgreSQL is used instead of Redis
because the key claim must be atomic with the business write: the
`INSERT ... ON CONFLICT (tenant_id,key) DO NOTHING` inside the same
transaction makes a concurrent repeat wait for the first transaction and
then replay its stored response — Redis could not give that guarantee without
two stores to keep in sync.

## 7. CQRS / MediatR

Not used. There is one write path (`RideService`) and one read path; the
domain rules live in the pure `RideMachine`, which is unit-tested without any
infrastructure. Adding MediatR would add a layer without adding a boundary we
need. All writes for a command — state change, `ride_history` row, `outbox`
event, idempotency record — commit in a single transaction, so readers never
see partial results.

## 8. Why Dapper

The correctness lives in SQL we want to read and explain: `FOR UPDATE`,
conditional `UPDATE ... WHERE version=...`, `set_config`, `ON CONFLICT`,
column-level grants and RLS. Dapper keeps those statements plain and visible.
EF Core would hide the locking and conflict semantics behind change tracking
and make the one-winner guarantee harder to verify in an interview.

## 9. At much larger scale

- Partition `rides`/`outbox` by tenant or ride id; move history to a separate
  store or archive old rows.
- Replace the log sink with a real broker (Kafka/Pub-Sub); keep the outbox as
  the transactional hand-off.
- Shard the expiry scanner by deadline ranges or use `LISTEN/NOTIFY`/a timer
  queue per ride instead of polling.
- Cache GET responses per tenant; add cursor pagination on history.
- Move idempotency to a dedicated store only if PostgreSQL write volume
  becomes the bottleneck — the semantics would need rework (see §6).
