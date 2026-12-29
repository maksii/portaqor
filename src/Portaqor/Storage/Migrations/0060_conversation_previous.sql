-- portaqor: no transaction
CREATE INDEX CONCURRENTLY IF NOT EXISTS conversation_previous ON portaqor.conversation_control
    (environment, site, scope, scope_key, recipients, ended_at DESC) WHERE ended_at IS NOT NULL;
