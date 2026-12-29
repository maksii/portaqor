-- portaqor: no transaction
-- Removing a job removes its rows here.
CREATE INDEX CONCURRENTLY IF NOT EXISTS created_row_job ON portaqor.created_row (job_id);
