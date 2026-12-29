-- portaqor: no transaction
-- Unfinished jobs that no instance with OneAtATime has looked at.
CREATE INDEX CONCURRENTLY IF NOT EXISTS job_unchecked ON portaqor.job (job_type, environment, site, id) WHERE finished_at IS NULL AND NOT single_checked;
