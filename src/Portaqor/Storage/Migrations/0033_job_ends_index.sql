-- portaqor: no transaction
-- From a job to the work after its end: for erasure, and so that data stays until that work is done.
CREATE INDEX CONCURRENTLY IF NOT EXISTS job_ends ON portaqor.job (ends) WHERE ends IS NOT NULL;
