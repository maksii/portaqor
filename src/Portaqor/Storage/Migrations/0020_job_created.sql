-- portaqor: no transaction
-- Jobs of a period.
CREATE INDEX CONCURRENTLY IF NOT EXISTS job_created ON portaqor.job (created_at);
