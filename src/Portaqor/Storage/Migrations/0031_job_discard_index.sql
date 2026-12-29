-- portaqor: no transaction
-- Ended jobs that still have their input and result, for the types that do not keep them.
CREATE INDEX CONCURRENTLY IF NOT EXISTS job_kept ON portaqor.job (job_type, finished_at) WHERE finished_at IS NOT NULL AND discarded_at IS NULL;
