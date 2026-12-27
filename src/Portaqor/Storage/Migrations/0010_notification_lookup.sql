-- portaqor: no transaction
-- An empty string cannot be a scope or a key. Match both site and scoped filters by indexed equality.
CREATE INDEX CONCURRENTLY IF NOT EXISTS notification_lookup ON portaqor.notification (environment, site, message_type, COALESCE(scope, ''::text), COALESCE(scope_key, ''::text), created_at, id);
