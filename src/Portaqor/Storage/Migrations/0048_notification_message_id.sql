-- portaqor: no transaction
CREATE INDEX CONCURRENTLY IF NOT EXISTS notification_message_id ON portaqor.notification (message_id) WHERE message_id IS NOT NULL;
