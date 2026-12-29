-- portaqor: no transaction
-- Jobs of one site, newest first.
CREATE INDEX CONCURRENTLY IF NOT EXISTS job_site ON portaqor.job (environment, site, id);
