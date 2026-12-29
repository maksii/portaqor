-- portaqor: no transaction
CREATE INDEX CONCURRENTLY IF NOT EXISTS conversation_deadline ON portaqor.conversation_change (expires_at);
