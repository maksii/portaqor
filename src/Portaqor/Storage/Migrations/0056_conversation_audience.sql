-- portaqor: no transaction
-- Find a visit's invitations even when thousands of other groups share the key.
CREATE INDEX CONCURRENTLY IF NOT EXISTS conversation_audience ON portaqor.conversation USING gin(audience);
