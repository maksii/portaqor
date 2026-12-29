-- portaqor: no transaction
-- Waits that end without an answer, by the time when they end.
CREATE INDEX CONCURRENTLY IF NOT EXISTS job_wait_continue ON portaqor.job (wait_continue_at) WHERE state = 'waiting'::text AND wait_deadline = 'infinity'::timestamp with time zone;
