-- portaqor: no transaction
CREATE INDEX CONCURRENTLY IF NOT EXISTS event_expires_at ON portaqor.event (expires_at) WHERE expires_at IS NOT NULL;
