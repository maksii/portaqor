-- portaqor: no transaction
-- Jobs about one record.
CREATE INDEX CONCURRENTLY IF NOT EXISTS job_record ON portaqor.job (record_id, id) WHERE record_id IS NOT NULL;
