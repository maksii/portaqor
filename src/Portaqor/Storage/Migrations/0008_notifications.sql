-- One message per destination site. Erasure may narrow the audience before subsequent claims.
CREATE TABLE portaqor.notification (
    id                  uuid PRIMARY KEY,
    environment         text COLLATE "C" NOT NULL,
    site                text COLLATE "C" NOT NULL,
    originator_kind     text COLLATE "C" NOT NULL,
    originator_name     text COLLATE "C",
    contact_id          uuid,
    message_type        text COLLATE "C" NOT NULL,
    scope               text COLLATE "C",
    scope_key           text COLLATE "C",
    roles               text[] COLLATE "C" NOT NULL DEFAULT '{}',
    contacts            uuid[] NOT NULL DEFAULT '{}',
    exclude_contact_id  uuid,
    payload             jsonb NOT NULL,
    created_at          timestamptz NOT NULL DEFAULT now(),
    UNIQUE (id, environment, site),
    CHECK ((scope IS NULL) = (scope_key IS NULL)),
    CHECK ((originator_kind = 'contact') = (contact_id IS NOT NULL)),
    CHECK ((originator_kind IN ('system', 'schedule')) = (originator_name IS NOT NULL))
);

-- A tab keeps the lease only until acknowledgement, release or timeout. An acknowledgement
-- survives reconnects and restarts until the message itself expires.
CREATE TABLE portaqor.notification_receipt (
    notification_id uuid NOT NULL,
    environment     text COLLATE "C" NOT NULL,
    site            text COLLATE "C" NOT NULL,
    contact_id      uuid NOT NULL,
    lease           uuid UNIQUE,
    lease_until     timestamptz,
    acknowledged_at timestamptz,
    PRIMARY KEY (notification_id, contact_id),
    FOREIGN KEY (notification_id, environment, site) REFERENCES portaqor.notification (id, environment, site) ON DELETE CASCADE,
    CHECK ((lease IS NULL) = (lease_until IS NULL)),
    CHECK (acknowledged_at IS NULL OR lease IS NULL)
) WITH (autovacuum_vacuum_scale_factor = 0.02);
