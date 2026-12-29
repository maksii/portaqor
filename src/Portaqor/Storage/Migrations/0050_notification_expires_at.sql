-- portaqor: no transaction
CREATE INDEX CONCURRENTLY IF NOT EXISTS notification_expires_at ON portaqor.notification (expires_at) WHERE expires_at IS NOT NULL;
