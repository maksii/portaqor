-- portaqor: no transaction
CREATE INDEX CONCURRENTLY IF NOT EXISTS conversation_order ON portaqor.conversation_change (environment, site, id, number);
