-- portaqor: no transaction
CREATE INDEX CONCURRENTLY IF NOT EXISTS event_message_id ON portaqor.event (message_id) WHERE message_id IS NOT NULL;
