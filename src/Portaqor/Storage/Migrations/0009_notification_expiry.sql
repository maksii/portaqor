-- portaqor: no transaction
CREATE INDEX CONCURRENTLY IF NOT EXISTS notification_expiry ON portaqor.notification (created_at);
