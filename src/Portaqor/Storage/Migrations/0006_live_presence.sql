-- One short lease per contact, key and instance. Lost on database failover and rebuilt from authorized streams.
CREATE UNLOGGED TABLE portaqor.live_presence (
    environment text COLLATE "C" NOT NULL,
    site        text COLLATE "C" NOT NULL,
    scope       text COLLATE "C" NOT NULL,
    scope_key   text COLLATE "C" NOT NULL,
    contact_id  uuid NOT NULL,
    instance_id uuid NOT NULL,
    expires_at  timestamptz NOT NULL,
    PRIMARY KEY (environment, site, scope, scope_key, contact_id, instance_id)
) WITH (autovacuum_vacuum_scale_factor = 0.02);
