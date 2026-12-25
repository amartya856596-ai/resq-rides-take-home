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
