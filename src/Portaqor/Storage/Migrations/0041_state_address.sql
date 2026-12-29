-- portaqor: no transaction
-- Older instances cannot read a scope key beginning with '!'. One logical entry even when changing its audience.
CREATE UNIQUE INDEX CONCURRENTLY IF NOT EXISTS state_address ON portaqor.shared_state (environment, site, name, ltrim(scope_key, '!'::text), entry_key);
