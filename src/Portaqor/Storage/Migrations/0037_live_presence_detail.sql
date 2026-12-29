-- Since when a contact is there. An instance of the version before does not write it, so a contact that moves there begins again.
ALTER TABLE portaqor.live_presence ADD COLUMN since timestamptz NOT NULL DEFAULT now();

-- What an open page says about its contact, such as the part of the form. One row for each page, because a contact can have several. It ends with the
-- lease of the page. Lost on database failover: the pages then send it again.
CREATE UNLOGGED TABLE portaqor.live_presence_detail (
    environment text COLLATE "C" NOT NULL,
    site        text COLLATE "C" NOT NULL,
    scope       text COLLATE "C" NOT NULL,
    scope_key   text COLLATE "C" NOT NULL,
    contact_id  uuid NOT NULL,
    page_id     uuid NOT NULL,
    details     jsonb NOT NULL,
    set_at      timestamptz NOT NULL,
    expires_at  timestamptz NOT NULL,
    PRIMARY KEY (environment, site, scope, scope_key, contact_id, page_id)
) WITH (autovacuum_vacuum_scale_factor = 0.02);
