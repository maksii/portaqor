-- portaqor: no transaction
-- For the list that a page gets when it opens. Only unfinished jobs that somebody else sees, so it stays small.
CREATE INDEX CONCURRENTLY IF NOT EXISTS job_shown ON portaqor.job (record_id) WHERE shown_on IS NOT NULL AND finished_at IS NULL;
