-- portaqor: no transaction
CREATE INDEX CONCURRENTLY IF NOT EXISTS conversation_observe ON portaqor.conversation_control (environment, site, id) WHERE observe AND ended_at IS NULL;
