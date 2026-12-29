-- An opaque identifier for one visit, shared by every instance that sees the same viewer on this key.
ALTER TABLE portaqor.live_presence ADD COLUMN viewer_id uuid NOT NULL DEFAULT gen_random_uuid();

-- Recipient metadata is separate from the event payload. Older readers ignore the new event kind.
ALTER TABLE portaqor.event ADD COLUMN state_audience jsonb;
ALTER TABLE portaqor.shared_state
    ADD COLUMN audience jsonb,
    ADD COLUMN viewers uuid[],
    ADD COLUMN appended boolean;

-- Include the same primary key and indexes. Keep the value out of the logged pg_statistic catalog too.
CREATE UNLOGGED TABLE portaqor.ephemeral_state (LIKE portaqor.shared_state INCLUDING ALL)
    WITH (fillfactor = 60, autovacuum_vacuum_scale_factor = 0.05, autovacuum_vacuum_threshold = 500, autovacuum_vacuum_cost_delay = 1);
ALTER TABLE portaqor.ephemeral_state ALTER COLUMN value SET STATISTICS 0;

-- Capture the visits, not just the people. Even when somebody returns before maintenance runs, their new visit cannot revive the entry.
CREATE FUNCTION portaqor.state_viewers(env text, portal text, address text, author uuid, audience jsonb) RETURNS uuid[]
    LANGUAGE plpgsql STABLE
AS $$
DECLARE
    visits uuid[];
BEGIN
    SELECT array_agg((
        SELECT p.viewer_id FROM portaqor.live_presence p
         WHERE (p.environment, p.site, p.scope, p.scope_key, p.contact_id) =
               (env, portal, split_part(ltrim(address, '!'), '/', 1), split_part(address, '/', 2), contact)
           AND p.expires_at > statement_timestamp() ORDER BY p.since, p.viewer_id LIMIT 1))
      INTO visits
      FROM (SELECT author AS contact WHERE author IS NOT NULL
            UNION SELECT value::uuid FROM jsonb_array_elements_text(audience->'contacts')) people;
    IF visits IS NULL OR array_position(visits, NULL) IS NOT NULL THEN
        RAISE EXCEPTION USING ERRCODE = 'PQ004', MESSAGE = 'A viewer is missing.';
    END IF;
    RETURN visits;
END
$$;

CREATE FUNCTION portaqor.state_present(env text, portal text, address text, visits uuid[]) RETURNS boolean
    LANGUAGE sql STABLE
AS $$
    SELECT visits IS NULL OR NOT EXISTS (
        SELECT 1 FROM unnest(visits) AS v(id)
         WHERE NOT EXISTS (
            SELECT 1 FROM portaqor.live_presence p
             WHERE (p.environment, p.site, p.scope, p.scope_key, p.viewer_id) =
                   (env, portal, split_part(ltrim(address, '!'), '/', 1), split_part(address, '/', 2), v.id)
               AND p.expires_at > statement_timestamp()))
$$;
