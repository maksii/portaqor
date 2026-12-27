-- portaqor: no transaction
-- Sweep expired leases without scanning active viewers.
CREATE INDEX CONCURRENTLY IF NOT EXISTS live_presence_expiry ON portaqor.live_presence (expires_at);
