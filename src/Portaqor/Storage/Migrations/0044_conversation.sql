-- An empty audience means every viewer on this site and key. For private rooms it includes the initiator.
-- Viewer references identify one continuous visit. Keep contact IDs separately for erasure.
CREATE UNLOGGED TABLE portaqor.conversation (
    environment  text COLLATE "C" NOT NULL,
    site         text COLLATE "C" NOT NULL,
    scope        text COLLATE "C" NOT NULL,
    scope_key    text COLLATE "C" NOT NULL,
    audience     uuid[] NOT NULL,
    id           uuid NOT NULL,
    contact_id   uuid NOT NULL,
    participants uuid[] NOT NULL,
    contacts     uuid[] NOT NULL,
    content      bytea NOT NULL,
    expires_at   timestamptz NOT NULL,
    PRIMARY KEY (environment, site, scope, scope_key, audience),
    UNIQUE (environment, site, id)
);
-- Even a sample of values in pg_statistic would put conversation text in the WAL.
ALTER TABLE portaqor.conversation
    ALTER COLUMN content SET STATISTICS 0,
    ALTER COLUMN contacts SET STATISTICS 0,
    ALTER COLUMN contact_id SET STATISTICS 0,
    ALTER COLUMN participants SET STATISTICS 0,
    ALTER COLUMN audience SET STATISTICS 0,
    ALTER COLUMN id SET STATISTICS 0,
    ALTER COLUMN scope_key SET STATISTICS 0;

-- A repeated send cannot bring back an entry that has fallen off the list. An end removes every receipt.
CREATE UNLOGGED TABLE portaqor.conversation_send (
    environment text COLLATE "C" NOT NULL,
    site        text COLLATE "C" NOT NULL,
    id          uuid NOT NULL,
    contact_id  uuid NOT NULL,
    request     uuid NOT NULL,
    PRIMARY KEY (environment, site, id, contact_id, request),
    FOREIGN KEY (environment, site, id) REFERENCES portaqor.conversation (environment, site, id) ON DELETE CASCADE
);
ALTER TABLE portaqor.conversation_send
    ALTER COLUMN contact_id SET STATISTICS 0,
    ALTER COLUMN id SET STATISTICS 0,
    ALTER COLUMN request SET STATISTICS 0;
