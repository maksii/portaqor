-- A row of its own for each retained message. Changing a read mark leaves every message untouched.
CREATE UNLOGGED TABLE portaqor.conversation_entry (
    environment text COLLATE "C" NOT NULL,
    site        text COLLATE "C" NOT NULL,
    id          uuid NOT NULL,
    sequence    bigint NOT NULL,
    contact_id  uuid NOT NULL,
    viewer_id   uuid NOT NULL,
    at          timestamptz NOT NULL DEFAULT clock_timestamp(),
    data        bytea NOT NULL,
    PRIMARY KEY (environment, site, id, sequence),
    FOREIGN KEY (environment, site, id) REFERENCES portaqor.conversation (environment, site, id) ON DELETE CASCADE
);
ALTER TABLE portaqor.conversation_entry
    ALTER COLUMN id SET STATISTICS 0,
    ALTER COLUMN contact_id SET STATISTICS 0,
    ALTER COLUMN viewer_id SET STATISTICS 0,
    ALTER COLUMN data SET STATISTICS 0;

ALTER TABLE portaqor.conversation ADD COLUMN min_participants integer NOT NULL DEFAULT 1;

-- Participants are distinct visits, not tabs. A newly arrived viewer cannot revive an expired group.
CREATE FUNCTION portaqor.conversation_active(members uuid[], viewers uuid[], minimum integer) RETURNS boolean
LANGUAGE sql IMMUTABLE STRICT PARALLEL SAFE AS $$
    SELECT CASE
        WHEN minimum = 1 THEN members && viewers
        -- A private group has at most twenty members. Avoid rebuilding a set of every viewer for each invitation.
        WHEN cardinality(members) <= 20 THEN
            (SELECT count(DISTINCT member) FROM unnest(members) member WHERE member = ANY(viewers)) >= minimum
        ELSE (SELECT count(*) FROM (SELECT unnest(members) INTERSECT SELECT unnest(viewers)) present) >= minimum
    END
$$;
