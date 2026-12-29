-- portaqor: no transaction
-- Decides which of two starts at the same moment wins, on whichever instances they arrive.
CREATE UNIQUE INDEX CONCURRENTLY IF NOT EXISTS job_single ON portaqor.job (environment, site, job_type, single_key) WHERE finished_at IS NULL AND single_key IS NOT NULL;
