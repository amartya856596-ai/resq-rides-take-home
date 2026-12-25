-- ============================================================================
-- ResQ Rides — complete local database setup
-- ============================================================================
-- Run this with psql as the postgres superuser, from the repo root:
--
--   psql -U postgres -d postgres -f database/setup.sql
--
-- (In pgAdmin: create the database "resq_rides" first, then run everything
-- below the \c line inside it.)
--
-- What it does:
--   1. creates the resq_rides database if missing and connects to it
--   2. creates schema_migrations, rides, ride_drivers, ride_history,
--      outbox, idempotency_keys  (src/RideOffers.Api/Data/Migrations/001)
--   3. creates the least-privilege roles resq_app / resq_scanner / resq_relay /
--      resq_cleaner, grants and ENABLE+FORCE ROW LEVEL SECURITY policies (002)
--   4. adds idempotency_keys.response_content_type (003)
--
-- Safe to re-run: every statement is idempotent. The API's own migration
-- runner will simply re-apply the same scripts as no-ops at startup.
-- ============================================================================

-- 1. database (skipped silently if it already exists)
SELECT 'CREATE DATABASE resq_rides'
WHERE NOT EXISTS (SELECT FROM pg_database WHERE datname = 'resq_rides')\gexec

\c resq_rides

CREATE TABLE IF NOT EXISTS schema_migrations (
    id text PRIMARY KEY,
    applied_at timestamptz NOT NULL
);

CREATE TABLE IF NOT EXISTS rides (
    id uuid PRIMARY KEY,
    tenant_id uuid NOT NULL,
    booking_ref text NOT NULL,
    status text NOT NULL,
    current_index integer NOT NULL,
    current_driver_id uuid NULL,
    offer_deadline timestamptz NULL,
    version integer NOT NULL,
    created_at timestamptz NOT NULL,
    CONSTRAINT rides_status_check CHECK (status IN ('Offered', 'Accepted', 'Unassigned')),
    CONSTRAINT rides_index_check CHECK (current_index >= 0 AND current_index <= 5),
    CONSTRAINT rides_version_check CHECK (version >= 1),
    CONSTRAINT rides_offer_shape_check CHECK (
        (status = 'Offered' AND current_driver_id IS NOT NULL AND offer_deadline IS NOT NULL)
        OR
        (status <> 'Offered' AND current_driver_id IS NULL AND offer_deadline IS NULL)
    ),
    CONSTRAINT rides_tenant_id_key UNIQUE (tenant_id, id),
    CONSTRAINT rides_tenant_booking_ref_key UNIQUE (tenant_id, booking_ref)
);

CREATE INDEX IF NOT EXISTS rides_offered_deadline_idx
    ON rides (offer_deadline)
    WHERE status = 'Offered';

CREATE TABLE IF NOT EXISTS ride_drivers (
    tenant_id uuid NOT NULL,
    ride_id uuid NOT NULL,
    position integer NOT NULL,
    driver_id uuid NOT NULL,
    CONSTRAINT ride_drivers_pkey PRIMARY KEY (ride_id, position),
    CONSTRAINT ride_drivers_position_check CHECK (position >= 0 AND position <= 4),
    CONSTRAINT ride_drivers_ride_driver_key UNIQUE (ride_id, driver_id),
    CONSTRAINT ride_drivers_ride_fkey
        FOREIGN KEY (tenant_id, ride_id) REFERENCES rides (tenant_id, id)
);

CREATE TABLE IF NOT EXISTS ride_history (
    id bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
    tenant_id uuid NOT NULL,
    ride_id uuid NOT NULL,
    action text NOT NULL,
    status text NOT NULL,
    previous_driver_id uuid NULL,
    new_driver_id uuid NULL,
    occurred_at timestamptz NOT NULL,
    CONSTRAINT ride_history_action_check CHECK (action IN ('Created', 'Accepted', 'Declined', 'Expired')),
    CONSTRAINT ride_history_status_check CHECK (status IN ('Offered', 'Accepted', 'Unassigned')),
    CONSTRAINT ride_history_ride_fkey
        FOREIGN KEY (tenant_id, ride_id) REFERENCES rides (tenant_id, id)
);

CREATE TABLE IF NOT EXISTS outbox (
    id bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
    event_id uuid NOT NULL,
    tenant_id uuid NOT NULL,
    ride_id uuid NOT NULL,
    type text NOT NULL,
    payload jsonb NOT NULL,
    occurred_at timestamptz NOT NULL,
    sent_at timestamptz NULL,
    CONSTRAINT outbox_event_id_key UNIQUE (event_id),
    CONSTRAINT outbox_type_check CHECK (type IN ('ride.offered', 'ride.accepted', 'ride.unassigned')),
    CONSTRAINT outbox_ride_fkey
        FOREIGN KEY (tenant_id, ride_id) REFERENCES rides (tenant_id, id)
);

CREATE INDEX IF NOT EXISTS outbox_unsent_idx
    ON outbox (id)
    WHERE sent_at IS NULL;

CREATE TABLE IF NOT EXISTS idempotency_keys (
    tenant_id uuid NOT NULL,
    key text NOT NULL,
    request_hash text NOT NULL,
    status_code integer NULL,
    response_body text NULL,
    created_at timestamptz NOT NULL,
    expires_at timestamptz NOT NULL,
    CONSTRAINT idempotency_keys_pkey PRIMARY KEY (tenant_id, key),
    CONSTRAINT idempotency_keys_key_length_check CHECK (char_length(key) BETWEEN 1 AND 200)
);

-- ============================================================================
-- 002_roles_rls.sql
-- ============================================================================

-- Local development passwords only. Request code must not connect as a superuser:
-- superusers bypass row-level security even when FORCE ROW LEVEL SECURITY is set.
DO $$
BEGIN
    IF NOT EXISTS (SELECT 1 FROM pg_roles WHERE rolname = 'resq_app') THEN
        CREATE ROLE resq_app LOGIN PASSWORD 'resq_app_dev' NOSUPERUSER NOBYPASSRLS NOCREATEDB NOCREATEROLE;
    END IF;
    IF NOT EXISTS (SELECT 1 FROM pg_roles WHERE rolname = 'resq_scanner') THEN
        CREATE ROLE resq_scanner LOGIN PASSWORD 'resq_scanner_dev' NOSUPERUSER NOBYPASSRLS NOCREATEDB NOCREATEROLE;
    END IF;
    IF NOT EXISTS (SELECT 1 FROM pg_roles WHERE rolname = 'resq_relay') THEN
        CREATE ROLE resq_relay LOGIN PASSWORD 'resq_relay_dev' NOSUPERUSER NOBYPASSRLS NOCREATEDB NOCREATEROLE;
    END IF;
    IF NOT EXISTS (SELECT 1 FROM pg_roles WHERE rolname = 'resq_cleaner') THEN
        CREATE ROLE resq_cleaner LOGIN PASSWORD 'resq_cleaner_dev' NOSUPERUSER NOBYPASSRLS NOCREATEDB NOCREATEROLE;
    END IF;
END
$$;

DO $$
DECLARE
    dbname text := current_database();
BEGIN
    EXECUTE format(
        'GRANT CONNECT, TEMP ON DATABASE %I TO resq_app, resq_scanner, resq_relay, resq_cleaner',
        dbname);
END
$$;

GRANT USAGE ON SCHEMA public TO resq_app, resq_scanner, resq_relay, resq_cleaner;

REVOKE ALL ON ALL TABLES IN SCHEMA public FROM resq_app, resq_scanner, resq_relay, resq_cleaner;
REVOKE ALL ON ALL SEQUENCES IN SCHEMA public FROM resq_app, resq_scanner, resq_relay, resq_cleaner;

GRANT SELECT, INSERT, UPDATE ON rides TO resq_app;
GRANT SELECT, INSERT, UPDATE ON ride_drivers TO resq_app;
GRANT SELECT, INSERT ON ride_history TO resq_app;
GRANT SELECT, INSERT ON outbox TO resq_app;
GRANT SELECT, INSERT, UPDATE ON idempotency_keys TO resq_app;
GRANT USAGE, SELECT ON SEQUENCE ride_history_id_seq TO resq_app;
GRANT USAGE, SELECT ON SEQUENCE outbox_id_seq TO resq_app;

-- Scanner lists due offers across tenants and cannot see the rest of the ride.
GRANT SELECT (id, tenant_id, status, offer_deadline) ON rides TO resq_scanner;

-- Relay publishes events and may only stamp sent_at.
GRANT SELECT ON outbox TO resq_relay;
GRANT UPDATE (sent_at) ON outbox TO resq_relay;

-- Cleaner drops expired idempotency keys and cannot read stored responses.
GRANT SELECT (expires_at), DELETE ON idempotency_keys TO resq_cleaner;

ALTER TABLE rides ENABLE ROW LEVEL SECURITY;
ALTER TABLE rides FORCE ROW LEVEL SECURITY;
ALTER TABLE ride_drivers ENABLE ROW LEVEL SECURITY;
ALTER TABLE ride_drivers FORCE ROW LEVEL SECURITY;
ALTER TABLE ride_history ENABLE ROW LEVEL SECURITY;
ALTER TABLE ride_history FORCE ROW LEVEL SECURITY;
ALTER TABLE outbox ENABLE ROW LEVEL SECURITY;
ALTER TABLE outbox FORCE ROW LEVEL SECURITY;
ALTER TABLE idempotency_keys ENABLE ROW LEVEL SECURITY;
ALTER TABLE idempotency_keys FORCE ROW LEVEL SECURITY;

-- Missing or blank app.tenant_id becomes NULL, and "tenant_id = NULL" matches nothing.
DROP POLICY IF EXISTS tenant_isolation ON rides;
CREATE POLICY tenant_isolation ON rides
    FOR ALL TO resq_app
    USING (tenant_id = NULLIF(current_setting('app.tenant_id', true), '')::uuid)
    WITH CHECK (tenant_id = NULLIF(current_setting('app.tenant_id', true), '')::uuid);

DROP POLICY IF EXISTS tenant_isolation ON ride_drivers;
CREATE POLICY tenant_isolation ON ride_drivers
    FOR ALL TO resq_app
    USING (tenant_id = NULLIF(current_setting('app.tenant_id', true), '')::uuid)
    WITH CHECK (tenant_id = NULLIF(current_setting('app.tenant_id', true), '')::uuid);

DROP POLICY IF EXISTS tenant_isolation ON ride_history;
CREATE POLICY tenant_isolation ON ride_history
    FOR ALL TO resq_app
    USING (tenant_id = NULLIF(current_setting('app.tenant_id', true), '')::uuid)
    WITH CHECK (tenant_id = NULLIF(current_setting('app.tenant_id', true), '')::uuid);

DROP POLICY IF EXISTS tenant_isolation ON outbox;
CREATE POLICY tenant_isolation ON outbox
    FOR ALL TO resq_app
    USING (tenant_id = NULLIF(current_setting('app.tenant_id', true), '')::uuid)
    WITH CHECK (tenant_id = NULLIF(current_setting('app.tenant_id', true), '')::uuid);

DROP POLICY IF EXISTS tenant_isolation ON idempotency_keys;
CREATE POLICY tenant_isolation ON idempotency_keys
    FOR ALL TO resq_app
    USING (tenant_id = NULLIF(current_setting('app.tenant_id', true), '')::uuid)
    WITH CHECK (tenant_id = NULLIF(current_setting('app.tenant_id', true), '')::uuid);

DROP POLICY IF EXISTS scanner_read ON rides;
CREATE POLICY scanner_read ON rides
    FOR SELECT TO resq_scanner
    USING (true);

DROP POLICY IF EXISTS relay_read ON outbox;
CREATE POLICY relay_read ON outbox
    FOR SELECT TO resq_relay
    USING (true);

DROP POLICY IF EXISTS relay_update ON outbox;
CREATE POLICY relay_update ON outbox
    FOR UPDATE TO resq_relay
    USING (true)
    WITH CHECK (true);

DROP POLICY IF EXISTS cleaner_read ON idempotency_keys;
CREATE POLICY cleaner_read ON idempotency_keys
    FOR SELECT TO resq_cleaner
    USING (true);

DROP POLICY IF EXISTS cleaner_delete ON idempotency_keys;
CREATE POLICY cleaner_delete ON idempotency_keys
    FOR DELETE TO resq_cleaner
    USING (true);

-- ============================================================================
-- 003_idempotency_content_type.sql
-- ============================================================================

ALTER TABLE idempotency_keys
    ADD COLUMN IF NOT EXISTS response_content_type text NULL;
