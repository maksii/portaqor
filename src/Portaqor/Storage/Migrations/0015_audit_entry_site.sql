-- portaqor: no transaction
-- Audit of one site, newest first.
CREATE INDEX CONCURRENTLY IF NOT EXISTS audit_entry_site ON portaqor.audit_entry (environment, site, id);
