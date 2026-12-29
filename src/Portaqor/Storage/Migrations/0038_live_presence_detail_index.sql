-- portaqor: no transaction
-- Sweep the details of closed pages without scanning those of open ones.
CREATE INDEX CONCURRENTLY IF NOT EXISTS live_presence_detail_expiry ON portaqor.live_presence_detail (expires_at);
