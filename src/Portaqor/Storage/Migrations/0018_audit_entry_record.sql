-- portaqor: no transaction
-- Audit of one record.
CREATE INDEX CONCURRENTLY IF NOT EXISTS audit_entry_record ON portaqor.audit_entry (record_id, id) WHERE record_id IS NOT NULL;
