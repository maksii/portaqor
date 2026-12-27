-- portaqor: no transaction
-- A single named recipient has a separate range. Shared audiences use the empty UUID.
CREATE INDEX CONCURRENTLY IF NOT EXISTS notification_by_recipient ON portaqor.notification ((
CASE
    WHEN cardinality(contacts) = 1 AND cardinality(roles) = 0 THEN contacts[1]
    ELSE '00000000-0000-0000-0000-000000000000'::uuid
END), environment, site, message_type, COALESCE(scope, ''::text), COALESCE(scope_key, ''::text), created_at, id);
