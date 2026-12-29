-- portaqor: no transaction
-- Problems about one record.
CREATE INDEX CONCURRENTLY IF NOT EXISTS request_problem_record ON portaqor.request_problem (record_id, id) WHERE record_id IS NOT NULL;
