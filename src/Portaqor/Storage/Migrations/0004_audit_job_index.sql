-- portaqor: no transaction
-- The staff page follows one job through its attempts and staff actions, even across references.
CREATE INDEX CONCURRENTLY IF NOT EXISTS audit_entry_job ON portaqor.audit_entry (job_id, id) WHERE job_id IS NOT NULL;
