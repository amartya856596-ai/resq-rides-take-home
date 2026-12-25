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
