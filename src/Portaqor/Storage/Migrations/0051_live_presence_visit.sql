-- portaqor: no transaction
-- Visit references are random UUIDs. Check the site, scope and key on the matching lease rows.
CREATE INDEX CONCURRENTLY IF NOT EXISTS live_presence_visit ON portaqor.live_presence (viewer_id);
