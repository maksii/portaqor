-- portaqor: no transaction
CREATE INDEX CONCURRENTLY IF NOT EXISTS conversation_available ON portaqor.conversation_change (available);
